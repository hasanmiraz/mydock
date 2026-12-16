// MyDock: the Running apps page. Apps and their windows come from NSWorkspace and Accessibility; nothing is polled:
// app and window events mark the list dirty, and it is rebuilt at most a few times a second while the page is on the
// phone's screen. The Mac's usage (CPU, GPU, memory, network) is sampled every 2 s, only while the page is shown.

import AppKit
import ApplicationServices
import Darwin
import Foundation
import IOKit

// ---------- Accessibility helpers ----------
func axAttr(_ e: AXUIElement, _ a: String) -> AnyObject? {
    var v: AnyObject?
    return AXUIElementCopyAttributeValue(e, a as CFString, &v) == .success ? v : nil
}
func axKids(_ e: AXUIElement) -> [AXUIElement] { (axAttr(e, kAXChildrenAttribute) as? [AXUIElement]) ?? [] }
func axApp(_ pid: pid_t) -> AXUIElement {
    let a = AXUIElementCreateApplication(pid)
    AXUIElementSetMessagingTimeout(a, 0.6) // a hung app must not hold up the rest
    return a
}
func axWindowMenuItems(_ app: AXUIElement) -> [AXUIElement]? {
    guard let bar = axAttr(app, kAXMenuBarAttribute) else { return nil }
    for item in axKids(bar as! AXUIElement) where (axAttr(item, kAXTitleAttribute) as? String) == "Window" {
        guard let menu = axKids(item).first else { return nil }
        return axKids(menu)
    }
    return nil
}
func axStandardWindows(_ app: AXUIElement) -> [AXUIElement] {
    ((axAttr(app, kAXWindowsAttribute) as? [AXUIElement]) ?? []).filter {
        let s = (axAttr($0, kAXSubroleAttribute) as? String) ?? ""; return s.isEmpty || s == "AXStandardWindow"
    }
}
// The Window menu shortens long titles in the middle ("Django admin image delet… — project"): match the two ends.
func sameTitle(_ a: String, _ b: String) -> Bool {
    if a == b { return true }
    for (short, full) in [(a, b), (b, a)] {
        guard let r = short.range(of: "…") else { continue }
        let pre = String(short[..<r.lowerBound]), post = String(short[r.upperBound...])
        if full.count >= pre.count + post.count && full.hasPrefix(pre) && full.hasSuffix(post) { return true }
    }
    return false
}
func pause(_ s: Double) { Thread.sleep(forTimeInterval: s) }

// macOS's own window commands that sit among the windows at the bottom of the Window menu
private let notAWindow = try! NSRegularExpression(pattern: "^(Move & Resize|Full Screen Tile|Arrange in Front|Remove Window from Set|Move( All)? to .+|Move (Window )?(to|Back to) .+|Tile .+|Fill|Center|Return to Previous Size|Merge All Windows|Show (Previous|Next) Tab|Move Tab to New Window|Show All Tabs|Bring All to Front|Always on Top|Zoom|Minimi[sz]e( All)?)$", options: [.caseInsensitive])
private func isCommand(_ s: String) -> Bool { notAWindow.firstMatch(in: s, range: NSRange(location: 0, length: (s as NSString).length)) != nil }

final class RunningApps {
    let hub: Hub
    let config: Config
    let axq = DispatchQueue(label: "mydock.ax", qos: .userInitiated) // Accessibility reads and actions, off the main thread
    let iconDir = supportDir + "/icons"

    var wantedUntil = 0.0          // the page is on the phone's screen until then (it checks in every 8 s)
    var dirty = true, building = false, again = false
    var firstAt = 0.0, lastBuild = 0.0
    var debounce: Timer?
    var statsTimer: Timer?
    var lastSig = ""
    var lastList: [[String: Any]] = []
    var observers: [pid_t: AXObserver] = [:]
    var iconCache: [String: String] = [:] // app key -> icon URL
    var prev = Prev()
    var trusted = AXIsProcessTrusted()
    var weather: Weather!

