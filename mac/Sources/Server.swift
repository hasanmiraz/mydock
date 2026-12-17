// MyDock: the phone's only link to the Mac. A small HTTP/1.1 server on 127.0.0.1 (the phone reaches it through
// `adb reverse`), with one Server-Sent Events stream per phone instead of polling.
//
// Safety: only requests that name this server as their Host are answered (no DNS rebinding), and everything except the
// page itself needs the SameSite=Strict cookie the page sets, so other web pages on the Mac cannot read or drive it.

import Foundation
import Network

struct Request {
    var method = ""
    var path = ""
    var query: [String: String] = [:]
    var headers: [String: String] = [:]
    var body = Data()
    func q(_ k: String) -> String? { query[k] }
    func qi(_ k: String) -> Int? { query[k].flatMap { Int($0) } }
}

final class Conn {
    let c: NWConnection
    var buf = Data()
    var streaming = false
    var closed = false
    var idle: DispatchWorkItem?
    weak var server: HTTPServer?
    let lan: Bool          // came over Wi‑Fi (TLS), not through the USB cable
    var device: String?    // the paired phone it proved to be (Wi‑Fi only)

    init(_ c: NWConnection, _ s: HTTPServer, lan: Bool) { self.c = c; self.server = s; self.lan = lan }

    func start() {
        c.stateUpdateHandler = { [weak self] st in
            switch st {
            case .failed, .cancelled: self?.finish()
            default: break
            }
        }
        c.start(queue: .main)
        armIdle()
        receive()
    }

    func armIdle() {
        idle?.cancel()
        guard !streaming else { return }
        let w = DispatchWorkItem { [weak self] in self?.close() }
        idle = w
        DispatchQueue.main.asyncAfter(deadline: .now() + 75, execute: w)
    }

    func receive() {
        c.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] data, _, done, err in
            guard let self = self else { return }
            if let d = data, !d.isEmpty { self.buf.append(d); self.parse() }
            if done || err != nil { self.close(); return }
            if !self.closed && !self.streaming { self.receive() }
        }
    }

    func parse() {
        while !closed && !streaming {
            guard let he = buf.range(of: Data("\r\n\r\n".utf8)) else {
                if buf.count > 16384 { close() }
                return
            }
            let head = String(decoding: buf[buf.startIndex..<he.lowerBound], as: UTF8.self)
            var lines = head.components(separatedBy: "\r\n")
            let first = lines.removeFirst().split(separator: " ")
            guard first.count >= 2 else { close(); return }
            var r = Request()
            r.method = String(first[0])
            for l in lines {
                guard let i = l.firstIndex(of: ":") else { continue }
                r.headers[l[..<i].lowercased()] = l[l.index(after: i)...].trimmingCharacters(in: .whitespaces)
            }
            let len = Int(r.headers["content-length"] ?? "0") ?? 0
            if len < 0 || len > 2_000_000 { close(); return } // anyone on the network can send this: never trust the number
            let bodyStart = he.upperBound
            guard buf.count - (bodyStart - buf.startIndex) >= len else { return } // the rest of the body is on its way
            r.body = buf.subdata(in: bodyStart..<(bodyStart + len))
            buf.removeSubrange(buf.startIndex..<(bodyStart + len))
            let target = String(first[1])
            let parts = target.split(separator: "?", maxSplits: 1)
            r.path = String(parts.first ?? "/").removingPercentEncoding ?? "/"
            if parts.count > 1 {
                for kv in parts[1].split(separator: "&") {
                    let p = kv.split(separator: "=", maxSplits: 1, omittingEmptySubsequences: false)
                    let k = String(p[0]).removingPercentEncoding ?? String(p[0])
                    r.query[k] = p.count > 1 ? (String(p[1]).replacingOccurrences(of: "+", with: " ").removingPercentEncoding ?? "") : ""
                }
            }
            armIdle()
            server?.handle(r, self)
        }
    }

    // ---------- answers ----------
    func send(_ status: Int, _ type: String, _ body: Data, headers: [String: String] = [:]) {
        guard !closed else { return }
        var h = "HTTP/1.1 \(status) \(status == 200 ? "OK" : status == 304 ? "Not Modified" : "Error")\r\n"
        h += "Content-Type: \(type)\r\nContent-Length: \(body.count)\r\n"
        if headers["Cache-Control"] == nil { h += "Cache-Control: no-store\r\n" }
        for (k, v) in headers { h += "\(k): \(v)\r\n" }
        h += "Connection: keep-alive\r\n\r\n"
        var d = Data(h.utf8); d.append(body)
        c.send(content: d, completion: .contentProcessed { [weak self] e in if e != nil { self?.close() } })
    }
    func json(_ o: Any, status: Int = 200) { send(status, "application/json", jsonData(o)) }
    func ok() { send(200, "application/json", Data("{\"ok\":true}".utf8)) }
    func fail(_ status: Int, _ msg: String) { send(status, "text/plain; charset=utf-8", Data(msg.utf8)) }

    /// Turns this connection into an event stream.
    func beginStream() {
        streaming = true
        idle?.cancel()
        let h = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nX-Accel-Buffering: no\r\nConnection: keep-alive\r\n\r\nretry: 1500\n\n"
        c.send(content: Data(h.utf8), completion: .contentProcessed { _ in })
        receiveUntilClosed()
    }
    private func receiveUntilClosed() {
        c.receive(minimumIncompleteLength: 1, maximumLength: 1024) { [weak self] _, _, done, err in
            if done || err != nil { self?.close() } else { self?.receiveUntilClosed() }
        }
    }
    func event(_ payload: Data) {
        guard !closed else { return }
        var d = Data("data: ".utf8); d.append(payload); d.append(Data("\n\n".utf8))
        c.send(content: d, completion: .contentProcessed { [weak self] e in if e != nil { self?.close() } })
    }
    func ping() { event(Data("{\"t\":\"p\"}".utf8)) }

    func close() {
        guard !closed else { return }
        closed = true
        idle?.cancel()
        c.cancel()
        finish()
    }
    private var finished = false
    func finish() {
        guard !finished else { return }
        finished = true
        closed = true
        idle?.cancel()
        server?.gone(self)
    }
}

