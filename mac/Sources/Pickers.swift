// MyDock: the Browser and VS Code shortcut keys. A tap opens Chrome's profile picker or a new Claude Code session in
// VS Code; a hold shows a list on the phone (Chrome profiles, VS Code's recent folders) to open one directly.
//
// Codes from the phone: 3 refresh the Chrome list, 4 refresh the VS Code list,
// 10*i + 5 open Chrome profile i, 10*i + 6 open VS Code folder i (1-based, from the list last sent).

import AppKit
import Foundation

final class Pickers {
    let hub: Hub
    weak var apps: RunningApps?
    let dir = supportDir + "/pick"
    let chromeDir = home + "/Library/Application Support/Google/Chrome"
    let codeStorage = home + "/Library/Application Support/Code/User/globalStorage/storage.json"
    let maxItems = 12
    var browser: [[String: Any]] = []   // dir, label, sub, color, pic, mt
    var vscode: [[String: Any]] = []    // label, sub, uri, remote
    let q = DispatchQueue(label: "mydock.pick", qos: .utility)

    var known: [String: [String: Any]] = [:] // dir -> label, sub, color, pic: the last profiles read, for when Chrome's folder is closed to MyDock
    var knownFile: String { dir + "/profiles.json" }

    init(hub: Hub) {
        self.hub = hub
        ensureDir(dir)
        known = (readJSON(knownFile) as? [String: [String: Any]]) ?? [:]
    }

    // ---------- taps ----------
    func tapChrome() {
        q.async { [weak self] in
            guard let self = self else { return }
            if let r = run("/usr/bin/open", ["-na", "Google Chrome", "--args", "--profile-picker"], timeout: 15), r.code != 0 {
                log("pick: Chrome's profile picker did not open: \(r.out.prefix(200))")
            }
            // a picker that was already open is reused but left behind Chrome's other windows: bring it forward
            pause(0.8)
            DispatchQueue.main.async {
                for t in ["Who's using Chrome?", "Who\u{2019}s using Chrome?"] { self.apps?.raise(bundle: "com.google.Chrome", title: t) }
            }
            self.refreshChrome()
        }
    }
    func tapVSCode() {
        spawn("/usr/bin/open", ["vscode://anthropic.claude-code/open"])
        q.async { [weak self] in self?.refreshVSCode() }
    }
    func refresh() { q.async { [weak self] in self?.refreshChrome(); self?.refreshVSCode() } }

    func act(_ n: Int) {
        switch n {
        case 1: tapChrome()
        case 2: tapVSCode()
        case 3: q.async { [weak self] in self?.refreshChrome() }
        case 4: q.async { [weak self] in self?.refreshVSCode() }
        default:
            let i = n / 10
            if n % 10 == 5 {
                q.async { [weak self] in
                    guard let self = self, let p = self.browser[safe: i - 1], let d = p["dir"] as? String else { log("pick: profile \(i) not in the list"); return }
                    spawn("/usr/bin/open", ["-na", "Google Chrome", "--args", "--profile-directory=\(d)"])
                    self.refreshChrome()
                }
            } else if n % 10 == 6 {
                q.async { [weak self] in
                    guard let self = self, let f = self.vscode[safe: i - 1], let uri = f["uri"] as? String else { log("pick: folder \(i) not in the list"); return }
                    let cli = "/Applications/Visual Studio Code.app/Contents/Resources/app/bin/code"
                    if fm.isExecutableFile(atPath: cli) { spawn(cli, ["--folder-uri", uri]) }
                    else if let u = URL(string: uri) { DispatchQueue.main.async { NSWorkspace.shared.open(u) } }
                    pause(1.5) // VS Code reorders its recent list once the folder opens
                    self.refreshVSCode()
                }
            }
        }
    }

    /// a profile's picture file for the phone
    func picPath(_ name: String) -> String? {
        guard name.range(of: "^[a-z0-9]+\\.jpg$", options: .regularExpression) != nil else { return nil }
        let p = dir + "/" + name
        return fm.fileExists(atPath: p) ? p : nil
    }

