// MyDock: OBS Studio on the phone, through OBS's own WebSocket server (obs-websocket 5, inside OBS 28 and newer).
//
// MyDock connects only while a page of the person's own has an OBS tile or key on it. The connection is to this Mac
// only (127.0.0.1); its port and password are in obs.json, never in the settings that go to the phones.
//
// What the phone sees comes from OBS's events (recording, scenes, mute), so nothing polls while no OBS tile is on the
// phone's screen. While one is (act 9, or a frame asked for in the last 25 s): OBS's stats every 2 s, the audio meters,
// and the picture, one JPEG at a time, made by OBS itself (GetSourceScreenshot of the program scene).
//
// The picture adapts so it never costs the recording a frame: one level down the ladder when OBS skipped or lagged
// frames, took long to render, its CPU is high, or a picture took long to come; one level up after 15 s without any.
//
// act codes: 9 the page is on screen; 1 start recording, 2 stop recording, 3 pause or resume, 4 chapter marker,
// 5 start streaming, 6 stop streaming, 7 save the replay buffer; 100 + i switch to scene i, 200 + i mute or unmute
// audio input i (both in the lists last sent).

import CryptoKit
import Foundation

final class Obs: NSObject, URLSessionWebSocketDelegate {
    let hub: Hub
    let file = supportDir + "/obs.json"
    private(set) var port = 4455
    private(set) var password = ""
    private(set) var control = true   // phones may change things in OBS, not only watch

    /// off (not used), connecting, on, noobs (nothing answers: OBS closed or its server off), auth (password wrong or missing)
    private(set) var state = "off"
    private var used = false           // a tile or key needs OBS
    private var keyInputs: [String] = [] // audio inputs the person's keys mute
    private var session: URLSession?
    private var task: URLSessionWebSocketTask?
    private var identified = false
    private var retry: DispatchWorkItem?
    private var nextId = 0
    private var pending: [String: ([String: Any]?) -> Void] = [:]
    private var wantUntil = Date.distantPast
    private var meters = false         // subscribed to the audio meters
    private var poller: Timer?
    var onState: (() -> Void)?         // for the Customise window

    // what OBS last said
    private var scene = ""
    private var scenes: [String] = []
    private var audio: [(name: String, kind: String)] = []
    private var muted: [String: Bool] = [:]
    private var rec: [String: Any] = ["on": false, "paused": false, "ms": 0, "t": 0]
    private var stream: [String: Any] = ["on": false, "ms": 0, "t": 0]
    private var stats: [String: Any] = [:]
    private var queued = false
    private var meterAt = 0.0
    private var meterLevels: [String: Int] = [:]

    // the picture: width, JPEG quality, pictures a second
    private struct Level { let w: Int; let q: Int; let fps: Double }
    private let ladder = [Level(w: 1280, q: 65, fps: 5), Level(w: 960, q: 55, fps: 5), Level(w: 960, q: 45, fps: 3), Level(w: 640, q: 40, fps: 2), Level(w: 480, q: 35, fps: 1)]
    private var level = 1
    private var calmSince = Date()
    private var lastSkip: (render: Double, output: Double)? = nil
    private var rtts: [Double] = []

    init(hub: Hub) {
        self.hub = hub
        super.init()
        load()
    }

    // ---------- settings (obs.json, mode 600: the password is needed as it is to answer OBS) ----------
    private func load() {
        let d = (readJSON(file) as? [String: Any]) ?? [:]
        port = max(1, min(65535, (d["port"] as? Int) ?? 4455))
        password = (d["password"] as? String) ?? ""
        control = (d["control"] as? Bool) ?? true
    }
    func status() -> [String: Any] {
        // the names OBS has, for Customise to offer when a key switches scenes or mutes an input
        ["port": port, "hasPassword": !password.isEmpty, "control": control, "state": state, "used": used,
         "scenes": state == "on" ? scenes : [], "inputs": state == "on" ? Array(Set(audio.map { $0.name } + muted.keys)).sorted() : []]
    }
    /// From Customise: any of port, password, control. Reconnects with them.
    func set(_ d: [String: Any]) {
        let (oldPort, oldPassword) = (port, password)
        if let p = d["port"] as? Int { port = max(1, min(65535, p)) }
        if let p = d["password"] as? String { password = String(p.prefix(200)) }
        if let c = d["control"] as? Bool { control = c }
        writeFileAtomic(file, jsonData(["port": port, "password": password, "control": control]))
        publish()
        if used && (port != oldPort || password != oldPassword) { disconnect(); connect() } // the control switch needs no new connection
    }

