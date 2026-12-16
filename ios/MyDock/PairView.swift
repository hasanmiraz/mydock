// The pairing panel: the computer's verification code stays in view above the keyboard while the password is typed,
// and the computer's answers are shown in plain words.
import UIKit

final class PairView: UIView, UITextFieldDelegate {
    var onPair: ((String) -> Void)?
    var onClose: (() -> Void)?

    private let titleL = UILabel()
    private let codeL = UILabel()
    private let noteL = UILabel()
    private let field = UITextField()
    private let pairB = UIButton(type: .system)
    private let closeB = UIButton(type: .system)
    private let spinner = UIActivityIndicatorView(style: .medium)

    /// `password: false` is pairing with a scanned QR code: no field to fill in, the answer comes by itself.
    init(macName: String, code: String, password: Bool = true) {
        super.init(frame: .zero)
        backgroundColor = .black

        titleL.text = "Pair with \(macName)"
        titleL.font = .systemFont(ofSize: 16, weight: .semibold)
        titleL.textColor = Look.high

        let codeCaption = UILabel()
        codeCaption.text = "Verification code"
        codeCaption.font = .systemFont(ofSize: 13)
        codeCaption.textColor = Look.dim
        codeL.text = code
        codeL.font = .monospacedSystemFont(ofSize: 26, weight: .semibold)
        codeL.textColor = Look.accent
        codeL.accessibilityLabel = "Verification code " + code.map { String($0) }.joined(separator: " ")
        let codeRow = UIStackView(arrangedSubviews: [codeCaption, codeL])
        codeRow.spacing = 12
        codeRow.alignment = .firstBaseline

        noteL.font = .systemFont(ofSize: 13)
        noteL.numberOfLines = 2
        noteL.textAlignment = .center

        field.isSecureTextEntry = true
        field.attributedPlaceholder = NSAttributedString(string: "MyDock password", attributes: [.foregroundColor: Look.dim])
        field.autocorrectionType = .no
        field.autocapitalizationType = .none
        field.returnKeyType = .go
        field.enablesReturnKeyAutomatically = true
        field.borderStyle = .none
        field.backgroundColor = Look.button
        field.textColor = Look.high
        field.tintColor = Look.accent
        field.layer.cornerRadius = 10
        field.leftView = UIView(frame: CGRect(x: 0, y: 0, width: 12, height: 1))
        field.leftViewMode = .always
        field.delegate = self

        pairB.configuration = Look.primary("Pair")
        pairB.addAction(UIAction { [weak self] _ in self?.submit() }, for: .touchUpInside)

        closeB.configuration = Look.secondary("Cancel")
        closeB.addAction(UIAction { [weak self] _ in self?.field.resignFirstResponder(); self?.onClose?() }, for: .touchUpInside)

        spinner.color = Look.dim
        spinner.hidesWhenStopped = true

        let row = UIStackView(arrangedSubviews: [field, spinner, closeB, pairB])
        row.spacing = 8
        row.alignment = .fill

        let stack = UIStackView(arrangedSubviews: [titleL, codeRow, noteL, row])
        stack.axis = .vertical
        stack.alignment = .center
        stack.spacing = 6
        stack.setCustomSpacing(10, after: noteL)
        stack.translatesAutoresizingMaskIntoConstraints = false
        addSubview(stack)
        NSLayoutConstraint.activate([
            stack.centerXAnchor.constraint(equalTo: centerXAnchor),
            stack.centerYAnchor.constraint(equalTo: centerYAnchor),
            stack.topAnchor.constraint(greaterThanOrEqualTo: topAnchor, constant: 6),
            noteL.widthAnchor.constraint(lessThanOrEqualToConstant: 520),
            field.widthAnchor.constraint(equalToConstant: 240),
            row.heightAnchor.constraint(equalToConstant: 40),
        ])
        if password {
            note("Check that MyDock on \(macName) shows the same code (Customise), then type the MyDock password.", warn: false)
        } else {
            field.isHidden = true
            pairB.isHidden = true
            note("Pairing with the QR code…", warn: false)
            busy(true)
        }
    }

    required init?(coder: NSCoder) { fatalError() }

    func focus() { field.becomeFirstResponder() }

    func note(_ text: String, warn: Bool) {
        noteL.text = text
        noteL.textColor = warn ? Look.warn : Look.dim
    }

    func busy(_ on: Bool) {
        field.isEnabled = !on
        pairB.isEnabled = !on
        if on { spinner.startAnimating() } else { spinner.stopAnimating() }
    }

    /// Wrong password: clear the field and let the person try again.
    func again(_ text: String) {
        busy(false)
        field.text = ""
        note(text, warn: true)
        focus()
    }

    /// An answer that ends this pairing attempt (locked, Wi-Fi off, unreachable): only Close is left.
    func done(_ text: String) {
        busy(false)
        field.resignFirstResponder()
        field.isHidden = true
        pairB.isHidden = true
        closeB.configuration?.title = "Close"
        note(text, warn: true)
    }

    private func submit() {
        let pw = field.text ?? ""
        guard !pw.isEmpty, pairB.isEnabled, !pairB.isHidden else { return }
        busy(true)
        onPair?(pw)
    }

    func textFieldShouldReturn(_ tf: UITextField) -> Bool { submit(); return false }
}
