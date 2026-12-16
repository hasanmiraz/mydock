// Draws MyDock's icon at the sizes an .icns needs: a phone lying on its side on a flat tangerine square, its page laid out as blocks.
// With a second argument it also writes the Android launcher picture there.
import AppKit
let out = CommandLine.arguments[1]
try? FileManager.default.createDirectory(atPath: out, withIntermediateDirectories: true)
func rgb(_ v: Int) -> NSColor {
    NSColor(srgbRed: CGFloat(v >> 16 & 255) / 255, green: CGFloat(v >> 8 & 255) / 255, blue: CGFloat(v & 255) / 255, alpha: 1)
}
func draw(_ px: Int) -> Data {
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: px, pixelsHigh: px, bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true,
                               isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
    let s = CGFloat(px) / 1024
    func box(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ r: CGFloat, _ c: Int) {
        rgb(c).setFill()
        NSBezierPath(roundedRect: NSRect(x: x * s, y: y * s, width: w * s, height: h * s), xRadius: r * s, yRadius: r * s).fill()
    }
    box(100, 100, 824, 824, 185, 0xFF8A3D)
    box(184, 304, 656, 416, 76, 0x17120C)
    box(232, 352, 264, 320, 34, 0xF6F1E9)      // one tall block
    box(520, 524, 272, 148, 34, 0xFF8A3D)      // one wide one, in the accent
    box(520, 352, 124, 148, 34, 0xF6F1E9)
    box(668, 352, 124, 148, 34, 0xF6F1E9)
    NSGraphicsContext.restoreGraphicsState()
    return rep.representation(using: .png, properties: [:])!
}
for (name, px) in [("16x16", 16), ("16x16@2x", 32), ("32x32", 32), ("32x32@2x", 64), ("128x128", 128), ("128x128@2x", 256),
                   ("256x256", 256), ("256x256@2x", 512), ("512x512", 512), ("512x512@2x", 1024)] {
    try! draw(px).write(to: URL(fileURLWithPath: out + "/icon_" + name + ".png"))
}
if CommandLine.arguments.count > 2 { try! draw(192).write(to: URL(fileURLWithPath: CommandLine.arguments[2])) }
