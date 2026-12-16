// The app's colours: the same palette as the pages from the computer (web/phone/app.css).
import UIKit

enum Look {
    static let accent = rgb(0xFF8A3D)       // main buttons, the code, the scanner's frame
    static let ink = rgb(0x17120C)          // text on the accent
    static let button = rgb(0x2C2925)       // other buttons, rows and fields
    static let high = rgb(0xF6F1E9)         // headings
    static let text = rgb(0xD9D4CC)
    static let dim = rgb(0x9A9288)
    static let warn = rgb(0xFFD257)

    static func primary(_ title: String) -> UIButton.Configuration { filled(title, accent, ink) }
    static func secondary(_ title: String) -> UIButton.Configuration { filled(title, button, text) }

    private static func filled(_ title: String, _ back: UIColor, _ front: UIColor) -> UIButton.Configuration {
        var c = UIButton.Configuration.filled()
        c.title = title
        c.baseBackgroundColor = back
        c.baseForegroundColor = front
        c.cornerStyle = .medium
        return c
    }

    private static func rgb(_ v: Int) -> UIColor {
        UIColor(red: CGFloat(v >> 16 & 255) / 255, green: CGFloat(v >> 8 & 255) / 255, blue: CGFloat(v & 255) / 255, alpha: 1)
    }
}
