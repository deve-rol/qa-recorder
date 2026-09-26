import AppKit

/// An overlay that stays visible on every Space, including other apps in full screen.
/// A plain NSWindow of a regular (Dock) app is not shown over full-screen apps; a
/// non-activating panel is.
class OverlayPanel: NSPanel {
    init(frame: NSRect) {
        super.init(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        setFrame(frame, display: false)
        isOpaque = false
        backgroundColor = .clear
        hasShadow = false
        isReleasedWhenClosed = false
        hidesOnDeactivate = false
        isFloatingPanel = true
        collectionBehavior = [.canJoinAllSpaces, .stationary, .fullScreenAuxiliary, .ignoresCycle]
    }
}

/// A coloured frame drawn just outside the recorded region. It never gets into the video:
/// the whole app is excluded from capture.
@MainActor
final class RegionFrameWindow {
    enum Style {
        case recording
        case paused
        case preview
    }

    private static let lineWidth: CGFloat = 3
    private let panel: OverlayPanel
    private let frameView: FrameView
    private var style: Style
    private var pulseCount = 0

    init(region: ResolvedRegion, style: Style) {
        // Outside the region where there is room; along the display edge it overlaps the region.
        let frame = region.globalRect.insetBy(dx: -Self.lineWidth, dy: -Self.lineWidth)
            .intersection(region.screen.frame)
        panel = OverlayPanel(frame: frame)
        panel.ignoresMouseEvents = true
        panel.level = .statusBar
        frameView = FrameView(frame: NSRect(origin: .zero, size: frame.size), lineWidth: Self.lineWidth)
        panel.contentView = frameView
        self.style = style
        apply()
    }

    func show() {
        panel.orderFrontRegardless()
    }

    func close() {
        panel.orderOut(nil)
    }

    func setStyle(_ style: Style) {
        self.style = style
        apply()
    }

    /// Briefly turns the frame yellow: confirmation that a bug was marked.
    func pulse() {
        pulseCount += 1
        apply()
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) { [weak self] in
            guard let self else { return }
            pulseCount -= 1
            apply()
        }
    }

    private func apply() {
        if pulseCount > 0 {
            frameView.color = .systemYellow
            frameView.dashed = false
            return
        }
        switch style {
        case .recording:
            frameView.color = .systemRed
            frameView.dashed = false
        case .paused:
            frameView.color = .systemOrange
            frameView.dashed = true
        case .preview:
            frameView.color = .systemBlue
            frameView.dashed = false
        }
    }

    /// Shows the frame briefly, e.g. right after a region is selected.
    static func flash(_ region: ResolvedRegion, seconds: Double = 1.2) {
        let frame = RegionFrameWindow(region: region, style: .preview)
        frame.show()
        DispatchQueue.main.asyncAfter(deadline: .now() + seconds) { frame.close() }
    }
}

private final class FrameView: NSView {
    let lineWidth: CGFloat
    var color: NSColor = .systemRed { didSet { needsDisplay = true } }
    var dashed = false { didSet { needsDisplay = true } }

    init(frame: NSRect, lineWidth: CGFloat) {
        self.lineWidth = lineWidth
        super.init(frame: frame)
    }

    required init?(coder: NSCoder) { fatalError("not used") }

    override func draw(_ dirtyRect: NSRect) {
        let path = NSBezierPath(rect: bounds.insetBy(dx: lineWidth / 2, dy: lineWidth / 2))
        path.lineWidth = lineWidth
        if dashed {
            path.setLineDash([10, 6], count: 2, phase: 0)
        }
        color.setStroke()
        path.stroke()
    }
}
