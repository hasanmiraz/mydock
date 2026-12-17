// MyDock over Wi‑Fi: a second, encrypted listener on the Mac's own network, found with Bonjour (_mydock._tcp).
//
// Safety:
// - Off until switched on in Customise, and only with a pairing password set there.
// - Everything is TLS with MyDock's own certificate; phones pin its SHA-256 (also shown in Customise as the "Mac code").
// - A phone pairs once with the password and gets its own key (only a hash of it is kept here); each can be removed.
// - Three wrong passwords lock pairing for 30 minutes, for everyone, and the lock survives a restart.
// - The password itself is never stored: only a salted PBKDF2-SHA256 hash, in wireless.json (not in the settings the
//   phones receive).

import Foundation
import Network
import Security
import CommonCrypto
import CryptoKit

final class Wireless {
    static let port: UInt16 = 8791
    static let maxTries = 3
    static let lockSeconds: Double = 30 * 60
    static let service = "_mydock._tcp"

    private let file = supportDir + "/wireless.json"
    private let tlsDir = supportDir + "/tls"
    weak var server: HTTPServer?
    var onChange: (() -> Void)?

    private var listener: NWListener?
    private var identity: SecIdentity?
    private(set) var fingerprint = ""
    private(set) var macId = ""
    private(set) var listening = false
    private(set) var problem: String?
    private var wanted = false
    private var requested = false // switched on in Customise (it runs once a password is set too)

    // kept in wireless.json
    private var pw: [String: Any]?
    private(set) var devices: [[String: Any]] = []
    private var fails = 0
    private var lastFail: Double = 0
    private(set) var lockedUntil: Double = 0

    init() {
        let d = (readJSON(file) as? [String: Any]) ?? [:]
        pw = d["password"] as? [String: Any]
        devices = (d["devices"] as? [[String: Any]]) ?? []
        fails = (d["fails"] as? Int) ?? 0
        lastFail = (d["lastFail"] as? Double) ?? 0
        lockedUntil = (d["lockedUntil"] as? Double) ?? 0
        macId = (d["macId"] as? String) ?? ""
        if macId.isEmpty { macId = Wireless.randomToken(9); persist() }
    }

    private func persist() {
        var d: [String: Any] = ["macId": macId, "devices": devices, "fails": fails, "lastFail": lastFail, "lockedUntil": lockedUntil]
        if let p = pw { d["password"] = p }
        writeFileAtomic(file, (try? JSONSerialization.data(withJSONObject: d, options: [.prettyPrinted, .sortedKeys])) ?? Data())
    }

    var hasPassword: Bool { pw != nil }
    var macName: String { Host.current().localizedName ?? "Mac" }
    /// what people compare on the phone and the Mac: the start of the certificate's fingerprint, as ten digits
    var code: String {
        guard let n = UInt32(fingerprint.prefix(8), radix: 16) else { return "" }
        let s = String(format: "%010u", n)
        return s.prefix(5) + " " + s.suffix(5)
    }
    var locked: Bool { lockedUntil > Date().timeIntervalSince1970 }

    // ---------- on and off ----------
    /// Runs the listener when Wi‑Fi is switched on and a password is set; stops it (and drops Wi‑Fi phones) otherwise.
    func set(_ on: Bool) {
        requested = on
        wanted = on && hasPassword
        if wanted { start() } else { stop() }
    }

    private func start() {
        guard listener == nil else { return }
        if identity == nil && !loadIdentity() { problem = "The Wi‑Fi certificate could not be made"; onChange?(); return }
        guard let p = tlsParameters() else { return }
        do {
            let l = try NWListener(using: p, on: NWEndpoint.Port(rawValue: Wireless.port)!)
            l.service = NWListener.Service(name: macName, type: Wireless.service, domain: nil,
                                           txtRecord: NWTXTRecord(["id": macId, "fp": fingerprint, "v": "1", "os": "mac"]))
            l.newConnectionHandler = { [weak self] c in self?.server?.accept(c, via: .wifi) }
            l.stateUpdateHandler = { [weak self] st in
                guard let self = self else { return }
                switch st {
                case .ready:
                    self.listening = true; self.problem = nil
                    log("wireless: listening on port \(Wireless.port) (\(Wireless.addresses().joined(separator: ", ")))")
                    self.onChange?()
                case .failed(let e):
                    log("wireless: \(e); trying again in 5 s")
                    self.listening = false; self.problem = "Wi‑Fi listener: \(e.localizedDescription)"
                    self.listener?.cancel(); self.listener = nil
                    self.onChange?()
                    DispatchQueue.main.asyncAfter(deadline: .now() + 5) { [weak self] in if self?.wanted == true { self?.start() } }
                default: break
                }
            }
            l.start(queue: .main)
            listener = l
        } catch {
            problem = "Wi‑Fi listener: \(error.localizedDescription)"
            log("wireless: \(error)")
        }
    }

