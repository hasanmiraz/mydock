// MyDock: the Customise window. A web page (Resources/customise/customise.html, served by MyDock itself so its live
// preview of the phone can share this window's cookie) that reads and saves the settings through a message handler only
// this window has: no web page can change the settings over HTTP. The window's web view is let go when it closes.

import AppKit
import CoreImage
import WebKit

final class CustomiseWindow: NSObject, WKScriptMessageHandlerWithReply, NSWindowDelegate, WKNavigationDelegate {
    unowned let app: AppDelegate
    var window: NSWindow?
    var web: WKWebView?
    var appList: [[String: Any]]? = nil

    init(app: AppDelegate) { self.app = app }

    /// OBS connected, or could not (its state in the OBS section)
    func obsChanged() { web?.evaluateJavaScript("window.obsChanged && window.obsChanged()", completionHandler: nil) }
    /// Wi‑Fi changed (a phone paired, the lock started…): the window shows it now
    func wirelessChanged() { web?.evaluateJavaScript("window.wirelessChanged && window.wirelessChanged()", completionHandler: nil) }

    func show() {
        if window == nil {
            let cfg = WKWebViewConfiguration()
            cfg.userContentController.addScriptMessageHandler(self, contentWorld: .page, name: "mydock")
            cfg.websiteDataStore = .default()
            let w = WKWebView(frame: NSRect(x: 0, y: 0, width: 1180, height: 760), configuration: cfg)
            w.navigationDelegate = self
            w.setValue(false, forKey: "drawsBackground")
            let win = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1180, height: 760), styleMask: [.titled, .closable, .miniaturizable, .resizable],
                               backing: .buffered, defer: false)
            win.title = "Customise MyDock"
            win.minSize = NSSize(width: 900, height: 600)
            win.isReleasedWhenClosed = false
            win.contentView = w
            win.delegate = self
            win.appearance = NSAppearance(named: .darkAqua)
            win.backgroundColor = NSColor(srgbRed: 0x14 / 255, green: 0x13 / 255, blue: 0x11 / 255, alpha: 1)
            win.center()
            win.setFrameAutosaveName("MyDockCustomise")
            var r = URLRequest(url: URL(string: "http://127.0.0.1:\(K.port)/customise")!)
            r.setValue(app.server.windowKey, forHTTPHeaderField: "X-MyDock-Device") // the page gets it as its cookie
            w.load(r)
            window = win
            web = w
        }
        NSApp.setActivationPolicy(.regular) // so the window can come to the front and take the keyboard
        NSApp.activate(ignoringOtherApps: true)
        window?.makeKeyAndOrderFront(nil)
    }

    func windowWillClose(_ n: Notification) {
        app.wireless.retireTicket() // a QR code on screen stops working once the window is gone
        web?.configuration.userContentController.removeAllScriptMessageHandlers()
        web?.navigationDelegate = nil
        web = nil
        window?.contentView = nil
        window = nil
        appList = nil
        NSApp.setActivationPolicy(.accessory)
        DispatchQueue.main.async { [weak self] in self?.app.customise = nil }
    }

    // only MyDock's own page may load in this window; links open in the browser
    func webView(_ w: WKWebView, decidePolicyFor a: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        if let u = a.request.url, u.host == "127.0.0.1", u.port == Int(K.port) { decisionHandler(.allow); return }
        if let u = a.request.url, a.navigationType == .linkActivated { NSWorkspace.shared.open(u) }
        decisionHandler(.cancel)
    }

    func userContentController(_ uc: WKUserContentController, didReceive m: WKScriptMessage, replyHandler: @escaping (Any?, String?) -> Void) {
        guard m.frameInfo.isMainFrame, m.frameInfo.request.url?.path == "/customise",
              let body = m.body as? [String: Any], let op = body["op"] as? String else { replyHandler(nil, "not allowed"); return }
        switch op {
        case "getConfig":
            replyHandler(String(decoding: app.config.json, as: UTF8.self), nil)
        case "saveConfig":
            guard let s = body["data"] as? String, let d = try? JSONSerialization.jsonObject(with: Data(s.utf8)) as? [String: Any] else { replyHandler(nil, "bad settings"); return }
            let c = app.config.save(d)
            log("customise: settings saved")
            replyHandler(jsonString(c), nil)
        case "defaults":
            let d = (readJSON(resDir + "/defaults.json") as? [String: Any]) ?? [:]
            replyHandler(jsonString(Config.clean(d)), nil)
        case "icons":
            replyHandler((try? String(contentsOfFile: resDir + "/phone/icons.json", encoding: .utf8)) ?? "{}", nil)
        case "status":
            replyHandler(jsonString(["phone": app.adb.status, "connected": app.adb.connected, "ax": AXIsProcessTrusted(), "version": K.version]), nil)
        case "listApps":
            if let l = appList { replyHandler(jsonString(l), nil); return }
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                let l = CustomiseWindow.installedApps()
                DispatchQueue.main.async { self?.appList = l; replyHandler(jsonString(l), nil) }
            }
        case "appIcon":
            guard let b = body["data"] as? String, let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: b),
                  let png = pngOf(NSWorkspace.shared.icon(forFile: url.path), px: 64) else { replyHandler("", nil); return }
            replyHandler("data:image/png;base64," + png.base64EncodedString(), nil)
        case "chooseFile":
            let p = NSOpenPanel()
            p.canChooseFiles = true; p.canChooseDirectories = true; p.allowsMultipleSelection = false
            p.directoryURL = URL(fileURLWithPath: home)
            guard let win = window else { replyHandler("", nil); return }
            p.beginSheetModal(for: win) { r in
                let path = r == .OK ? (p.url?.path ?? "") : ""
                replyHandler(path.hasPrefix(home + "/") ? "~" + path.dropFirst(home.count) : path, nil)
            }
        case "wireless":
            replyHandler(jsonString(app.wireless.status()), nil)
        case "setPassword":
            replyHandler(app.wireless.setPassword((body["data"] as? String) ?? "") ?? "", nil) // "" = done, else what is wrong
        case "qr":
            guard let q = app.wireless.qrLink(), let img = qrImage(q.link) else {
                replyHandler(jsonString(["error": app.wireless.listening ? "This Mac has no Wi‑Fi address" : "Turn on Wi‑Fi first"]), nil); break
            }
            replyHandler(jsonString(["img": img, "until": Int64(q.until * 1000)]), nil)
        case "qrDone":
            app.wireless.retireTicket(); replyHandler(true, nil)
        case "removeDevice":
            app.wireless.remove((body["data"] as? String) ?? ""); replyHandler(true, nil)
        case "host":
            // what this computer offers; Customise hides the rest (Windows answers with its own list)
            replyHandler(jsonString(["os": "mac", "name": app.wireless.macName,
                                     "features": ["ax", "chromeProfiles", "vscode", "notifications", "media", "usb", "wifi", "obs", "appAudio"]]), nil)
        case "obs":
            replyHandler(jsonString(app.obs.status()), nil)
        case "obsSet":
            guard let s = body["data"] as? String, let d = try? JSONSerialization.jsonObject(with: Data(s.utf8)) as? [String: Any] else { replyHandler(nil, "bad settings"); return }
            app.obs.set(d)
            replyHandler(jsonString(app.obs.status()), nil)
        case "openAX":
            app.openAX(); replyHandler(true, nil)
        default:
            replyHandler(nil, "unknown")
        }
    }

    /// Apps in the usual places: name and bundle id, sorted by name.
    static func installedApps() -> [[String: Any]] {
        var out: [String: [String: Any]] = [:]
        let roots = ["/Applications", "/Applications/Utilities", "/System/Applications", "/System/Applications/Utilities", home + "/Applications"]
        for r in roots {
            for f in (try? fm.contentsOfDirectory(atPath: r)) ?? [] where f.hasSuffix(".app") {
                let p = r + "/" + f
                guard let b = Bundle(path: p), let id = b.bundleIdentifier, out[id] == nil else { continue }
                let name = (b.localizedInfoDictionary?["CFBundleDisplayName"] ?? b.infoDictionary?["CFBundleDisplayName"] ?? b.infoDictionary?["CFBundleName"]) as? String
                out[id] = ["name": (name?.isEmpty == false ? name! : String(f.dropLast(4))), "bundle": id, "file": String(f.dropLast(4))]
            }
        }
        return out.values.sorted { ($0["name"] as! String).localizedCaseInsensitiveCompare($1["name"] as! String) == .orderedAscending }
    }
}

/// A QR code as a PNG data URL: black on white, sharp pixels, for the Customise window.
func qrImage(_ text: String) -> String? {
    guard let f = CIFilter(name: "CIQRCodeGenerator") else { return nil }
    f.setValue(Data(text.utf8), forKey: "inputMessage")
    f.setValue("M", forKey: "inputCorrectionLevel")
    guard let img = f.outputImage?.transformed(by: CGAffineTransform(scaleX: 8, y: 8)) else { return nil }
    let rep = NSBitmapImageRep(ciImage: img)
    guard let png = rep.representation(using: .png, properties: [:]) else { return nil }
    return "data:image/png;base64," + png.base64EncodedString()
}