    /// The settings changed: connect if a tile or key needs OBS, let go of it if none does.
    func configure(_ config: Config) {
        let ts = config.tiles
        let inputs = ts.compactMap { t -> String? in
            guard let a = t["action"] as? [String: Any], a["type"] as? String == "obs", a["obs"] as? String == "mute" else { return nil }
            return a["target"] as? String
        } + config.keys.compactMap { k -> String? in
            guard let a = k["action"] as? [String: Any], a["type"] as? String == "obs", a["obs"] as? String == "mute" else { return nil }
            return a["target"] as? String
        }
        keyInputs = Array(Set(inputs)).sorted()
        let need = config.obsUsed
        if need == used { if identified { refreshMutes() }; return }
        used = need
        if used { connect() } else { disconnect(); state = "off"; hub.remove("obs"); hub.remove("obs-meters"); onState?() }
    }

    // ---------- the connection ----------
    private func connect() {
        retry?.cancel(); retry = nil
        guard used, task == nil, let url = URL(string: "ws://127.0.0.1:\(port)") else { return }
        setState("connecting")
        if session == nil {
            let cfg = URLSessionConfiguration.ephemeral
            cfg.connectionProxyDictionary = [:] // straight to this Mac, never through a proxy
            session = URLSession(configuration: cfg, delegate: self, delegateQueue: .main)
        }
        let t = session!.webSocketTask(with: url)
        t.maximumMessageSize = 16 << 20 // a picture
        task = t
        t.resume()
        receive(t)
    }

    private func disconnect() {
        retry?.cancel(); retry = nil
        poller?.invalidate(); poller = nil
        task?.cancel(with: .normalClosure, reason: nil)
        task = nil
        identified = false
        meters = false
        let p = pending; pending = [:]
        for cb in p.values { cb(nil) }
    }

    /// Lost: try again in a while (later after a wrong password: only new settings help then).
    private func lost(_ why: String) {
        guard task != nil else { return }
        disconnect()
        setState(why)
        guard used else { return }
        let w = DispatchWorkItem { [weak self] in self?.connect() }
        retry = w
        DispatchQueue.main.asyncAfter(deadline: .now() + (why == "auth" ? 60 : 5), execute: w)
    }

    private func setState(_ s: String) {
        guard s != state else { return }
        if s == "on" || state == "on" { log("obs: \(s)") }
        state = s
        publish()
        onState?()
    }

    func urlSession(_ s: URLSession, webSocketTask t: URLSessionWebSocketTask, didCloseWith code: URLSessionWebSocketTask.CloseCode, reason: Data?) {
        guard t === task else { return }
        // 4009: authentication failed; 4010: this MyDock speaks an RPC version OBS does not
        lost(code.rawValue == 4009 ? "auth" : "noobs")
    }

    private func receive(_ t: URLSessionWebSocketTask) {
        t.receive { [weak self] r in
            guard let self = self, t === self.task else { return }
            switch r {
            case .failure: self.lost(t.closeCode.rawValue == 4009 ? "auth" : "noobs") // 4009: OBS did not take the password
            case .success(let m):
                var d: Data?
                switch m {
                case .string(let s): d = Data(s.utf8)
                case .data(let x): d = x
                @unknown default: d = nil
                }
                if let d = d, let o = try? JSONSerialization.jsonObject(with: d) as? [String: Any] { self.message(o) }
                self.receive(t)
            }
        }
    }

    private func sendRaw(_ op: Int, _ d: [String: Any]) {
        guard let t = task else { return }
        t.send(.string(jsonString(["op": op, "d": d]))) { [weak self] e in
            if e != nil { DispatchQueue.main.async { if t === self?.task { self?.lost("noobs") } } }
        }
    }

