import AppKit
import AudioToolbox
import CoreAudio

// ---------- Media: play/pause, next, previous, volume and mute for whatever plays on the Mac ----------
// Nothing polls. Volume and mute come from CoreAudio listeners on the current output device; the title comes from
// the notes Music and Spotify post when a track or its state changes (other players, a browser for one, do not
// say what they play, so the phone shows only the controls for them). Playback is driven with the media keys, so
// it goes to whatever app macOS considers "now playing". One small "media" item goes to the phone, only on change.
//
// act codes: 1 play/pause, 2 next, 3 previous, 4 volume up, 5 volume down, 6 mute on/off, 1000…1100 volume 0…100 %
final class Media {
    let hub: Hub
    private var dev = AudioObjectID(kAudioObjectUnknown)
    private var devBlock: AudioObjectPropertyListenerBlock?
    private var track: [String: Any]? = nil   // title, artist, album, app, playing
    private var queued = false

    private static let players = ["com.apple.Music.playerInfo": "com.apple.Music", "com.spotify.client.PlaybackStateChanged": "com.spotify.client"]

    init(hub: Hub) { self.hub = hub }

    func start() {
        // the output device changes (headphones in, a speaker chosen): follow it
        var a = addr(kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal)
        AudioObjectAddPropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &a, .main) { [weak self] _, _ in self?.follow() }
        follow()

