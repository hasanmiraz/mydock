// MyDock: the USB link to the phone. adb's own server tells us when a phone comes and goes (host:track-devices on
// 127.0.0.1:5037), so nothing is polled. For each phone that comes: the phone's 127.0.0.1:8790 is pointed at MyDock's
// cable port (adb reverse), the MyDock phone app is installed or updated if needed, given the cable's key, and started.

import Foundation
import Network

final class Adb {
    let exe: String?
    let apk = resDir + "/MyDock.apk"
    let apkVersion = Int((try? String(contentsOfFile: resDir + "/apk-version.txt", encoding: .utf8))?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "") ?? 0
    let q = DispatchQueue(label: "mydock.adb", qos: .utility) // adb commands, one at a time
    var conn: NWConnection?
    var buf = Data()
    var devices: [String: String] = [:]  // serial -> state
    var ready: Set<String> = []          // phones set up
    var onChange: ((Bool) -> Void)?
    var status = "Looking for the phone"
    var retry = 1.0
    var handover: (() -> (fp: String, key: String)?)? // what the phone app needs for the cable

    init() {
        exe = [ "/opt/homebrew/bin/adb", home + "/Library/Android/sdk/platform-tools/adb", "/usr/local/bin/adb", resDir + "/adb"]
            .first { fm.isExecutableFile(atPath: $0) }
        if exe == nil { status = "adb is missing" }
    }

    var serial: String? { ready.sorted().first }
    var connected: Bool { serial != nil }

    func start() {
        guard exe != nil else { log("adb: not found"); return }
        track()
    }

    // ---------- adb server's device list ----------
    private func track() {
        let c = NWConnection(host: "127.0.0.1", port: 5037, using: .tcp)
        conn = c
        buf.removeAll()
        c.stateUpdateHandler = { [weak self] st in
            guard let self = self, self.conn === c else { return }
            switch st {
            case .ready:
                self.retry = 1
                let cmd = "host:track-devices"
                c.send(content: Data((String(format: "%04x", cmd.utf8.count) + cmd).utf8), completion: .contentProcessed { _ in })
                self.read(c)
            case .failed, .waiting:
                self.lost(c, startServer: true)
            default: break
            }
        }
        c.start(queue: .main)
    }

