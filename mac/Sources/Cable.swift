// MyDock over the cable: the phone's own 127.0.0.1:8790 leads here (adb reverse), and any app on the phone can knock on
// that. So the cable is TLS like Wi‑Fi, with the same certificate, and needs a key only MyDock's phone app has: it is
// handed over through adb itself (Adb.setup), to a part of the phone app that only adb may call.

import Foundation
import Network

final class Cable {
    static let port: UInt16 = 8792
    weak var server: HTTPServer?
    weak var wireless: Wireless?
    private var listener: NWListener?
    /// made once and kept, so an open page carries on when MyDock restarts
    let key: String

    init() {
        let f = supportDir + "/cable"
        if let t = try? String(contentsOfFile: f, encoding: .utf8), t.range(of: "^[0-9a-f]{64}$", options: .regularExpression) != nil { key = t }
        else {
            var b = [UInt8](repeating: 0, count: 32)
            _ = SecRandomCopyBytes(kSecRandomDefault, b.count, &b)
            key = b.map { String(format: "%02x", $0) }.joined()
            ensureDir(supportDir)
            writeFileAtomic(f, Data(key.utf8))
        }
    }

    /// What the phone app needs to know this Mac and be known by it: the certificate's fingerprint and the key.
    var handover: (fp: String, key: String)? {
        wireless?.prepareCode()
        guard let fp = wireless?.fingerprint, !fp.isEmpty else { return nil }
        return (fp, key)
    }

    func start() {
        guard listener == nil else { return }
        guard let p = wireless?.tlsParameters() else { log("cable: no certificate; trying again in 30 s"); again(30); return }
        p.requiredLocalEndpoint = .hostPort(host: .ipv4(.loopback), port: NWEndpoint.Port(rawValue: Cable.port)!)
        do {
            let l = try NWListener(using: p)
            l.newConnectionHandler = { [weak self] c in self?.server?.accept(c, via: .cable) }
            l.stateUpdateHandler = { [weak self] st in
                if case .failed(let e) = st {
                    log("cable: \(e); trying again in 3 s")
                    self?.listener?.cancel(); self?.listener = nil
                    self?.again(3)
                } else if case .ready = st { log("cable: listening on 127.0.0.1:\(Cable.port)") }
            }
            l.start(queue: .main)
            listener = l
        } catch { log("cable: \(error); trying again in 3 s"); again(3) }
    }
    private func again(_ s: Double) { DispatchQueue.main.asyncAfter(deadline: .now() + s) { [weak self] in self?.start() } }
}