    init(hub: Hub, config: Config) {
        self.hub = hub
        self.config = config
        ensureDir(iconDir)
        for f in (try? fm.contentsOfDirectory(atPath: iconDir)) ?? [] where f.hasSuffix(".png") {
            iconCache[String(f.dropLast(4))] = "" // file names only; the key -> name map is rebuilt as apps show up
        }
        weather = Weather(hub: hub)
    }

    func start() {
        let nc = NSWorkspace.shared.notificationCenter
        for n in [NSWorkspace.didLaunchApplicationNotification, NSWorkspace.didTerminateApplicationNotification, NSWorkspace.didActivateApplicationNotification,
                  NSWorkspace.didHideApplicationNotification, NSWorkspace.didUnhideApplicationNotification, NSWorkspace.activeSpaceDidChangeNotification] {
            nc.addObserver(forName: n, object: nil, queue: .main) { [unowned self] note in
                if note.name == NSWorkspace.didLaunchApplicationNotification || note.name == NSWorkspace.didTerminateApplicationNotification {
                    self.publishOpen()
                }
                if let ra = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication {
                    if note.name == NSWorkspace.didTerminateApplicationNotification { self.unobserve(ra.processIdentifier) }
                    else if note.name == NSWorkspace.didLaunchApplicationNotification {
                        DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { self.observe(ra); self.changed() }
                    }
                }
                self.changed()
            }
        }
        observeAll()
        publishOpen()
        watchTrust()
    }

    /// Accessibility can be granted (or taken away) while MyDock runs: look every 5 s while it is missing, so granting
    /// it shows at once, and every 30 s once it is there.
    private func watchTrust() {
        let t = Timer(timeInterval: trusted ? 30 : 5, repeats: false) { [unowned self] _ in
            if AXIsProcessTrusted() != self.trusted {
                self.trusted = AXIsProcessTrusted()
                log("accessibility: \(self.trusted ? "granted" : "taken away")")
                if self.trusted { self.observeAll() }
                self.changed()
            }
            self.watchTrust()
        }
        t.tolerance = trusted ? 5 : 1
        RunLoop.main.add(t, forMode: .common)
    }

    /// Which apps are open, for the dots on the Shortcuts keys. Sent only when an app opens or quits, and only if the
    /// list really changed (the hub drops repeats), so it costs nothing in between.
    func publishOpen() {
        let b = NSWorkspace.shared.runningApplications
            .filter { $0.activationPolicy == .regular && !$0.isTerminated }
            .compactMap { $0.bundleIdentifier }
        hub.set("open-apps", ["b": Array(Set(b)).sorted()])
    }

    // ---------- the page tells us it is on screen ----------
    func wanted() {
        let was = wantedUntil > Date().timeIntervalSince1970
        wantedUntil = Date().timeIntervalSince1970 + 25
        if !was {
            if dirty || lastList.isEmpty { changed() }
            startStats()
            if config.weatherOn { weather.maybeFetch() }
        }
    }
    var isWanted: Bool { wantedUntil > Date().timeIntervalSince1970 }

    // ---------- events ----------
    func observeAll() { if trusted { for ra in NSWorkspace.shared.runningApplications { observe(ra) } } }
    func observe(_ ra: NSRunningApplication) {
        let pid = ra.processIdentifier
        guard trusted, ra.activationPolicy == .regular, observers[pid] == nil, !ra.isTerminated else { return }
        var obs: AXObserver?
        let cb: AXObserverCallback = { _, el, note, refcon in
            let me = Unmanaged<RunningApps>.fromOpaque(refcon!).takeUnretainedValue()
            if (note as String) == kAXWindowCreatedNotification { me.watchWindow(el, refcon!) }
            me.changed()
        }
        guard AXObserverCreate(pid, cb, &obs) == .success, let o = obs else { return }
        let app = axApp(pid), ref = Unmanaged.passUnretained(self).toOpaque()
        for n in [kAXWindowCreatedNotification, kAXFocusedWindowChangedNotification, kAXMainWindowChangedNotification] {
            AXObserverAddNotification(o, app, n as CFString, ref)
        }
        observers[pid] = o
        CFRunLoopAddSource(CFRunLoopGetMain(), AXObserverGetRunLoopSource(o), .defaultMode)
        for w in (axAttr(app, kAXWindowsAttribute) as? [AXUIElement]) ?? [] { watchWindow(w, ref) }
    }
    func watchWindow(_ w: AXUIElement, _ ref: UnsafeMutableRawPointer) {
        var pid: pid_t = 0
        guard AXUIElementGetPid(w, &pid) == .success, let o = observers[pid] else { return }
        for n in [kAXUIElementDestroyedNotification, kAXWindowMiniaturizedNotification, kAXWindowDeminiaturizedNotification,
                  kAXTitleChangedNotification, kAXWindowResizedNotification] {
            AXObserverAddNotification(o, w, n as CFString, ref)
        }
    }
    func unobserve(_ pid: pid_t) {
        if let o = observers.removeValue(forKey: pid) { CFRunLoopRemoveSource(CFRunLoopGetMain(), AXObserverGetRunLoopSource(o), .defaultMode) }
    }

