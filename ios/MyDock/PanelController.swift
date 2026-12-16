// The only screen: waits for the Mac (Bonjour + pinned HTTPS probes), pairs with it, then holds the Mac's page.
// While the page is showing, discovery and timers are stopped; while the app is not on screen, nothing runs.
import UIKit
import WebKit

final class PanelController: UIViewController, WKNavigationDelegate {
    private enum Mode { case waiting, panel }

    private var mode: Mode = .waiting
    private var active = false
    private var pairing: Pairing? = Store.load()
    private var link: Link?                 // pinned to the paired Mac's certificate
    private let finder = Finder()
    private var timer: Timer?
    private var rounds = 0                  // probe rounds since we started waiting
    private var probing = false
    private var pairingFlow = false         // a pairing dialog is open: stay put
    private var showOthers = false          // paired, but the person wants to pick another Mac
    private var keyChanged = false          // the paired Mac now announces a different certificate
    private var resolved: [String: (host: String, port: Int)] = [:]
    private var problem: String?
    private var pairView: PairView?
    private var pendingURL: URL?            // a mydock:// link waiting to be asked about
    private var urlWaiting = false

    // the page
    private var web: WKWebView?
    private var webHost = ""
    private var webPort = 0
    private var loaded = false
    private var wantBrightness: CGFloat = -1
    private var savedBrightness: CGFloat?
    private var lastBuzz: TimeInterval = 0
    private let haptic = UIImpactFeedbackGenerator(style: .light)

    // the waiting screen
    private let waitView = UIView()
    private let statusL = UILabel()
    private let hintL = UILabel()
    private let problemL = UILabel()
    private let macList = UIStackView()
    private let otherButton = UIButton(type: .system)
    private let scanButton = UIButton(type: .system)

    private static let version = Int(Bundle.main.object(forInfoDictionaryKey: "CFBundleVersion") as? String ?? "1") ?? 1

