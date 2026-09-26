import AppKit
import Combine
import SwiftUI

/// Main window. While it is open the app has a Dock icon; once closed the app keeps running
/// in the menu bar only.
@MainActor
final class MainWindowController: NSObject, NSWindowDelegate {
    private let window: NSWindow
    private let settings: AppSettings
    private let regionSelector = RegionSelector()

    init(settings: AppSettings, recorder: RecorderController,
         toggleRecording: @escaping () -> Void, markBug: @escaping () -> Void) {
        self.settings = settings
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 560, height: 840),
                          styleMask: [.titled, .closable, .miniaturizable, .resizable],
                          backing: .buffered, defer: false)
        super.init()

        let actions = WindowActions(
            chooseFolder: { [weak self] in self?.chooseFolder() },
            selectRegion: { [weak self] in self?.selectRegion() },
            useFullScreen: { [weak self] in self?.useFullScreen() },
            toggleRecording: toggleRecording,
            markBug: markBug)
        let hosting = NSHostingController(rootView: ContentView(settings: settings, recorder: recorder, actions: actions))
        hosting.sizingOptions = [.minSize]
        window.contentViewController = hosting
        window.title = "QA Recorder"
        window.isReleasedWhenClosed = false
        window.delegate = self
        window.setContentSize(NSSize(width: 560, height: 840))
        window.center()
        window.setFrameAutosaveName("MainWindow")
    }

    func show() {
        NSApp.setActivationPolicy(.regular)
        window.makeKeyAndOrderFront(nil)
        NSApp.activate()
    }

    func windowWillClose(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)
    }

    private func chooseFolder() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        panel.allowsMultipleSelection = false
        panel.prompt = "Выбрать"
        panel.message = "Выберите папку, куда QA Recorder будет сохранять записи"
        if let folder = settings.outputFolder {
            panel.directoryURL = folder
        }
        panel.beginSheetModal(for: window) { [weak self] response in
            guard response == .OK, let url = panel.url else { return }
            self?.settings.outputFolderPath = url.path
        }
    }

    /// From the window or from the menu bar. Started from the menu bar over an app in full screen,
    /// it stays on that Space and does not bring the window back afterwards.
    func selectRegion() {
        let windowWasHere = window.isVisible && window.isOnActiveSpace
        if windowWasHere {
            // Out of the way, so the user sees what is underneath.
            window.orderOut(nil)
        }
        regionSelector.begin { [weak self] region in
            guard let self else { return }
            if let region {
                settings.region = region
                if let resolved = region.resolve() {
                    RegionFrameWindow.flash(resolved)
                }
            }
            if windowWasHere {
                show()
            }
        }
    }

    private func useFullScreen() {
        let screen = settings.region?.resolve()?.screen ?? NSScreen.screens.first
        settings.region = screen.flatMap(CaptureRegion.fullScreen(of:))
    }
}

/// Icon in the menu bar: grey when idle, red while recording, orange while paused.
@MainActor
final class StatusBarController: NSObject, NSMenuDelegate {
    private let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
    private let recorder: RecorderController
    private let settings: AppSettings
    private let toggleRecording: () -> Void
    private let markBug: () -> Void
    private let selectRegion: () -> Void
    private let showWindow: () -> Void
    private var stateObserver: AnyCancellable?

    init(recorder: RecorderController, settings: AppSettings, toggleRecording: @escaping () -> Void,
         markBug: @escaping () -> Void, selectRegion: @escaping () -> Void, showWindow: @escaping () -> Void) {
        self.recorder = recorder
        self.settings = settings
        self.toggleRecording = toggleRecording
        self.markBug = markBug
        self.selectRegion = selectRegion
        self.showWindow = showWindow
        super.init()
        let menu = NSMenu()
        menu.delegate = self
        item.menu = menu
        stateObserver = recorder.$state.sink { [weak self] state in
            MainActor.assumeIsolated { self?.updateIcon(for: state) }
        }
    }

