// MyDock: keys pressed on the Mac for a "keys" key: "mod+shift+p", "cmd+k cmd+s", "ctrl+a 200ms delete".
//
// KeyBinding reads the text (the same rules as windows/src/Core/KeyBinding.cs and Customise's check; PROTOCOL.md §8).
// KeyPresser posts the keys as a keyboard would (Accessibility lets it): the modifiers go down in order, the key goes down and
// up, the modifiers come up in reverse. A letter, digit or sign is found by what it types on the keyboard layout in use, so
// "mod+z" is the Z key on a German keyboard too; the rest by their own key codes. A key that holds (one chord) goes down
// when the phone's key is pressed and up when it is let go, or after 30 s, or when the last phone page goes away.

import AppKit
import Carbon.HIToolbox

enum KeyBinding {
    static let modifiers = ["mod", "ctrl", "alt", "shift", "cmd"]
    private static let named: Set<String> = ["enter", "tab", "space", "esc", "backspace", "delete", "home", "end", "pageup", "pagedown", "up", "down", "left", "right", "insert"]
    private static let alias: [String: String] = [
        "control": "ctrl", "option": "alt", "opt": "alt", "command": "cmd", "meta": "cmd", "win": "cmd", "super": "cmd",
        "return": "enter", "escape": "esc", "del": "delete", "pgup": "pageup", "pgdn": "pagedown", "ins": "insert",
        "arrowup": "up", "arrowdown": "down", "arrowleft": "left", "arrowright": "right",
        "minus": "-", "equal": "=", "equals": "=", "comma": ",", "period": ".", "dot": ".", "slash": "/", "backslash": "\\",
        "semicolon": ";", "quote": "'", "apostrophe": "'", "bracketleft": "[", "bracketright": "]", "backquote": "`", "grave": "`", "backtick": "`",
    ]
    private static let punct = "-=[]\\;',./`"

    static func isKey(_ k: String) -> Bool {
        if named.contains(k) { return true }
        let u = Array(k.unicodeScalars)
        if u.count == 1, let c = u.first { return (c >= "a" && c <= "z") || (c >= "0" && c <= "9") || punct.unicodeScalars.contains(c) }
        if (u.count == 2 || u.count == 3), k.hasPrefix("f"), let n = Int(k.dropFirst()), n >= 1, n <= 20, !k.hasPrefix("f0") { return true }
        return false
    }

    /// one step: a wait (ms > 0) or a chord (its modifiers, in the usual order, and its key or nil)
    struct Step { let ms: Int; let mods: [String]; let key: String? }

    static func parse(_ text: String?) -> [Step]? {
        guard let text = text else { return nil }
        let parts = text.lowercased().split(whereSeparator: { $0 == " " || $0 == "\t" || $0 == "\n" || $0 == "\r" }).map(String.init)
        guard !parts.isEmpty, parts.count <= 16 else { return nil }
        var steps: [Step] = []
        for p in parts {
            if p.count >= 3, p.count <= 6, p.hasSuffix("ms"), p.dropLast(2).allSatisfy({ $0.isASCII && $0.isNumber }) {
                guard let ms = Int(p.dropLast(2)), ms >= 1, ms <= 5000 else { return nil }
                steps.append(Step(ms: ms, mods: [], key: nil))
                continue
            }
            var mods = Set<String>(), key: String? = nil
            for raw in p.split(separator: "+", omittingEmptySubsequences: false).map(String.init) {
                guard !raw.isEmpty else { return nil }
                let t = alias[raw] ?? raw
                if modifiers.contains(t) { guard mods.insert(t).inserted else { return nil } }
                else if isKey(t) && key == nil { key = t }
                else { return nil }
            }
            steps.append(Step(ms: 0, mods: modifiers.filter { mods.contains($0) }, key: key))
        }
        return steps.contains { $0.ms == 0 } ? steps : nil
    }

    static func normalise(_ text: String?) -> String? {
        parse(text).map { $0.map { s in s.ms > 0 ? "\(s.ms)ms" : (s.mods + (s.key.map { [$0] } ?? [])).joined(separator: "+") }.joined(separator: " ") }
    }
}

final class KeyPresser {
    private let q = DispatchQueue(label: "mydock.keys")
    private var held: [String: (steps: [Chord], binding: String, timer: DispatchWorkItem)] = [:] // main queue
    private var queued = 0 // presses waiting or running (main queue)
    /// a step with its key code found (on the main queue: the keyboard layout is read there)
    private struct Chord { let ms: Int; let mods: [String]; let code: CGKeyCode? }
    private func resolve(_ steps: [KeyBinding.Step]) -> [Chord] {
        steps.map { Chord(ms: $0.ms, mods: $0.mods.map { $0 == "mod" ? "cmd" : $0 }, code: $0.key.flatMap { code($0) }) }
    }

