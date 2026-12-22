// MyDock: the menu bar app. One process does everything: the phone's web server, the USB link, Running apps,
// Clipboard, notifications, the Shortcuts keys, and the Customise window.

import AppKit
import LocalAuthentication
import ServiceManagement

// ---------- the Shortcuts page ----------
final class Shortcuts {
    let config: Config
    let pick: Pickers
    let obs: Obs
    let presser = KeyPresser()
    init(config: Config, pick: Pickers, obs: Obs) { self.config = config; self.pick = pick; self.obs = obs }

    /// down: nil = a tap; true / false = a "keys" key that holds, pressed or let go on the phone
    func run(_ id: String, down: Bool? = nil) {
        if down == false { presser.release(id); return } // letting go is always allowed
        guard let k = config.key(id), let a = k["action"] as? [String: Any], let t = a["type"] as? String else { log("shortcut \(id): not found"); return }
        if macLocked() { log("shortcut \(id): refused, the Mac is locked"); return }
        if t == "keys", let b = a["keys"] as? String {
            if down == true { if a["hold"] as? Bool == true { presser.hold(id, b, down: true) } } else { presser.press(b) }
            return
        }
        if down != nil { return }
        switch t {
        case "app":
            if let b = a["bundle"] as? String, let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: b) { openApp(url) }
            else if let n = a["app"] as? String {
                if let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: n) { openApp(url) }
                else { spawn("/usr/bin/open", ["-a", n]) }
            }
        case "open":
            guard let p = a["path"] as? String else { return }
            if p.range(of: "^[a-zA-Z][a-zA-Z0-9+.-]*://", options: .regularExpression) != nil, let u = URL(string: p) { NSWorkspace.shared.open(u) }
            else { NSWorkspace.shared.open(URL(fileURLWithPath: (p as NSString).expandingTildeInPath)) }
        case "command":
            guard let c = a["command"] as? String else { return }
            let p = Process()
            p.executableURL = URL(fileURLWithPath: "/bin/sh")
            p.arguments = ["-c", c]
            p.currentDirectoryURL = URL(fileURLWithPath: home)
            p.standardInput = FileHandle.nullDevice; p.standardOutput = FileHandle.nullDevice; p.standardError = FileHandle.nullDevice
            do { try p.run() } catch { log("shortcut \(id): \(error.localizedDescription)") }
        case "chrome": pick.tapChrome()
        case "vscode": pick.tapVSCode()
        case "obs": obs.runKey(a)
        default: break
        }
    }
    private func openApp(_ url: URL) {
        let cfg = NSWorkspace.OpenConfiguration(); cfg.activates = true; cfg.addsToRecentItems = false
        NSWorkspace.shared.openApplication(at: url, configuration: cfg) { _, e in if let e = e { log("open \(url.lastPathComponent): \(e.localizedDescription)") } }
    }
}

// ---------- the phone's page: one document built from the parts in Resources/phone ----------
final class PhonePage {
    let dir = resDir + "/phone"
    let parts = ["index.html", "app.css", "app.js", "apps.html", "clip.html", "icons.json", "media.html", "tiles.html"]
    var html = Data()
    var hash = ""
    var stamp = ""

    func get() -> Data { refresh(); return html }
    var version: String { refresh(); return hash }