    /// Something changed: one rebuild 50 ms after the last event (a burst is one rebuild), at most 300 ms after the first,
    /// never more than one per 0.4 s; nothing at all while the page is not on the phone's screen.
    func changed() {
        dirty = true
        guard isWanted else { return }
        let now = Date().timeIntervalSince1970
        if debounce == nil { firstAt = now }
        let due = max(min(now + 0.05, firstAt + 0.3), lastBuild + 0.4)
        debounce?.invalidate()
        debounce = Timer.scheduledTimer(withTimeInterval: max(0, due - now), repeats: false) { [unowned self] _ in self.debounce = nil; self.build() }
    }

    // ---------- the list ----------
    func build() {
        if building { again = true; return }
        building = true; again = false; dirty = false
        lastBuild = Date().timeIntervalSince1970
        let pins = config.pins
        let apps = NSWorkspace.shared.runningApplications.filter { $0.activationPolicy == .regular && !$0.isTerminated }
        let ax = trusted
        axq.async { [unowned self] in
            var list: [[String: Any]] = []
            for a in apps {
                let pid = a.processIdentifier
                let key = a.bundleIdentifier ?? a.localizedName ?? ""
                let wins = ax ? self.windows(pid) : []
                let front = wins.first { $0["front"] as? Bool == true }
                list.append(["pid": Int(pid), "key": key, "name": a.localizedName ?? "?", "active": a.isActive, "hidden": a.isHidden,
                             "pinned": (pins.firstIndex(of: key) ?? -1) + 1, "fullscreen": (front?["full"] as? Bool) ?? false,
                             "windows": wins.enumerated().map { k, w in
                                 ["slot": k + 1, "title": w["title"]!, "here": w["here"]!, "front": w["front"]!, "min": w["min"]!, "full": w["full"]!]
                             }])
            }
            DispatchQueue.main.async { self.finish(list, apps) }
        }
    }

    private func finish(_ raw: [[String: Any]], _ apps: [NSRunningApplication]) {
        var list = raw
        // two copies of the same app: number them
        var count: [String: Int] = [:], nth: [String: Int] = [:]
        for a in list { count[a["name"] as! String, default: 0] += 1 }
        for i in list.indices {
            let n = list[i]["name"] as! String
            if count[n]! > 1 { nth[n, default: 0] += 1; list[i]["instance"] = nth[n]! }
            list[i]["icon"] = iconURL(list[i]["key"] as! String, apps[i])
        }
        // pinned first (in pin order), then the app in front, then by name
        list.sort { x, y in
            let px = (x["pinned"] as! Int) == 0 ? Int.max : x["pinned"] as! Int, py = (y["pinned"] as! Int) == 0 ? Int.max : y["pinned"] as! Int
            if px != py { return px < py }
            let ax = x["active"] as! Bool, ay = y["active"] as! Bool
            if ax != ay { return ax }
            let c = (x["name"] as! String).localizedCompare(y["name"] as! String)
            if c != .orderedSame { return c == .orderedAscending }
            return (x["pid"] as! Int) < (y["pid"] as! Int)
        }
        lastList = list
        let sig = jsonString(list)
        if sig != lastSig {
            lastSig = sig
            hub.set("running-apps", ["value": String(list.count), "apps": list, "at": nowMs()])
        }
        building = false
        if again || dirty { changed() }
    }

