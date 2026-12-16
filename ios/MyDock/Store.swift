// What the phone remembers about its computer (a Mac or a Windows PC; the names say "mac" for history): the device token in the Keychain (this device only),
// everything else (not secret) in UserDefaults.
import Foundation
import Security

struct Pairing {
    var macId: String
    var macName: String
    var fp: String          // SHA-256 of the Mac's TLS certificate (DER), lowercase hex
    var port: Int
    var host: String?       // the address that answered last time
    var ips: [String]       // addresses the Mac gave when pairing
    var token: String
}

enum Store {
    private static let d = UserDefaults.standard
    private static let service = "com.mydock.ios"
    private static let account = "device-token"

    /// The phone's own id, made once and kept: the Mac knows the phone by it.
    static var deviceId: String {
        if let s = d.string(forKey: "deviceId"), !s.isEmpty { return s }
        let s = UUID().uuidString
        d.set(s, forKey: "deviceId")
        return s
    }

    static func load() -> Pairing? {
        guard let id = d.string(forKey: "macId"), let fp = d.string(forKey: "macFp"), let token = readToken() else { return nil }
        return Pairing(macId: id, macName: d.string(forKey: "macName") ?? "your computer", fp: fp,
                       port: d.integer(forKey: "macPort") > 0 ? d.integer(forKey: "macPort") : 8791,
                       host: d.string(forKey: "macHost"), ips: d.stringArray(forKey: "macIps") ?? [], token: token)
    }

    static func save(_ p: Pairing) {
        guard writeToken(p.token) else { return }
        d.set(p.macId, forKey: "macId")
        d.set(p.macName, forKey: "macName")
        d.set(p.fp, forKey: "macFp")
        d.set(p.port, forKey: "macPort")
        d.set(p.host, forKey: "macHost")
        d.set(p.ips, forKey: "macIps")
    }

    static func remember(host: String, port: Int) {
        d.set(host, forKey: "macHost")
        d.set(port, forKey: "macPort")
    }

    static func forget() {
        for k in ["macId", "macName", "macFp", "macPort", "macHost", "macIps"] { d.removeObject(forKey: k) }
        SecItemDelete(query() as CFDictionary)
    }

    // ---------- Keychain ----------
    private static func query() -> [String: Any] {
        [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service, kSecAttrAccount as String: account]
    }

    private static func readToken() -> String? {
        var q = query()
        q[kSecReturnData as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var out: CFTypeRef?
        guard SecItemCopyMatching(q as CFDictionary, &out) == errSecSuccess, let data = out as? Data else { return nil }
        return String(data: data, encoding: .utf8)
    }

    @discardableResult
    private static func writeToken(_ token: String) -> Bool {
        SecItemDelete(query() as CFDictionary)
        var q = query()
        q[kSecValueData as String] = Data(token.utf8)
        q[kSecAttrAccessible as String] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        return SecItemAdd(q as CFDictionary, nil) == errSecSuccess
    }
}