    private func updateIcon(for state: RecorderController.State) {
        let symbol: String
        let color: NSColor?
        switch state {
        case .idle:
            symbol = "record.circle"
            color = nil
        case .starting, .recording, .stopping:
            symbol = "record.circle.fill"
            color = .systemRed
        case .paused:
            symbol = "pause.circle.fill"
            color = .systemOrange
        }
        var image = NSImage(systemSymbolName: symbol, accessibilityDescription: "QA Recorder")
        if let color {
            image = image?.withSymbolConfiguration(NSImage.SymbolConfiguration(paletteColors: [color]))
            image?.isTemplate = false
        } else {
            image?.isTemplate = true
        }
        item.button?.image = image
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        let status = NSMenuItem(title: recorder.statusText, action: nil, keyEquivalent: "")
        status.isEnabled = false
        menu.addItem(status)
        if recorder.isActive {
            let bugs = recorder.bugsMarked > 0 ? " · багов: \(recorder.bugsMarked)" : ""
            let details = NSMenuItem(
                title: "\(Format.duration(recorder.elapsed)) · файлов: \(recorder.filesWritten) · "
                    + "\(Format.bytes(recorder.bytesWritten))\(bugs)",
                action: nil, keyEquivalent: "")
            details.isEnabled = false
            menu.addItem(details)
        }
        menu.addItem(.separator())

        let toggle = NSMenuItem(title: recorder.isActive ? "Остановить запись" : "Начать запись",
                                action: #selector(toggleClicked), keyEquivalent: "r")
        toggle.keyEquivalentModifierMask = [.control, .option, .command]
        toggle.target = self
        toggle.isEnabled = recorder.state != .starting && recorder.state != .stopping
        menu.addItem(toggle)

        let bug = NSMenuItem(title: "Здесь баг", action: #selector(bugClicked), keyEquivalent: "b")
        bug.keyEquivalentModifierMask = [.control, .option, .command]
        bug.target = self
        bug.isEnabled = recorder.state == .recording || { if case .paused = recorder.state { true } else { false } }()
        menu.addItem(bug)

        let region = NSMenuItem(title: "Выбрать область…", action: #selector(regionClicked), keyEquivalent: "")
        region.target = self
        region.isEnabled = !recorder.isActive
        menu.addItem(region)

        let open = NSMenuItem(title: "Открыть папку записей", action: #selector(openFolder), keyEquivalent: "")
        open.target = self
        open.isEnabled = folderToOpen != nil
        menu.addItem(open)
        menu.addItem(.separator())

        let show = NSMenuItem(title: "Настройки и управление…", action: #selector(showClicked), keyEquivalent: "")
        show.target = self
        menu.addItem(show)
        menu.addItem(.separator())
        menu.addItem(NSMenuItem(title: "Завершить QA Recorder", action: #selector(NSApplication.terminate(_:)),
                                keyEquivalent: "q"))
    }

    private var folderToOpen: URL? {
        [recorder.sessionFolder, settings.outputFolder].compactMap { $0 }
            .first { FileManager.default.fileExists(atPath: $0.path) }
    }

    @objc private func toggleClicked() { toggleRecording() }
    @objc private func bugClicked() { markBug() }
    @objc private func regionClicked() { selectRegion() }
    @objc private func showClicked() { showWindow() }
    @objc private func openFolder() {
        if let folder = folderToOpen { NSWorkspace.shared.open(folder) }
    }
}

enum MainMenu {
    /// Without an Edit menu ⌘C/⌘V do not work in text fields of an AppKit-hosted window.
    static func make() -> NSMenu {
        let main = NSMenu()

        let app = NSMenu()
        app.addItem(withTitle: "О программе QA Recorder",
                    action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)), keyEquivalent: "")
        app.addItem(.separator())
        app.addItem(withTitle: "Скрыть QA Recorder", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        app.addItem(.separator())
        app.addItem(withTitle: "Завершить QA Recorder", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        main.addItem(submenu: app, title: "QA Recorder")

        let edit = NSMenu(title: "Правка")
        edit.addItem(withTitle: "Отменить", action: Selector(("undo:")), keyEquivalent: "z")
        edit.addItem(withTitle: "Повторить", action: Selector(("redo:")), keyEquivalent: "Z")
        edit.addItem(.separator())
        edit.addItem(withTitle: "Вырезать", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        edit.addItem(withTitle: "Скопировать", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        edit.addItem(withTitle: "Вставить", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        edit.addItem(withTitle: "Выбрать все", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        main.addItem(submenu: edit, title: "Правка")

        let window = NSMenu(title: "Окно")
        window.addItem(withTitle: "Свернуть", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        window.addItem(withTitle: "Закрыть", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        main.addItem(submenu: window, title: "Окно")
        NSApp.windowsMenu = window
        return main
    }
}

private extension NSMenu {
    func addItem(submenu: NSMenu, title: String) {
        let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
        item.submenu = submenu
        addItem(item)
    }
}