    /// One app's windows: those on this Space (Accessibility) merged with the Window menu's list (every Space).
    private func windows(_ pid: pid_t) -> [[String: Any]] {
        let app = axApp(pid)
        var ax: [(title: String, min: Bool, full: Bool)] = []
        for w in (axAttr(app, kAXWindowsAttribute) as? [AXUIElement]) ?? [] {
            let sub = (axAttr(w, kAXSubroleAttribute) as? String) ?? ""
            if !sub.isEmpty && sub != "AXStandardWindow" { continue } // panels, sheets, tooltips
            ax.append(((axAttr(w, kAXTitleAttribute) as? String) ?? "", (axAttr(w, kAXMinimizedAttribute) as? Bool) ?? false,
                       (axAttr(w, "AXFullScreen") as? Bool) ?? false))
        }
        var menu: [String]? = nil
        if let items = axWindowMenuItems(app) {
            let titles = items.map { mi -> (String, Bool) in
                ((axAttr(mi, kAXTitleAttribute) as? String) ?? "", axKids(mi).contains { (axAttr($0, kAXRoleAttribute) as? String) == kAXMenuRole })
            }
            if let start = titles.firstIndex(where: { $0.0.caseInsensitiveCompare("Bring All to Front") == .orderedSame }) {
                menu = titles[(start + 1)...].filter { !$0.0.isEmpty && !$0.1 && !isCommand($0.0) }.map { $0.0 }
            }
        }
        var out: [[String: Any]] = []
        func add(_ title: String, _ hit: Int?) {
            guard out.count < 12 else { return }
            let h = hit.map { ax[$0] }
            out.append(["title": title, "here": hit != nil, "front": hit == 0, "min": h?.min ?? false, "full": h?.full ?? false])
        }
        if let m = menu, !m.isEmpty {
            for t in m { add(t, ax.firstIndex { sameTitle($0.title, t) }) }
            for (i, w) in ax.enumerated() where !m.contains(where: { sameTitle($0, w.title) }) { add(w.title, i) } // untitled ones
        } else {
            for i in ax.indices { add(ax[i].title, i) }
        }
        return out
    }

    /// The app's icon as a file the phone loads once and keeps (not inside every list).
    private func iconURL(_ key: String, _ app: NSRunningApplication) -> String {
        if let u = iconCache[key], !u.isEmpty { return u }
        let name = shortHash(key), path = iconDir + "/" + name + ".png"
        if !fm.fileExists(atPath: path), let img = app.icon, let png = pngOf(img, px: 144) {
            fm.createFile(atPath: path, contents: png, attributes: [.posixPermissions: 0o600])
        }
        let u = fm.fileExists(atPath: path) ? "/icon/" + name + ".png" : ""
        iconCache[key] = u
        return u
    }

    // ---------- actions from the phone: n = (pid * 100 + slot) * 10 + action; 9 = the page is on screen ----------
    // App:    1 bring to front, 2 hide, 3 full screen on/off, 4 quit, 5 force quit, 7 pin / unpin
    // Window: 1 bring to front (switching Space), 3 full screen on/off, 4 close, 6 minimize
    func act(_ n: Int) {
        if n == 9 { wanted(); return }
        let action = n % 10, rest = n / 10, slot = rest % 100, pid = pid_t(rest / 100)
        guard let ra = NSRunningApplication(processIdentifier: pid), ra.activationPolicy == .regular else { log("apps: no app with pid \(pid)"); return }
        if action == 7 {
            let key = ra.bundleIdentifier ?? ra.localizedName ?? ""
            config.update { d in
                var ap = (d["apps"] as? [String: Any]) ?? [:]
                var pins = (ap["pins"] as? [String]) ?? []
                if let i = pins.firstIndex(of: key) { pins.remove(at: i) } else { pins.append(key) }
                ap["pins"] = pins; d["apps"] = ap
            }
            changed()
            return
        }
        if macLocked() { log("apps: action refused, the Mac is locked"); return }
        var title = ""
        if slot > 0 {
            let app = lastList.first { $0["pid"] as? Int == Int(pid) }
            guard let w = (app?["windows"] as? [[String: Any]])?.first(where: { $0["slot"] as? Int == slot }) else { log("apps: window \(slot) not known"); return }
            title = (w["title"] as? String) ?? ""
        }
        let t0 = Date()
        axq.async { [unowned self] in
            self.perform(ra, slot: slot, action: action, title: title)
            let ms = Int(Date().timeIntervalSince(t0) * 1000)
            if ms > 1500 { log("apps: action \(action) on \(ra.localizedName ?? "?") took \(ms) ms") }
            DispatchQueue.main.async { self.changed() }
        }
    }

