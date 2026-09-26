#if DEBUG
import AppKit
import SwiftUI

@MainActor
enum DebugRender {
    static func renderMainWindow(to url: URL) {
        _ = NSApplication.shared
        let defaults = UserDefaults(suiteName: "QARecorder.debug-render")!
        defaults.removePersistentDomain(forName: "QARecorder.debug-render")
        let settings = AppSettings(defaults: defaults)
        if CommandLine.arguments.contains("--with-folder") {
            settings.outputFolderPath = NSHomeDirectory() + "/Movies/QA записи"
            settings.title = "Регресс 2.14 — корзина"
        }
        let recorder = RecorderController(settings: settings)
        let actions = WindowActions(chooseFolder: {}, selectRegion: {}, useFullScreen: {}, toggleRecording: {}, markBug: {})
        let view = NSHostingView(rootView: ContentView(settings: settings, recorder: recorder, actions: actions))
        view.frame = NSRect(x: 0, y: 0, width: 560, height: 780)
        let window = NSWindow(contentRect: view.frame, styleMask: [.titled], backing: .buffered, defer: false)
        window.contentView = view
        window.appearance = NSAppearance(named: CommandLine.arguments.contains("--dark") ? .darkAqua : .aqua)
        view.layoutSubtreeIfNeeded()
        RunLoop.main.run(until: Date().addingTimeInterval(0.5))
        let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds)!
        view.cacheDisplay(in: view.bounds, to: rep)
        try? rep.representation(using: .png, properties: [:])?.write(to: url)
    }
}
#endif
