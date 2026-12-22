// MyDock: the settings (config.json in ~/Library/Application Support/MyDock). The first start copies the defaults that
// came with the installer; the Customise window changes them; every change goes straight to the phone.

import Foundation

final class Config {
    private(set) var data: [String: Any] = [:]
    private(set) var json = Data("{}".utf8)
    var onChange: (() -> Void)?
    let file = supportDir + "/config.json"

    static let pageIds = ["shortcuts", "apps", "clipboard", "media"]
    static let actionTypes: Set<String> = ["app", "open", "command", "chrome", "vscode", "page", "media", "obs", "keys"]
    static let shows = ["icon", "label", "keys"], shapes = ["square", "round", "cap", "hex"]
    static let tileTypes: Set<String> = ["key", "clock", "weather", "stat", "media", "volume", "clipboard", "apps", "note", "space",
                                          "obs", "obs-rec", "obs-scenes", "obs-audio"]
    static let obsDoes = ["record", "pause", "chapter", "stream", "replay", "scene", "mute"]

    init() {
        if !fm.fileExists(atPath: file), let d = fm.contents(atPath: resDir + "/defaults.json") {
            writeFileAtomic(file, d)
            log("config: started from the installer's settings")
        }
        let raw = (readJSON(file) as? [String: Any]) ?? (readJSON(resDir + "/defaults.json") as? [String: Any]) ?? [:]
        data = Config.clean(raw)
        json = jsonData(data)
    }

    /// Replaces the settings (from the Customise window). Returns the cleaned settings.
    @discardableResult
    func save(_ new: [String: Any]) -> [String: Any] {
        let c = Config.clean(new)
        data = c
        json = jsonData(c)
        writeFileAtomic(file, (try? JSONSerialization.data(withJSONObject: c, options: [.prettyPrinted, .sortedKeys])) ?? json)
        onChange?()
        return c
    }

    func update(_ f: (inout [String: Any]) -> Void) {
        var d = data
        f(&d)
        save(d)
    }

    // ---------- reading ----------
    var keys: [[String: Any]] { ((data["shortcuts"] as? [String: Any])?["keys"] as? [[String: Any]]) ?? [] }
    /// the tiles on the person's own pages
    var tiles: [[String: Any]] { ((data["pages"] as? [[String: Any]]) ?? []).flatMap { ($0["tiles"] as? [[String: Any]]) ?? [] } }
    func key(_ id: String) -> [String: Any]? { (keys + tiles).first { ($0["id"] as? String) == id && $0["action"] != nil } }
    var apps: [String: Any] { (data["apps"] as? [String: Any]) ?? [:] }
    var clipboard: [String: Any] { (data["clipboard"] as? [String: Any]) ?? [:] }
    var phone: [String: Any] { (data["phone"] as? [String: Any]) ?? [:] }
    var pins: [String] { (apps["pins"] as? [String]) ?? [] }
    var clipKeep: Int { max(5, min(100, (clipboard["keep"] as? Int) ?? 20)) }
    var screenshots: Bool { (clipboard["screenshots"] as? Bool) ?? true }
    // on the Running apps page, or on a page of the person's own
    var weatherOn: Bool { (apps["weather"] as? Bool) ?? true || tiles.contains { $0["type"] as? String == "weather" } }
    var statsOn: Bool { (apps["stats"] as? Bool) ?? true || tiles.contains { $0["type"] as? String == "stat" } }
    /// a tile or key needs OBS (Obs.swift connects to it only then)
    var obsUsed: Bool {
        (keys + tiles).contains { (($0["type"] as? String) ?? "").hasPrefix("obs") || ($0["action"] as? [String: Any])?["type"] as? String == "obs" }
    }
    var notificationsOn: Bool { (phone["notifications"] as? Bool) ?? true }
    var wirelessOn: Bool { ((data["wireless"] as? [String: Any])?["on"] as? Bool) ?? false }
    func pageOn(_ id: String) -> Bool {
        ((data["pages"] as? [[String: Any]])?.first { ($0["id"] as? String) == id }?["enabled"] as? Bool) ?? true
    }