    // Bring an app forward the way a Dock click does (macOS ignores a background process's own activate request).
    func bringForward(_ ra: NSRunningApplication) {
        ra.unhide()
        if let url = ra.bundleURL {
            let cfg = NSWorkspace.OpenConfiguration(); cfg.activates = true; cfg.addsToRecentItems = false
            let sem = DispatchSemaphore(value: 0)
            NSWorkspace.shared.openApplication(at: url, configuration: cfg) { _, _ in sem.signal() }
            _ = sem.wait(timeout: .now() + 0.6)
        } else {
            ra.activate(options: [])
        }
    }
    private func toggleFull(_ w: AXUIElement) {
        let on = (axAttr(w, "AXFullScreen") as? Bool) ?? false
        AXUIElementSetAttributeValue(w, "AXFullScreen" as CFString, (!on) as CFBoolean)
    }
    private func press(_ e: AXUIElement) { AXUIElementPerformAction(e, kAXPressAction as CFString) }

    /// The window with this title. One on another Space is first brought here through the Window menu (macOS switches to
    /// its Space): the menu only does that for the app in front, so the app comes forward first.
    func findWindow(_ ra: NSRunningApplication, _ app: AXUIElement, _ title: String, raiseOnly: Bool = false) -> AXUIElement? {
        let here = { axStandardWindows(app).first { sameTitle((axAttr($0, kAXTitleAttribute) as? String) ?? "", title) } }
        if let w = here() { return w }
        guard let items = axWindowMenuItems(app) else { return nil }
        let titles = items.map { (axAttr($0, kAXTitleAttribute) as? String) ?? "" }
        guard let start = titles.firstIndex(where: { $0.caseInsensitiveCompare("Bring All to Front") == .orderedSame }),
              let k = titles.indices.first(where: { $0 > start && sameTitle(titles[$0], title) }) else { return nil }
        bringForward(ra)
        for _ in 0..<50 where !ra.isActive { pause(0.01) }
        press(items[k])
        if raiseOnly { return nil }
        for _ in 0..<30 { if let w = here() { return w }; pause(0.05) }
        return nil
    }

    /// Runs on axq.
    func perform(_ ra: NSRunningApplication, slot: Int, action: Int, title: String) {
        let app = axApp(ra.processIdentifier)
        if slot > 0 {
            guard AXIsProcessTrusted() else { if action == 1 { bringForward(ra) }; return }
            let here = axStandardWindows(app).first { sameTitle((axAttr($0, kAXTitleAttribute) as? String) ?? "", title) }
            if here == nil && action == 1 { _ = findWindow(ra, app, title, raiseOnly: true); return } // on another Space
            guard let w = here ?? findWindow(ra, app, title) else { log("apps: window not found"); return }
            switch action {
            case 1, 3:
                if (axAttr(w, kAXMinimizedAttribute) as? Bool) == true { AXUIElementSetAttributeValue(w, kAXMinimizedAttribute as CFString, kCFBooleanFalse) }
                AXUIElementPerformAction(w, kAXRaiseAction as CFString)
                AXUIElementSetAttributeValue(w, kAXMainAttribute as CFString, kCFBooleanTrue)
                bringForward(ra)
                if action == 3 { pause(0.15); toggleFull(w) }
            case 4:
                if let b = axAttr(w, kAXCloseButtonAttribute) { press(b as! AXUIElement) }
            case 6:
                AXUIElementSetAttributeValue(w, kAXMinimizedAttribute as CFString, kCFBooleanTrue)
            default: break
            }
        } else {
            switch action {
            case 1: bringForward(ra)
            case 2: ra.hide()
            case 3:
                bringForward(ra); pause(0.15)
                let focused = axAttr(app, kAXFocusedWindowAttribute).map { $0 as! AXUIElement }
                if let w = focused ?? axStandardWindows(app).first { toggleFull(w) }
            case 4: ra.terminate()
            case 5: ra.forceTerminate()
            default: break
            }
        }
    }

