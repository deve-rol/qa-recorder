// Draws the app icon and writes Resources/AppIcon.icns.
// Run: swift scripts/make-icon.swift
import AppKit

func render(size: Int) -> Data {
    let s = CGFloat(size)
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8,
                               samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                               colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)

    // macOS icon grid: the rounded square takes ~80% of the canvas.
    let inset = s * 0.1
    let tile = NSRect(x: inset, y: inset, width: s - inset * 2, height: s - inset * 2)
    let radius = tile.width * 0.225
    NSGraphicsContext.saveGraphicsState()
    let shadow = NSShadow()
    shadow.shadowColor = NSColor.black.withAlphaComponent(0.3)
    shadow.shadowOffset = NSSize(width: 0, height: -s * 0.01)
    shadow.shadowBlurRadius = s * 0.02
    shadow.set()
    let tilePath = NSBezierPath(roundedRect: tile, xRadius: radius, yRadius: radius)
    NSGradient(starting: NSColor(calibratedRed: 0.20, green: 0.23, blue: 0.30, alpha: 1),
               ending: NSColor(calibratedRed: 0.08, green: 0.09, blue: 0.13, alpha: 1))!
        .draw(in: tilePath, angle: -90)
    NSGraphicsContext.restoreGraphicsState()

    // Viewfinder corners: "a selected region of the screen".
    let frame = tile.insetBy(dx: tile.width * 0.2, dy: tile.width * 0.2)
    let arm = frame.width * 0.24
    let line = NSBezierPath()
    line.lineWidth = tile.width * 0.045
    line.lineCapStyle = .round
    line.lineJoinStyle = .round
    for (corner, dx, dy) in [(NSPoint(x: frame.minX, y: frame.maxY), 1.0, -1.0),
                             (NSPoint(x: frame.maxX, y: frame.maxY), -1.0, -1.0),
                             (NSPoint(x: frame.minX, y: frame.minY), 1.0, 1.0),
                             (NSPoint(x: frame.maxX, y: frame.minY), -1.0, 1.0)] {
        line.move(to: NSPoint(x: corner.x, y: corner.y + dy * arm))
        line.line(to: corner)
        line.line(to: NSPoint(x: corner.x + dx * arm, y: corner.y))
    }
    NSColor.white.withAlphaComponent(0.92).setStroke()
    line.stroke()

    // Record dot.
    let dot = frame.width * 0.36
    let dotRect = NSRect(x: frame.midX - dot / 2, y: frame.midY - dot / 2, width: dot, height: dot)
    NSGradient(starting: NSColor(calibratedRed: 1.0, green: 0.36, blue: 0.33, alpha: 1),
               ending: NSColor(calibratedRed: 0.85, green: 0.12, blue: 0.14, alpha: 1))!
        .draw(in: NSBezierPath(ovalIn: dotRect), angle: -90)

    NSGraphicsContext.restoreGraphicsState()
    return rep.representation(using: .png, properties: [:])!
}

let root = URL(fileURLWithPath: CommandLine.arguments.count > 1 ? CommandLine.arguments[1] : ".")
let iconset = FileManager.default.temporaryDirectory.appendingPathComponent("AppIcon.iconset")
try? FileManager.default.removeItem(at: iconset)
try FileManager.default.createDirectory(at: iconset, withIntermediateDirectories: true)
for base in [16, 32, 128, 256, 512] {
    try render(size: base).write(to: iconset.appendingPathComponent("icon_\(base)x\(base).png"))
    try render(size: base * 2).write(to: iconset.appendingPathComponent("icon_\(base)x\(base)@2x.png"))
}
let output = root.appendingPathComponent("Resources/AppIcon.icns")
let iconutil = Process()
iconutil.executableURL = URL(fileURLWithPath: "/usr/bin/iconutil")
iconutil.arguments = ["-c", "icns", iconset.path, "-o", output.path]
try iconutil.run()
iconutil.waitUntilExit()
try render(size: 512).write(to: FileManager.default.temporaryDirectory.appendingPathComponent("AppIcon-preview.png"))
print(iconutil.terminationStatus == 0 ? "Wrote \(output.path)" : "iconutil failed")
