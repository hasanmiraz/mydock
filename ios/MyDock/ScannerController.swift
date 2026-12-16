// Scans the QR code that MyDock shows on the computer (Mac or Windows PC) (Customise → Wi‑Fi → Show QR code).
// The camera runs only while this screen is open.
import AVFoundation
import UIKit

final class ScannerController: UIViewController, AVCaptureMetadataOutputObjectsDelegate {
    var onCode: ((QRLink) -> Void)?

    private let session = AVCaptureSession()
    private let queue = DispatchQueue(label: "scanner")
    private var preview: AVCaptureVideoPreviewLayer?
    private var rotation: AVCaptureDevice.RotationCoordinator?
    private var rotationWatch: NSKeyValueObservation?
    private let messageL = UILabel()
    private let settingsB = UIButton(type: .system)
    private let frameV = UIView()
    private var finished = false
    private var lastWrong: TimeInterval = 0

    override var prefersStatusBarHidden: Bool { true }
    override var prefersHomeIndicatorAutoHidden: Bool { true }
    override var supportedInterfaceOrientations: UIInterfaceOrientationMask { .landscape }

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .black

        let titleL = UILabel()
        titleL.text = "Scan the QR code from MyDock"
        titleL.font = .systemFont(ofSize: 17, weight: .semibold)
        titleL.textColor = Look.high
        let hintL = UILabel()
        hintL.text = "On your computer: MyDock → Customise → Wi‑Fi → Show QR code"
        hintL.font = .systemFont(ofSize: 13)
        hintL.textColor = Look.text
        let top = UIStackView(arrangedSubviews: [titleL, hintL])
        top.axis = .vertical
        top.alignment = .center
        top.spacing = 2
        let topBar = UIView()
        topBar.backgroundColor = UIColor(white: 0, alpha: 0.55)
        topBar.layer.cornerRadius = 12

        frameV.layer.borderColor = Look.accent.cgColor
        frameV.layer.borderWidth = 3
        frameV.layer.cornerRadius = 18
        frameV.isUserInteractionEnabled = false

        messageL.font = .systemFont(ofSize: 15)
        messageL.textColor = Look.warn
        messageL.textAlignment = .center
        messageL.numberOfLines = 0
        messageL.backgroundColor = UIColor(white: 0, alpha: 0.6)
        messageL.layer.cornerRadius = 10
        messageL.clipsToBounds = true
        messageL.isHidden = true

        settingsB.configuration = Look.primary("Open Settings")
        settingsB.isHidden = true
        settingsB.addAction(UIAction { _ in
            if let u = URL(string: UIApplication.openSettingsURLString) { UIApplication.shared.open(u) }
        }, for: .touchUpInside)

        let cancel = UIButton(configuration: Look.secondary("Cancel"), primaryAction: UIAction { [weak self] _ in self?.close() })