    /// Brings the window with this title (or its app) to the front: used by the Chrome profile picker.
    func raise(bundle: String, title: String) {
        guard let ra = NSRunningApplication.runningApplications(withBundleIdentifier: bundle).first else { return }
        axq.async { [unowned self] in self.perform(ra, slot: 1, action: 1, title: title) }
    }

    // ---------- the Mac's usage ----------
    func startStats() {
        guard statsTimer == nil else { return }
        if config.statsOn { sampleStats() }
        let t = Timer(timeInterval: 2, repeats: true) { [unowned self] t in
            guard self.isWanted else { t.invalidate(); self.statsTimer = nil; return }
            if self.config.statsOn { self.sampleStats() }
            if Date().timeIntervalSince1970 - self.lastBuild > 15 { self.changed() } // catches anything no event told us about
            if self.config.weatherOn { self.weather.maybeFetch() }
        }
        t.tolerance = 0.2
        RunLoop.main.add(t, forMode: .common)
        statsTimer = t
    }
    private func sampleStats() { if let o = sample(&prev) { hub.set("running-apps-stats", o, ttl: 90) } }
}

// ---------- usage sampling (no subprocesses: kernel counters only) ----------
struct Prev { var ticks: [UInt64]? = nil; var net: (UInt64, UInt64, Int64)? = nil }

private func sysctlInt(_ name: String) -> Int64? {
    var v: Int64 = 0, n = MemoryLayout<Int64>.size
    if sysctlbyname(name, &v, &n, nil, 0) != 0 { return nil }
    return n == 4 ? Int64(Int32(truncatingIfNeeded: v)) : v
}
private var gpuService: io_service_t = 0
private func gpuUtil() -> Int? {
    if gpuService != 0, let ps = IORegistryEntryCreateCFProperty(gpuService, "PerformanceStatistics" as CFString, kCFAllocatorDefault, 0)?.takeRetainedValue() as? [String: Any],
       let u = ps["Device Utilization %"] as? Int { return u }
    var it: io_iterator_t = 0
    guard IOServiceGetMatchingServices(kIOMainPortDefault, IOServiceMatching("IOAccelerator"), &it) == KERN_SUCCESS else { return nil }
    defer { IOObjectRelease(it) }
    var svc = IOIteratorNext(it)
    while svc != 0 {
        if let ps = IORegistryEntryCreateCFProperty(svc, "PerformanceStatistics" as CFString, kCFAllocatorDefault, 0)?.takeRetainedValue() as? [String: Any],
           let u = ps["Device Utilization %"] as? Int {
            if gpuService != 0 { IOObjectRelease(gpuService) }
            gpuService = svc
            return u
        }
        IOObjectRelease(svc); svc = IOIteratorNext(it)
    }
    return nil
}
private func netBytes() -> (UInt64, UInt64)? {
    var mib: [Int32] = [CTL_NET, PF_ROUTE, 0, 0, NET_RT_IFLIST2, 0]
    var len = 0
    guard sysctl(&mib, 6, nil, &len, nil, 0) == 0, len > 0 else { return nil }
    var buf = [UInt8](repeating: 0, count: len)
    guard sysctl(&mib, 6, &buf, &len, nil, 0) == 0 else { return nil }
    var ib: UInt64 = 0, ob: UInt64 = 0, off = 0
    buf.withUnsafeBytes { raw in
        while off + MemoryLayout<if_msghdr>.size <= len {
            let h = raw.loadUnaligned(fromByteOffset: off, as: if_msghdr.self)
            if Int32(h.ifm_type) == RTM_IFINFO2 {
                let h2 = raw.loadUnaligned(fromByteOffset: off, as: if_msghdr2.self)
                var name = [CChar](repeating: 0, count: Int(IF_NAMESIZE))
                if if_indextoname(UInt32(h2.ifm_index), &name) != nil, String(cString: name).hasPrefix("en") {
                    ib += h2.ifm_data.ifi_ibytes; ob += h2.ifm_data.ifi_obytes
                }
            }
            if h.ifm_msglen == 0 { break }
            off += Int(h.ifm_msglen)
        }
    }
    return (ib, ob)
}
private let ncpu = Int(sysctlInt("hw.ncpu") ?? 1)
private let memsize = sysctlInt("hw.memsize") ?? 0

