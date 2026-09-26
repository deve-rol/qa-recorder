import AppKit

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    private let settings = AppSettings()
    private lazy var recorder = RecorderController(settings: settings)
    private var mainWindow: MainWindowController?
    private var statusBar: StatusBarController?
    private var hotKeys: [GlobalHotKey] = []

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.mainMenu = MainMenu.make()
        mainWindow = MainWindowController(settings: settings, recorder: recorder,
                                          toggleRecording: { [weak self] in self?.toggleRecording() },
                                          markBug: { [weak self] in self?.recorder.markBug() })
        statusBar = StatusBarController(recorder: recorder, settings: settings,
                                        toggleRecording: { [weak self] in self?.toggleRecording() },
                                        markBug: { [weak self] in self?.recorder.markBug() },
                                        selectRegion: { [weak self] in self?.mainWindow?.selectRegion() },
                                        showWindow: { [weak self] in self?.mainWindow?.show() })
        hotKeys = [
            GlobalHotKey(keyCode: GlobalHotKey.toggleRecording.keyCode) { [weak self] in
                MainActor.assumeIsolated { self?.toggleRecording() }
            },
            GlobalHotKey(keyCode: GlobalHotKey.markBug.keyCode) { [weak self] in
                MainActor.assumeIsolated { self?.recorder.markBug() }
            },
        ].compactMap { $0 }
        Notifier.requestAuthorization()
        mainWindow?.show()
    }

    /// Start/stop from the button, the menu bar or the hotkey. If recording cannot start
    /// (no folder, display gone…), bring up the window so the reason is visible.
    private func toggleRecording() {
        recorder.toggle()
        if recorder.state == .idle && recorder.message != nil {
            mainWindow?.show()
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        mainWindow?.show()
        return false
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        false
    }

    /// Quitting during a recording first finishes the current file, so it stays complete.
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        guard recorder.isActive else { return .terminateNow }
        Task {
            await recorder.stopAndWait()
            NSApp.reply(toApplicationShouldTerminate: true)
        }
        return .terminateLater
    }
}