        for v in [topBar, top, frameV, messageL, settingsB, cancel] {
            v.translatesAutoresizingMaskIntoConstraints = false
            view.addSubview(v)
        }
        let g = view.safeAreaLayoutGuide
        NSLayoutConstraint.activate([
            top.topAnchor.constraint(equalTo: g.topAnchor, constant: 18),
            top.centerXAnchor.constraint(equalTo: g.centerXAnchor),
            topBar.leadingAnchor.constraint(equalTo: top.leadingAnchor, constant: -16),
            topBar.trailingAnchor.constraint(equalTo: top.trailingAnchor, constant: 16),
            topBar.topAnchor.constraint(equalTo: top.topAnchor, constant: -8),
            topBar.bottomAnchor.constraint(equalTo: top.bottomAnchor, constant: 8),

            frameV.centerXAnchor.constraint(equalTo: g.centerXAnchor),
            frameV.centerYAnchor.constraint(equalTo: g.centerYAnchor, constant: 14),
            frameV.widthAnchor.constraint(equalTo: frameV.heightAnchor),
            frameV.heightAnchor.constraint(equalTo: g.heightAnchor, multiplier: 0.55),

            messageL.centerXAnchor.constraint(equalTo: g.centerXAnchor),
            messageL.centerYAnchor.constraint(equalTo: frameV.centerYAnchor),
            messageL.widthAnchor.constraint(lessThanOrEqualToConstant: 460),
            messageL.widthAnchor.constraint(lessThanOrEqualTo: g.widthAnchor, constant: -40),
            settingsB.topAnchor.constraint(equalTo: messageL.bottomAnchor, constant: 14),
            settingsB.centerXAnchor.constraint(equalTo: g.centerXAnchor),

            cancel.trailingAnchor.constraint(equalTo: g.trailingAnchor, constant: -16),
            cancel.bottomAnchor.constraint(equalTo: g.bottomAnchor, constant: -16),
        ])
    }

    override func viewDidAppear(_ animated: Bool) {
        super.viewDidAppear(animated)
        switch AVCaptureDevice.authorizationStatus(for: .video) {
        case .authorized: start()
        case .notDetermined:
            AVCaptureDevice.requestAccess(for: .video) { [weak self] ok in
                DispatchQueue.main.async { ok ? self?.start() : self?.denied() }
            }
        default: denied()
        }
    }

    override func viewWillDisappear(_ animated: Bool) {
        super.viewWillDisappear(animated)
        stop()
    }

    override func viewDidLayoutSubviews() {
        super.viewDidLayoutSubviews()
        preview?.frame = view.bounds
    }

    private func start() {
        guard !finished, preview == nil else { return }
        guard let device = AVCaptureDevice.default(.builtInWideAngleCamera, for: .video, position: .back)
                ?? AVCaptureDevice.default(for: .video),
              let input = try? AVCaptureDeviceInput(device: device) else {
            say("There is no camera MyDock can use. Pick your computer from the list and type the password instead.")
            return
        }
        let out = AVCaptureMetadataOutput()
        session.beginConfiguration()
        guard session.canAddInput(input), session.canAddOutput(out) else {
            session.commitConfiguration()
            say("The camera is busy. Close other apps that use it and try again.")
            return
        }
        session.addInput(input)
        session.addOutput(out)
        session.commitConfiguration()
        out.setMetadataObjectsDelegate(self, queue: .main)
        out.metadataObjectTypes = out.availableMetadataObjectTypes.contains(.qr) ? [.qr] : []

        let pl = AVCaptureVideoPreviewLayer(session: session)
        pl.videoGravity = .resizeAspectFill
        pl.frame = view.bounds
        view.layer.insertSublayer(pl, at: 0)
        preview = pl
        // keep the picture upright whichever way the phone is turned
        let rc = AVCaptureDevice.RotationCoordinator(device: device, previewLayer: pl)
        rotation = rc
        rotationWatch = rc.observe(\.videoRotationAngleForHorizonLevelPreview, options: [.initial, .new]) { [weak pl] c, _ in
            let a = c.videoRotationAngleForHorizonLevelPreview
            DispatchQueue.main.async {
                if let conn = pl?.connection, conn.isVideoRotationAngleSupported(a) { conn.videoRotationAngle = a }
            }
        }
        let s = session
        queue.async { s.startRunning() }
    }

    private func stop() {
        rotationWatch = nil
        let s = session
        queue.async { if s.isRunning { s.stopRunning() } }
    }

    private func denied() {
        say("MyDock may not use the camera. Allow it in Settings, or pick your computer from the list and type the password.")
        settingsB.isHidden = false
    }

    private func say(_ text: String) {
        messageL.text = "  " + text + "  "
        messageL.isHidden = false
        frameV.isHidden = true
    }

    private func close() {
        finished = true
        stop()
        dismiss(animated: true)
    }

    nonisolated func metadataOutput(_ output: AVCaptureMetadataOutput, didOutput objects: [AVMetadataObject],
                                    from connection: AVCaptureConnection) {
        let texts = objects.compactMap { ($0 as? AVMetadataMachineReadableCodeObject)?.stringValue }
        MainActor.assumeIsolated { self.read(texts) }   // the delegate queue is the main queue
    }

    private func read(_ texts: [String]) {
        guard !finished else { return }
        for t in texts {
            if let q = QRLink.parse(t) {
                finished = true
                UINotificationFeedbackGenerator().notificationOccurred(.success)
                stop()
                let done = onCode
                dismiss(animated: true) { done?(q) }
                return
            }
        }
        guard !texts.isEmpty else { return }
        let now = ProcessInfo.processInfo.systemUptime
        guard now - lastWrong > 2 else { return }
        lastWrong = now
        messageL.text = "  That isn't a MyDock code. Use the one in MyDock → Customise → Wi‑Fi.  "
        messageL.isHidden = false
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.5) { [weak self] in
            guard let self, !self.finished, ProcessInfo.processInfo.systemUptime - self.lastWrong >= 2.4 else { return }
            self.messageL.isHidden = true
        }
    }
}
