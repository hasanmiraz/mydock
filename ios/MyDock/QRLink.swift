// What the QR code in MyDock → Customise → Wi‑Fi holds:
// mydock://join?link=2&id=<mac id>&n=<name>&ips=<IPv4,IPv4…>&p=8791&cert=<sha-256 of the cert>&t=<one-time ticket>
import Foundation
import Network

struct QRLink: Equatable {
    let id: String
    let name: String
    let hosts: [String]
    let port: Int
    let fp: String
    let ticket: String

    static func parse(_ text: String) -> QRLink? {
        guard text.count <= 2048, let c = URLComponents(string: text.trimmingCharacters(in: .whitespacesAndNewlines)),
              c.scheme?.lowercased() == "mydock", c.host?.lowercased() == "join" else { return nil }
        var q: [String: String] = [:]
        for i in c.queryItems ?? [] where q[i.name] == nil { q[i.name] = i.value ?? "" }

        guard q["link"] == "2" else { return nil }
        guard let id = q["id"], !id.isEmpty, id.count <= 128 else { return nil }
        guard let fp = q["cert"]?.lowercased(), fp.count == 64, fp.allSatisfy({ $0.isASCII && $0.isHexDigit }) else { return nil }
        guard let t = q["t"], (8...256).contains(t.count),
              t.unicodeScalars.allSatisfy({ $0.isASCII && (CharacterSet.alphanumerics.contains($0) || "-_.~".unicodeScalars.contains($0)) }) else { return nil }
        let port = Int(q["p"] ?? "8791") ?? 0
        guard (1...65535).contains(port) else { return nil }

        var hosts: [String] = []
        for h in (q["ips"] ?? "").split(separator: ",").prefix(8) {
            let s = h.trimmingCharacters(in: .whitespaces)
            guard let a = IPv4Address(s), usable(a), !hosts.contains(s) else { continue }
            hosts.append(s)
        }
        guard !hosts.isEmpty else { return nil }

        return QRLink(id: id, name: clean(q["n"] ?? ""), hosts: Array(hosts.prefix(4)), port: port, fp: fp, ticket: t)
    }

    /// Not loopback, multicast, broadcast or 0.0.0.0: those can't be a computer on the Wi‑Fi.
    private static func usable(_ a: IPv4Address) -> Bool {
        let b = [UInt8](a.rawValue)
        guard b.count == 4 else { return false }
        return b[0] != 0 && b[0] != 127 && b[0] < 224
    }

    /// The name is shown to the person, and a link from outside the app could carry anything.
    private static func clean(_ s: String) -> String {
        let t = String(s.unicodeScalars.filter { !CharacterSet.controlCharacters.contains($0) && $0.properties.generalCategory != .format })
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return t.isEmpty ? "your computer" : String(t.prefix(60))
    }
}
