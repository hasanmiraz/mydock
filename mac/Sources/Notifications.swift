// MyDock: the Mac's notification banners, shown on the phone as a card for 3 seconds.
// macOS logs which app presents a banner (usernoted: "Presenting <NotificationRecord app:"<bundle id>" ... uuid:"<hex>"");
// the banner's text is then read from Notification Center through Accessibility (its group's AXIdentifier starts with
// that uuid). The log is only followed while a phone is connected and the setting is on.

import AppKit
import ApplicationServices
import Foundation

final class Notifications {
    let hub: Hub
    var proc: Process?
    var buf = Data()
    var seen: [String] = []
    var wanted = false
    var appCache: [String: (name: String, icon: String)] = [:]
    let work = DispatchQueue(label: "mydock.notify", qos: .utility)
    private let presentRe = try! NSRegularExpression(pattern: "^Presenting <NotificationRecord app:\"([^\"]+)\".*? uuid:\"([0-9A-Fa-f]+)\"")

    init(hub: Hub) { self.hub = hub }

    /// on: follow the log; off: stop following it
    func set(_ on: Bool) {
        wanted = on
        if on && proc == nil { startStream() }
        if !on, let p = proc { proc = nil; p.terminate() }
    }

    private func startStream() {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/log")
        p.arguments = ["stream", "--style", "ndjson", "--level", "default",
                       "--predicate", "process == \"usernoted\" AND eventMessage BEGINSWITH \"Presenting <NotificationRecord\""]
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = FileHandle.nullDevice
        p.standardInput = FileHandle.nullDevice
        buf.removeAll()
        pipe.fileHandleForReading.readabilityHandler = { [weak self] h in
            let d = h.availableData
            if d.isEmpty { h.readabilityHandler = nil; return }
            DispatchQueue.main.async { self?.feed(d) }
        }
        p.terminationHandler = { [weak self] t in
            DispatchQueue.main.async {
                guard let self = self, self.proc === t else { return }
                self.proc = nil
                log("notifications: log stream ended (\(t.terminationStatus)), restarting")
                DispatchQueue.main.asyncAfter(deadline: .now() + 3) { if self.wanted && self.proc == nil { self.startStream() } }
            }
        }
        do { try p.run(); proc = p } catch { log("notifications: \(error.localizedDescription)") }
    }

    private func feed(_ d: Data) {
        buf.append(d)
        if buf.count > 1_000_000 { buf.removeAll(); return }
        while let nl = buf.firstIndex(of: 0x0A) {
            let line = buf.subdata(in: buf.startIndex..<nl)
            buf.removeSubrange(buf.startIndex...nl)
            guard let j = try? JSONSerialization.jsonObject(with: line) as? [String: Any], let msg = j["eventMessage"] as? String else { continue }
            let ns = msg as NSString
            guard let m = presentRe.firstMatch(in: msg, range: NSRange(location: 0, length: ns.length)) else { continue }
            let bid = ns.substring(with: m.range(at: 1)), uuid = ns.substring(with: m.range(at: 2)).uppercased()
            if seen.contains(uuid) { continue }
            seen.append(uuid); if seen.count > 50 { seen.removeFirst() }
            let info = appInfo(bid)
            work.async { [weak self] in self?.send(bid, uuid, info) }
        }
    }

    /// the app's name and icon (an icon file the phone loads once)
    private func appInfo(_ bid: String) -> (name: String, icon: String) {
        if let c = appCache[bid] { return c }
        var name = bid, icon = ""
        if let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bid) {
            name = fm.displayName(atPath: url.path).replacingOccurrences(of: ".app", with: "")
            if let b = Bundle(url: url), let n = (b.localizedInfoDictionary?["CFBundleDisplayName"] ?? b.infoDictionary?["CFBundleDisplayName"] ?? b.infoDictionary?["CFBundleName"]) as? String, !n.isEmpty { name = n }
            let file = shortHash(bid), path = supportDir + "/icons/" + file + ".png"
            if !fm.fileExists(atPath: path), let png = pngOf(NSWorkspace.shared.icon(forFile: url.path), px: 144) {
                fm.createFile(atPath: path, contents: png, attributes: [.posixPermissions: 0o600])
            }
            if fm.fileExists(atPath: path) { icon = "/icon/" + file + ".png" }
        }
        appCache[bid] = (name, icon)
        return (name, icon)
    }

    private func findBanner(_ e: AXUIElement, prefix: String, depth: Int = 0) -> AXUIElement? {
        if let id = axAttr(e, kAXIdentifierAttribute) as? String, id.uppercased().hasPrefix(prefix) { return e }
        if depth > 8 { return nil }
        for c in axKids(e) { if let f = findBanner(c, prefix: prefix, depth: depth + 1) { return f } }
        return nil
    }
    private func readBanner(prefix: String) -> (title: String, sub: String, body: String)? {
        guard let nc = NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.notificationcenterui").first else { return nil }
        let app = axApp(nc.processIdentifier)
        for w in (axAttr(app, kAXWindowsAttribute) as? [AXUIElement]) ?? [] {
            guard let g = findBanner(w, prefix: prefix) else { continue }
            var t = "", s = "", b = ""
            func texts(_ e: AXUIElement, _ d: Int) {
                for c in axKids(e) {
                    if (axAttr(c, kAXRoleAttribute) as? String) == kAXStaticTextRole {
                        let v = (axAttr(c, kAXValueAttribute) as? String) ?? ""
                        switch (axAttr(c, kAXIdentifierAttribute) as? String) ?? "" {
                        case "title": t = v
                        case "subtitle": s = v
                        case "body": b = v
                        default: if b.isEmpty { b = v }
                        }
                    } else if d < 3 { texts(c, d + 1) }
                }
            }
            texts(g, 0)
            return (t, s, b)
        }
        return nil
    }

    /// runs on `work`
    private func send(_ bid: String, _ uuid: String, _ info: (name: String, icon: String)) {
        guard AXIsProcessTrusted() else { return }
        var found: (title: String, sub: String, body: String)? = nil
        for _ in 0..<20 { // the banner slides in a moment after the log line
            if let r = readBanner(prefix: uuid) { found = r; break }
            pause(0.1)
        }
        guard let f = found else { log("notifications: \(bid): banner not found"); return }
        if f.title.isEmpty && f.body.isEmpty { return }
        var obj: [String: Any] = ["t": "notify", "title": String((f.title.isEmpty ? info.name : f.title).prefix(200)),
                                  "text": String(f.body.prefix(600)), "app": info.name, "seconds": 3]
        if !f.sub.isEmpty { obj["sub"] = String(f.sub.prefix(200)) }
        if !info.icon.isEmpty { obj["icon"] = info.icon }
        DispatchQueue.main.async { [weak self] in self?.hub.event(obj) }
    }
}