    /// the keys of a binding, one step after another (off the main queue: waits and small gaps between events)
    func press(_ binding: String) {
        guard let steps = KeyBinding.parse(binding), allowed() else { return }
        guard queued < 4 else { log("keys: a press dropped, \(queued) still to finish"); return } // taps faster than their keys
        let cs = resolve(steps)
        queued += 1
        q.async {
            for s in cs {
                if macLocked() { log("keys: the rest let go, the Mac locked"); break } // no keys into the lock screen
                if s.ms > 0 { usleep(useconds_t(s.ms * 1000)) } else { self.chord(s, down: true); self.chord(s, down: false) }
            }
            DispatchQueue.main.async { self.queued -= 1 }
        }
    }

    /// a key that holds: down while the phone's key is pressed
    func hold(_ id: String, _ binding: String, down: Bool) {
        if !down { release(id); return }
        guard let steps = KeyBinding.parse(binding), steps.count == 1, let s = resolve(steps).first, allowed() else { return }
        let t = DispatchWorkItem { [weak self] in log("keys \(id): let go after 30 s"); self?.release(id) }
        if let h = held[id], h.binding == binding { // still held: the phone says so every 10 s; only the 30 s start again
            h.timer.cancel()
            held[id] = (h.steps, binding, t)
            DispatchQueue.main.asyncAfter(deadline: .now() + 30, execute: t)
            return
        }
        release(id) // a down without its up (a lost touch): let go first
        held[id] = ([s], binding, t)
        DispatchQueue.main.asyncAfter(deadline: .now() + 30, execute: t)
        q.async { self.chord(s, down: true) }
    }
    func release(_ id: String) {
        guard let h = held.removeValue(forKey: id) else { return }
        h.timer.cancel()
        q.async { for s in h.steps { self.chord(s, down: false) } }
    }
    func releaseAll() { for id in Array(held.keys) { release(id) } }

    private func allowed() -> Bool {
        if CGPreflightPostEventAccess() { return true }
        log("keys: cannot press keys until MyDock is allowed in Privacy & Security > Accessibility")
        _ = CGRequestPostEventAccess()
        return false
    }

    // ---------- key codes (main queue) and events (on q) ----------
    private static let modCode: [String: CGKeyCode] = ["mod": CGKeyCode(kVK_Command), "cmd": CGKeyCode(kVK_Command), "ctrl": CGKeyCode(kVK_Control),
                                                       "alt": CGKeyCode(kVK_Option), "shift": CGKeyCode(kVK_Shift)]
    private static let modFlag: [String: CGEventFlags] = ["mod": .maskCommand, "cmd": .maskCommand, "ctrl": .maskControl, "alt": .maskAlternate, "shift": .maskShift]
    private static let namedCode: [String: Int] = [
        "enter": kVK_Return, "tab": kVK_Tab, "space": kVK_Space, "esc": kVK_Escape, "backspace": kVK_Delete, "delete": kVK_ForwardDelete,
        "home": kVK_Home, "end": kVK_End, "pageup": kVK_PageUp, "pagedown": kVK_PageDown, "up": kVK_UpArrow, "down": kVK_DownArrow,
        "left": kVK_LeftArrow, "right": kVK_RightArrow, "insert": kVK_Help,
        "f1": kVK_F1, "f2": kVK_F2, "f3": kVK_F3, "f4": kVK_F4, "f5": kVK_F5, "f6": kVK_F6, "f7": kVK_F7, "f8": kVK_F8, "f9": kVK_F9, "f10": kVK_F10,
        "f11": kVK_F11, "f12": kVK_F12, "f13": kVK_F13, "f14": kVK_F14, "f15": kVK_F15, "f16": kVK_F16, "f17": kVK_F17, "f18": kVK_F18, "f19": kVK_F19, "f20": kVK_F20,
    ]
    // where the signs are on a US keyboard: used when the layout in use has no key that types one
    private static let ansi: [String: Int] = [
        "a": kVK_ANSI_A, "b": kVK_ANSI_B, "c": kVK_ANSI_C, "d": kVK_ANSI_D, "e": kVK_ANSI_E, "f": kVK_ANSI_F, "g": kVK_ANSI_G, "h": kVK_ANSI_H, "i": kVK_ANSI_I,
        "j": kVK_ANSI_J, "k": kVK_ANSI_K, "l": kVK_ANSI_L, "m": kVK_ANSI_M, "n": kVK_ANSI_N, "o": kVK_ANSI_O, "p": kVK_ANSI_P, "q": kVK_ANSI_Q, "r": kVK_ANSI_R,
        "s": kVK_ANSI_S, "t": kVK_ANSI_T, "u": kVK_ANSI_U, "v": kVK_ANSI_V, "w": kVK_ANSI_W, "x": kVK_ANSI_X, "y": kVK_ANSI_Y, "z": kVK_ANSI_Z,
        "0": kVK_ANSI_0, "1": kVK_ANSI_1, "2": kVK_ANSI_2, "3": kVK_ANSI_3, "4": kVK_ANSI_4, "5": kVK_ANSI_5, "6": kVK_ANSI_6, "7": kVK_ANSI_7, "8": kVK_ANSI_8, "9": kVK_ANSI_9,
        "-": kVK_ANSI_Minus, "=": kVK_ANSI_Equal, "[": kVK_ANSI_LeftBracket, "]": kVK_ANSI_RightBracket, "\\": kVK_ANSI_Backslash, ";": kVK_ANSI_Semicolon,
        "'": kVK_ANSI_Quote, ",": kVK_ANSI_Comma, ".": kVK_ANSI_Period, "/": kVK_ANSI_Slash, "`": kVK_ANSI_Grave,
    ]

