// Draws the iPhone app icon (1024×1024, opaque, full bleed): the same picture as the Mac's icon (tools/make-icon.swift),
// a phone on its side with its page laid out as blocks. iOS rounds the corners itself, so the tangerine fills the square.
//   swift ios/tools/make-icon.swift ios/MyDock/Assets.xcassets/AppIcon.appiconset/icon-1024.png
import AppKit
let out = CommandLine.arguments[1]
let px = 1024
let ctx = CGContext(data: nil, width: px, height: px, bitsPerComponent: 8, bytesPerRow: 0, space: CGColorSpace(name: CGColorSpace.sRGB)!,
                    bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)!
// the Mac icon's tile spans 100…924; map it onto the whole square
let k = CGFloat(px) / 824
ctx.scaleBy(x: k, y: k)
ctx.translateBy(x: -100, y: -100)
func box(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ r: CGFloat, _ c: Int) {
    ctx.setFillColor(CGColor(srgbRed: CGFloat(c >> 16 & 255) / 255, green: CGFloat(c >> 8 & 255) / 255, blue: CGFloat(c & 255) / 255, alpha: 1))
    ctx.addPath(CGPath(roundedRect: CGRect(x: x, y: y, width: w, height: h), cornerWidth: r, cornerHeight: r, transform: nil))
    ctx.fillPath()
}
box(100, 100, 824, 824, 0, 0xFF8A3D)
box(184, 304, 656, 416, 76, 0x17120C)
box(232, 352, 264, 320, 34, 0xF6F1E9)      // one tall block
box(520, 524, 272, 148, 34, 0xFF8A3D)      // one wide one, in the accent
box(520, 352, 124, 148, 34, 0xF6F1E9)
box(668, 352, 124, 148, 34, 0xF6F1E9)
let rep = NSBitmapImageRep(cgImage: ctx.makeImage()!)
try! rep.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: out))