final class HTTPServer {
    var listener: NWListener?
    var handler: ((Request, Conn) -> Void)?
    var streams: [ObjectIdentifier: Conn] = [:]
    var conns: [ObjectIdentifier: Conn] = [:]
    var onStreams: ((Int) -> Void)?
    weak var wireless: Wireless?
    let cookieName = "mydock"
    let token: String

    init() {
        let f = supportDir + "/token"
        if let t = try? String(contentsOfFile: f, encoding: .utf8), t.count >= 32 { token = t.trimmingCharacters(in: .whitespacesAndNewlines) }
        else {
            var b = [UInt8](repeating: 0, count: 24)
            _ = SecRandomCopyBytes(kSecRandomDefault, b.count, &b)
            token = Data(b).base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
            writeFileAtomic(f, Data(token.utf8))
        }
        Timer.scheduledTimer(withTimeInterval: 20, repeats: true) { [weak self] _ in self?.streams.values.forEach { $0.ping() } }.tolerance = 2
    }

    func start() {
        let p = NWParameters.tcp
        p.allowLocalEndpointReuse = true
        p.requiredLocalEndpoint = .hostPort(host: .ipv4(.loopback), port: NWEndpoint.Port(rawValue: K.port)!)
        do {
            let l = try NWListener(using: p)
            l.newConnectionHandler = { [weak self] c in self?.accept(c, lan: false) }
            l.stateUpdateHandler = { [weak self] st in
                if case .failed(let e) = st {
                    log("server: \(e); trying again in 3 s")
                    self?.listener?.cancel(); self?.listener = nil
                    DispatchQueue.main.asyncAfter(deadline: .now() + 3) { self?.start() }
                } else if case .ready = st { log("server: listening on 127.0.0.1:\(K.port)") }
            }
            l.start(queue: .main)
            listener = l
        } catch {
            log("server: \(error); trying again in 3 s")
            DispatchQueue.main.asyncAfter(deadline: .now() + 3) { [weak self] in self?.start() }
        }
    }

    func accept(_ c: NWConnection, lan: Bool) {
        guard conns.count < 64 else { c.cancel(); return }
        let conn = Conn(c, self, lan: lan)
        conns[ObjectIdentifier(conn)] = conn // kept here until it closes
        conn.start()
    }