    // ---------- cleaning: whatever comes in, what is kept has the right shape ----------
    private static func cleanId(_ v: Any?) -> String { String(((v as? String) ?? "").lowercased().filter { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-") }.prefix(40)) }
    private static func num(_ v: Any?, _ lo: Int, _ hi: Int, _ dflt: Int) -> Int { max(lo, min(hi, (v as? Int) ?? dflt)) }
    /// A page's layout on a tablet (PROTOCOL.md): more columns and rows than on the phone, and for a free page each tile's place
    /// there, by its id: [x, y, w, h]. A tile without one is placed by the phone. Nil when there is none.
    private static func cleanTablet(_ v: Any?, tiles: [[String: Any]], free: Bool, columns: Int, rows: Int) -> [String: Any]? {
        guard let tb = v as? [String: Any] else { return nil }
        let tc = num(tb["columns"], 1, free ? 24 : 12, columns), tr = num(tb["rows"], 1, free ? 16 : 8, rows)
        var o: [String: Any] = ["columns": tc, "rows": tr]
        guard free else { return o }
        var at: [String: Any] = [:]
        if let was = tb["at"] as? [String: Any] {
            for t in tiles {
                guard let id = t["id"] as? String, let a = was[id] as? [Any], a.count == 4 else { continue }
                let x = num(a[0], 0, tc - 1, 0), y = num(a[1], 0, tr - 1, 0)
                at[id] = [x, y, num(a[2], 1, tc - x, 1), num(a[3], 1, tr - y, 1)]
            }
        }
        o["at"] = at
        return o
    }
    private static func one(_ v: Any?, _ of: [String], _ dflt: String) -> String { (v as? String).flatMap { of.contains($0) ? $0 : nil } ?? dflt }
    /// the known values that were given, in the usual order; all of them when nothing was given
    private static func some(_ v: Any?, _ of: [String]) -> [String] { (v as? [String]).map { g in of.filter { g.contains($0) } } ?? of }
    private static func cleanColor(_ v: Any?) -> String? { (v as? String).flatMap { $0.range(of: "^#[0-9a-fA-F]{6}$", options: .regularExpression) != nil ? $0 : nil } }

    /// Keys (the Shortcuts page) or tiles (the person's own pages: keys too, and live widgets, each with a size; on a page with
    /// free placement each also has its place, x and y, and stays inside the page's columns and rows).
    private static func cleanTiles(_ v: Any?, max most: Int, only: Set<String>, columns: Int, rows: Int = 6, free: Bool = false, seen: inout Set<String>) -> [[String: Any]] {
        var out: [[String: Any]] = []
        let plain = only == ["key"]
        for k in (v as? [[String: Any]]) ?? [] {
            let type = plain ? "key" : (k["type"] as? String) ?? ""
            guard only.contains(type) else { continue }
            var t: [String: Any] = [:]
            if type == "key" {
                guard let act = cleanAction(k["action"]) else { continue }
                t = ["label": String(((k["label"] as? String) ?? "").prefix(40)), "icon": String(((k["icon"] as? String) ?? "square").prefix(40)),
                     "color": cleanColor(k["color"]) ?? "#7f8ea3", "action": act]
                if k["symbol"] as? Bool == true { t["symbol"] = true } // the symbol instead of the app's icon
                // what the key shows (absent: its icon, and its name when look.names), its shape, and whether its colour fills it
                if let sh = k["show"] as? [String] { let s = shows.filter { sh.contains($0) }; if !s.isEmpty { t["show"] = s } }
                let shape = one(k["shape"], shapes, ""); if !shape.isEmpty { t["shape"] = shape }
                if k["fill"] as? Bool == true { t["fill"] = true }
            } else {
                if let c = cleanColor(k["color"]) { t["color"] = c } // without one it follows the accent
                if type == "stat" { t["stat"] = one(k["stat"], ["cpu", "gpu", "mem", "net"], "cpu") }
                if type == "note" {
                    t["text"] = String(((k["text"] as? String) ?? "").prefix(500))
                    let z = one(k["size"], ["small", "large"], ""); if !z.isEmpty { t["size"] = z }
                }
            }
            if !plain && free {
                let x = num(k["x"], 0, columns - 1, 0), y = num(k["y"], 0, rows - 1, 0)
                t["type"] = type; t["x"] = x; t["y"] = y; t["w"] = num(k["w"], 1, columns - x, 1); t["h"] = num(k["h"], 1, rows - y, 1)
            } else if !plain { t["type"] = type; t["w"] = num(k["w"], 1, columns, 1); t["h"] = num(k["h"], 1, 6, 1) }
            var id = cleanId(k["id"])
            if id.isEmpty || seen.contains(id) { id = "k" + shortHash(UUID().uuidString) }
            seen.insert(id)
            t["id"] = id
            out.append(t)
            if out.count >= most { break }
        }
        return out
    }
    private static func cleanAction(_ v: Any?) -> [String: Any]? {
        guard let a = v as? [String: Any], let t = a["type"] as? String, actionTypes.contains(t) else { return nil }
        var act: [String: Any] = ["type": t]
        for f in ["app", "bundle", "path", "command"] { if let v = a[f] as? String, !v.isEmpty { act[f] = String(v.prefix(2000)) } }
        switch t {
        case "app": if act["app"] == nil && act["bundle"] == nil { return nil }
        case "open": if act["path"] == nil { return nil }
        case "command": if act["command"] == nil { return nil }
        case "page": let p = cleanId(a["page"]); if p.isEmpty { return nil }; act["page"] = p // the phone moves to that page itself
        case "media": act["media"] = one(a["media"], ["play", "next", "prev", "up", "down", "mute"], "play") // the phone sends the Media page's own action
        case "obs": // OBS Studio: a scene to switch to or an audio input to mute, by its name in OBS
            let o = one(a["obs"], obsDoes, "record")
            act["obs"] = o
            if o == "scene" || o == "mute" {
                guard let t = a["target"] as? String, !t.isEmpty else { return nil }
                act["target"] = String(t.prefix(200))
            }
        case "keys": // keys pressed on the Mac (Keys.swift); held while the phone's key is held: one chord only
            guard let keys = KeyBinding.normalise(a["keys"] as? String) else { return nil }
            act["keys"] = keys
            if a["hold"] as? Bool == true && !keys.contains(" ") { act["hold"] = true }
        default: break
        }
        return act
    }

    static func clean(_ d: [String: Any]) -> [String: Any] {
        var out: [String: Any] = ["version": 1]
        var seen = Set<String>() // every key and tile id, on all pages: a key is run by its id alone

        // pages, in the person's order. The built-in four are always there (a missing one goes last); the rest are the person's own
        let titles = ["shortcuts": "Shortcuts", "apps": "Running apps", "clipboard": "Clipboard", "media": "Media"]
        let sc = (d["shortcuts"] as? [String: Any]) ?? [:]
        let keys = cleanTiles(sc["keys"], max: 48, only: ["key"], columns: 1, seen: &seen) // first, so these keys keep their ids
        var pages: [[String: Any]] = [], ids = Set<String>(), own = 0
        for g in (d["pages"] as? [[String: Any]]) ?? [] {
            let id = cleanId(g["id"]), on = (g["enabled"] as? Bool) ?? true
            let name = String(((g["title"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines).prefix(24))
            if let t = titles[id] {
                if ids.insert(id).inserted { pages.append(["id": id, "title": name.isEmpty ? t : name, "enabled": on]) }
            } else if g["custom"] as? Bool == true, own < 12 {
                own += 1
                let pid = id.isEmpty || ids.contains(id) ? "p" + shortHash(UUID().uuidString) : id
                ids.insert(pid)
                let free = g["free"] as? Bool == true // tiles where the person put them, on a finer grid
                let cols = num(g["columns"], 1, free ? 24 : 8, 4), rows = num(g["rows"], 1, free ? 16 : 6, 3)
                var pg: [String: Any] = ["id": pid, "title": name.isEmpty ? "My page" : name, "enabled": on, "custom": true, "columns": cols, "rows": rows,
                                         "tiles": cleanTiles(g["tiles"], max: 48, only: tileTypes, columns: cols, rows: rows, free: free, seen: &seen)]
                if free { pg["free"] = true }
                if let tab = cleanTablet(g["tablet"], tiles: pg["tiles"] as? [[String: Any]] ?? [], free: free, columns: cols, rows: rows) { pg["tablet"] = tab }
                pages.append(pg)
            }
        }
        for id in pageIds where !ids.contains(id) { pages.append(["id": id, "title": titles[id]!, "enabled": true]) }
        let isOn = { (p: [String: Any]) in p["enabled"] as? Bool == true }
        if !pages.contains(where: isOn), let i = pages.firstIndex(where: { $0["id"] as? String == "apps" }) { pages[i]["enabled"] = true }
        out["pages"] = pages
        let homeId = (d["homePage"] as? String) ?? "apps"
        out["homePage"] = pages.contains { isOn($0) && $0["id"] as? String == homeId } ? homeId : (pages.first(where: isOn)?["id"] as? String) ?? "apps"

        out["shortcuts"] = ["columns": num(sc["columns"], 1, 8, 4), "keys": keys]

        // running apps
        let ap = (d["apps"] as? [String: Any]) ?? [:]
        out["apps"] = ["pins": Array(((ap["pins"] as? [String]) ?? []).prefix(50)), "stats": (ap["stats"] as? Bool) ?? true,
                       "meters": some(ap["meters"], ["cpu", "gpu", "mem", "net"]), "weather": (ap["weather"] as? Bool) ?? true, "clock": (ap["clock"] as? Bool) ?? true]

        // clipboard
        let cb = (d["clipboard"] as? [String: Any]) ?? [:]
        out["clipboard"] = ["keep": num(cb["keep"], 5, 100, 20), "screenshots": (cb["screenshots"] as? Bool) ?? true,
                            "kinds": some(cb["kinds"], ["text", "image", "files"]), "size": one(cb["size"], ["small", "medium", "large"], "medium")]

        // the look: one accent colour, for the phone's pages and the Customise window, and whether keys show their names
        let lk = (d["look"] as? [String: Any]) ?? [:]
        out["look"] = ["accent": cleanColor(lk["accent"]) ?? "#f2ede4", "names": (lk["names"] as? Bool) ?? false]

        // media
        let md = (d["media"] as? [String: Any]) ?? [:]
        out["media"] = ["playing": (md["playing"] as? Bool) ?? true, "volume": (md["volume"] as? Bool) ?? true, "output": (md["output"] as? Bool) ?? true,
                        "apps": (md["apps"] as? Bool) ?? true] // a tab for each app with sound

        // the phone itself
        let ph = (d["phone"] as? [String: Any]) ?? [:]
        let ev = (ph["evening"] as? [String: Any]) ?? [:]
        let hhmm = { (v: Any?, dflt: String) -> String in
            if let s = v as? String, s.range(of: "^([01][0-9]|2[0-3]):[0-5][0-9]$", options: .regularExpression) != nil { return s }
            return dflt
        }
        out["phone"] = [
            "homeAfter": max(0, min(3600, (ph["homeAfter"] as? Int) ?? 120)),
            "dimAfter": max(0, min(240, (ph["dimAfter"] as? Int) ?? 10)),
            "restAfter": max(0, min(240, (ph["restAfter"] as? Int) ?? 30)),
            "clock": one(ph["clock"], ["simple", "bats"], "simple"),
            "shift": (ph["shift"] as? Bool) ?? true,
            "notifications": (ph["notifications"] as? Bool) ?? true,
            "vibrate": (ph["vibrate"] as? Bool) ?? true,
            "evening": ["on": (ev["on"] as? Bool) ?? true, "from": hhmm(ev["from"], "23:00"), "to": hhmm(ev["to"], "07:00"),
                      "light": max(0.0, min(1.0, (ev["light"] as? Double) ?? 0.04))],
        ]
        // Wi‑Fi: only the switch lives here (the settings go to the phones); the password and paired phones are in wireless.json
        out["wireless"] = ["on": ((d["wireless"] as? [String: Any])?["on"] as? Bool) ?? false]
        return out
    }
}
