import AppKit
import os
import RecorderCore
import ScreenCaptureKit

private let log = Logger(subsystem: "com.qa-tools.QARecorder", category: "recorder")

/// Recording session lifecycle: start, stop, pause while the Mac sleeps or is locked,
/// and the safety checks that keep an all-day recording from going wrong silently.
@MainActor
final class RecorderController: ObservableObject {
    enum State: Equatable {
        case idle
        case starting
        case recording
        case paused(String)
        case stopping
    }

    @Published private(set) var state: State = .idle
    @Published private(set) var sessionFolder: URL?
    @Published private(set) var filesWritten = 0
    @Published private(set) var bytesWritten: Int64 = 0
    @Published private(set) var bugsMarked = 0
    @Published private(set) var elapsed: TimeInterval = 0
    /// Last problem or notice, shown in the window until the next start.
    @Published private(set) var message: String?

    var isActive: Bool { state != .idle }

    private final class Session {
        let folder: URL
        let region: CaptureRegion
        let encoder: EncoderSettings
        let showsCursor: Bool
        let engine: CaptureEngine
        let activity: NSObjectProtocol
        var frame: RegionFrameWindow?
        var activeSince: Date?
        var accumulated: TimeInterval = 0

        init(folder: URL, region: CaptureRegion, encoder: EncoderSettings, showsCursor: Bool,
             engine: CaptureEngine, frame: RegionFrameWindow) {
            self.folder = folder
            self.region = region
            self.encoder = encoder
            self.showsCursor = showsCursor
            self.engine = engine
            self.frame = frame
            // Keeps App Nap from slowing down timers while the app sits in the background.
            activity = ProcessInfo.processInfo.beginActivity(options: .userInitiatedAllowingIdleSystemSleep,
                                                             reason: "Screen recording")
        }

        var totalActive: TimeInterval {
            accumulated + (activeSince.map { Date().timeIntervalSince($0) } ?? 0)
        }

        func markInactive() {
            accumulated = totalActive
            activeSince = nil
        }
    }

    private enum RecorderError: LocalizedError {
        case displayMissing

        var errorDescription: String? {
            "Экран, на котором выбрана область записи, не подключён."
        }
    }

    private static let minimumFreeBytes: Int64 = 2_000_000_000

    private let settings: AppSettings
    private let events = SystemEventMonitor()
    private var session: Session?
    private var pauseReasons: Set<PauseReason> = []
    private var lastOperation: Task<Void, Never>?
    private var clockTimer: Timer?
    private var housekeepingTimer: Timer?
    private var lastCleanup = Date.distantPast
    private var restartAttempts = 0
    private var lastRestart = Date.distantPast