    /// One request; the answer's responseData (nil on any failure). Gives up after 5 s.
    private func request(_ type: String, _ data: [String: Any]? = nil, _ done: (([String: Any]?) -> Void)? = nil) {
        guard identified else { done?(nil); return }
        nextId += 1
        let id = String(nextId)
        pending[id] = { done?($0) }
        var d: [String: Any] = ["requestType": type, "requestId": id]
        if let x = data { d["requestData"] = x }
        sendRaw(6, d)
        DispatchQueue.main.asyncAfter(deadline: .now() + 5) { [weak self] in
            if let cb = self?.pending.removeValue(forKey: id) { cb(nil) }
        }
    }

    private static let subscriptions = 1 | 2 | 4 | 8 | 64 // General, Config, Scenes, Inputs, Outputs: the events event() uses
    private static let meterEvents = 1 << 16       // InputVolumeMeters, 20 a second

    private func message(_ m: [String: Any]) {
        let d = (m["d"] as? [String: Any]) ?? [:]
        switch m["op"] as? Int {
        case 0: // Hello: answer with the password, if OBS asks for one
            var id: [String: Any] = ["rpcVersion": 1, "eventSubscriptions": Obs.subscriptions]
            if let a = d["authentication"] as? [String: Any], let ch = a["challenge"] as? String, let salt = a["salt"] as? String {
                if password.isEmpty { lost("auth"); return }
                let secret = Data(SHA256.hash(data: Data((password + salt).utf8))).base64EncodedString()
                id["authentication"] = Data(SHA256.hash(data: Data((secret + ch).utf8))).base64EncodedString()
            }
            sendRaw(1, id)
        case 2: // Identified
            identified = true
            setState("on")
            refreshAll()
            if poller == nil {
                poller = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in self?.tick() }
                poller?.tolerance = 0.3
            }
        case 5: event(d["eventType"] as? String ?? "", (d["eventData"] as? [String: Any]) ?? [:])
        case 7:
            guard let id = d["requestId"] as? String, let cb = pending.removeValue(forKey: id) else { return }
            let ok = ((d["requestStatus"] as? [String: Any])?["result"] as? Bool) ?? false
            if !ok {
                let st = (d["requestStatus"] as? [String: Any]) ?? [:]
                let why = (st["comment"] as? String) ?? "code " + String((st["code"] as? Int) ?? 0)
                log("obs: " + ((d["requestType"] as? String) ?? "?") + ": " + why)
            }
            cb(ok ? ((d["responseData"] as? [String: Any]) ?? [:]) : nil)
        default: break
        }
    }

    // ---------- what OBS is doing ----------
    private func refreshAll() {
        request("GetSceneList") { [weak self] r in self?.takeScenes(r) }
        request("GetSpecialInputs") { [weak self] r in
            guard let self = self, let r = r else { return }
            var l: [(String, String)] = []
            for k in ["mic1", "mic2", "mic3", "mic4", "desktop1", "desktop2"] {
                if let n = r[k] as? String, !n.isEmpty { l.append((n, k.hasPrefix("mic") ? "mic" : "desktop")) }
            }
            self.audio = l.map { (name: $0.0, kind: $0.1) }
            self.refreshMutes()
        }
        refreshOutputs()
    }
    private func takeScenes(_ r: [String: Any]?) {
        guard let r = r else { return }
        // OBS numbers its scenes from the bottom of its list: the phone shows them as OBS does, top first
        let l = ((r["scenes"] as? [[String: Any]]) ?? []).sorted { ($0["sceneIndex"] as? Int ?? 0) > ($1["sceneIndex"] as? Int ?? 0) }
        scenes = Array(l.compactMap { $0["sceneName"] as? String }.prefix(24))
        if let s = r["currentProgramSceneName"] as? String { scene = s }
        publish()
    }
    private func refreshMutes() {
        for n in Set(audio.map { $0.name } + keyInputs) {
            request("GetInputMute", ["inputName": n]) { [weak self] r in
                guard let self = self else { return }
                if let m = r?["inputMuted"] as? Bool { self.muted[n] = m } else { self.muted.removeValue(forKey: n) }
                self.publish()
            }
        }
    }
    private func refreshOutputs() {
        request("GetRecordStatus") { [weak self] r in
            guard let self = self, let r = r else { return }
            let on = r["outputActive"] as? Bool ?? false, paused = r["outputPaused"] as? Bool ?? false
            // the phone counts on its own: nothing new to send while the state stays the same
            if self.rec["on"] as? Bool == on && self.rec["paused"] as? Bool == paused && (on || self.rec["ms"] as? Int == 0) { return }
            self.rec = ["on": on, "paused": paused, "ms": Int((r["outputDuration"] as? Double) ?? 0), "t": nowMs()]
            self.publish()
        }
        request("GetStreamStatus") { [weak self] r in
            guard let self = self, let r = r else { return }
            let on = r["outputActive"] as? Bool ?? false
            if self.stream["on"] as? Bool == on && (on || self.stream["ms"] as? Int == 0) { return }
            self.stream = ["on": on, "ms": Int((r["outputDuration"] as? Double) ?? 0), "t": nowMs()]
            self.publish()
        }
    }

    private func event(_ type: String, _ d: [String: Any]) {
        switch type {
        case "CurrentProgramSceneChanged": if let s = d["sceneName"] as? String { scene = s; publish() }
        case "SceneListChanged", "SceneNameChanged", "SceneCreated", "SceneRemoved": request("GetSceneList") { [weak self] r in self?.takeScenes(r) }
        case "InputMuteStateChanged":
            if let n = d["inputName"] as? String, let m = d["inputMuted"] as? Bool { muted[n] = m; publish() }
        case "InputNameChanged", "InputCreated", "InputRemoved", "CurrentSceneCollectionChanged": refreshAll()
        case "RecordStateChanged", "StreamStateChanged": refreshOutputs()
        case "InputVolumeMeters": takeMeters(d)
        case "ExitStarted": lost("noobs") // OBS is quitting
        default: break
        }
    }

    /// The loudest channel of each input, in dB (-60 to 0), at most 8 times a second.
    private func takeMeters(_ d: [String: Any]) {
        let names = Set(audio.map { $0.name })
        for i in (d["inputs"] as? [[String: Any]]) ?? [] {
            guard let n = i["inputName"] as? String, names.contains(n) else { continue }
            let peak = ((i["inputLevelsMul"] as? [[Double]]) ?? []).map { $0.count > 1 ? $0[1] : 0 }.max() ?? 0
            meterLevels[n] = Int(max(-60, min(0, 20 * log10(max(peak, 1e-6)))).rounded())
        }
        let now = Date().timeIntervalSince1970
        guard now - meterAt >= 0.125 else { return }
        meterAt = now
        hub.set("obs-meters", meterLevels, ttl: 3)
    }

    // ---------- while an OBS tile is on the phone's screen ----------
    private var wanted: Bool { Date() < wantUntil }
    private func want() {
        wantUntil = Date().addingTimeInterval(25)
        if identified && !meters { meters = true; sendRaw(3, ["eventSubscriptions": Obs.subscriptions | Obs.meterEvents]) }
    }
    private func tick() {
        guard identified else { return }
        if !wanted {
            if meters { meters = false; sendRaw(3, ["eventSubscriptions": Obs.subscriptions]); meterLevels = [:]; hub.remove("obs-meters") }
            if !stats.isEmpty { stats = [:]; publish() }
            return
        }
        refreshOutputs()
        request("GetStats") { [weak self] r in self?.takeStats(r) }
    }

    private func takeStats(_ r: [String: Any]?) {
        guard let r = r else { return }
        let num = { (k: String) in (r[k] as? Double) ?? Double((r[k] as? Int) ?? 0) }
        let fps = num("activeFps"), render = num("averageFrameRenderTime"), cpu = num("cpuUsage")
        let rs = num("renderSkippedFrames"), os = num("outputSkippedFrames"), ot = num("outputTotalFrames")
        // what went wrong since the last look
        var bad: [String] = []
        if let l = lastSkip {
            if rs > l.render { bad.append("lagged frames") }
            if os > l.output { bad.append("skipped frames") }
        }
        lastSkip = (rs, os)
        if fps > 0 && render > 0.6 * 1000 / fps { bad.append("render \(String(format: "%.1f", render)) ms") }
        if cpu > 80 { bad.append("CPU \(Int(cpu))%") }
        let rtt = rtts.isEmpty ? 0 : rtts.reduce(0, +) / Double(rtts.count)
        rtts.removeAll()
        if rtt > 0.15 { bad.append("pictures take \(Int(rtt * 1000)) ms") }
        if !bad.isEmpty {
            if level < ladder.count - 1 { level += 1; log("obs: picture down to level \(level) (\(bad.joined(separator: ", ")))") }
            calmSince = Date()
        } else if level > 0 && Date().timeIntervalSince(calmSince) > 15 {
            level -= 1
            calmSince = Date()
        }
        stats = ["fps": (fps * 10).rounded() / 10, "cpu": Int(cpu.rounded()), "render": (render * 10).rounded() / 10,
                 "drop": ot > 0 ? (os / ot * 1000).rounded() / 10 : 0, "disk": (num("availableDiskSpace") / 1024 * 10).rounded() / 10]
        publish()
    }

    /// The program's picture as a JPEG at most w pixels wide, and how long the phone should wait before the next (ms).
    func frame(width w: Int, _ done: @escaping (Data?, Int) -> Void) {
        want()
        guard identified, !scene.isEmpty else { done(nil, 2000); return }
        let l = ladder[level], t0 = Date()
        request("GetSourceScreenshot", ["sourceName": scene, "imageFormat": "jpg", "imageWidth": max(64, min(w, l.w)), "imageCompressionQuality": l.q]) { [weak self] r in
            guard let self = self else { return }
            let took = Date().timeIntervalSince(t0)
            self.rtts.append(took)
            guard let s = r?["imageData"] as? String, let comma = s.firstIndex(of: ","), let jpg = Data(base64Encoded: String(s[s.index(after: comma)...])) else { done(nil, 1000); return }
            done(jpg, max(0, Int((1 / l.fps - took) * 1000)))
        }
    }

    // ---------- from the phone ----------
    func act(_ n: Int) {
        if n == 9 { want(); return }
        guard control, identified else { return }
        switch n {
        case 1: request("StartRecord")
        case 2: request("StopRecord")
        case 3: request("ToggleRecordPause")
        case 4: request("CreateRecordChapter") // OBS 30.2 and newer, recording to Hybrid MP4
        case 5: request("StartStream")
        case 6: request("StopStream")
        case 7: request("SaveReplayBuffer")
        case 100..<(100 + scenes.count): request("SetCurrentProgramScene", ["sceneName": scenes[n - 100]])
        case 200..<(200 + audio.count): request("ToggleInputMute", ["inputName": audio[n - 200].name])
        default: break
        }
    }

    /// A key with action type "obs" (Shortcuts.run).
    func runKey(_ a: [String: Any]) {
        guard control, identified else { log("obs: key not run (\(control ? "OBS is not connected" : "phones may not control OBS"))"); return }
        let target = (a["target"] as? String) ?? ""
        switch a["obs"] as? String {
        case "record": request(rec["on"] as? Bool == true ? "StopRecord" : "StartRecord")
        case "pause": if rec["on"] as? Bool == true { request("ToggleRecordPause") }
        case "chapter": request("CreateRecordChapter")
        case "stream": request(stream["on"] as? Bool == true ? "StopStream" : "StartStream")
        case "replay": request("SaveReplayBuffer")
        case "scene": if !target.isEmpty { request("SetCurrentProgramScene", ["sceneName": target]) }
        case "mute": if !target.isEmpty { request("ToggleInputMute", ["inputName": target]) }
        default: break
        }
    }

    // ---------- to the phone: one "obs" item, only on change (several changes at once make one message) ----------
    private func publish() {
        guard used, !queued else { return }
        queued = true
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.05) { [weak self] in
            guard let self = self else { return }
            self.queued = false
            guard self.used else { return }
            let on = self.state == "on"
            let off: [String: Any] = ["on": false, "paused": false, "ms": 0, "t": 0]
            var o: [String: Any] = ["state": self.state, "control": self.control, "q": self.level]
            o["scene"] = on ? self.scene : ""
            o["scenes"] = on ? self.scenes : [String]()
            o["audio"] = on ? self.audio.map { a -> [String: Any] in ["n": a.name, "k": a.kind, "m": self.muted[a.name] ?? false] } : [[String: Any]]()
            o["muted"] = on ? self.muted : [String: Bool]()
            o["rec"] = on ? self.rec : off
            o["stream"] = on ? self.stream : off
            o["stats"] = on && self.wanted ? self.stats : [String: Any]()
            self.hub.set("obs", o)
        }
    }
}