    /// TLS with this Mac's own certificate, for both ways in (Wi‑Fi and the cable).
    func tlsParameters() -> NWParameters? {
        guard identity != nil || loadIdentity(), let id = identity, let sid = sec_identity_create(id) else { return nil }
        let tls = NWProtocolTLS.Options()
        sec_protocol_options_set_local_identity(tls.securityProtocolOptions, sid)
        sec_protocol_options_set_min_tls_protocol_version(tls.securityProtocolOptions, .TLSv12)
        let tcp = NWProtocolTCP.Options()
        tcp.enableKeepalive = true
        tcp.keepaliveIdle = 30
        tcp.noDelay = true
        let p = NWParameters(tls: tls, tcp: tcp)
        p.allowLocalEndpointReuse = true
        p.includePeerToPeer = false
        return p
    }

    private func stop() {
        guard listener != nil || listening else { return }
        listener?.cancel(); listener = nil
        listening = false
        server?.closeLAN(device: nil)
        log("wireless: off")
        onChange?()
    }

    // ---------- the certificate: made once on this Mac, kept in MyDock's own folder ----------
    private func loadIdentity() -> Bool {
        ensureDir(tlsDir)
        chmod(tlsDir, 0o700)
        let p12 = tlsDir + "/id.p12", passFile = tlsDir + "/pass"
        if !fm.fileExists(atPath: p12) || !fm.fileExists(atPath: passFile) {
            let t = tlsDir + "/tmp-" + Wireless.randomToken(6)
            ensureDir(t); chmod(t, 0o700)
            defer { try? fm.removeItem(atPath: t) }
            let pass = Wireless.randomToken(24)
            writeFileAtomic(t + "/pass", Data(pass.utf8))
            guard run("/usr/bin/openssl", ["req", "-x509", "-newkey", "rsa:2048", "-sha256", "-days", "3650", "-nodes",
                                           "-keyout", t + "/key.pem", "-out", t + "/cert.pem", "-subj", "/CN=MyDock " + macId], timeout: 30)?.code == 0,
                  run("/usr/bin/openssl", ["pkcs12", "-export", "-inkey", t + "/key.pem", "-in", t + "/cert.pem", "-out", t + "/id.p12",
                                           "-passout", "file:" + t + "/pass", "-name", "MyDock",
                                           "-keypbe", "PBE-SHA1-3DES", "-certpbe", "PBE-SHA1-3DES", "-macalg", "sha1"], timeout: 30)?.code == 0,
                  let d = fm.contents(atPath: t + "/id.p12") else { log("wireless: could not make the certificate"); return false }
            writeFileAtomic(p12, d)
            writeFileAtomic(passFile, Data(pass.utf8))
            log("wireless: made this Mac's Wi‑Fi certificate")
        }
        guard let d = fm.contents(atPath: p12), let pass = try? String(contentsOfFile: passFile, encoding: .utf8) else { return false }
        var opts: [String: Any] = [kSecImportExportPassphrase as String: pass]
        if #available(macOS 15.0, *) { opts[kSecImportToMemoryOnly as String] = true } // never into a keychain
        var items: CFArray?
        let st = SecPKCS12Import(d as CFData, opts as CFDictionary, &items)
        guard st == errSecSuccess, let arr = items as? [[String: Any]], let first = arr.first,
              let idRef = first[kSecImportItemIdentity as String] else { log("wireless: certificate import failed (\(st))"); return false }
        let ident = idRef as! SecIdentity
        var cert: SecCertificate?
        SecIdentityCopyCertificate(ident, &cert)
        guard let c = cert else { return false }
        identity = ident
        fingerprint = SHA256.hash(data: SecCertificateCopyData(c) as Data).map { String(format: "%02x", $0) }.joined()
        return true
    }

