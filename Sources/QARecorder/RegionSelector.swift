import AppKit

/// Full-screen overlay on every display: drag to select a region, click to take the whole
/// display, Esc or right click to cancel. Works like ⇧⌘4 in macOS screenshots, also on top
/// of an app in full screen: the overlay does not activate the app, so the Space stays put.
@MainActor
final class RegionSelector {
    private var windows: [SelectionWindow] = []
    private var completion: ((CaptureRegion?) -> Void)?

    var isActive: Bool { !windows.isEmpty }

    func begin(completion: @escaping (CaptureRegion?) -> Void) {
        guard !isActive else { return }
        self.completion = completion
        for screen in NSScreen.screens {
            let window = SelectionWindow(screen: screen) { [weak self] region in self?.finish(region) }
            windows.append(window)
            window.orderFrontRegardless()
        }
        let mouse = NSEvent.mouseLocation
        (windows.first { $0.frame.contains(mouse) } ?? windows.first)?.makeKey()
        NSCursor.crosshair.push()
    }

    private func finish(_ region: CaptureRegion?) {
        NSCursor.pop()
        windows.forEach { $0.orderOut(nil) }
        windows.removeAll()
        let completion = completion
        self.completion = nil
        completion?(region)
    }
}

private final class SelectionWindow: OverlayPanel {
    init(screen: NSScreen, onFinish: @escaping (CaptureRegion?) -> Void) {
        super.init(frame: screen.frame)
        level = .screenSaver
        contentView = SelectionView(screen: screen, onFinish: onFinish)
        acceptsMouseMovedEvents = true
    }

    override var canBecomeKey: Bool { true }
}

private final class SelectionView: NSView {
    private let screen: NSScreen
    private let onFinish: (CaptureRegion?) -> Void
    private var anchor: NSPoint?
    private var selection: NSRect?

    init(screen: NSScreen, onFinish: @escaping (CaptureRegion?) -> Void) {
        self.screen = screen
        self.onFinish = onFinish
        super.init(frame: NSRect(origin: .zero, size: screen.frame.size))
    }

    required init?(coder: NSCoder) { fatalError("not used") }

    override var acceptsFirstResponder: Bool { true }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func resetCursorRects() {
        addCursorRect(bounds, cursor: .crosshair)
    }

    override func viewDidMoveToWindow() {
        window?.makeFirstResponder(self)
    }

    override func mouseDown(with event: NSEvent) {
        anchor = clamped(convert(event.locationInWindow, from: nil))
        selection = nil
        needsDisplay = true
    }

    override func mouseDragged(with event: NSEvent) {
        guard let anchor else { return }
        let point = clamped(convert(event.locationInWindow, from: nil))
        selection = NSRect(x: min(anchor.x, point.x), y: min(anchor.y, point.y),
                           width: abs(point.x - anchor.x), height: abs(point.y - anchor.y)).integral
        needsDisplay = true
    }

    override func mouseUp(with event: NSEvent) {
        defer { anchor = nil }
        guard let selection, selection.width >= 4 || selection.height >= 4 else {
            // A click without dragging: the whole display.
            onFinish(CaptureRegion.fullScreen(of: screen))
            return
        }
        guard selection.width >= ResolvedRegion.minimumSide, selection.height >= ResolvedRegion.minimumSide,
              let uuid = screen.displayUUID
        else {
            NSSound.beep()
            self.selection = nil
            needsDisplay = true
            return
        }
        // View coordinates start at the bottom-left; ScreenCaptureKit wants the top-left.
        let rect = CGRect(x: selection.minX, y: bounds.height - selection.maxY,
                          width: selection.width, height: selection.height)
        onFinish(CaptureRegion(displayUUID: uuid, displayName: screen.localizedName, rect: rect, isFullScreen: false))
    }

    override func rightMouseDown(with event: NSEvent) {
        onFinish(nil)
    }

    override func keyDown(with event: NSEvent) {
        if event.keyCode == 53 { // Esc
            onFinish(nil)
        } else {
            super.keyDown(with: event)
        }
    }

    override func draw(_ dirtyRect: NSRect) {
        NSColor.black.withAlphaComponent(0.4).setFill()
        bounds.fill()

        if let selection {
            NSColor.clear.setFill()
            selection.fill(using: .copy)
            NSColor.white.setStroke()
            let border = NSBezierPath(rect: selection.insetBy(dx: -0.5, dy: -0.5))
            border.lineWidth = 1
            border.stroke()
            drawLabel("\(Int(selection.width)) × \(Int(selection.height))",
                      at: NSPoint(x: selection.minX, y: max(selection.minY - 26, 4)))
        }

        let hint = "Выделите область мышью  ·  Клик — весь экран  ·  Esc или правый клик — отмена"
        let size = (hint as NSString).size(withAttributes: labelAttributes)
        drawLabel(hint, at: NSPoint(x: (bounds.width - size.width) / 2, y: bounds.height - 80))
    }

    private let labelAttributes: [NSAttributedString.Key: Any] = [
        .font: NSFont.systemFont(ofSize: 13, weight: .medium),
        .foregroundColor: NSColor.white,
    ]

    private func drawLabel(_ text: String, at origin: NSPoint) {
        let size = (text as NSString).size(withAttributes: labelAttributes)
        let background = NSRect(x: origin.x - 8, y: origin.y - 4, width: size.width + 16, height: size.height + 8)
        NSColor.black.withAlphaComponent(0.7).setFill()
        NSBezierPath(roundedRect: background, xRadius: 6, yRadius: 6).fill()
        (text as NSString).draw(at: origin, withAttributes: labelAttributes)
    }

    private func clamped(_ point: NSPoint) -> NSPoint {
        NSPoint(x: point.x.clamped(to: 0...bounds.width), y: point.y.clamped(to: 0...bounds.height))
    }
}