    private var layoutMap: [String: CGKeyCode] = [:], layoutId = ""
    /// what each key types on the keyboard layout in use, without modifiers (made again when the layout changes)
    private func typed(_ s: String) -> CGKeyCode? {
        guard let src = TISCopyCurrentKeyboardLayoutInputSource()?.takeRetainedValue() else { return nil }
        let id = TISGetInputSourceProperty(src, kTISPropertyInputSourceID).map { Unmanaged<CFString>.fromOpaque($0).takeUnretainedValue() as String } ?? ""
        if id != layoutId {
            layoutId = id
            layoutMap = [:]
            if let ptr = TISGetInputSourceProperty(src, kTISPropertyUnicodeKeyLayoutData) {
                let data = Unmanaged<CFData>.fromOpaque(ptr).takeUnretainedValue() as Data
                data.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in
                    guard let layout = raw.bindMemory(to: UCKeyboardLayout.self).baseAddress else { return }
                    for code in 0..<128 { // the main keys come before the keypad's, so a digit is the main row's
                        var dead: UInt32 = 0, len = 0
                        var chars = [UniChar](repeating: 0, count: 4)
                        let st = UCKeyTranslate(layout, UInt16(code), UInt16(kUCKeyActionDisplay), 0, UInt32(LMGetKbdType()),
                                                OptionBits(kUCKeyTranslateNoDeadKeysMask), &dead, 4, &len, &chars)
                        guard st == noErr, len == 1 else { continue }
                        let c = String(utf16CodeUnits: chars, count: len).lowercased()
                        if layoutMap[c] == nil { layoutMap[c] = CGKeyCode(code) }
                    }
                }
            }
        }
        return layoutMap[s]
    }
    private func code(_ key: String) -> CGKeyCode? {
        if let n = KeyPresser.namedCode[key] { return CGKeyCode(n) }
        return typed(key) ?? KeyPresser.ansi[key].map { CGKeyCode($0) }
    }

    private let source = CGEventSource(stateID: .hidSystemState)
    private func post(_ c: CGKeyCode, _ down: Bool, _ flags: CGEventFlags) {
        guard let e = CGEvent(keyboardEventSource: source, virtualKey: c, keyDown: down) else { return }
        e.flags = flags
        e.post(tap: .cghidEventTap)
        usleep(3000) // some apps miss events that come all at once
    }
    private func chord(_ s: Chord, down: Bool) {
        let mods = s.mods
        let all = mods.reduce(CGEventFlags()) { $0.union(KeyPresser.modFlag[$1] ?? []) }
        let k = s.code
        if down {
            var f = CGEventFlags()
            for m in mods { f.formUnion(KeyPresser.modFlag[m] ?? []); post(KeyPresser.modCode[m]!, true, f) }
            if let k = k { post(k, true, all) }
        } else {
            if let k = k { post(k, false, all) }
            var f = all
            for m in mods.reversed() { f.subtract(KeyPresser.modFlag[m] ?? []); post(KeyPresser.modCode[m]!, false, f) }
        }
    }
}