    init(settings: AppSettings) {
        self.settings = settings
        events.onPause = { [weak self] in self?.pause(because: $0) }
        events.onResume = { [weak self] in self?.resume(from: $0) }
        events.onScreensChanged = { [weak self] in self?.screensChanged() }
        events.start()
        if SystemEventMonitor.isScreenLocked { pauseReasons.insert(.screenLocked) }

        housekeepingTimer = Timer.scheduledTimer(withTimeInterval: 30, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.housekeeping() }
        }
        runCleanup()
    }

    var statusText: String {
        switch state {
        case .idle: "Запись не идёт"
        case .starting: "Запускаю запись…"
        case .recording: "Идёт запись"
        case .paused(let reason): "Пауза: \(reason)"
        case .stopping: "Сохраняю последний файл…"
        }
    }

    func toggle() {
        isActive ? stop() : start()
    }

    // MARK: Start

    func start() {
        guard state == .idle else { return }
        message = nil
        let fm = FileManager.default
        guard let root = settings.outputFolder else {
            message = "Выберите папку, куда сохранять записи."
            return
        }
        var isDirectory: ObjCBool = false
        guard fm.fileExists(atPath: root.path, isDirectory: &isDirectory), isDirectory.boolValue else {
            message = "Папка «\(root.path)» не найдена. Выберите другую."
            return
        }
        guard fm.isWritableFile(atPath: root.path) else {
            message = "Нет прав на запись в папку «\(root.lastPathComponent)». Выберите другую."
            return
        }
        if let free = Self.freeSpace(at: root), free < Self.minimumFreeBytes {
            message = "На диске меньше 2 ГБ свободного места — освободите место или выберите другую папку."
            return
        }
        guard let region = settings.effectiveRegion, let resolved = region.resolve() else {
            message = "Экран, на котором выбрана область, не подключён. Выберите область заново."
            return
        }

        state = .starting
        let request = (root: root, title: settings.title, region: region,
                       encoder: settings.encoderSettings(for: resolved), showsCursor: settings.showsCursor,
                       segmentSeconds: Double(settings.segmentMinutes * 60))
        enqueue { [self] in
            // The frame goes up first: then the app has a window on screen and
            // ScreenCaptureKit lists it, so the whole app can be excluded from the video.
            let frame = RegionFrameWindow(region: resolved, style: .recording)
            frame.show()

            let content: SCShareableContent
            do {
                content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: false)
            } catch {
                frame.close()
                state = .idle
                reportStartFailure(error)
                return
            }

            let folder: URL
            do {
                folder = try FileNaming.createSessionFolder(in: request.root, title: request.title, start: Date())
            } catch {
                frame.close()
                state = .idle
                message = "Не удалось создать папку сессии: \(error.localizedDescription)"
                return
            }

            let writer = SegmentedVideoWriter(
                configuration: .init(directory: folder, title: request.title, encoder: request.encoder,
                                     segmentDuration: request.segmentSeconds),
                referenceHostTime: CaptureEngine.hostTimeNow())
            writer.onSegmentFinished = { [weak self] segment in
                DispatchQueue.main.async { self?.segmentFinished(segment) }
            }
            writer.onFailure = { [weak self] error in
                DispatchQueue.main.async { self?.writerFailed(error) }
            }
            let engine = CaptureEngine(writer: writer)
            engine.onStreamStopped = { [weak self] error in self?.streamStopped(error) }
            let session = Session(folder: folder, region: request.region, encoder: request.encoder,
                                  showsCursor: request.showsCursor, engine: engine, frame: frame)

            do {
                try await startStream(for: session, content: content)
            } catch {
                frame.close()
                ProcessInfo.processInfo.endActivity(session.activity)
                Self.removeFolderIfEmpty(folder)
                state = .idle
                reportStartFailure(error)
                return
            }

            self.session = session
            sessionFolder = folder
            filesWritten = 0
            bytesWritten = 0
            bugsMarked = 0
            restartAttempts = 0
            session.activeSince = Date()
            startClock()
            log.info("Recording started: \(folder.path, privacy: .public) \(request.encoder.width)x\(request.encoder.height)@\(request.encoder.fps)")
            if state == .starting {
                state = .recording
                // The screen may have been locked while the stream was starting.
                if !pauseReasons.isEmpty { pauseNow() }
            }
            runCleanup()
        }
    }

    private func startStream(for session: Session, content: SCShareableContent? = nil) async throws {
        guard let resolved = session.region.resolve() else { throw RecorderError.displayMissing }
        let shareable: SCShareableContent
        if let content {
            shareable = content
        } else {
            shareable = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: false)
        }
        guard let display = shareable.displays.first(where: { $0.displayID == resolved.displayID }) else {
            throw RecorderError.displayMissing
        }
        let pid = ProcessInfo.processInfo.processIdentifier
        let filter: SCContentFilter
        if let app = shareable.applications.first(where: { $0.processID == pid }) {
            filter = SCContentFilter(display: display, excludingApplications: [app], exceptingWindows: [])
        } else {
            filter = SCContentFilter(display: display,
                                     excludingWindows: shareable.windows.filter { $0.owningApplication?.processID == pid })
        }
        let configuration = SCStreamConfiguration.make(region: resolved, encoder: session.encoder,
                                                       showsCursor: session.showsCursor)
        try await session.engine.startStream(filter: filter, configuration: configuration)
    }

    private func reportStartFailure(_ error: Error) {
        let nsError = error as NSError
        let declined = nsError.domain == SCStreamErrorDomain && nsError.code == SCStreamError.userDeclined.rawValue
        if declined || !ScreenRecordingPermission.isGranted {
            ScreenRecordingPermission.request()
            message = "Нет разрешения на запись экрана. Включите QA Recorder в «Системных настройках» → "
                + "«Конфиденциальность и безопасность» → «Запись экрана» и перезапустите приложение."
            // Outside the current operation: a modal alert would block the operation queue.
            DispatchQueue.main.async { Self.showPermissionAlert() }
        } else {
            message = "Не удалось начать запись: \(error.localizedDescription)"
        }
        log.error("Start failed: \(error.localizedDescription, privacy: .public)")
    }

    private static func showPermissionAlert() {
        let alert = NSAlert()
        alert.messageText = "Нужно разрешение на запись экрана"
        alert.informativeText = "Откройте «Системные настройки» → «Конфиденциальность и безопасность» → "
            + "«Запись экрана» и включите QA Recorder. После этого перезапустите приложение."
        alert.addButton(withTitle: "Открыть настройки")
        alert.addButton(withTitle: "Позже")
        NSApp.activate()
        if alert.runModal() == .alertFirstButtonReturn {
            ScreenRecordingPermission.openSystemSettings()
        }
    }

    // MARK: Stop

    /// `reason` is set when the app stops on its own; the user then also gets a notification.
    func stop(reason: String? = nil) {
        guard isActive, state != .stopping else { return }
        state = .stopping
        if let reason {
            message = reason
            Notifier.post("Запись остановлена", reason)
            log.error("Stopped automatically: \(reason, privacy: .public)")
        }
        enqueue { [self] in
            guard let session else {
                state = .idle
                return
            }
            await session.engine.stopStream()
            await session.engine.waitForPendingFiles()
            session.markInactive()
            session.frame?.close()
            session.frame = nil
            ProcessInfo.processInfo.endActivity(session.activity)
            Self.removeFolderIfEmpty(session.folder)
            elapsed = session.totalActive
            self.session = nil
            clockTimer?.invalidate()
            clockTimer = nil
            state = .idle
            log.info("Recording stopped: \(self.filesWritten) files")
        }
    }

    /// For app termination: stops and waits until the last file is written.
    func stopAndWait() async {
        stop()
        await lastOperation?.value
    }

    // MARK: Bug marks

    /// «Здесь баг»: the file with this moment gets «_БАГ» at the end of its name and a red Finder tag
    /// once it is complete. The recording and file lengths are not affected.
    /// Confirmation is a sound and a yellow flash of the frame, not a notification banner:
    /// a banner would get into the recording and could cover the bug itself.
    func markBug() {
        guard let session, state == .recording || isPaused else {
            NSSound.beep()
            return
        }
        Task { [self] in
            let mark = await session.engine.markBug()
            guard !mark.isEmpty else {
                // Recording has just started and no file exists yet.
                NSSound.beep()
                return
            }
            bugsMarked += 1
            session.frame?.pulse()
            NSSound(named: "Tink")?.play()
            log.info("Bug marked: \(mark.currentFile ?? "-", privacy: .public) previous: \(mark.previousFile ?? "-", privacy: .public)")
        }
    }

    private var isPaused: Bool {
        if case .paused = state { return true }
        return false
    }

    // MARK: Pause while the Mac sleeps or is locked

    private func pause(because reason: PauseReason) {
        pauseReasons.insert(reason)
        if state == .recording { pauseNow() }
    }

    private func pauseNow() {
        guard let session else { return }
        state = .paused(pauseReasonsText)
        session.markInactive()
        session.frame?.setStyle(.paused)
        log.info("Paused: \(self.pauseReasonsText, privacy: .public)")
        enqueue { await session.engine.stopStream() }
    }

    private func resume(from reason: PauseReason) {
        pauseReasons.remove(reason)
        guard case .paused = state else { return }
        guard pauseReasons.isEmpty else {
            state = .paused(pauseReasonsText)
            return
        }
        enqueue { [self] in
            // Displays need a moment to come back after wake-up or unlock.
            try? await Task.sleep(for: .seconds(1.5))
            guard case .paused = state, pauseReasons.isEmpty, let session else { return }
            do {
                try await startStream(for: session)
                state = .recording
                session.activeSince = Date()
                session.frame?.setStyle(.recording)
                log.info("Resumed")
            } catch {
                stop(reason: "Не удалось продолжить запись после паузы: \(error.localizedDescription)")
            }
        }
    }

    private var pauseReasonsText: String {
        let order: [PauseReason] = [.screenLocked, .systemSleep, .displaySleep, .userSwitched]
        let text = order.filter(pauseReasons.contains).map(\.text).joined(separator: ", ")
        return text.isEmpty ? "продолжаю…" : text
    }

    // MARK: Problems during recording

    private func streamStopped(_ error: Error) {
        guard state == .recording, let session else { return }
        let nsError = error as NSError
        log.error("Stream stopped: \(nsError.domain, privacy: .public) \(nsError.code) \(error.localizedDescription, privacy: .public)")
        if nsError.domain == SCStreamErrorDomain && nsError.code == SCStreamError.userStopped.rawValue {
            stop(reason: "Запись остановлена через системное меню macOS.")
            return
        }
        guard session.region.resolve() != nil else {
            stop(reason: "Экран «\(session.region.displayName)» отключён — запись остановлена.")
            return
        }
        if Date().timeIntervalSince(lastRestart) > 300 { restartAttempts = 0 }
        restartAttempts += 1
        guard restartAttempts <= 3 else {
            stop(reason: "Запись прервалась: \(error.localizedDescription) Проверьте разрешение на запись экрана.")
            return
        }
        lastRestart = Date()
        enqueue { [self] in
            try? await Task.sleep(for: .seconds(2))
            guard state == .recording, let session = self.session else { return }
            do {
                try await startStream(for: session)
                log.info("Stream restarted")
            } catch {
                streamStopped(error)
            }
        }
    }

    private func writerFailed(_ error: Error) {
        stop(reason: "Ошибка записи файла: \(error.localizedDescription)")
    }

    private func segmentFinished(_ segment: SegmentedVideoWriter.Segment) {
        guard segment.url.deletingLastPathComponent().path == sessionFolder?.path else { return }
        filesWritten += 1
        bytesWritten += segment.bytes
    }

    private func screensChanged() {
        guard let session, state != .stopping, state != .idle else { return }
        guard let resolved = session.region.resolve() else {
            stop(reason: "Экран «\(session.region.displayName)» отключён — запись остановлена.")
            return
        }
        // Displays may have been rearranged: put the frame back around the region.
        let style: RegionFrameWindow.Style = state == .recording ? .recording : .paused
        session.frame?.close()
        let frame = RegionFrameWindow(region: resolved, style: style)
        frame.show()
        session.frame = frame
    }

    private func housekeeping() {
        if isActive, let root = settings.outputFolder, let free = Self.freeSpace(at: root), free < Self.minimumFreeBytes {
            stop(reason: "На диске осталось меньше 2 ГБ — запись остановлена.")
        }
        // A missed "unlocked" notification must not leave the recording paused forever.
        if pauseReasons.contains(.screenLocked) && !SystemEventMonitor.isScreenLocked {
            resume(from: .screenLocked)
        }
        if Date().timeIntervalSince(lastCleanup) > 3600 {
            runCleanup()
        }
    }

    // MARK: Helpers

    private func runCleanup() {
        lastCleanup = Date()
        guard settings.autoDeleteEnabled, let root = settings.outputFolder else { return }
        let days = settings.retentionDays
        let active = session?.folder
        Task.detached(priority: .utility) {
            let removed = RetentionCleaner.removeExpiredSessions(in: root, olderThanDays: days, excluding: active)
            for folder in removed {
                log.info("Deleted expired session: \(folder.lastPathComponent, privacy: .public)")
            }
        }
    }

    private func startClock() {
        clockTimer?.invalidate()
        elapsed = 0
        clockTimer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, let session = self.session else { return }
                self.elapsed = session.totalActive
            }
        }
    }

    /// Operations that touch the stream run one after another, so a quick lock/unlock
    /// or stop-while-starting cannot interleave.
    private func enqueue(_ operation: @escaping @MainActor () async -> Void) {
        let previous = lastOperation
        lastOperation = Task { @MainActor in
            await previous?.value
            await operation()
        }
    }

    private static func freeSpace(at url: URL) -> Int64? {
        let values = try? url.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey,
                                                       .volumeAvailableCapacityKey])
        if let important = values?.volumeAvailableCapacityForImportantUsage, important > 0 { return important }
        return values?.volumeAvailableCapacity.map(Int64.init)
    }

    /// A session stopped before the first file was written leaves nothing but the marker.
    private static func removeFolderIfEmpty(_ folder: URL) {
        let contents = (try? FileManager.default.contentsOfDirectory(atPath: folder.path)) ?? []
        if contents.allSatisfy({ $0 == SessionMarker.fileName || $0 == ".DS_Store" }) {
            try? FileManager.default.removeItem(at: folder)
        }
    }
}