    /// For Customise before the listener ever ran: the code needs the certificate.
    func prepareCode() { if identity == nil { _ = loadIdentity() } }

    // ---------- the password ----------
    func setPassword(_ p: String) -> String? {
        guard p.count >= 6 else { return "Use at least 6 characters." }
        guard p.count <= 128 else { return "That is too long." }
        let salt = Data((0..<16).map { _ in UInt8.random(in: 0...255) })
        let iter = 200_000
        pw = ["salt": salt.base64EncodedString(), "hash": Wireless.pbkdf2(p, salt, iter).base64EncodedString(), "iter": iter]
        fails = 0; lockedUntil = 0 // set by the person at the Mac: the lock is theirs to lift
        persist()
        log("wireless: pairing password set")
        set(requested)
        onChange?()
        return nil
    }

    private func check(_ p: String) -> Bool {
        guard let pw = pw, let s = (pw["salt"] as? String).flatMap({ Data(base64Encoded: $0) }),
              let h = (pw["hash"] as? String).flatMap({ Data(base64Encoded: $0) }), let it = pw["iter"] as? Int else { return false }
        let got = Wireless.pbkdf2(p, s, it)
        guard got.count == h.count else { return false }
        var diff: UInt8 = 0
        for i in 0..<h.count { diff |= got[i] ^ h[i] } // the same time whatever is wrong
        return diff == 0
    }

    // ---------- pairing ----------
    enum PairResult { case ok(String), wrong(Int), locked(Double), off, expired }

    /// Pairs a phone that knows the password, or that scanned the QR code on this Mac (a one-time ticket).
    func pair(password: String?, ticket: String?, deviceId: String, name: String) -> PairResult {
        let now = Date().timeIntervalSince1970
        guard listening || wanted, hasPassword else { return .off }
        if let t = ticket {
            let h = Wireless.sha256hex(t)
            // the QR code proves the phone was in front of this Mac: it works even while password tries are locked
            if let cur = ticketHash, cur == h, ticketUntil > now { retireTicket(); return add(deviceId, name, now, how: "QR code") }
            if ticketHash == h || oldTickets.contains(h) { return .expired } // a late scan, not a guess
        }
        if lockedUntil > now { return .locked(lockedUntil) }
        if lockedUntil > 0 || (fails > 0 && now - lastFail > Wireless.lockSeconds) { lockedUntil = 0; fails = 0 } // 30 minutes on: fresh start
        guard ticket == nil, let password = password, check(password) else {
            fails += 1; lastFail = now
            if fails >= Wireless.maxTries {
                lockedUntil = now + Wireless.lockSeconds
                log("wireless: pairing locked for 30 minutes after \(fails) wrong tries (last from “\(name)”)")
            } else {
                log("wireless: wrong pairing \(ticket == nil ? "password" : "code") from “\(name)” (\(Wireless.maxTries - fails) left)")
            }
            persist(); onChange?()
            return fails >= Wireless.maxTries ? .locked(lockedUntil) : .wrong(Wireless.maxTries - fails)
        }
        fails = 0; lastFail = 0
        return add(deviceId, name, now, how: "password")
    }

    private func add(_ deviceId: String, _ name: String, _ now: TimeInterval, how: String) -> PairResult {
        let token = Wireless.randomToken(32)
        devices.removeAll { ($0["id"] as? String) == deviceId }
        devices.append(["id": deviceId, "name": String(name.prefix(60)), "th": Wireless.sha256hex(token),
                        "added": Int64(now * 1000), "seen": Int64(now * 1000)])
        persist()
        log("wireless: paired “\(name)” with the \(how)")
        onChange?()
        return .ok(token)
    }

    // ---------- QR code: a one-time ticket in place of the password ----------
    static let ticketSeconds: TimeInterval = 120
    private var ticketHash: String?
    private var ticketUntil: TimeInterval = 0
    private var oldTickets: [String] = [] // used or expired: a late scan is told so, rather than counted as a wrong try
    var ticketLive: Bool { ticketHash != nil && ticketUntil > Date().timeIntervalSince1970 }

