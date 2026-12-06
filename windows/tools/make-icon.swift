// Draws the application icon for Windows and writes src/QARecorder/AppIcon.ico.
// The same picture as the macOS icon (scripts/make-icon.swift in the repository root), on the
// Windows grid: the tile fills the canvas, no shadow, thicker strokes at small sizes.
// Run: swift windows/tools/make-icon.swift windows [preview-folder]
import AppKit

func bitmap(size: Int) -> NSBitmapImageRep {
    let s = CGFloat(size)
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8,
                               samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                               colorSpaceName: .deviceRGB, bytesPerRow: size * 4, bitsPerPixel: 32)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)

    // Small icons live on a pixel grid: the tile takes whole pixels, the strokes at least 1.5 px.
    let small = size <= 32
    let inset = small ? 0 : (s * 0.03).rounded()
    let tile = NSRect(x: inset, y: inset, width: s - inset * 2, height: s - inset * 2)
    let radius = tile.width * 0.22
    let tilePath = NSBezierPath(roundedRect: tile, xRadius: radius, yRadius: radius)
    NSGradient(starting: NSColor(calibratedRed: 0.20, green: 0.23, blue: 0.30, alpha: 1),
               ending: NSColor(calibratedRed: 0.08, green: 0.09, blue: 0.13, alpha: 1))!
        .draw(in: tilePath, angle: -90)

    // Viewfinder corners: "a selected region of the screen".
    let frame = tile.insetBy(dx: tile.width * (small ? 0.19 : 0.2), dy: tile.width * (small ? 0.19 : 0.2))
    let arm = frame.width * (small ? 0.27 : 0.24)
    let line = NSBezierPath()
    line.lineWidth = max(tile.width * 0.05, 1.5)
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
    NSColor.white.withAlphaComponent(0.94).setStroke()
    line.stroke()

    // Record dot.
    let dot = frame.width * (small ? 0.42 : 0.36)
    let dotRect = NSRect(x: frame.midX - dot / 2, y: frame.midY - dot / 2, width: dot, height: dot)
    NSGradient(starting: NSColor(calibratedRed: 1.0, green: 0.36, blue: 0.33, alpha: 1),
               ending: NSColor(calibratedRed: 0.85, green: 0.12, blue: 0.14, alpha: 1))!
        .draw(in: NSBezierPath(ovalIn: dotRect), angle: -90)

    NSGraphicsContext.restoreGraphicsState()
    return rep
}

extension Data {
    mutating func append16(_ value: Int) { append(contentsOf: [UInt8(value & 0xFF), UInt8((value >> 8) & 0xFF)]) }
    mutating func append32(_ value: Int) { append16(value & 0xFFFF); append16((value >> 16) & 0xFFFF) }
}

/// A picture the way small icons are stored in an .ico: an uncompressed bitmap, bottom row
/// first, blue-green-red-alpha, followed by an (empty) one-bit transparency mask.
func iconBitmap(_ rep: NSBitmapImageRep) -> Data {
    let size = rep.pixelsWide
    let pixels = rep.bitmapData!
    var data = Data()
    data.append32(40)            // BITMAPINFOHEADER
    data.append32(size)
    data.append32(size * 2)      // picture and mask
    data.append16(1)
    data.append16(32)
    data.append32(0)
    data.append32(size * size * 4)
    data.append32(0); data.append32(0); data.append32(0); data.append32(0)
    for y in stride(from: size - 1, through: 0, by: -1) {
        for x in 0..<size {
            let p = pixels + y * rep.bytesPerRow + x * 4
            let a = Int(p[3])
            // The drawing is premultiplied by alpha; icons are not.
            func straight(_ c: UInt8) -> UInt8 { a == 0 ? 0 : UInt8(min(255, (Int(c) * 255 + a / 2) / a)) }
            data.append(contentsOf: [straight(p[2]), straight(p[1]), straight(p[0]), UInt8(a)])
        }
    }
    let maskRow = ((size + 31) / 32) * 4
    data.append(Data(count: maskRow * size))
    return data
}

let root = URL(fileURLWithPath: CommandLine.arguments.count > 1 ? CommandLine.arguments[1] : "windows")
let preview = CommandLine.arguments.count > 2 ? URL(fileURLWithPath: CommandLine.arguments[2]) : nil

// The sizes Windows asks for at 100–250 % scaling: title bar and taskbar, Alt+Tab, Explorer.
let sizes = [16, 20, 24, 32, 40, 48, 64, 256]
var images: [(size: Int, data: Data)] = []
for size in sizes {
    let rep = bitmap(size: size)
    let png = rep.representation(using: .png, properties: [:])!
    // By convention only the 256-pixel picture is stored as PNG.
    images.append((size, size >= 256 ? png : iconBitmap(rep)))
    if let preview { try png.write(to: preview.appendingPathComponent("icon-\(size).png")) }
}

var ico = Data()
ico.append16(0)
ico.append16(1)                  // an icon
ico.append16(images.count)
var offset = 6 + 16 * images.count
for image in images {
    ico.append(UInt8(image.size >= 256 ? 0 : image.size))
    ico.append(UInt8(image.size >= 256 ? 0 : image.size))
    ico.append(0)
    ico.append(0)
    ico.append16(1)
    ico.append16(32)
    ico.append32(image.data.count)
    ico.append32(offset)
    offset += image.data.count
}
for image in images { ico.append(image.data) }

let output = root.appendingPathComponent("src/QARecorder/AppIcon.ico")
try ico.write(to: output)
print("Wrote \(output.path): \(sizes.map(String.init).joined(separator: ", ")) px, \(ico.count) bytes")
