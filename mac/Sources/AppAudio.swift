// MyDock: every app with sound, for the Media page's tabs (the same list and act codes as windows/src/Core/AppAudio.cs).
//
// What the Mac can tell, and do:
// - which apps are making sound: Core Audio's list of processes (macOS 14.2 and newer). A helper process (Chrome's, an
//   Electron app's) counts for its app; Safari's sound comes from WebKit's own process and counts for Safari.
// - mute an app: a Core Audio tap on its processes that keeps their sound from the speakers (macOS 14.2 and newer; macOS asks
//   once whether MyDock may record other apps' audio). Unmuting removes the tap. macOS has no volume per app, so there is none.
// - Music and Spotify: their track, play/pause, next, previous and their own volume, through AppleScript.
// - browser tabs that play (Chrome, Brave, Edge, Vivaldi, Safari): found and worked by a few lines of JavaScript run in each
//   tab through AppleScript: play/pause, volume and mute for that tab. The browser has to allow it ("Allow JavaScript from Apple
//   Events": Chrome's View → Developer, Safari's Develop menu); the page says so when it does not.
// macOS asks once for each app whether MyDock may control it (Automation).
//
// Nothing is looked at while the Media page is not on the phone's screen: act 9 (every 8 s from the page) keeps the list
// fresh for 25 s: apps every 2 s, browser tabs every 4 s.
//
// act codes: 9 the page is on screen; else n = app * 100000 + item * 1000 + code, app 1-based in the list last sent, item
// 0 for the app itself or 1-based in its items; code 1 play/pause, 2 next, 3 previous, 6 mute on/off, 100…200 volume 0…100 %.

import AppKit
import CoreAudio

final class AppAudio {
    let hub: Hub
    private let q = DispatchQueue(label: "mydock.app-audio")
    private var wantUntil = Date.distantPast   // main
    private var timer: Timer?                  // main
    private var busy = false                   // main
    private var ticks = 0                      // main

    // on q
    private struct Item { var title = "", sub = "", can = ""; var playing: Bool? = nil, vol: Int? = nil, muted: Bool? = nil; var ref: [String] = [] }
    private struct App { var key = "", name = "", icon = ""; var sound = false; var vol: Int? = nil, muted: Bool? = nil; var items: [Item] = []; var objs: [AudioObjectID] = [] }
    private var shown: [App] = []
    private var tabs: [String: [Item]] = [:]   // browser bundle id → its tabs with media, from the last look
    private var taps: [String: AudioObjectID] = [:] // app → the tap that mutes it
    private var hints: [String: String] = [:]  // what needs the person, by app

    private static let players = ["com.apple.Music", "com.spotify.client"]
    private static let chromes = ["com.google.Chrome", "com.brave.Browser", "com.microsoft.edgemac", "com.vivaldi.Vivaldi"]
    private static let safari = "com.apple.Safari"

    init(hub: Hub) { self.hub = hub }

    // ---------- from the phone (main) ----------
    private let volLock = NSLock()
    private var volumes: [String: Int] = [:] // a slider's latest value, not yet set (volLock)

    /// key: the app the phone meant. Its place in the list can have changed since the phone drew it; then the app is
    /// found by its key, and a tap for an app that has gone does nothing
    func act(_ n: Int, key: String? = nil) {
        want()
        if n == 9 { return }
        let a0 = n / 100000, i = n / 1000 % 100, code0 = n % 1000
        guard a0 >= 1, [1, 2, 3, 6].contains(code0) || (100...200).contains(code0) else { return }
        // a slider sends many while it moves: only the latest waits, so it never lags behind the finger
        let vk = "\(a0)/\(i)/\(key ?? "")"
        if code0 >= 100 {
            volLock.lock(); let waiting = volumes[vk] != nil; volumes[vk] = code0; volLock.unlock()
            if waiting { return }
        }
        q.async {
            var a = a0, code = code0
            if code >= 100 { self.volLock.lock(); code = self.volumes.removeValue(forKey: vk) ?? code; self.volLock.unlock() }
            if let key, a > self.shown.count || self.shown[a - 1].key != key { a = (self.shown.firstIndex { $0.key == key } ?? -1) + 1 }
            guard a >= 1, a <= self.shown.count else { return }
            let app = self.shown[a - 1]
            if i > 0 { guard i <= app.items.count else { return }; self.doItem(app, app.items[i - 1], code) }
            else { self.doApp(app, code) }
            usleep(200_000) // let it take effect, then show it
            self.refresh(tabsToo: true)
        }
    }