    // ---------- full screen, landscape, system gestures deferred ----------
    override var prefersStatusBarHidden: Bool { true }
    override var prefersHomeIndicatorAutoHidden: Bool { true }
    override var preferredScreenEdgesDeferringSystemGestures: UIRectEdge { .all }
    override var supportedInterfaceOrientations: UIInterfaceOrientationMask { .landscape }

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .black
        buildWaiting()
        finder.onChange = { [weak self] _ in self?.foundChanged() }
        finder.onProblem = { [weak self] p in self?.problem = p; self?.refresh() }
        refresh()
    }

    func setActive(_ on: Bool) {
        let wasActive = active
        active = on
        if on {
            if mode == .waiting { startLooking(after: 0.2) }
            else if !wasActive { recheck() }
            applyBrightness()
            openPendingURL()
        } else {
            stopLooking()
            restoreBrightness()
        }
        updateIdle()
    }

    // ---------- waiting for the Mac ----------
    private func startLooking(after delay: TimeInterval) {
        guard active, mode == .waiting else { return }
        timer?.invalidate()
        rounds = 0
        if pairing == nil || showOthers || keyChanged { finder.start() }
        timer = Timer.scheduledTimer(withTimeInterval: 3, repeats: true) { [weak self] _ in self?.tick() }
        timer?.tolerance = 0.5
        DispatchQueue.main.asyncAfter(deadline: .now() + delay) { [weak self] in self?.tick() }
    }

    private func stopLooking() {
        timer?.invalidate()
        timer = nil
        finder.stop()
        resolved = [:]
    }

    private func tick() {
        guard active, mode == .waiting else { return }
        if !finder.running && (pairing == nil || rounds > 0 || showOthers) { finder.start() }
        guard let p = pairing, !probing, !pairingFlow, !showOthers else { return }
        probing = true
        Task { @MainActor in
            await self.probe(p)
            self.probing = false
            self.rounds += 1
        }
    }

    /// Ask the paired Mac "is this phone still welcome?" at every address we know, last one that worked first.
    private func probe(_ p: Pairing) async {
        var tries: [(String, Int)] = []
        func add(_ h: String?, _ port: Int) {
            guard let h, !h.isEmpty, !tries.contains(where: { $0.0 == h && $0.1 == port }) else { return }
            tries.append((h, port))
        }
        add(p.host, p.port)
        var changed = false
        for m in finder.found where m.id == p.macId {
            if m.fp != p.fp { changed = true; continue }
            if let a = await address(m) { add(a.host, a.port) }
        }
        if changed != keyChanged { keyChanged = changed; refresh() }
        for ip in p.ips { add(ip, p.port) }
        guard !tries.isEmpty else { return }

        let l = pinnedLink(p.fp)
        let token = p.token
        let answer: (String, Int, Int)? = await withTaskGroup(of: (String, Int, Int)?.self) { g in
            for (h, port) in tries {
                g.addTask {
                    let r = try? await l.request(h, port, "/api/ok", token: token, timeout: 2.5)
                    return r.map { (h, port, $0.status) }
                }
            }
            for await r in g {
                if let r, r.2 == 200 || r.2 == 401 { g.cancelAll(); return r }
            }
            return nil
        }
        guard active, mode == .waiting, pairing?.token == token, !pairingFlow, !showOthers else { return }
        guard let (host, port, status) = answer else {
            resolved = [:]  // addresses may have moved: ask Bonjour again next time
            return
        }
        if status == 401 { removedOnMac() } else { showPanel(host: host, port: port) }
    }

    private func pinnedLink(_ fp: String) -> Link {
        if let l = link, l.fp == fp.lowercased() { return l }
        link?.close()
        let l = Link(fp: fp)
        link = l
        return l
    }

    private func address(_ m: FoundMac) async -> (host: String, port: Int)? {
        let key = "\(m.endpoint)"
        if let a = resolved[key] { return a }
        guard let a = await Finder.resolve(m.endpoint) else { return nil }
        resolved[key] = a
        return a
    }

    private func foundChanged() {
        refresh()
        // the paired Mac just showed up: try it now rather than at the next tick
        if let p = pairing, finder.found.contains(where: { $0.id == p.macId }) { tick() }
    }

    private func removedOnMac() {
        let name = pairing?.macName ?? "your computer"
        forgetPairing()
        info("This iPhone was removed", "MyDock on \(name) no longer knows this iPhone. Pair again to use it.")
    }

    private func forgetPairing() {
        Store.forget()
        pairing = nil
        link?.close()
        link = nil
        keyChanged = false
        showOthers = false
        toWaiting(after: 0.2)
    }

    // ---------- pairing ----------
    /// A Mac we are pairing with: who it says it is, where it answered, and a link pinned to its certificate.
    private struct PairTarget {
        let id: String, fp: String, name: String, host: String, port: Int
        let link: Link
    }

    private func choose(_ m: FoundMac) {
        guard !pairingFlow else { return }
        pairingFlow = true
        statusL.text = "Contacting \(m.service)…"
        Task { @MainActor in
            guard let a = await self.address(m) else {
                self.pairingFlow = false
                self.info("Can't reach \(m.service)", "Check that the iPhone and \(m.service) are on the same Wi‑Fi.")
                return
            }
            let l = Link(fp: m.fp)   // first contact: trust only the certificate the computer announced on Bonjour
            do {
                let r = try await l.request(a.host, a.port, "/api/hello")
                guard r.status == 200, (r.json["fp"] as? String)?.lowercased() == m.fp, (r.json["id"] as? String) == m.id else {
                    throw URLError(.serverCertificateUntrusted)
                }
                let name = Self.hostName(r.json) ?? m.service
                self.openPair(PairTarget(id: m.id, fp: m.fp, name: name, host: a.host, port: a.port, link: l))
            } catch {
                l.close()
                self.pairingFlow = false
                if Self.untrusted(error) {
                    self.info("\(m.service) can't be trusted", "Its security key doesn't match what it announced on the network, so MyDock stopped before sending anything.")
                } else {
                    self.info("Can't reach \(m.service)", "Check that MyDock is open on \(m.service) and that both are on the same Wi‑Fi.")
                }
            }
        }
    }

    /// The computer's own name from /api/hello: `host` (newer Mac and Windows builds), else `name`.
    nonisolated private static func hostName(_ j: [String: Any]) -> String? {
        for k in ["host", "name"] { if let s = j[k] as? String, !s.trimmingCharacters(in: .whitespaces).isEmpty { return String(s.prefix(60)) } }
        return nil
    }

    nonisolated private static func untrusted(_ error: Error) -> Bool {
        guard let e = error as? URLError else { return false }
        return e.code == .cancelled || e.code == .serverCertificateUntrusted || e.code == .secureConnectionFailed
    }

    /// With a ticket (a scanned QR code) the panel pairs at once; without one it asks for the password.
    private func openPair(_ t: PairTarget, ticket: String? = nil) {
        closePair()
        let pv = PairView(macName: t.name, code: Pin.code(t.fp), password: ticket == nil)
        pv.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(pv)
        NSLayoutConstraint.activate([
            pv.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            pv.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            pv.topAnchor.constraint(equalTo: view.topAnchor),
            pv.bottomAnchor.constraint(equalTo: view.keyboardLayoutGuide.topAnchor),
        ])
        pv.onClose = { [weak self] in
            t.link.close()
            self?.closePair()
            self?.pairingFlow = false
            self?.refresh()
        }
        pv.onPair = { [weak self] pw in self?.sendPair(t, ["password": pw]) }
        pairView = pv
        if let ticket { sendPair(t, ["ticket": ticket]) } else { pv.focus() }
    }

    private func closePair() {
        pairView?.removeFromSuperview()
        pairView = nil
    }

    private func sendPair(_ t: PairTarget, _ secret: [String: String]) {
        let qr = secret["ticket"] != nil
        Task { @MainActor in
            var body: [String: Any] = ["id": Store.deviceId, "name": UIDevice.current.name]
            for (k, v) in secret { body[k] = v }
            let r: Link.Reply
            do { r = try await t.link.request(t.host, t.port, "/api/pair", method: "POST", body: body, timeout: 10) } catch {
                self.pairView?.done("\(t.name) didn't answer. Check that both are on the same Wi‑Fi and try again.")
                return
            }
            switch r.status {
            case 200:
                let mac = r.json["mac"] as? [String: Any]
                guard let token = r.json["token"] as? String, !token.isEmpty,
                      (mac?["id"] as? String ?? t.id) == t.id,
                      (r.json["fp"] as? String ?? t.fp).lowercased() == t.fp else {
                    self.pairView?.done("The answer from \(t.name) didn't make sense. Try again.")
                    return
                }
                let p = Pairing(macId: t.id, macName: mac.flatMap { Self.hostName($0) } ?? t.name, fp: t.fp,
                                port: (r.json["port"] as? NSNumber)?.intValue ?? t.port, host: t.host,
                                ips: r.json["ips"] as? [String] ?? [], token: token)
                Store.save(p)
                self.pairing = Store.load() ?? p
                self.keyChanged = false
                self.showOthers = false
                t.link.close()
                self.closePair()
                self.pairingFlow = false
                self.showPanel(host: t.host, port: t.port)
            case 410 where qr:
                self.pairView?.done("This QR code has run out or was already used. Show a new one in MyDock on \(t.name) (Customise → Wi‑Fi → Show QR code) and scan it again.")
            case 403 where qr:
                self.pairView?.done("\(t.name) didn't accept this QR code. Show a new one in MyDock on it (Customise → Wi‑Fi → Show QR code) and scan it again.")
            case 403:
                let left = (r.json["left"] as? NSNumber)?.intValue ?? 0
                if left <= 0 { self.pairView?.done("Wrong password. No tries left: pairing on \(t.name) is locked for a while.") }
                else { self.pairView?.again("Wrong password. \(left) \(left == 1 ? "try" : "tries") left.") }
            case 429:
                var mins = (r.json["minutes"] as? NSNumber)?.intValue ?? 0
                if mins <= 0, let until = (r.json["until"] as? NSNumber)?.doubleValue {
                    mins = Int(ceil((until / 1000 - Date().timeIntervalSince1970) / 60))
                }
                mins = max(1, mins)
                let wait = "\(mins) \(mins == 1 ? "minute" : "minutes")"
                self.pairView?.done(qr ? "Pairing on \(t.name) is locked after too many wrong tries. Show a new QR code on it, or try again in \(wait)."
                                       : "Too many wrong passwords: pairing is locked. Try again in \(wait).")
            case 409:
                self.pairView?.done("Wi‑Fi is off in MyDock on \(t.name). Switch it on and set a password in Customise, then try again.")
            default:
                self.pairView?.done("\(t.name) answered with an error (\(r.status)). Try again.")
            }
        }
    }

    // ---------- pairing with a QR code ----------
    /// A mydock:// link handed to the app by iOS (the Camera app, or any other app or web page).
    func open(url: URL) {
        pendingURL = url
        if active { openPendingURL() }
    }

    private func openPendingURL(tries: Int = 0) {
        guard pendingURL != nil, !urlWaiting else { return }
        urlWaiting = true
        // let iOS finish what it is doing first ("Open in MyDock?", the switch from the Camera app):
        // a question put up in the middle of that can get stuck, invisible, in front of everything
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.6) { [weak self] in
            guard let self else { return }
            self.urlWaiting = false
            guard self.active else { return }   // setActive(true) tries again
            if UIApplication.shared.applicationState != .active || self.presentedViewController?.isBeingDismissed == true {
                if tries < 10 { self.openPendingURL(tries: tries + 1) }
                return
            }
            self.askPendingURL()
        }
    }

    private func askPendingURL() {
        guard let u = pendingURL else { return }
        pendingURL = nil
        guard let q = QRLink.parse(u.absoluteString) else {
            info("Not a MyDock pairing code", "On your computer, open MyDock → Customise → Wi‑Fi → Show QR code, and scan that.")
            return
        }
        if refused(q) { return }
        // it came from outside the app, so anyone could have made it: the person confirms before anything is sent
        let ac = UIAlertController(title: "Pair with “\(q.name)”?",
                                   message: "Pair only if MyDock on your computer is showing this QR code right now.\n\nCode on the computer: \(Pin.code(q.fp))",
                                   preferredStyle: .alert)
        ac.addAction(UIAlertAction(title: "Cancel", style: .cancel))
        ac.addAction(UIAlertAction(title: "Pair", style: .default) { [weak self] _ in self?.pairQR(q) })
        ac.preferredAction = ac.actions.last
        presentOnTop(ac, replacing: true)
    }

    private func presentScanner() {
        guard !pairingFlow, presentedViewController == nil else { return }
        let s = ScannerController()
        s.onCode = { [weak self] q in self?.pairQR(q) }   // scanned here, in front of the computer: no need to ask again
        s.modalPresentationStyle = .fullScreen
        present(s, animated: true)
    }

    /// Codes this iPhone won't use: one for the Mac it is already showing, or one that names the paired Mac
    /// but carries a different certificate.
    private func refused(_ q: QRLink) -> Bool {
        guard let p = pairing, p.macId == q.id else { return false }
        if p.fp != q.fp {
            info("This QR code doesn't match", "It is for \(p.macName), but with a different security key from the one this iPhone trusts. If you reset MyDock's Wi‑Fi on \(p.macName), pair with the password instead.")
            return true
        }
        if mode == .panel {
            info("Already paired", "This iPhone is already paired with \(p.macName) and showing its panel.")
            return true
        }
        return false
    }

    private func pairQR(_ q: QRLink) {
        if pairingFlow {
            guard let pv = pairView else { return }   // still contacting a computer: let that finish
            pv.onClose?()
        }
        if refused(q) { return }
        pairingFlow = true
        if mode == .panel { toWaiting(after: 1) }
        statusL.text = "Contacting \(q.name)…"
        Task { @MainActor in
            let l = Link(fp: q.fp)   // the QR code was on the computer's own screen: its certificate can be trusted
            // the ticket works once, so it goes only to an address that has shown it is this computer
            let (found, untrusted) = await withTaskGroup(of: (String?, String?, Bool).self) { g -> ((String, String?)?, Bool) in
                for h in q.hosts {
                    g.addTask {
                        do {
                            let r = try await l.request(h, q.port, "/api/hello", timeout: 4)
                            guard r.status == 200, (r.json["fp"] as? String)?.lowercased() == q.fp, (r.json["id"] as? String) == q.id else {
                                return (nil, nil, false)
                            }
                            return (h, Self.hostName(r.json), false)
                        } catch { return (nil, nil, Self.untrusted(error)) }
                    }
                }
                var bad = false
                for await (h, name, u) in g {
                    if let h { g.cancelAll(); return ((h, name), bad) }
                    bad = bad || u
                }
                return (nil, bad)
            }
            guard let (host, name) = found else {
                l.close()
                self.pairingFlow = false
                if untrusted {
                    self.info("\(q.name) can't be trusted", "Its security key doesn't match the QR code, so MyDock stopped before sending anything.")
                } else {
                    self.info("Can't reach \(q.name)", "Check that the iPhone is on the same Wi‑Fi as \(q.name) and that MyDock may use the Local Network (Settings → Privacy & Security → Local Network). Then show a new QR code and scan it again.")
                }
                return
            }
            let shown = name.flatMap { $0.isEmpty ? nil : $0 } ?? q.name
            self.openPair(PairTarget(id: q.id, fp: q.fp, name: shown, host: host, port: q.port, link: l), ticket: q.ticket)
        }
    }

    // ---------- the panel ----------
    private func showPanel(host: String, port: Int) {
        guard let p = pairing else { return }
        stopLooking()
        mode = .panel
        Store.remember(host: host, port: port)
        pairing?.host = host
        pairing?.port = port
        dropWeb()
        webHost = host.lowercased()
        webPort = port
        statusL.text = "Connecting to \(p.macName)…"
        let w = makeWeb()
        guard let url = URL(string: "https://\(urlHost(host)):\(port)/") else { toWaiting(after: 3); return }
        var r = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 10)
        r.setValue(p.token, forHTTPHeaderField: "X-MyDock-Device")
        w.load(r)
    }

    private func makeWeb() -> WKWebView {
        let c = WKWebViewConfiguration()
        c.websiteDataStore = .nonPersistent()   // the session cookie lives in memory only
        c.dataDetectorTypes = []
        c.allowsInlineMediaPlayback = true
        c.mediaTypesRequiringUserActionForPlayback = .all
        c.preferences.javaScriptCanOpenWindowsAutomatically = false
        c.preferences.isFraudulentWebsiteWarningEnabled = false
        let js = """
        (() => {
          const h = window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.mydock;
          if (!h) return;
          const send = (m, v) => { try { h.postMessage({ m: m, v: v }); } catch (e) {} };
          const n = Object.freeze({
            setBrightness: (v) => send('b', Number(v)),
            vibrate: (ms) => send('v', Number(ms) | 0),
            version: () => \(Self.version),
            lost: () => send('l', 0),
          });
          Object.defineProperty(window, 'MyDockNative', { value: n, writable: false, configurable: false });
        })();
        """
        c.userContentController.addUserScript(WKUserScript(source: js, injectionTime: .atDocumentStart, forMainFrameOnly: true))
        c.userContentController.add(WeakHandler(self), contentWorld: .page, name: "mydock")

        let w = WKWebView(frame: view.bounds, configuration: c)
        w.autoresizingMask = [.flexibleWidth, .flexibleHeight]
        w.isOpaque = false
        w.backgroundColor = .black
        w.underPageBackgroundColor = .black
        w.scrollView.backgroundColor = .black
        w.scrollView.isScrollEnabled = false     // the page scrolls its own parts
        w.scrollView.bounces = false
        w.scrollView.contentInsetAdjustmentBehavior = .never
        w.allowsLinkPreview = false
        w.allowsBackForwardNavigationGestures = false
        w.navigationDelegate = self
        #if DEBUG
        w.isInspectable = true
        #endif
        w.alpha = 0
        view.insertSubview(w, belowSubview: waitView)
        web = w
        loaded = false
        return w
    }

    private func dropWeb() {
        guard let w = web else { return }
        web = nil
        loaded = false
        w.navigationDelegate = nil
        w.stopLoading()
        w.configuration.userContentController.removeAllScriptMessageHandlers()
        w.configuration.userContentController.removeAllUserScripts()
        w.removeFromSuperview()
        wantBrightness = -1
        restoreBrightness()
        updateIdle()
    }

    /// Back to the waiting screen (the page lost the Mac, failed to load, or its process died).
    private func toWaiting(after delay: TimeInterval) {
        dropWeb()
        mode = .waiting
        waitView.isHidden = false
        waitView.alpha = 1
        refresh()
        startLooking(after: delay)
    }

    /// Back on screen with the panel showing: the phone may have slept for hours, so ask the Mac once
    /// whether it is still there and still knows this iPhone.
    private func recheck() {
        guard let p = pairing, !webHost.isEmpty else { return }
        let host = webHost, port = webPort, token = p.token
        let l = pinnedLink(p.fp)
        Task { [weak self] in
            let r = try? await l.request(host, port, "/api/ok", token: token, timeout: 3)
            guard let self, self.active, self.mode == .panel, self.webHost == host, self.webPort == port,
                  self.pairing?.token == token else { return }
            if r?.status == 401 { self.removedOnMac() } else if r?.status != 200 { self.toWaiting(after: 0.2) }
        }
    }

    private func lost() {
        guard mode == .panel else { return }
        toWaiting(after: 2)
    }

    private func isMac(_ host: String?, _ port: Int?) -> Bool {
        guard let host else { return false }
        let h = host.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        return h == webHost && port == webPort
    }

    // ---------- the page's navigation: only the Mac's own page, over the pinned certificate ----------
    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction,
                 decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        guard webView === web, let u = action.request.url else { decisionHandler(.cancel); return }
        if u.scheme == "about" || (u.scheme == "https" && isMac(u.host, u.port)) { decisionHandler(.allow) }
        else { decisionHandler(.cancel) }
    }

    func webView(_ webView: WKWebView, decidePolicyFor nav: WKNavigationResponse,
                 decisionHandler: @escaping (WKNavigationResponsePolicy) -> Void) {
        guard webView === web else { decisionHandler(.cancel); return }
        if nav.isForMainFrame, let r = nav.response as? HTTPURLResponse, r.statusCode != 200 {
            decisionHandler(.cancel)
            if r.statusCode == 401 { removedOnMac() } else { toWaiting(after: 3) }
            return
        }
        decisionHandler(.allow)
    }

    func webView(_ webView: WKWebView, didReceive challenge: URLAuthenticationChallenge,
                 completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let ps = challenge.protectionSpace
        guard ps.authenticationMethod == NSURLAuthenticationMethodServerTrust else { completionHandler(.performDefaultHandling, nil); return }
        guard webView === web, let p = pairing, isMac(ps.host, ps.port) else { completionHandler(.cancelAuthenticationChallenge, nil); return }
        let (d, c) = Pin.check(challenge, fp: p.fp)
        completionHandler(d, c)
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        guard webView === web, mode == .panel else { return }
        loaded = true
        UIView.animate(withDuration: 0.2) { webView.alpha = 1; self.waitView.alpha = 0 } completion: { _ in
            if self.mode == .panel && self.loaded { self.waitView.isHidden = true }
        }
        updateIdle()
    }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        failed(webView, error)
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        failed(webView, error)
    }

    private func failed(_ webView: WKWebView, _ error: Error) {
        guard webView === web, mode == .panel else { return }
        if (error as NSError).code == NSURLErrorCancelled { return } // a newer load replaced this one
        toWaiting(after: 3)
    }

    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) {
        // the page's process died (memory pressure, or a crash): start again with a new view
        guard webView === web else { return }
        toWaiting(after: 0.5)
    }

    // ---------- what the page may ask of the phone ----------
    fileprivate func message(_ m: WKScriptMessage) {
        guard mode == .panel, let w = web, m.webView === w, m.frameInfo.isMainFrame else { return }
        let o = m.frameInfo.securityOrigin
        guard o.protocol == "https", isMac(o.host, o.port) else { return }
        guard let b = m.body as? [String: Any], let k = b["m"] as? String else { return }
        let v = (b["v"] as? NSNumber)?.doubleValue ?? 0
        switch k {
        case "b":
            wantBrightness = v < 0 || v.isNaN ? -1 : CGFloat(min(1, max(0.01, v)))
            applyBrightness()
        case "v":
            let now = ProcessInfo.processInfo.systemUptime
            guard active, now - lastBuzz > 0.04 else { return }
            lastBuzz = now
            haptic.impactOccurred()
        case "l":
            lost()
        default: break
        }
    }

    private var screen: UIScreen? { view.window?.windowScene?.screen }

    private func applyBrightness() {
        guard active, mode == .panel, let s = screen else { return }
        if wantBrightness < 0 { restoreBrightness(); return }
        if savedBrightness == nil { savedBrightness = s.brightness }
        s.brightness = wantBrightness
    }

    private func restoreBrightness() {
        guard let b = savedBrightness else { return }
        savedBrightness = nil
        screen?.brightness = b
    }

    /// The screen stays on only while the panel is showing; while waiting the phone may sleep as usual.
    private func updateIdle() {
        UIApplication.shared.isIdleTimerDisabled = active && mode == .panel && loaded
    }

    // ---------- the waiting screen ----------
    private func buildWaiting() {
        waitView.backgroundColor = .black
        waitView.frame = view.bounds
        waitView.autoresizingMask = [.flexibleWidth, .flexibleHeight]
        view.addSubview(waitView)

        let scroll = UIScrollView()
        scroll.translatesAutoresizingMaskIntoConstraints = false
        scroll.alwaysBounceVertical = false
        scroll.showsVerticalScrollIndicator = false
        waitView.addSubview(scroll)

        let titleL = UILabel()
        titleL.text = "MyDock"
        titleL.font = .systemFont(ofSize: 15, weight: .semibold)
        titleL.textColor = Look.dim

        statusL.font = .systemFont(ofSize: 20, weight: .medium)
        statusL.textColor = Look.high
        statusL.textAlignment = .center
        statusL.numberOfLines = 0

        for l in [hintL, problemL] {
            l.font = .systemFont(ofSize: 14)
            l.textAlignment = .center
            l.numberOfLines = 0
        }
        hintL.textColor = Look.dim
        problemL.textColor = Look.warn

        macList.axis = .vertical
        macList.spacing = 8
        macList.alignment = .fill

        otherButton.configuration = Look.secondary("Back")
        otherButton.addAction(UIAction { [weak self] _ in self?.toggleOthers() }, for: .touchUpInside)

        var sc = Look.primary("Scan QR code")
        sc.image = UIImage(systemName: "qrcode.viewfinder")
        sc.imagePadding = 8
        sc.cornerStyle = .large
        sc.contentInsets = NSDirectionalEdgeInsets(top: 10, leading: 18, bottom: 10, trailing: 18)
        scanButton.configuration = sc
        scanButton.addAction(UIAction { [weak self] _ in self?.presentScanner() }, for: .touchUpInside)

        let stack = UIStackView(arrangedSubviews: [titleL, statusL, hintL, problemL, macList, scanButton, otherButton])
        stack.axis = .vertical
        stack.alignment = .center
        stack.spacing = 10
        stack.setCustomSpacing(18, after: hintL)
        stack.setCustomSpacing(18, after: problemL)
        stack.translatesAutoresizingMaskIntoConstraints = false
        scroll.addSubview(stack)

        let content = scroll.contentLayoutGuide, frame = scroll.frameLayoutGuide
        // content is as tall as the screen, or as the stack when that is taller; the stack keeps its own height
        let fit = content.heightAnchor.constraint(equalTo: frame.heightAnchor)
        fit.priority = .defaultLow
        NSLayoutConstraint.activate([
            scroll.topAnchor.constraint(equalTo: waitView.safeAreaLayoutGuide.topAnchor),
            scroll.bottomAnchor.constraint(equalTo: waitView.safeAreaLayoutGuide.bottomAnchor),
            scroll.leadingAnchor.constraint(equalTo: waitView.safeAreaLayoutGuide.leadingAnchor),
            scroll.trailingAnchor.constraint(equalTo: waitView.safeAreaLayoutGuide.trailingAnchor),
            content.widthAnchor.constraint(equalTo: frame.widthAnchor),
            content.heightAnchor.constraint(greaterThanOrEqualTo: frame.heightAnchor),
            content.heightAnchor.constraint(greaterThanOrEqualTo: stack.heightAnchor, constant: 48),
            fit,
            stack.centerXAnchor.constraint(equalTo: content.centerXAnchor),
            stack.centerYAnchor.constraint(equalTo: content.centerYAnchor),
            stack.topAnchor.constraint(greaterThanOrEqualTo: content.topAnchor, constant: 24),
            stack.widthAnchor.constraint(lessThanOrEqualToConstant: 480),
            stack.widthAnchor.constraint(lessThanOrEqualTo: frame.widthAnchor, constant: -40),
            hintL.widthAnchor.constraint(lessThanOrEqualToConstant: 460),
            macList.widthAnchor.constraint(equalToConstant: 320),
        ])
    }

    private func toggleOthers() {
        guard pairing != nil else { return }
        showOthers.toggle()
        startLooking(after: 0.1)
        refresh()
    }

    private func refresh() {
        let found = finder.found
        var rows: [FoundMac] = []
        if let p = pairing, !showOthers {
            if keyChanged {
                statusL.text = "\(p.macName) has a new security key"
                hintL.text = "Its certificate changed, so MyDock no longer trusts it. If you reset MyDock's Wi‑Fi on \(p.macName), pair again."
                rows = found.filter { $0.id == p.macId }
            } else {
                statusL.text = "Connecting to \(p.macName)…"
                hintL.text = "Open MyDock on \(p.macName). The iPhone and the computer need to be on the same Wi‑Fi."
            }
            otherButton.configuration?.title = "Pair with another computer"
        } else {
            statusL.text = found.isEmpty ? "Looking for your computer…" : "Choose your computer"
            hintL.text = "Open MyDock on your Mac or Windows PC and switch on Wi‑Fi in Customise, then pick it below or scan the QR code it shows. The iPhone and the computer need to be on the same Wi‑Fi."
            rows = found
            otherButton.configuration?.title = "Back"
        }
        otherButton.isHidden = pairing == nil
        scanButton.isHidden = pairing != nil && !showOthers && !keyChanged
        problemL.text = problem
        problemL.isHidden = problem == nil

        macList.arrangedSubviews.forEach { $0.removeFromSuperview() }
        for m in rows {
            var c = Look.secondary(m.service)
            c.cornerStyle = .large
            c.subtitle = (m.id == pairing?.macId && m.fp == pairing?.fp ? "Paired · " : "") + (m.os == "windows" ? "Windows · " : m.os == "mac" ? "Mac · " : "") + "Code " + Pin.code(m.fp)
            c.titleAlignment = .leading
            c.contentInsets = NSDirectionalEdgeInsets(top: 12, leading: 16, bottom: 12, trailing: 16)
            c.image = UIImage(systemName: "chevron.right")
            c.imagePlacement = .trailing
            c.imagePadding = 12
            c.preferredSymbolConfigurationForImage = UIImage.SymbolConfiguration(pointSize: 13, weight: .semibold)
            let b = UIButton(configuration: c, primaryAction: UIAction { [weak self] _ in self?.choose(m) })
            b.contentHorizontalAlignment = .fill
            macList.addArrangedSubview(b)
        }
        macList.isHidden = rows.isEmpty
    }

    private func info(_ title: String, _ text: String) {
        refresh()
        let ac = UIAlertController(title: title, message: text, preferredStyle: .alert)
        ac.addAction(UIAlertAction(title: "OK", style: .default))
        presentOnTop(ac)
    }

    /// `replacing`: close whatever is showing first (an older question, the scanner).
    private func presentOnTop(_ vc: UIViewController, replacing: Bool = false) {
        if replacing, let shown = presentedViewController {
            shown.dismiss(animated: false) { [weak self] in self?.present(vc, animated: true) }
            return
        }
        var top: UIViewController = self
        while let p = top.presentedViewController, !p.isBeingDismissed { top = p }
        top.present(vc, animated: true)
    }
}

/// The content controller holds its message handlers strongly; this keeps it from holding the screen.
private final class WeakHandler: NSObject, WKScriptMessageHandler {
    weak var target: PanelController?
    init(_ t: PanelController) { target = t }
    func userContentController(_ u: WKUserContentController, didReceive m: WKScriptMessage) { target?.message(m) }
}
