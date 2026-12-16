// Finding computers (Macs and Windows PCs) on the Wi-Fi with Bonjour (_mydock._tcp). Runs only while the app waits.
import Foundation
import Network

struct FoundMac: Equatable {
    let service: String      // the Bonjour service name (the computer's name)
    let os: String?          // "mac" or "windows" when the TXT says so
    let id: String
    let fp: String
    let endpoint: NWEndpoint

    static func == (a: FoundMac, b: FoundMac) -> Bool { a.id == b.id && a.fp == b.fp && a.endpoint == b.endpoint }
}

final class Finder {
    var onChange: (([FoundMac]) -> Void)?
    var onProblem: ((String?) -> Void)?
    private var browser: NWBrowser?
    private(set) var found: [FoundMac] = []

    var running: Bool { browser != nil }

    func start() {
        guard browser == nil else { return }
        let p = NWParameters()
        p.includePeerToPeer = false
        let b = NWBrowser(for: .bonjourWithTXTRecord(type: "_mydock._tcp", domain: nil), using: p)
        b.browseResultsChangedHandler = { [weak self] results, _ in
            let list = results.compactMap(Finder.mac).sorted { $0.service.localizedCaseInsensitiveCompare($1.service) == .orderedAscending }
            DispatchQueue.main.async {
                guard let self, self.browser === b else { return }
                if list != self.found { self.found = list; self.onChange?(list) }
            }
        }
        b.stateUpdateHandler = { [weak self] state in
            DispatchQueue.main.async {
                guard let self, self.browser === b else { return }
                switch state {
                case .ready: self.onProblem?(nil)
                case .waiting(let e), .failed(let e):
                    if case .dns(let code) = e, code == -65555 { // kDNSServiceErr_PolicyDenied: no Local Network permission
                        self.onProblem?("MyDock may not look for your computer. Allow it in Settings → Privacy & Security → Local Network.")
                    } else {
                        self.onProblem?("Can't look on this network right now.")
                    }
                    if case .failed = state { self.stop() } // the next retry tick starts it again
                default: break
                }
            }
        }
        browser = b
        b.start(queue: .main)
    }

    func stop() {
        browser?.cancel()
        browser = nil
        if !found.isEmpty { found = []; onChange?([]) }
    }

    private static func mac(_ r: NWBrowser.Result) -> FoundMac? {
        guard case let .service(name, _, _, _) = r.endpoint, case let .bonjour(txt) = r.metadata else { return nil }
        guard txt["v"] == "1", let id = txt["id"], !id.isEmpty, let fp = txt["fp"]?.lowercased(),
              fp.count == 64, fp.allSatisfy({ $0.isASCII && $0.isHexDigit }) else { return nil }
        return FoundMac(service: name, os: txt["os"], id: id, fp: fp, endpoint: r.endpoint)
    }

    /// The IPv4 address and port behind a Bonjour service (WKWebView needs a plain host to load from).
    static func resolve(_ endpoint: NWEndpoint) async -> (host: String, port: Int)? {
        let p = NWParameters.tcp
        p.includePeerToPeer = false
        (p.defaultProtocolStack.internetProtocol as? NWProtocolIP.Options)?.version = .v4
        let c = NWConnection(to: endpoint, using: p)
        return await withCheckedContinuation { (k: CheckedContinuation<(host: String, port: Int)?, Never>) in
            let once = Once(c, k)   // everything below runs on one queue
            let q = DispatchQueue(label: "resolve")
            c.stateUpdateHandler = { s in
                switch s {
                case .ready:
                    if case let .hostPort(host, port) = c.currentPath?.remoteEndpoint, let h = Finder.plain(host) {
                        once.finish((h, Int(port.rawValue)))
                    } else { once.finish(nil) }
                case .failed, .cancelled, .waiting: once.finish(nil)
                default: break
                }
            }
            c.start(queue: q)
            q.asyncAfter(deadline: .now() + 4) { once.finish(nil) }
        }
    }

    private final class Once: @unchecked Sendable {
        private var done = false
        private let c: NWConnection
        private let k: CheckedContinuation<(host: String, port: Int)?, Never>
        init(_ c: NWConnection, _ k: CheckedContinuation<(host: String, port: Int)?, Never>) { self.c = c; self.k = k }
        func finish(_ v: (host: String, port: Int)?) {
            if done { return }
            done = true
            c.cancel()
            k.resume(returning: v)
        }
    }

    private static func plain(_ h: NWEndpoint.Host) -> String? {
        switch h {
        case .ipv4(let a): return a.rawValue.map(String.init).joined(separator: ".")
        case .ipv6(let a):
            let s = "\(a)"
            return s.contains("%") ? nil : s  // link-local addresses with a zone don't work in URLs
        case .name(let n, _): return n
        @unknown default: return nil
        }
    }
}