    private func want() {
        let was = Date() < wantUntil
        wantUntil = Date().addingTimeInterval(25)
        guard !was, timer == nil else { return }
        tick()
        timer = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in self?.tick() }
        timer?.tolerance = 0.3
    }
    private func tick() {
        guard Date() < wantUntil else { timer?.invalidate(); timer = nil; return }
        guard !busy else { return }
        busy = true
        ticks += 1
        let tabsToo = ticks % 2 == 1
        q.async { self.refresh(tabsToo: tabsToo); DispatchQueue.main.async { self.busy = false } }
    }

    // ---------- the list (on q) ----------
    private func refresh(tabsToo: Bool) {
        var apps: [String: App] = [:]
        let running = NSWorkspace.shared.runningApplications.filter { $0.activationPolicy == .regular && $0.bundleIdentifier != nil }
        func app(_ r: NSRunningApplication) -> App {
            let b = r.bundleIdentifier!
            return apps[b] ?? App(key: b, name: r.localizedName ?? b, icon: b)
        }
        // what makes sound, by app
        if #available(macOS 14.2, *) {
            for p in AppAudio.processes() {
                guard let owner = AppAudio.owner(p.pid, p.bundle, running) else { continue }
                var x = app(owner)
                x.objs.append(p.obj)
                x.sound = x.sound || p.out
                x.muted = taps[x.key] != nil
                apps[x.key] = x
            }
            for (k, t) in taps where apps[k] == nil { AudioHardwareDestroyProcessTap(t); taps.removeValue(forKey: k) } // the app is gone
        }
        // the players: their track and their own volume
        for r in running where AppAudio.players.contains(r.bundleIdentifier!) {
            var x = app(r)
            if let p = player(x.key) { x.vol = p.vol; x.items = [p.item]; x.sound = x.sound || p.item.playing == true }
            apps[x.key] = x
        }
        // browsers: the tabs that play, or played and are paused
        for r in running where AppAudio.chromes.contains(r.bundleIdentifier!) || r.bundleIdentifier == AppAudio.safari {
            let b = r.bundleIdentifier!
            if tabsToo && (apps[b]?.sound == true || !(tabs[b] ?? []).isEmpty || !AppAudio.knowsSound) { tabs[b] = browserTabs(b) }
            guard let t = tabs[b], !t.isEmpty else { continue }
            var x = app(r)
            x.items = t
            x.sound = x.sound || t.contains { $0.playing == true }
            apps[x.key] = x
        }
        for b in tabs.keys where !running.contains(where: { $0.bundleIdentifier == b }) { tabs.removeValue(forKey: b) }
        // listed while making sound, or with something that plays
        var l = apps.values.filter { $0.sound || !$0.items.isEmpty }
        // in the order they came: an app keeps its tab's place (sound coming and going does not move the tabs under a
        // finger); new ones after them, by name
        let was = Dictionary(shown.enumerated().map { ($1.key, $0) }, uniquingKeysWith: { a, _ in a })
        l.sort {
            let x = was[$0.key] ?? Int.max, y = was[$1.key] ?? Int.max
            return x != y ? x < y : $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending
        }
        l = Array(l.prefix(24)).map { var x = $0; x.items = Array(x.items.prefix(12)); return x }
        shown = l
        var o: [String: Any] = ["apps": l.map { a -> [String: Any] in
            let items = a.items.map { i -> [String: Any] in
                ["title": i.title, "sub": i.sub, "can": i.can, "playing": i.playing as Any? ?? NSNull(), "vol": i.vol as Any? ?? NSNull(), "muted": i.muted as Any? ?? NSNull()]
            }
            return ["key": a.key, "name": a.name, "icon": a.icon, "sound": a.sound, "vol": a.vol as Any? ?? NSNull(), "muted": a.muted as Any? ?? NSNull(), "items": items]
        }]
        if let h = hints.values.sorted().first { o["hint"] = h }
        DispatchQueue.main.async { self.hub.set("media-apps", o) }
    }

    /// whether this Mac can tell which apps make sound (macOS 14.2)
    private static var knowsSound: Bool { if #available(macOS 14.2, *) { return true } else { return false } }

    // ---------- Core Audio's processes (macOS 14.2) ----------
    @available(macOS 14.2, *)
    private static func processes() -> [(obj: AudioObjectID, pid: pid_t, bundle: String, out: Bool)] {
        var a = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyProcessObjectList, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var size: UInt32 = 0
        let sys = AudioObjectID(kAudioObjectSystemObject)
        guard AudioObjectGetPropertyDataSize(sys, &a, 0, nil, &size) == noErr, size > 0 else { return [] }
        var ids = [AudioObjectID](repeating: 0, count: Int(size) / MemoryLayout<AudioObjectID>.size)
        guard AudioObjectGetPropertyData(sys, &a, 0, nil, &size, &ids) == noErr else { return [] }
        return ids.compactMap { id -> (obj: AudioObjectID, pid: pid_t, bundle: String, out: Bool)? in
            var pa = AudioObjectPropertyAddress(mSelector: kAudioProcessPropertyPID, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
            var pid: pid_t = 0, ps = UInt32(MemoryLayout<pid_t>.size)
            guard AudioObjectGetPropertyData(id, &pa, 0, nil, &ps, &pid) == noErr, pid > 0 else { return nil }
            var ra = AudioObjectPropertyAddress(mSelector: kAudioProcessPropertyIsRunningOutput, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
            var out: UInt32 = 0, os = UInt32(MemoryLayout<UInt32>.size)
            _ = AudioObjectGetPropertyData(id, &ra, 0, nil, &os, &out)
            var ba = AudioObjectPropertyAddress(mSelector: kAudioProcessPropertyBundleID, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
            var name: Unmanaged<CFString>?, bs = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
            let bundle = AudioObjectGetPropertyData(id, &ba, 0, nil, &bs, &name) == noErr ? (name?.takeRetainedValue() as String?) ?? "" : ""
            return (id, pid, bundle, out != 0)
        }
    }

    /// the app a sound process belongs to: itself, the app whose helper it is, or Safari for WebKit's own process
    private static func owner(_ pid: pid_t, _ bundle: String, _ apps: [NSRunningApplication]) -> NSRunningApplication? {
        if let r = apps.first(where: { $0.processIdentifier == pid }) { return r }
        if bundle.hasPrefix("com.apple.WebKit.") { return apps.first { $0.bundleIdentifier == safari } }
        guard !bundle.isEmpty else { return nil }
        return apps.filter { bundle.hasPrefix($0.bundleIdentifier! + ".") }.max { $0.bundleIdentifier!.count < $1.bundleIdentifier!.count }
    }

    // ---------- AppleScript ----------
    /// runs a script; its output, or nil with the reason kept as a hint for that app
    private func osa(_ script: String, for app: String, name: String) -> String? {
        guard let r = run("/usr/bin/osascript", ["-e", script], timeout: 8) else { return nil }
        if r.code == 0 { hints.removeValue(forKey: app); return r.out }
        if r.out.contains("-1743") || r.out.lowercased().contains("not authorized") || r.out.lowercased().contains("not allowed") {
            hints[app] = "Allow MyDock to control \(name): System Settings → Privacy & Security → Automation"
        }
        log("app audio: \(name): \(r.out.trimmingCharacters(in: .whitespacesAndNewlines).prefix(200))")
        return nil
    }
    private func appName(_ b: String) -> String {
        NSRunningApplication.runningApplications(withBundleIdentifier: b).first?.localizedName ?? b
    }

    private func player(_ b: String) -> (vol: Int?, item: Item)? {
        let s = """
        tell application id "\(b)"
          set s to (player state as text)
          set v to sound volume
          set t to ""
          set a to ""
          try
            set t to name of current track
            set a to artist of current track
          end try
          return s & linefeed & v & linefeed & t & linefeed & a
        end tell
        """
        guard let out = osa(s, for: b, name: appName(b)) else { return nil }
        let l = out.components(separatedBy: "\n")
        guard l.count >= 4 else { return nil }
        var it = Item(title: l[2], sub: l[3], can: "pnb", playing: l[0] == "playing")
        if it.title.isEmpty { it.title = l[0] == "stopped" ? "Not playing" : appName(b) }
        return (Int(l[1].trimmingCharacters(in: .whitespaces)), it)
    }

    // the media on a page: the ones that play, or have played (a paused video stays); written without double quotes
    private static let media = "Array.prototype.slice.call(document.querySelectorAll('video,audio')).filter(function(x){return x.currentTime>0||!x.paused})"
    private static let look = "(function(){var m=\(media);if(!m.length)return '';var v=0;m.forEach(function(x){v=Math.max(v,x.volume)});" +
        "return JSON.stringify({p:m.some(function(x){return !x.paused}),m:m.every(function(x){return x.muted}),v:Math.round(v*100),t:document.title})})()"

    private func browserTabs(_ b: String) -> [Item] {
        let chrome = b != AppAudio.safari
        let run = chrome ? "set r to execute t javascript \"\(AppAudio.look)\"" : "set r to do JavaScript \"\(AppAudio.look)\" in t"
        let s = """
        set sep to character id 9
        set out to ""
        set err to ""
        tell application id "\(b)"
          repeat with w in windows
            try
              set wid to id of w
              set i to 0
              repeat with t in tabs of w
                set i to i + 1
                try
                  \(run)
                  if r is not missing value and r is not "" then set out to out & wid & sep & \(chrome ? "(id of t)" : "i") & sep & r & linefeed
                on error e
                  set err to e
                end try
              end repeat
            end try
          end repeat
        end tell
        if out is "" and err is not "" then return "ERR" & sep & err
        return out
        """
        let name = appName(b)
        guard let out = osa(s, for: b, name: name) else { return [] }
        if out.hasPrefix("ERR\t") {
            if out.contains("JavaScript") {
                hints[b] = chrome ? "To see \(name)’s tabs: in \(name), View → Developer → Allow JavaScript from Apple Events"
                    : "To see Safari’s tabs: in Safari, Develop → Allow JavaScript from Apple Events (Settings → Advanced shows the Develop menu)"
            }
            return []
        }
        hints.removeValue(forKey: b)
        return out.split(separator: "\n").compactMap { line -> Item? in
            let p = line.split(separator: "\t", maxSplits: 2).map(String.init)
            guard p.count == 3, let d = try? JSONSerialization.jsonObject(with: Data(p[2].utf8)) as? [String: Any] else { return nil }
            return Item(title: (d["t"] as? String) ?? name, sub: "", can: "pvm", playing: d["p"] as? Bool, vol: d["v"] as? Int, muted: d["m"] as? Bool, ref: [b, p[0], p[1]])
        }
    }

    /// runs JavaScript in one browser tab (its window id and its tab id, or its place in Safari)
    private func inTab(_ ref: [String], _ js: String) {
        guard ref.count == 3, Int(ref[1]) != nil, Int(ref[2]) != nil else { return }
        let b = ref[0]
        let s = b == AppAudio.safari ? "tell application id \"\(b)\" to do JavaScript \"\(js)\" in tab \(ref[2]) of window id \(ref[1])"
            : "tell application id \"\(b)\" to execute (tab id \(ref[2]) of window id \(ref[1])) javascript \"\(js)\""
        _ = osa(s, for: b, name: appName(b))
    }

    // ---------- doing (on q) ----------
    private func doItem(_ app: App, _ it: Item, _ code: Int) {
        if AppAudio.players.contains(app.key) { doPlayer(app.key, code); return }
        let m = AppAudio.media
        switch code {
        case 1: inTab(it.ref, "(function(){var m=\(m);var p=m.some(function(x){return !x.paused});m.forEach(function(x){if(p)x.pause();else x.play()})})()")
        case 6: inTab(it.ref, "(function(){var m=\(m);var u=!m.every(function(x){return x.muted});m.forEach(function(x){x.muted=u})})()")
        case 100...200: inTab(it.ref, "(function(){var m=\(m);m.forEach(function(x){x.volume=\(code - 100)/100;if(\(code - 100)>0)x.muted=false})})()")
        default: break
        }
    }
    private func doPlayer(_ b: String, _ code: Int) {
        let cmd: String
        switch code {
        case 1: cmd = "playpause"
        case 2: cmd = "next track"
        case 3: cmd = "previous track"
        case 100...200: cmd = "set sound volume to \(code - 100)"
        default: return
        }
        _ = osa("tell application id \"\(b)\" to \(cmd)", for: b, name: appName(b))
    }
    private func doApp(_ app: App, _ code: Int) {
        if code == 6 { mute(app, !(app.muted ?? false)); return }
        if AppAudio.players.contains(app.key) { doPlayer(app.key, code); return } // its own volume, or its track
        if code == 1 || code == 2 || code == 3, let first = app.items.first { doItem(app, first, code) }
    }

    /// mutes an app with a tap on its processes, or lets its sound out again
    private func mute(_ app: App, _ on: Bool) {
        guard #available(macOS 14.2, *) else { return }
        if !on { if let t = taps.removeValue(forKey: app.key) { AudioHardwareDestroyProcessTap(t) }; return }
        guard taps[app.key] == nil, !app.objs.isEmpty else { return }
        let d = CATapDescription(stereoMixdownOfProcesses: app.objs.map { NSNumber(value: $0) })
        d.muteBehavior = .muted // what the tap takes does not reach the speakers
        var tap = AudioObjectID(kAudioObjectUnknown)
        let st = AudioHardwareCreateProcessTap(d, &tap)
        if st == noErr { taps[app.key] = tap; hints.removeValue(forKey: "tap") }
        else {
            log("app audio: cannot mute \(app.name) (\(st))")
            hints["tap"] = "To mute apps: allow MyDock in System Settings → Privacy & Security → Screen & System Audio Recording"
        }
    }
}