    // ---------- Chrome (runs on q) ----------
    private func refreshChrome() {
        let items = chromeProfiles()
        browser = items
        let out: [String: Any] = ["value": String(items.count), "title": "Chrome profile", "refresh": 3,
                                  "items": items.enumerated().map { i, p -> [String: Any] in
                                      var o: [String: Any] = ["v": 10 * (i + 1) + 5, "label": p["label"]!, "sub": p["sub"]!]
                                      if let c = p["color"] as? String { o["color"] = c }
                                      if let pic = p["pic"] as? String { o["icon"] = pic }
                                      return o
                                  }]
        DispatchQueue.main.async { self.hub.set("picker-browser", out) }
    }

    private func chromeProfiles() -> [[String: Any]] {
        guard let d = fm.contents(atPath: chromeDir + "/Local State"),
              let ls = (try? JSONSerialization.jsonObject(with: d)) as? [String: Any] else { return chromeProfilesByStat() }
        let prof = (ls["profile"] as? [String: Any]) ?? [:]
        let info = (prof["info_cache"] as? [String: [String: Any]]) ?? [:]
        let order0 = (prof["profiles_order"] as? [String]) ?? []
        let order = order0.filter { info[$0] != nil } + info.keys.sorted().filter { !order0.contains($0) }
        let out: [[String: Any]] = order.prefix(maxItems).map { dirName in
            let v = info[dirName]!
            var o: [String: Any] = ["dir": dirName, "label": (v["name"] as? String).flatMap { $0.isEmpty ? nil : $0 } ?? dirName,
                                    "sub": (v["user_name"] as? String) ?? ""]
            if let n = v["default_avatar_fill_color"] as? Int { o["color"] = String(format: "#%06x", n & 0xFFFFFF) }
            if let pic = picture(dirName) ?? known[dirName]?["pic"] as? String { o["pic"] = pic }
            return o
        }
        var k: [String: [String: Any]] = [:]
        for (i, o) in out.enumerated() { var x = o; x.removeValue(forKey: "dir"); x["n"] = i; k[o["dir"] as! String] = x }
        if jsonData(k) != jsonData(known) { known = k; writeFileAtomic(knownFile, jsonData(k)) }
        return out
    }
    /// The profile's Google picture as a small JPEG, made again only when Chrome's file changes.
    private func picture(_ dirName: String) -> String? {
        let src = chromeDir + "/" + dirName + "/Google Profile Picture.png"
        guard let a = try? fm.attributesOfItem(atPath: src), let mt = a[.modificationDate] as? Date else { return nil }
        let name = shortHash(dirName + "@" + String(mt.timeIntervalSince1970)) + ".jpg", out = dir + "/" + name
        if !fm.fileExists(atPath: out) {
            guard let img = NSImage(contentsOfFile: src), let tiff = img.tiffRepresentation, let rep = NSBitmapImageRep(data: tiff) else { return nil }
            let px = 72
            guard let small = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: px, pixelsHigh: px, bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true,
                                               isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0) else { return nil }
            NSGraphicsContext.saveGraphicsState()
            NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: small)
            NSColor.black.setFill(); NSRect(x: 0, y: 0, width: px, height: px).fill()
            rep.draw(in: NSRect(x: 0, y: 0, width: px, height: px))
            NSGraphicsContext.restoreGraphicsState()
            guard let j = small.representation(using: .jpeg, properties: [.compressionFactor: 0.7]) else { return nil }
            // drop this profile's older pictures
            for f in (try? fm.contentsOfDirectory(atPath: dir)) ?? [] where f.hasSuffix(".jpg") && f != name {
                if let old = try? fm.attributesOfItem(atPath: dir + "/" + f)[.modificationDate] as? Date, Date().timeIntervalSince(old) > 86400 * 30 {
                    try? fm.removeItem(atPath: dir + "/" + f)
                }
            }
            fm.createFile(atPath: out, contents: j, attributes: [.posixPermissions: 0o600])
        }
        return "/pick/" + name
    }
    /// macOS can refuse to let other apps open Chrome's folder; its profile folders can still be found by name.
    private func chromeProfilesByStat() -> [[String: Any]] {
        var found: [(Date, String)] = []
        for d in ["Default"] + (1...40).map({ "Profile \($0)" }) {
            let p = chromeDir + "/" + d
            var isDir: ObjCBool = false
            guard fm.fileExists(atPath: p, isDirectory: &isDir), isDir.boolValue else { continue }
            let used = (try? fm.attributesOfItem(atPath: p + "/Preferences")[.modificationDate] as? Date) ?? .distantPast
            found.append((used, d))
        }
        // in Chrome's own order when it was last read; profiles not seen then come after, most recently used first
        let byUse = found.sorted { $0.0 > $1.0 }.map { $0.1 }
        let names = Set(byUse)
        let ordered = known.keys.sorted { ((known[$0]?["n"] as? Int) ?? 999, $0) < ((known[$1]?["n"] as? Int) ?? 999, $1) }.filter { names.contains($0) }
            + byUse.filter { known[$0] == nil }
        return ordered.prefix(maxItems).map { d in
            var o: [String: Any] = known[d] ?? ["label": d == "Default" ? "Main profile" : d, "sub": "Chrome"]
            o["dir"] = d
            return o
        }
    }

    // ---------- VS Code (runs on q) ----------
    private func refreshVSCode() {
        guard let d = fm.contents(atPath: codeStorage), let st = (try? JSONSerialization.jsonObject(with: d)) as? [String: Any] else {
            log("pick: VS Code's recent list is not readable"); return
        }
        var out: [[String: Any]] = []
        let menus = ((st["lastKnownMenubarData"] as? [String: Any])?["menus"] as? [String: Any]) ?? [:]
        for it in ((menus["File"] as? [String: Any])?["items"] as? [[String: Any]]) ?? [] {
            for s in ((it["submenu"] as? [String: Any])?["items"] as? [[String: Any]]) ?? [] {
                guard s["id"] as? String == "openRecentFolder", let u = s["uri"] as? [String: Any] else { continue }
                let scheme = (u["scheme"] as? String) ?? "file", auth = (u["authority"] as? String) ?? "", path = (u["path"] as? String) ?? ""
                if path.isEmpty { continue }
                let trimmed = path.hasSuffix("/") ? String(path.dropLast()) : path
                let name = (trimmed as NSString).lastPathComponent.isEmpty ? path : (trimmed as NSString).lastPathComponent
                let enc = path.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? path
                var sub: String, uri: String
                if scheme == "file" {
                    sub = path.hasPrefix(home) ? "~" + path.dropFirst(home.count) : path
                    uri = "file://" + enc
                } else {
                    let parts = auth.split(separator: "+", maxSplits: 1)
                    let host = parts.count > 1 ? String(parts[1]) : auth
                    let kind = parts.count > 1 ? parts[0].replacingOccurrences(of: "-remote", with: "").uppercased() : scheme
                    sub = "\(kind): \(host) · \(path)"
                    uri = "\(scheme)://\(auth)\(enc)"
                }
                out.append(["label": name, "sub": sub, "uri": uri, "remote": scheme != "file"])
            }
        }
        vscode = Array(out.prefix(maxItems))
        let msg: [String: Any] = ["value": String(vscode.count), "title": "Open in VS Code", "refresh": 4,
                                  "items": vscode.enumerated().map { i, p -> [String: Any] in
                                      ["v": 10 * (i + 1) + 6, "label": p["label"]!, "sub": p["sub"]!, "glyph": (p["remote"] as? Bool) == true ? "remote" : "folder"]
                                  }]
        DispatchQueue.main.async { self.hub.set("picker-vscode", msg) }
    }
}
