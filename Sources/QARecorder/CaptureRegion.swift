import AppKit
import CoreGraphics

/// Area of one display to record. Stored between launches, so the display is identified by its
/// UUID: `CGDirectDisplayID` may change after a reboot or reconnecting a monitor.
struct CaptureRegion: Codable, Equatable {
    var displayUUID: String
    var displayName: String
    /// In display points, origin at the top-left corner of the display (ScreenCaptureKit convention).
    var rect: CGRect
    /// Whole display: the rect is re-read at start, in case the resolution has changed.
    var isFullScreen: Bool

    static func fullScreen(of screen: NSScreen) -> CaptureRegion? {
        guard let uuid = screen.displayUUID else { return nil }
        return CaptureRegion(displayUUID: uuid, displayName: screen.localizedName,
                             rect: CGRect(origin: .zero, size: screen.frame.size), isFullScreen: true)
    }

    /// Primary display (the one with the menu bar).
    static var defaultRegion: CaptureRegion? {
        NSScreen.screens.first.flatMap(fullScreen(of:))
    }

    func resolve() -> ResolvedRegion? {
        guard let screen = NSScreen.screens.first(where: { $0.displayUUID == displayUUID }),
              let displayID = screen.displayID
        else { return nil }
        let bounds = CGRect(origin: .zero, size: screen.frame.size)
        let area = (isFullScreen ? bounds : rect.intersection(bounds)).integral
        guard area.width >= ResolvedRegion.minimumSide, area.height >= ResolvedRegion.minimumSide else { return nil }
        return ResolvedRegion(screen: screen, displayID: displayID, rect: area)
    }
}

/// A region matched to a display that is connected right now.
struct ResolvedRegion {
    static let minimumSide: CGFloat = 40

    let screen: NSScreen
    let displayID: CGDirectDisplayID
    let rect: CGRect

    /// Same area in AppKit global coordinates (origin at the bottom-left of the primary display).
    var globalRect: CGRect {
        let frame = screen.frame
        return CGRect(x: frame.minX + rect.minX, y: frame.maxY - rect.maxY, width: rect.width, height: rect.height)
    }

    func pixelsPerPoint(for scale: CaptureScale) -> CGFloat {
        scale == .retina ? screen.backingScaleFactor : 1
    }
}

extension NSScreen {
    var displayID: CGDirectDisplayID? {
        deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? CGDirectDisplayID
    }

    var displayUUID: String? {
        guard let id = displayID, let uuid = CGDisplayCreateUUIDFromDisplayID(id)?.takeRetainedValue() else { return nil }
        return CFUUIDCreateString(nil, uuid) as String
    }
}