func sample(_ prev: inout Prev) -> [String: Any]? {
    var cpuPct: Double? = nil
    var load = host_cpu_load_info_data_t()
    var cnt = mach_msg_type_number_t(MemoryLayout<host_cpu_load_info_data_t>.size / MemoryLayout<integer_t>.size)
    let kr = withUnsafeMutablePointer(to: &load) { $0.withMemoryRebound(to: integer_t.self, capacity: Int(cnt)) { host_statistics(mach_host_self(), HOST_CPU_LOAD_INFO, $0, &cnt) } }
    if kr == KERN_SUCCESS {
        let t = load.cpu_ticks
        let now = [UInt64(t.0), UInt64(t.1), UInt64(t.2), UInt64(t.3)] // user, system, idle, nice
        if let p = prev.ticks, now[0] >= p[0], now[1] >= p[1], now[2] >= p[2], now[3] >= p[3] {
            let busy = Double((now[0] - p[0]) + (now[1] - p[1]) + (now[3] - p[3])), idle = Double(now[2] - p[2])
            if busy + idle > 0 { cpuPct = busy / (busy + idle) * 100 }
        }
        prev.ticks = now
    }
    let gpu = gpuUtil()
    var vm = vm_statistics64_data_t()
    var vcnt = mach_msg_type_number_t(MemoryLayout<vm_statistics64_data_t>.size / MemoryLayout<integer_t>.size)
    let vr = withUnsafeMutablePointer(to: &vm) { $0.withMemoryRebound(to: integer_t.self, capacity: Int(vcnt)) { host_statistics64(mach_host_self(), HOST_VM_INFO64, $0, &vcnt) } }
    guard vr == KERN_SUCCESS else { return nil }
    let pressure = sysctlInt("kern.memorystatus_vm_pressure_level") ?? 1
    let t = nowMs()
    var rx: Any = NSNull(), tx: Any = NSNull()
    if let (i, o) = netBytes() {
        var keep = true
        if let p = prev.net {
            let dt = Double(t - p.2) / 1000
            if dt >= 0.5 && dt <= 30 && i >= p.0 && o >= p.1 { rx = Int((Double(i - p.0) / dt).rounded()); tx = Int((Double(o - p.1) / dt).rounded()) }
            keep = dt >= 0.5 || dt < 0
        }
        if keep { prev.net = (i, o, t) }
    }
    var swapMB = 0.0
    var sw = xsw_usage(), swn = MemoryLayout<xsw_usage>.size
    if sysctlbyname("vm.swapusage", &sw, &swn, nil, 0) == 0 { swapMB = Double(sw.xsu_used) / 1048576 }
    let G = 1073741824.0, page = Double(vm_kernel_page_size)
    let r1 = { (x: Double) -> Double in (x / G * 10).rounded() / 10 }
    return ["mt": r1(Double(memsize)),
            "ma": r1(max(0, Double(vm.internal_page_count) - Double(vm.purgeable_count)) * page),
            "mw": r1(Double(vm.wire_count) * page), "mc": r1(Double(vm.compressor_page_count) * page),
            "sw": (swapMB / 1024 * 10).rounded() / 10, "pr": Int(pressure),
            "cpu": cpuPct.map { min(100, Int($0.rounded())) } as Any? ?? NSNull(),
            "gpu": gpu.map { min(100, $0) } as Any? ?? NSNull(), "rx": rx, "tx": tx, "at": t]
}
