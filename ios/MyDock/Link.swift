// Talking to the Mac over HTTPS with its self-signed certificate pinned: a server is accepted only when
// SHA-256 of its leaf certificate (DER) equals the fingerprint we expect. Nothing else is ever trusted.
import CryptoKit
import Foundation

enum Pin {
    static func fingerprint(_ trust: SecTrust) -> String? {
        guard let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate], let leaf = chain.first else { return nil }
        let der = SecCertificateCopyData(leaf) as Data
        return SHA256.hash(data: der).map { String(format: "%02x", $0) }.joined()
    }

    /// The answer to a TLS server-trust challenge: the pinned certificate or nothing.
    static func check(_ challenge: URLAuthenticationChallenge, fp: String) -> (URLSession.AuthChallengeDisposition, URLCredential?) {
        guard challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              let trust = challenge.protectionSpace.serverTrust else { return (.performDefaultHandling, nil) }
        guard !fp.isEmpty, let got = fingerprint(trust), got == fp.lowercased() else { return (.cancelAuthenticationChallenge, nil) }
        return (.useCredential, URLCredential(trust: trust))
    }

    /// The start of the fingerprint as ten digits, "01234 56789", as the Mac shows it in Customise.
    static func code(_ fp: String) -> String {
        guard fp.count >= 8, let n = UInt32(fp.prefix(8), radix: 16) else { return "" }
        let s = String(format: "%010u", n)
        return s.prefix(5) + " " + s.suffix(5)
    }
}

/// "host" ready to go in a URL (IPv6 in brackets).
func urlHost(_ host: String) -> String { host.contains(":") ? "[\(host)]" : host }

/// One HTTPS session pinned to one certificate. Its connections are never shared with another pin.
final class Link: NSObject, URLSessionDelegate {
    let fp: String
    private var session: URLSession!

    init(fp: String) {
        self.fp = fp.lowercased()
        super.init()
        let c = URLSessionConfiguration.ephemeral
        c.httpCookieStorage = nil
        c.httpShouldSetCookies = false
        c.urlCache = nil
        c.requestCachePolicy = .reloadIgnoringLocalCacheData
        c.timeoutIntervalForRequest = 3
        c.timeoutIntervalForResource = 8
        c.waitsForConnectivity = false
        c.httpMaximumConnectionsPerHost = 2
        c.tlsMinimumSupportedProtocolVersion = .TLSv12
        session = URLSession(configuration: c, delegate: self, delegateQueue: nil)
    }

    /// Ends the session (it holds on to this object until then).
    func close() { session.invalidateAndCancel() }

    func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let (d, c) = Pin.check(challenge, fp: fp)
        completionHandler(d, c)
    }

    struct Reply {
        let status: Int
        let json: [String: Any]
    }

    func request(_ host: String, _ port: Int, _ path: String, method: String = "GET", token: String? = nil,
                 body: [String: Any]? = nil, timeout: TimeInterval = 3) async throws -> Reply {
        guard let url = URL(string: "https://\(urlHost(host)):\(port)\(path)") else { throw URLError(.badURL) }
        var r = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: timeout)
        r.httpMethod = method
        if let token { r.setValue(token, forHTTPHeaderField: "X-MyDock-Device") }
        if let body {
            r.setValue("application/json", forHTTPHeaderField: "Content-Type")
            r.httpBody = try JSONSerialization.data(withJSONObject: body)
        }
        let (data, resp) = try await session.data(for: r)
        let status = (resp as? HTTPURLResponse)?.statusCode ?? 0
        let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] ?? [:]
        return Reply(status: status, json: json)
    }
}