    private func cookie(_ r: Request) -> String? {
        for part in (r.headers["cookie"] ?? "").split(separator: ";") {
            let kv = part.trimmingCharacters(in: .whitespaces).split(separator: "=", maxSplits: 1)
            if kv.count == 2 && kv[0] == cookieName { return String(kv[1]) }
        }
        return nil
    }
    /// USB: the cookie the page set. Wi‑Fi: a paired phone's own key, as a header (first load) or the cookie.
    func authorized(_ r: Request, _ c: Conn) -> Bool {
        if c.lan {
            guard let t = r.headers["x-mydock-device"] ?? cookie(r), let id = wireless?.device(for: t) else { return false }
            c.device = id
            return true
        }
        return cookie(r) == token
    }
    var cookieHeader: String { "\(cookieName)=\(token); Path=/; SameSite=Strict; HttpOnly; Max-Age=315360000" }
    /// Wi‑Fi: the phone's key becomes the cookie, so the page's own requests carry it
    func lanCookie(_ r: Request) -> String? {
        guard let t = r.headers["x-mydock-device"] ?? cookie(r) else { return nil }
        return "\(cookieName)=\(t); Path=/; Secure; SameSite=Strict; HttpOnly; Max-Age=315360000"
    }

    func handle(_ r: Request, _ c: Conn) {
        if !c.lan { // Wi‑Fi requests are proved by the phone's key instead
            let host = (r.headers["host"] ?? "").lowercased()
            guard host == "127.0.0.1:\(K.port)" || host == "localhost:\(K.port)" else { c.fail(421, "wrong host"); return }
        }
        handler?(r, c)
    }

    /// Drops Wi‑Fi connections: one phone's (it was removed), or all (Wi‑Fi switched off).
    func closeLAN(device: String?) {
        for c in Array(conns.values) where c.lan && (device == nil || c.device == device) { c.close() }
    }
    func lanDevicesOnline() -> Set<String> { Set(streams.values.compactMap { $0.lan ? $0.device : nil }) }
    var lanStreams: Int { streams.values.filter { $0.lan }.count }

    func addStream(_ c: Conn) {
        streams[ObjectIdentifier(c)] = c
        c.beginStream()
        onStreams?(streams.count)
    }
    func gone(_ c: Conn) {
        conns.removeValue(forKey: ObjectIdentifier(c))
        if streams.removeValue(forKey: ObjectIdentifier(c)) != nil { onStreams?(streams.count) }
    }
    func broadcast(_ payload: Data) { for s in streams.values { s.event(payload) } }
}

/// What the phone is shown: named values (the push keys the pages read), each sent once and then only when it changes.
final class Hub {
    struct Item { var json: Data; var at: Int64; var exp: Int64 }
    var items: [String: Item] = [:]
    let server: HTTPServer

    init(_ s: HTTPServer) {
        server = s
        Timer.scheduledTimer(withTimeInterval: 30, repeats: true) { [weak self] _ in self?.expire() }.tolerance = 5
    }

    /// ttl in seconds, 0 = keeps
    func set(_ key: String, _ obj: Any, ttl: Double = 0) {
        let d = jsonData(obj), now = nowMs()
        if let old = items[key], old.json == d { items[key]!.exp = ttl > 0 ? now + Int64(ttl * 1000) : 0; return }
        items[key] = Item(json: d, at: now, exp: ttl > 0 ? now + Int64(ttl * 1000) : 0)
        server.broadcast(message(key, d, now))
    }
    func get(_ key: String) -> Data? { items[key]?.json }
    func remove(_ key: String) {
        guard items.removeValue(forKey: key) != nil else { return }
        server.broadcast(Data("{\"t\":\"del\",\"k\":\(jsonString(key))}".utf8))
    }
    /// a one-off message (a notification, a page switch): not kept
    func event(_ obj: [String: Any]) { server.broadcast(jsonData(obj)) }

    private func message(_ key: String, _ d: Data, _ at: Int64) -> Data {
        var m = Data("{\"t\":\"push\",\"k\":\(jsonString(key)),\"at\":\(at),\"d\":".utf8)
        m.append(d); m.append(Data("}".utf8))
        return m
    }
    /// everything, for a phone that just connected
    func snapshot(config: Data, ui: String) -> Data {
        var m = Data("{\"t\":\"snap\",\"ui\":\(jsonString(ui)),\"config\":".utf8)
        m.append(config)
        m.append(Data(",\"push\":{".utf8))
        var first = true
        for (k, it) in items {
            if !first { m.append(Data(",".utf8)) }
            first = false
            m.append(Data("\(jsonString(k)):{\"at\":\(it.at),\"data\":".utf8)); m.append(it.json); m.append(Data("}".utf8))
        }
        m.append(Data("}}".utf8))
        return m
    }
    private func expire() {
        let now = nowMs()
        for (k, it) in items where it.exp > 0 && it.exp < now { remove(k) }
    }
}