        let dn = DistributedNotificationCenter.default()
        for name in Media.players.keys {
            dn.addObserver(self, selector: #selector(playerNote(_:)), name: .init(name), object: nil, suspensionBehavior: .deliverImmediately)
        }
        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(appQuit(_:)), name: NSWorkspace.didTerminateApplicationNotification, object: nil)
    }

    // ---------- from the phone ----------
    func act(_ n: Int) {
        switch n {
        case 1: key(16)                          // NX_KEYTYPE_PLAY
        case 2: key(17)                          // NX_KEYTYPE_NEXT
        case 3: key(18)                          // NX_KEYTYPE_PREVIOUS
        case 4: step(+1)
        case 5: step(-1)
        case 6: if let m = muted() { setMuted(!m) }
        case 1000...1100: setVolume(Float(n - 1000) / 100)
        default: return
        }
    }

    /// The same events the keyboard's media keys send; macOS hands them to the app that is playing.
    private func key(_ code: Int32) {
        guard CGPreflightPostEventAccess() else {
            log("media: cannot send media keys until MyDock is allowed in Privacy & Security > Accessibility")
            _ = CGRequestPostEventAccess()
            return
        }
        for down in [true, false] {
            let flags: UInt = down ? 0xa00 : 0xb00
            let data1 = Int((code << 16) | ((down ? 0xa : 0xb) << 8))
            NSEvent.otherEvent(with: .systemDefined, location: .zero, modifierFlags: NSEvent.ModifierFlags(rawValue: flags), timestamp: 0,
                               windowNumber: 0, context: nil, subtype: 8, data1: data1, data2: -1)?.cgEvent?.post(tap: .cghidEventTap)
        }
    }

    // ---------- volume (CoreAudio, on the current output device) ----------
    private func addr(_ sel: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: sel, mScope: scope, mElement: kAudioObjectPropertyElementMain)
    }
    private var volAddr: AudioObjectPropertyAddress { addr(kAudioHardwareServiceDeviceProperty_VirtualMainVolume, kAudioDevicePropertyScopeOutput) }
    private var muteAddr: AudioObjectPropertyAddress { addr(kAudioDevicePropertyMute, kAudioDevicePropertyScopeOutput) }

    private func follow() {
        var id = AudioObjectID(kAudioObjectUnknown), size = UInt32(MemoryLayout<AudioObjectID>.size)
        var a = addr(kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal)
        AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &a, 0, nil, &size, &id)
        guard id != dev else { publish(); return }
        if dev != kAudioObjectUnknown, let b = devBlock {
            var v = volAddr, m = muteAddr
            AudioObjectRemovePropertyListenerBlock(dev, &v, .main, b)
            AudioObjectRemovePropertyListenerBlock(dev, &m, .main, b)
        }
        dev = id
        let b: AudioObjectPropertyListenerBlock = { [weak self] _, _ in self?.publish() }
        devBlock = b
        if dev != kAudioObjectUnknown {
            var v = volAddr, m = muteAddr
            if AudioObjectHasProperty(dev, &v) { AudioObjectAddPropertyListenerBlock(dev, &v, .main, b) }
            if AudioObjectHasProperty(dev, &m) { AudioObjectAddPropertyListenerBlock(dev, &m, .main, b) }
        }
        publish()
    }

    private func volume() -> Float? {
        var a = volAddr
        guard dev != kAudioObjectUnknown, AudioObjectHasProperty(dev, &a) else { return nil }
        var v = Float32(0), size = UInt32(MemoryLayout<Float32>.size)
        return AudioObjectGetPropertyData(dev, &a, 0, nil, &size, &v) == noErr ? v : nil
    }
    private func canSet(_ a: AudioObjectPropertyAddress) -> Bool {
        var a = a, ok: DarwinBoolean = false
        return dev != kAudioObjectUnknown && AudioObjectHasProperty(dev, &a) && AudioObjectIsPropertySettable(dev, &a, &ok) == noErr && ok.boolValue
    }
    private func setVolume(_ v: Float) {
        guard canSet(volAddr) else { return }
        var a = volAddr, x = Float32(max(0, min(1, v)))
        AudioObjectSetPropertyData(dev, &a, 0, nil, UInt32(MemoryLayout<Float32>.size), &x)
        if x > 0, muted() == true { setMuted(false) } // turning it up means wanting to hear it, as the keyboard does
    }
    /// macOS's own volume keys move in sixteenths
    private func step(_ d: Int) {
        guard let v = volume() else { return }
        setVolume((Float((v * 16).rounded()) + Float(d)) / 16)
    }
    private func muted() -> Bool? {
        var a = muteAddr
        guard dev != kAudioObjectUnknown, AudioObjectHasProperty(dev, &a) else { return nil }
        var m = UInt32(0), size = UInt32(MemoryLayout<UInt32>.size)
        return AudioObjectGetPropertyData(dev, &a, 0, nil, &size, &m) == noErr ? m != 0 : nil
    }
    private func setMuted(_ on: Bool) {
        guard canSet(muteAddr) else { return }
        var a = muteAddr, m = UInt32(on ? 1 : 0)
        AudioObjectSetPropertyData(dev, &a, 0, nil, UInt32(MemoryLayout<UInt32>.size), &m)
    }
    private func deviceName() -> String {
        var a = addr(kAudioObjectPropertyName, kAudioObjectPropertyScopeGlobal)
        var name: Unmanaged<CFString>?, size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard dev != kAudioObjectUnknown, AudioObjectGetPropertyData(dev, &a, 0, nil, &size, &name) == noErr, let n = name else { return "" }
        return n.takeRetainedValue() as String
    }

    // ---------- what is playing (Music and Spotify say so themselves) ----------
    @objc private func playerNote(_ n: Notification) {
        guard let app = Media.players[n.name.rawValue] else { return }
        let u = n.userInfo ?? [:]
        let state = u["Player State"] as? String ?? ""
        if state == "Stopped" || (u["Name"] == nil && state != "Paused") {
            if track?["app"] as? String == app { track = nil }
        } else {
            let s = { (k: String) in ((u[k] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines) }
            var t: [String: Any] = ["title": s("Name"), "artist": s("Artist"), "album": s("Album"), "app": app, "playing": state == "Playing"]
            // a paused note can come without the track; keep the one we had for that app
            if s("Name").isEmpty, let old = track, old["app"] as? String == app { t = old; t["playing"] = false }
            track = t
        }
        publish()
    }
    @objc private func appQuit(_ n: Notification) {
        guard let b = (n.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication)?.bundleIdentifier,
              track?["app"] as? String == b else { return }
        track = nil
        publish()
    }

    /// several changes at once (a device switch moves volume and mute) make one message
    private func publish() {
        guard !queued else { return }
        queued = true
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.05) { [weak self] in
            guard let self = self else { return }
            self.queued = false
            var o: [String: Any] = ["out": self.deviceName(), "canVol": self.canSet(self.volAddr), "canMute": self.canSet(self.muteAddr)]
            o["vol"] = self.volume().map { Int(($0 * 100).rounded()) } ?? NSNull()
            o["muted"] = self.muted() ?? false
            o["track"] = self.track ?? NSNull()
            self.hub.set("media", o)
        }
    }
}
