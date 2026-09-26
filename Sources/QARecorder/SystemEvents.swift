import AppKit
import Carbon.HIToolbox
import CoreGraphics
import UserNotifications

// MARK: - Sleep, lock, display changes

enum PauseReason: Hashable {
    case screenLocked
    case systemSleep
    case displaySleep
    case userSwitched

    var text: String {
        switch self {
        case .screenLocked: "экран заблокирован"
        case .systemSleep: "Mac в режиме сна"
        case .displaySleep: "дисплей выключен"
        case .userSwitched: "активен другой пользователь"
        }
    }
}

@MainActor
final class SystemEventMonitor {
    var onPause: ((PauseReason) -> Void)?
    var onResume: ((PauseReason) -> Void)?
    var onScreensChanged: (() -> Void)?

    private var observers: [(NotificationCenter, NSObjectProtocol)] = []

    func start() {
        let workspace = NSWorkspace.shared.notificationCenter
        observe(workspace, NSWorkspace.willSleepNotification) { $0.onPause?(.systemSleep) }
        observe(workspace, NSWorkspace.didWakeNotification) { $0.onResume?(.systemSleep) }
        observe(workspace, NSWorkspace.screensDidSleepNotification) { $0.onPause?(.displaySleep) }
        observe(workspace, NSWorkspace.screensDidWakeNotification) { $0.onResume?(.displaySleep) }
        observe(workspace, NSWorkspace.sessionDidResignActiveNotification) { $0.onPause?(.userSwitched) }
        observe(workspace, NSWorkspace.sessionDidBecomeActiveNotification) { $0.onResume?(.userSwitched) }
        let distributed = DistributedNotificationCenter.default()
        observe(distributed, Notification.Name("com.apple.screenIsLocked")) { $0.onPause?(.screenLocked) }
        observe(distributed, Notification.Name("com.apple.screenIsUnlocked")) { $0.onResume?(.screenLocked) }
        observe(NotificationCenter.default, NSApplication.didChangeScreenParametersNotification) {
            $0.onScreensChanged?()
        }
    }

    /// Used to double-check a lock state in case an "unlocked" notification was missed.
    static var isScreenLocked: Bool {
        let info = CGSessionCopyCurrentDictionary() as? [String: Any]
        return info?["CGSSessionScreenIsLocked"] as? Bool ?? false
    }

    private func observe(_ center: NotificationCenter, _ name: Notification.Name,
                         _ handler: @escaping @MainActor (SystemEventMonitor) -> Void) {
        let token = center.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self else { return }
                handler(self)
            }
        }
        observers.append((center, token))
    }
}

// MARK: - Notifications

enum Notifier {
    /// UNUserNotificationCenter crashes outside an app bundle (e.g. a bare binary during development).
    private static var isAvailable: Bool { Bundle.main.bundleIdentifier != nil && Bundle.main.bundlePath.hasSuffix(".app") }

    static func requestAuthorization() {
        guard isAvailable else { return }
        UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound]) { _, _ in }
    }

    static func post(_ title: String, _ body: String) {
        guard isAvailable else { return }
        let content = UNMutableNotificationContent()
        content.title = title
        content.body = body
        content.sound = .default
        let request = UNNotificationRequest(identifier: UUID().uuidString, content: content, trigger: nil)
        UNUserNotificationCenter.current().add(request)
    }
}

// MARK: - Screen recording permission

enum ScreenRecordingPermission {
    static var isGranted: Bool { CGPreflightScreenCaptureAccess() }

    /// Shows the system prompt the first time and adds the app to the list in System Settings.
    static func request() {
        CGRequestScreenCaptureAccess()
    }

    static func openSystemSettings() {
        let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture")!
        NSWorkspace.shared.open(url)
    }
}

// MARK: - Global hotkeys

/// System-wide shortcut through Carbon: unlike an event monitor it needs no Accessibility permission.
final class GlobalHotKey {
    static let toggleRecording = (keyCode: UInt32(kVK_ANSI_R), display: "⌃⌥⌘R")
    static let markBug = (keyCode: UInt32(kVK_ANSI_B), display: "⌃⌥⌘B")

    private static var nextID: UInt32 = 1
    private let id: UInt32
    private var hotKeyRef: EventHotKeyRef?
    private var handlerRef: EventHandlerRef?
    private let action: () -> Void

    /// ⌃⌥⌘ + the key.
    init?(keyCode: UInt32, action: @escaping () -> Void) {
        id = Self.nextID
        Self.nextID += 1
        self.action = action
        var eventType = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        let status = InstallEventHandler(GetApplicationEventTarget(), { _, event, userData in
            guard let event, let userData else { return OSStatus(eventNotHandledErr) }
            let hotKey = Unmanaged<GlobalHotKey>.fromOpaque(userData).takeUnretainedValue()
            var pressed = EventHotKeyID()
            GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                              nil, MemoryLayout<EventHotKeyID>.size, nil, &pressed)
            // Every registered handler sees every hotkey: let the others handle theirs.
            guard pressed.id == hotKey.id else { return OSStatus(eventNotHandledErr) }
            DispatchQueue.main.async { hotKey.action() }
            return noErr
        }, 1, &eventType, Unmanaged.passUnretained(self).toOpaque(), &handlerRef)
        guard status == noErr else { return nil }

        let hotKeyID = EventHotKeyID(signature: OSType(0x5141_5252), id: id) // 'QARR'
        let modifiers = UInt32(controlKey | optionKey | cmdKey)
        guard RegisterEventHotKey(keyCode, modifiers, hotKeyID, GetApplicationEventTarget(), 0, &hotKeyRef) == noErr
        else {
            RemoveEventHandler(handlerRef)
            return nil
        }
    }

    deinit {
        if let hotKeyRef { UnregisterEventHotKey(hotKeyRef) }
        if let handlerRef { RemoveEventHandler(handlerRef) }
    }
}