    private func refresh() {
        let s = parts.map { ((try? fm.attributesOfItem(atPath: dir + "/" + $0)[.modificationDate] as? Date)?.timeIntervalSince1970 ?? 0).description }.joined(separator: ",")
        guard s != stamp else { return }
        stamp = s
        let txt = parts.map { (try? String(contentsOfFile: dir + "/" + $0, encoding: .utf8)) ?? "" }
        hash = shortHash(txt.joined(separator: "\u{0}"))
        let page = txt[0].replacingOccurrences(of: "/*CSS*/", with: txt[1])
            .replacingOccurrences(of: "<!--APPS-->", with: txt[3])
            .replacingOccurrences(of: "<!--CLIP-->", with: txt[4])
            .replacingOccurrences(of: "<!--MEDIA-->", with: txt[6])
            .replacingOccurrences(of: "<!--TILES-->", with: txt[7])
            .replacingOccurrences(of: "/*JS*/", with: txt[2].replacingOccurrences(of: "/*ICONS*/null", with: txt[5].isEmpty ? "{}" : txt[5])
                                    .replacingOccurrences(of: "__UI__", with: hash))
            .replacingOccurrences(of: "__KIND__", with: "Mac").replacingOccurrences(of: "__FILES__", with: "Finder") // Windows: "PC", "Explorer"
        html = Data(page.utf8)
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    let server = HTTPServer()
    lazy var hub = Hub(server)
    let config = Config()
    let page = PhonePage()
    let adb = Adb()
    let wireless = Wireless()
    let cable = Cable()
    var apps: RunningApps!
    var clip: Clipboard!
    var lock: LockWatch!
    var notes: Notifications!
    var pick: Pickers!
    var media: Media!
    var audio: AppAudio!
    var keys: Shortcuts!
    var obs: Obs!
    var customise: CustomiseWindow?
    private var asking = false // Touch ID or the password is being asked for
    var item: NSStatusItem!
    var phones = 0

    func applicationDidFinishLaunching(_ n: Notification) {
        // one MyDock at a time
        let me = ProcessInfo.processInfo.processIdentifier
        if NSRunningApplication.runningApplications(withBundleIdentifier: Bundle.main.bundleIdentifier ?? "com.mydock.mac").contains(where: { $0.processIdentifier != me }) {
            // opening MyDock again shows Customise in the copy that is already running
            DistributedNotificationCenter.default().postNotificationName(.init("com.mydock.mac.customise"), object: nil, userInfo: nil, deliverImmediately: true)
            NSApp.terminate(nil); return
        }
        DistributedNotificationCenter.default().addObserver(self, selector: #selector(customiseNote(_:)), name: .init("com.mydock.mac.customise"), object: nil)
        ensureDir(supportDir); ensureDir(supportDir + "/icons")
        log("MyDock \(K.version) starting")

        apps = RunningApps(hub: hub, config: config)
        clip = Clipboard(hub: hub, config: config)
        lock = LockWatch(hub: hub)
        notes = Notifications(hub: hub)
        pick = Pickers(hub: hub)
        media = Media(hub: hub)
        audio = AppAudio(hub: hub)
        pick.apps = apps
        obs = Obs(hub: hub)
        obs.onState = { [unowned self] in self.customise?.obsChanged() }
        keys = Shortcuts(config: config, pick: pick, obs: obs)
        apps.weather.phoneLocation = { [weak self] in self?.adb.location() }

        server.handler = { [unowned self] r, c in self.route(r, c) }
        server.wireless = wireless
        wireless.server = server
        server.cable = cable
        cable.server = server
        cable.wireless = wireless
        adb.handover = { [unowned self] in self.cable.handover }
        wireless.onChange = { [unowned self] in self.customise?.wirelessChanged() }
        server.onStreams = { [unowned self] n in
            let was = self.phones
            self.phones = n
            if n > 0 && was == 0 { self.pick.refresh() }
            if n == 0 { self.keys.presser.releaseAll() } // no phone page left to let go of a held key
            self.updateNotes()
        }
        config.onChange = { [unowned self] in
            var m = Data("{\"t\":\"config\",\"config\":".utf8); m.append(self.config.json); m.append(Data("}".utf8))
            self.server.broadcast(m)
            self.wireless.set(self.config.wirelessOn)
            self.obs.configure(self.config)
            self.updateNotes()
        }
        adb.onChange = { [unowned self] on in
            log(on ? "phone connected" : "phone disconnected")
            self.updateNotes()
        }

        server.start()
        cable.start()
        wireless.set(config.wirelessOn)
        apps.start()
        clip.start()
        lock.start()
        media.start()
        adb.start()
        pick.refresh()
        obs.configure(config)
        setupMenu()
        if CommandLine.arguments.contains("--customise") { openCustomise() }

        let installed = Bundle.main.bundlePath.hasPrefix("/Applications/")
        if installed && !AXIsProcessTrusted() {
            // macOS asks the person (once) to allow MyDock in Accessibility; it cannot be granted from here
            _ = AXIsProcessTrustedWithOptions([kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary)
        }
        if installed && !UserDefaults.standard.bool(forKey: "loginItemSet") {
            UserDefaults.standard.set(true, forKey: "loginItemSet")
            do { try SMAppService.mainApp.register() } catch { log("open at login: \(error.localizedDescription)") }
        }
    }

    /// Mac notifications go to the phone only while one is there (cable or Wi‑Fi) and the setting is on.
    func updateNotes() {
        notes.set((adb.connected || server.lanStreams > 0) && config.notificationsOn)
        clip.setPhone(adb.connected || phones > 0)
    }

    // ---------- requests from the phone ----------
    func route(_ r: Request, _ c: Conn) {
        let p = r.path
        switch p {
        case "/", "/index.html":
            guard server.authorized(r, c) else { c.fail(401, c.lan ? "pair this phone with MyDock first" : "not allowed"); return }
            c.send(200, "text/html; charset=utf-8", page.get(), headers: ["Set-Cookie": server.keyCookie(r, c)]); return
        case "/customise":
            guard c.via == .window else { c.fail(404, "not here"); return } // Customise is for the Mac only
            guard server.authorized(r, c) else { c.fail(401, "Customise opens from MyDock's menu"); return }
            c.send(200, "text/html; charset=utf-8", fm.contents(atPath: resDir + "/customise/customise.html") ?? Data(), headers: ["Set-Cookie": server.keyCookie(r, c)]); return
        case "/favicon.ico":
            c.send(204, "text/plain", Data()); return
        case "/api/hello":
            wireless.prepareCode() // the phone notes the Wi‑Fi certificate over the cable, before it ever uses Wi‑Fi
            c.json(["os": "mac", "host": wireless.macName, "name": wireless.macName, "id": wireless.macId, "fp": wireless.fingerprint, "port": Int(Wireless.port), "wireless": wireless.listening]); return
        case "/api/join":
            guard c.lan else { c.fail(404, "not here"); return }
            pair(r, c); return
        default: break
        }
        guard server.authorized(r, c) else { c.fail(401, "not allowed"); return }
        if p == "/api/live" {
            server.addStream(c)
            c.event(hub.snapshot(config: config.json, ui: page.version))
            return
        }
        if p == "/api/ok" { c.ok(); return }
        if p.hasPrefix("/api/") {
            guard r.method == "POST" else { c.fail(405, "POST only"); return }
            let n = r.qi("n") ?? 0
            switch p {
            case "/api/press": keys.run(r.q("k") ?? "", down: r.q("d").map { $0 == "1" })
            case "/api/act/apps": apps.act(n)
            case "/api/act/clip": clip.act(n)
            case "/api/act/pick": pick.act(n)
            case "/api/act/media": media.act(n)
            case "/api/act/obs": if n == 9 || !macLocked() { obs.act(n) } else { log("obs: refused, the Mac is locked") }
            case "/api/act/audio": if n == 9 || !macLocked() { audio.act(n, key: r.q("k")) } else { log("app audio: refused, the Mac is locked") }
            default: c.fail(404, "no such thing"); return
            }
            c.ok(); return
        }
        if p == "/obs/frame.jpg" {
            // OBS's picture, one at a time: X-Wait says how long the page waits before it asks for the next (ms)
            guard !macLocked() else { c.send(503, "text/plain", Data("locked".utf8), headers: ["X-Wait": "3000"]); return }
            obs.frame(width: max(64, min(1920, r.qi("w") ?? 960))) { jpg, wait in
                if let d = jpg { c.send(200, "image/jpeg", d, headers: ["X-Wait": String(wait)]) }
                else { c.send(503, "text/plain", Data("no picture".utf8), headers: ["X-Wait": String(wait)]) }
            }
            return
        }
        if p == "/appicon" {
            if let f = keyIcon(r) { c.send(200, "image/png", fm.contents(atPath: f) ?? Data(), headers: ["Cache-Control": "max-age=86400"]) }
            else { c.fail(404, "no icon") }
            return
        }
        var file: String? = nil, type = "image/png", cache = "max-age=604800"
        let name = (p as NSString).lastPathComponent
        if p.hasPrefix("/icon/"), name.range(of: "^[a-z0-9]+\\.png$", options: .regularExpression) != nil {
            file = supportDir + "/icons/" + name; cache = "max-age=86400"
        } else if p.hasPrefix("/clip/") {
            file = clip.thumbPath(name); if name.hasSuffix(".jpg") { type = "image/jpeg" }
        } else if p.hasPrefix("/pick/") {
            file = pick.picPath(name); type = "image/jpeg"
        }
        if let f = file, let d = fm.contents(atPath: f) { c.send(200, type, d, headers: ["Cache-Control": cache]) }
        else { c.fail(404, "not found") }
    }

    /// The icon for a Shortcuts key: an app (?b=bundle id or ?a=app name) or what a path opens (?p=). Made once and kept.
    private func keyIcon(_ r: Request) -> String? {
        let ws = NSWorkspace.shared
        var target: URL?
        if let b = r.q("b"), b.range(of: "^[A-Za-z0-9._-]{1,200}$", options: .regularExpression) != nil {
            target = ws.urlForApplication(withBundleIdentifier: b)
        } else if let a = r.q("a"), !a.contains("/"), a.count < 200 {
            target = ["/Applications", "/System/Applications", "/System/Applications/Utilities", "/Applications/Utilities", home + "/Applications"]
                .map { URL(fileURLWithPath: $0 + "/" + a + ".app") }.first { fm.fileExists(atPath: $0.path) }
        } else if let p = r.q("p"), p.count < 2000 {
            if p.range(of: "^[a-zA-Z][a-zA-Z0-9+.-]*://", options: .regularExpression) != nil, let u = URL(string: p) {
                target = ws.urlForApplication(toOpen: u)
            } else {
                let path = (p as NSString).expandingTildeInPath
                var dir: ObjCBool = false
                if fm.fileExists(atPath: path, isDirectory: &dir) {
                    // a folder opens in Finder, so it shows Finder; a file shows its own icon
                    target = dir.boolValue && !ws.isFilePackage(atPath: path) ? ws.urlForApplication(withBundleIdentifier: "com.apple.finder") : URL(fileURLWithPath: path)
                }
            }
        }
        guard let t = target else { return nil }
        let f = supportDir + "/icons/k" + shortHash("256|" + t.path) + ".png"
        if !fm.fileExists(atPath: f) {
            guard let png = pngOf(ws.icon(forFile: t.path), px: 256) else { return nil }
            writeFileAtomic(f, png)
        }
        return f
    }

    /// A phone pairs over Wi‑Fi, with the password or a QR code. Only JSON is accepted, which a web page cannot send here
    /// without asking first (and nothing here answers that ask).
    private func pair(_ r: Request, _ c: Conn) {
        guard r.method == "POST" else { c.fail(405, "POST only"); return }
        guard (r.headers["content-type"] ?? "").lowercased().hasPrefix("application/json"),
              let b = try? JSONSerialization.jsonObject(with: r.body) as? [String: Any],
              let id = b["id"] as? String, id.range(of: "^[A-Za-z0-9-]{8,64}$", options: .regularExpression) != nil,
              b["password"] is String || b["ticket"] is String else { c.json(["error": "bad"], status: 400); return }
        let name = ((b["name"] as? String) ?? "Phone").trimmingCharacters(in: .whitespacesAndNewlines)
        switch wireless.pair(password: b["password"] as? String, ticket: b["ticket"] as? String, deviceId: id, name: name.isEmpty ? "Phone" : name) {
        case .ok(let token):
            c.json(["token": token, "mac": ["id": wireless.macId, "name": wireless.macName], "fp": wireless.fingerprint,
                    "port": Int(Wireless.port), "ips": Wireless.addresses()])
        case .wrong(let left): c.json(["error": "wrong", "left": left], status: 403)
        case .locked(let until):
            c.json(["error": "locked", "until": Int64(until * 1000), "minutes": max(1, Int(ceil((until - Date().timeIntervalSince1970) / 60)))], status: 429)
        case .off: c.json(["error": "off"], status: 409)
        case .expired: c.json(["error": "expired"], status: 410)
        }
    }

    // ---------- menu bar ----------
    func setupMenu() {
        // MyDock shows no menu bar of its own, but copy, paste, undo and select all in Customise need these shortcuts
        let main = NSMenu(), editItem = NSMenuItem(), edit = NSMenu(title: "Edit")
        for (t, a, k, shift) in [("Undo", "undo:", "z", false), ("Redo", "redo:", "z", true), ("Cut", "cut:", "x", false),
                                 ("Copy", "copy:", "c", false), ("Paste", "paste:", "v", false), ("Select All", "selectAll:", "a", false)] {
            let i = NSMenuItem(title: t, action: Selector(a), keyEquivalent: k)
            if shift { i.keyEquivalentModifierMask = [.command, .shift] }
            edit.addItem(i)
        }
        editItem.submenu = edit
        main.addItem(editItem)
        NSApp.mainMenu = main
        item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        let img = NSImage(systemSymbolName: "iphone.gen3.landscape", accessibilityDescription: "MyDock")
            ?? NSImage(systemSymbolName: "rectangle.on.rectangle", accessibilityDescription: "MyDock")
        img?.isTemplate = true
        item.button?.image = img
        let m = NSMenu()
        m.delegate = self
        m.autoenablesItems = false
        item.menu = m
    }

    func menuNeedsUpdate(_ m: NSMenu) {
        m.removeAllItems()
        let head = NSMenuItem(title: "MyDock — " + adb.status, action: nil, keyEquivalent: "")
        head.isEnabled = false
        m.addItem(head)
        if phones > 0 { let x = NSMenuItem(title: phones == 1 ? "Phone page open" : "\(phones) phone pages open", action: nil, keyEquivalent: ""); x.isEnabled = false; m.addItem(x) }
        if config.wirelessOn {
            let f = DateFormatter(); f.timeStyle = .short
            let t = wireless.locked ? "Wi‑Fi pairing locked until \(f.string(from: Date(timeIntervalSince1970: wireless.lockedUntil)))"
                : !wireless.hasPassword ? "Wi‑Fi: set a pairing password in Customise"
                : wireless.listening ? "Wi‑Fi on — \(server.lanStreams) phone\(server.lanStreams == 1 ? "" : "s") connected" : "Wi‑Fi starting…"
            let x = NSMenuItem(title: t, action: nil, keyEquivalent: ""); x.isEnabled = false; m.addItem(x)
        }
        m.addItem(.separator())
        add(m, "Customise…", #selector(openCustomise), ",")
        add(m, "Open MyDock on the phone", #selector(openOnPhone), "", enabled: adb.connected)
        add(m, "Reinstall the phone app", #selector(reinstall), "", enabled: !adb.devices.isEmpty)
        m.addItem(.separator())
        let ax = AXIsProcessTrusted()
        add(m, ax ? "Accessibility: allowed" : "Accessibility: needed — open settings…", #selector(openAX), "", enabled: !ax)
        add(m, "Full Disk Access (for Chrome profile names)…", #selector(openFDA), "")
        let login = NSMenuItem(title: "Open at login", action: #selector(toggleLogin), keyEquivalent: "")
        login.target = self
        login.state = SMAppService.mainApp.status == .enabled ? .on : .off
        m.addItem(login)
        add(m, "Show log", #selector(showLog), "")
        m.addItem(.separator())
        add(m, "Quit MyDock", #selector(quit), "q")
    }
    private func add(_ m: NSMenu, _ t: String, _ s: Selector, _ k: String, enabled: Bool = true) {
        let i = NSMenuItem(title: t, action: s, keyEquivalent: k)
        i.target = self
        i.isEnabled = enabled
        m.addItem(i)
    }

    func applicationShouldHandleReopen(_ s: NSApplication, hasVisibleWindows: Bool) -> Bool { openCustomise(); return false }

    @objc func customiseNote(_ n: Notification) { openCustomise() }
    /// Customise holds the settings, the commands the keys run and the pairing code: whoever opens it shows first that the
    /// Mac is theirs (Touch ID, Apple Watch or the Mac's password). A Mac without a password has nothing to ask for.
    @objc func openCustomise() {
        if customise != nil { customise?.show(); return }
        guard !asking else { return }
        let ctx = LAContext()
        var e: NSError?
        guard ctx.canEvaluatePolicy(.deviceOwnerAuthentication, error: &e) else {
            if e?.code == LAError.passcodeNotSet.rawValue { showCustomise() }
            else { log("customise: cannot ask for the password: \(e?.localizedDescription ?? "?")") }
            return
        }
        asking = true
        ctx.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: "open Customise") { ok, err in
            DispatchQueue.main.async {
                self.asking = false
                _ = ctx // kept until it has answered
                if ok { self.showCustomise() } else { log("customise: not opened (\(err?.localizedDescription ?? "no answer"))") }
            }
        }
    }
    private func showCustomise() {
        if customise == nil { customise = CustomiseWindow(app: self) }
        customise?.show()
    }
    @objc func openOnPhone() { adb.openOnPhone() }
    @objc func reinstall() { adb.reinstall() }
    @objc func openAX() {
        _ = AXIsProcessTrustedWithOptions([kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary)
        NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")!)
    }
    @objc func openFDA() { NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_AllFiles")!) }
    @objc func toggleLogin() {
        do {
            if SMAppService.mainApp.status == .enabled { try SMAppService.mainApp.unregister() } else { try SMAppService.mainApp.register() }
        } catch { log("open at login: \(error.localizedDescription)") }
    }
    @objc func showLog() { NSWorkspace.shared.open(URL(fileURLWithPath: supportDir + "/mydock.log")) }
    @objc func quit() { NSApp.terminate(nil) }
}