    /// What the QR code on the Mac holds: where this Mac is, its certificate, and a ticket that works once, for 2 minutes.
    func qrLink() -> (link: String, until: TimeInterval)? {
        guard listening, hasPassword, !fingerprint.isEmpty else { return nil }
        let ips = Wireless.addresses()
        guard !ips.isEmpty else { return nil }
        retireTicket()
        let t = Wireless.randomToken(18)
        ticketHash = Wireless.sha256hex(t)
        ticketUntil = Date().timeIntervalSince1970 + Wireless.ticketSeconds
        var c = URLComponents()
        c.scheme = "mydock"; c.host = "join"
        c.queryItems = [.init(name: "link", value: "2"), .init(name: "id", value: macId), .init(name: "n", value: macName),
                        .init(name: "ips", value: ips.prefix(4).joined(separator: ",")), .init(name: "p", value: String(Wireless.port)),
                        .init(name: "cert", value: fingerprint), .init(name: "t", value: t)]
        return c.string.map { ($0, ticketUntil) }
    }

    func retireTicket() {
        if let h = ticketHash { oldTickets = Array((oldTickets + [h]).suffix(20)) }
        ticketHash = nil; ticketUntil = 0
    }

    /// The paired phone a token belongs to, if any.
    func device(for token: String) -> String? {
        guard token.count >= 20, token.count <= 100 else { return nil }
        let h = Wireless.sha256hex(token)
        guard let i = devices.firstIndex(where: { ($0["th"] as? String) == h }) else { return nil }
        let now = nowMs()
        if now - ((devices[i]["seen"] as? Int64) ?? 0) > 3_600_000 { devices[i]["seen"] = now; persist() } // at most hourly to disk
        return devices[i]["id"] as? String
    }

    func remove(_ id: String) {
        let n = devices.count
        devices.removeAll { ($0["id"] as? String) == id }
        guard devices.count != n else { return }
        persist()
        server?.closeLAN(device: id)
        log("wireless: removed a paired phone")
        onChange?()
    }

    func status() -> [String: Any] {
        prepareCode()
        return ["listening": listening, "hasPassword": hasPassword, "code": code, "name": macName, "port": Int(Wireless.port),
                "lockedUntil": locked ? Int64(lockedUntil * 1000) : 0, "qr": ticketLive, "problem": problem ?? "", "addresses": Wireless.addresses(),
                "devices": devices.map { d in ["id": d["id"] ?? "", "name": d["name"] ?? "", "added": d["added"] ?? 0, "seen": d["seen"] ?? 0,
                                              "online": server?.lanDevicesOnline().contains(d["id"] as? String ?? "") ?? false] }]
    }

    // ---------- helpers ----------
    static func randomToken(_ bytes: Int) -> String {
        var b = [UInt8](repeating: 0, count: bytes)
        _ = SecRandomCopyBytes(kSecRandomDefault, b.count, &b)
        return Data(b).base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
    }
    static func sha256hex(_ s: String) -> String { SHA256.hash(data: Data(s.utf8)).map { String(format: "%02x", $0) }.joined() }
    static func pbkdf2(_ p: String, _ salt: Data, _ iter: Int) -> Data {
        var out = [UInt8](repeating: 0, count: 32)
        let pb = Array(p.utf8)
        salt.withUnsafeBytes { s in
            _ = CCKeyDerivationPBKDF(CCPBKDFAlgorithm(kCCPBKDF2), pb.map { Int8(bitPattern: $0) }, pb.count,
                                     s.bindMemory(to: UInt8.self).baseAddress, salt.count,
                                     CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256), UInt32(iter), &out, out.count)
        }
        return Data(out)
    }
    /// This Mac's addresses on its own networks (IPv4, en* only).
    static func addresses() -> [String] {
        var out: [String] = []
        var ifa: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifa) == 0 else { return [] }
        defer { freeifaddrs(ifa) }
        var p = ifa
        while let i = p {
            let name = String(cString: i.pointee.ifa_name)
            if name.hasPrefix("en"), let a = i.pointee.ifa_addr, a.pointee.sa_family == UInt8(AF_INET),
               (i.pointee.ifa_flags & UInt32(IFF_UP)) != 0 {
                var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
                if getnameinfo(a, socklen_t(a.pointee.sa_len), &host, socklen_t(host.count), nil, 0, NI_NUMERICHOST) == 0 {
                    out.append(String(cString: host))
                }
            }
            p = i.pointee.ifa_next
        }
        return out
    }
}
