import AppKit

MainActor.assumeIsolated {
    #if DEBUG
    // Development aid: `QARecorder --render-ui out.png` draws the main window into an image
    // (works without the screen recording permission).
    if let index = CommandLine.arguments.firstIndex(of: "--render-ui"), index + 1 < CommandLine.arguments.count {
        DebugRender.renderMainWindow(to: URL(fileURLWithPath: CommandLine.arguments[index + 1]))
        exit(0)
    }
    #endif

    let app = NSApplication.shared
    let delegate = AppDelegate()
    app.delegate = delegate
    withExtendedLifetime(delegate) {
        app.run()
    }
}