    private func read(_ c: NWConnection) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] d, _, done, err in
            guard let self = self, self.conn === c else { return }
            if let d = d { self.buf.append(d); self.parse() }
            if done || err != nil { self.lost(c, startServer: false) } else { self.read(c) }
        }
    }

    private func parse() {
        if buf.starts(with: Data("OKAY".utf8)) { buf.removeFirst(4) }
        if buf.starts(with: Data("FAIL".utf8)) { log("adb: track-devices refused"); buf.removeAll(); return }
        while buf.count >= 4, let n = Int(String(decoding: buf.prefix(4), as: UTF8.self), radix: 16), buf.count >= 4 + n {
            let body = String(decoding: buf.dropFirst(4).prefix(n), as: UTF8.self)
            buf.removeFirst(4 + n)
            var now: [String: String] = [:]
            for line in body.split(separator: "\n") {
                let p = line.split(separator: "\t")
                if p.count >= 2 { now[String(p[0])] = String(p[1]) }
            }
            update(now)
        }
    }

    private func lost(_ c: NWConnection, startServer: Bool) {
        c.cancel()
        guard conn === c else { return }
        conn = nil
        update([:])
        // adb's server is not running (or restarted): start it, then listen again; a little longer each time
        let wait = retry
        retry = min(30, retry * 2)
        if startServer, let x = exe { q.async { run(x, ["start-server"], timeout: 20) } }
        DispatchQueue.main.asyncAfter(deadline: .now() + wait) { [weak self] in if self?.conn == nil { self?.track() } }
    }

    private func update(_ now: [String: String]) {
        let was = connected
        for (s, st) in now where st == "device" && devices[s] != "device" { setup(s) }
        for s in ready where now[s] != "device" { ready.remove(s); log("adb: \(s) gone") }
        devices = now
        if now.isEmpty { status = "Phone not connected" }
        else if let st = now.values.first(where: { $0 != "device" }), ready.isEmpty {
            status = st == "unauthorized" ? "Allow USB debugging on the phone" : "Phone: \(st)"
        }
        if was != connected { onChange?(connected) }
    }

    // ---------- one phone ----------
    func setup(_ s: String, forceInstall: Bool = false) {
        guard let x = exe else { return }
        status = "Setting up the phone"
        let link = handover?()
        q.async { [weak self] in
            guard let self = self else { return }
            let t0 = Date()
            guard run(x, ["-s", s, "reverse", "tcp:\(K.port)", "tcp:\(Cable.port)"], timeout: 10)?.code == 0 else {
                log("adb: reverse failed on \(s)")
                DispatchQueue.main.async { self.status = "Could not reach the phone" }
                return
            }
            var have = self.installedVersion(s)
            var note = "", problem: String? = nil
            if fm.fileExists(atPath: self.apk) && (forceInstall || have < self.apkVersion) {
                DispatchQueue.main.async { self.status = "Installing MyDock on the phone — confirm on the phone if it asks" }
                let r = run(x, ["-s", s, "install", "-r", self.apk], timeout: 180)
                if r?.code == 0 { have = self.apkVersion; note = " (installed version \(self.apkVersion))" }
                else {
                    let out = (r?.out ?? "timed out").replacingOccurrences(of: "\n", with: " ")
                    let code = out.range(of: "INSTALL_[A-Z_]+", options: .regularExpression).map { String(out[$0]) } ?? String(out.suffix(160))
                    note = " (install failed: \(code))"
                    // Xiaomi and some others refuse installs over USB unless the person allows them on the phone
                    problem = code == "INSTALL_FAILED_USER_RESTRICTED"
                        ? "Install refused by the phone: turn on “Install via USB” in Developer options, then Reinstall"
                        : "The phone app could not be installed (\(code))"
                }
            }
            if have > 0 {
                var given = self.giveKey(s, link)
                run(x, ["-s", s, "shell", "am", "start", "-n", K.phoneActivity], timeout: 10)
                // some phones do not wake an app for this: now that it is open, it can be told
                for _ in 0..<3 where !given { Thread.sleep(forTimeInterval: 0.7); given = self.giveKey(s, link) }
                if !given {
                    note += " (the phone app did not take the cable's key)"
                    if problem == nil { problem = "The MyDock app on the phone is too old: Reinstall the phone app" }
                }
            }
            log("adb: \(s) ready in \(Int(Date().timeIntervalSince(t0) * 1000)) ms\(note)")
            DispatchQueue.main.async {
                guard self.devices[s] == "device" else { return }
                let was = self.connected
                self.ready.insert(s)
                self.status = problem ?? (have > 0 ? "Phone connected" : "Phone connected — MyDock app not installed")
                if !was { self.onChange?(true) }
            }
        }
    }

    /// Gives the phone app the cable's key. Through the shell's input, so the key is in no list of running programs, and to
    /// a receiver that only adb may call (it answers 1).
    private func giveKey(_ s: String, _ link: (fp: String, key: String)?) -> Bool {
        guard let x = exe, let l = link else { return false }
        // the flags: an app that was never opened is told too, and at once
        let r = run(x, ["-s", s, "shell"], timeout: 10, input: "am broadcast -f 268435488 -n \(K.phoneKeyReceiver) --es fp \(l.fp) --es key \(l.key) </dev/null\nexit\n")
        return r?.out.contains("result=1") == true
    }

    private func installedVersion(_ s: String) -> Int {
        guard let x = exe, let r = run(x, ["-s", s, "shell", "pm", "list", "packages", "--show-versioncode", K.phonePackage], timeout: 10),
              let m = r.out.range(of: "versionCode:(\\d+)", options: .regularExpression) else { return 0 }
        return Int(r.out[m].dropFirst("versionCode:".count)) ?? 0
    }

    func reinstall() { if let s = serial ?? devices.first(where: { $0.value == "device" })?.key { setup(s, forceInstall: true) } }
    func openOnPhone() { if let s = serial, let x = exe { q.async { run(x, ["-s", s, "shell", "am", "start", "-n", K.phoneActivity], timeout: 10) } } }

    /// The phone's newest last-known location (blocking: call off the main thread).
    func location() -> (lat: Double, lon: Double)? {
        guard let s = serial, let x = exe, let r = run(x, ["-s", s, "shell", "dumpsys", "location"], timeout: 10) else { return nil }
        guard let re = try? NSRegularExpression(pattern: "Location\\[\\w+ (-?\\d+\\.\\d+),(-?\\d+\\.\\d+) .*?et=\\+([0-9dhms]+)") else { return nil }
        var best: (Double, Double, Double)? = nil
        let ns = r.out as NSString
        for m in re.matches(in: r.out, range: NSRange(location: 0, length: ns.length)) {
            guard let la = Double(ns.substring(with: m.range(at: 1))), let lo = Double(ns.substring(with: m.range(at: 2))) else { continue }
            let et = ns.substring(with: m.range(at: 3))
            var ms = 0.0
            let ure = try! NSRegularExpression(pattern: "(\\d+)(ms|d|h|m|s)")
            let es = et as NSString
            for u in ure.matches(in: et, range: NSRange(location: 0, length: es.length)) {
                let n = Double(es.substring(with: u.range(at: 1))) ?? 0
                ms += n * (["d": 864e5, "h": 36e5, "m": 6e4, "s": 1e3, "ms": 1][es.substring(with: u.range(at: 2))] ?? 0)
            }
            if best == nil || ms > best!.2 { best = (la, lo, ms) }
        }
        return best.map { ($0.0, $0.1) }
    }
}
