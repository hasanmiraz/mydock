# MyDock

Your Android phone (USB or Wi‑Fi) or iPhone (Wi‑Fi) as a panel for your Mac or Windows PC: **Shortcuts**, **Running apps**,
**Clipboard** and **Media**, plus up to 12 pages of your own. Everything is set up on the computer, in **Customise** (Mac: the
menu bar icon; Windows: the tray icon), including the accent colour. Opening Customise asks for Touch ID or the Mac's password
(Windows: Windows Hello or the Windows password).

| | State |
|---|---|
| Mac app | works |
| Android app | works with the Mac over USB and Wi‑Fi; pairing by QR code not tried on a real phone yet |
| iPhone app | works in the Simulator, not tried on a real iPhone yet |
| Windows app | builds, not tried on a real PC yet: see `windows/TESTING.md` |

## Cable

Android only: turn on USB debugging on the phone and plug it in. MyDock installs its phone app and opens it. The cable is
encrypted too, and only MyDock's own phone app gets in: the Mac hands it a key through USB debugging, so other apps on the
phone can neither open the panel nor pass for the Mac.

## Wi‑Fi

Customise → Wi‑Fi: set a password, turn on “Allow phones over Wi‑Fi”, Save. On the phone, tap “Connect over Wi‑Fi”,
check the Mac code matches, type the password. After that the phone uses the cable when it is plugged in and Wi‑Fi otherwise.

- Encrypted (TLS on port 8791, found with Bonjour `_mydock._tcp`). The Mac's certificate is made on the Mac and kept in
  `tls/`; each phone pins it, and learns it over the cable when it can.
- 3 wrong passwords lock pairing for 30 minutes (kept across restarts). Paired phones keep working.
- Each phone gets its own key; Customise lists them and Remove cuts one off at once. Customise itself is never served over Wi‑Fi.

## iPhone

The iPhone app works over Wi‑Fi only (no cable). Turn on Wi‑Fi in Customise as above, open MyDock on the iPhone, allow
“Local Network” when iOS asks, pick your Mac, check the code matches the one in Customise, and type the password.
After that it connects by itself whenever it is open and the Mac is on the same Wi‑Fi. It does nothing in the background.

**Or pair with the QR code, without typing the password:** on the Mac, Customise → Wi‑Fi → **Show QR code**. Then either
tap **Scan QR code** in MyDock on the iPhone (it asks for the camera the first time, and uses it only for this), or point
the iPhone's Camera app at the code and open the link: MyDock then shows the Mac's name and code and asks before it pairs.
Each QR code works once, for 2 minutes; if it has run out, show a new one.

```bash
tools/build-ios.sh          # build/ios/MyDock.app for the Simulator
tools/build-ios.sh run      # the same, then opens it in the newest iPhone Simulator
```

**On your own iPhone:** Apple only lets an app onto a phone if it is signed with your Apple ID.

1. Xcode → Settings → Accounts → **+** → Apple ID, and sign in.
2. Plug the iPhone in, trust the Mac, and turn on Developer Mode (iPhone Settings → Privacy & Security → Developer Mode).
3. Open `ios/MyDock.xcodeproj`, select the MyDock target → Signing & Capabilities → Team: your name. If Xcode says the
   bundle id is taken, change `com.mydock.ios` to something of your own.
4. Choose your iPhone at the top of the window and press Run. The first time, the iPhone asks you to trust the developer:
   Settings → General → VPN & Device Management.

Or from Terminal: `TEAM=<your team id> tools/build-ios.sh device` (the team id is shown in Xcode's Accounts window).

How long it keeps working depends on the account:

- **Free Apple ID:** the app stops opening after **7 days**. Run it from Xcode again to renew it (your pairing is kept).
- **Paid Apple Developer Program ($99 a year):** it lasts **a year**.

## The phone's screen

The phone can stay on all day without burning its screen in: the picture moves by one point every minute, it dims after 10
minutes without a touch, and after 30 minutes (or one minute after the computer locks) it gives way to a clock on
black that is somewhere else every minute: a simple one, or the Bat theme, where dark bats recolour it and push it around.
A touch, or unlocking the computer, brings the pages back. All of it is in
Customise → Phone.

## OBS

See what OBS Studio is recording on the phone, and control it: handy with one screen, where OBS sits behind what you are recording.

1. In OBS: Tools → WebSocket Server Settings → Enable WebSocket server (OBS 28 or newer). Note the port and password.
2. In Customise → OBS: the port (4455 unless you changed it) and the password.
3. Customise → Pages → New page → OBS. Or add the OBS tiles (picture, recording, scenes, audio) and OBS keys to a page of your own.

- The picture is made by OBS, up to 5 a second, and gets smaller and slower by itself whenever OBS drops or lags frames, so watching
  never costs the recording a frame. It is asked for only while the page is on the phone's screen.
- Keys: start or stop recording, pause, chapter marker, start or stop streaming, save the replay buffer, a scene, mute an input. A key
  shows a dot while what it does is on. Stopping a recording or a stream takes a one-second hold.
- MyDock connects to OBS on this computer only, and only while a page has an OBS tile or key. "Phones can control OBS" off: they
  only watch. The password is kept in `obs.json` in the data folder, never sent to the phone.

## Keyboard keys

A key can press keys on the computer: a shortcut (`mod+shift+p`), several one after another (`cmd+k cmd+s`), with waits
(`ctrl+a 200ms delete`). `mod` is Cmd on a Mac and Ctrl on a PC, so one key works on both. In Customise, pick "Presses keys" and
write them or press Record and type them. A key can also **hold**: its keys stay down while your finger is on it (push to talk).

- Each key can show its icon, its name, the keys it presses, or any mix; be rounded, square, round, a keycap or a hexagon; and be
  filled with its colour.
- **Free placement** (a page of your own → Free placement): put each tile exactly where you want it on a grid of up to 24 × 16,
  drag tiles to move them, pull a corner to resize. Pages → New page → Keyboard starts one with common shortcuts.
- Mac: needs Accessibility (as the media keys do). Windows: a window that runs as administrator does not get the keys.

## Apps with sound

The Media page has a tab for each app that plays, next to the computer's own controls, with what that app can do:

| | Mac | Windows |
|---|---|---|
| which apps make sound | macOS 14.2 and newer | yes |
| volume and mute per app | mute (macOS 14.2+; asks once to record other apps' audio, which it never does); volume for Music and Spotify | yes, every app |
| play, pause, next | Music, Spotify; browser tabs | every app that shares it with Windows, one entry per Chrome or Edge tab |
| browser tabs | Chrome, Brave, Edge, Vivaldi, Safari: play/pause, volume and mute per tab, once the browser allows JavaScript from Apple Events | as Windows lists them |

The list is only looked at while the Media page is on the phone's screen. Customise → Media → Apps with sound turns the tabs off.

## Windows

The same panel for a Windows PC (Windows 10 1809 or later, Windows 11; Arm or x64): Shortcuts, Running apps, Clipboard and
Media, set up from Customise. The phone apps are the same; a phone pairs with the PC as it does with a Mac.

- **Install:** run `MyDock.exe` (`build/windows/arm64` for Arm PCs, `build/windows/x64` for the rest). It is not signed, so
  SmartScreen warns the first time: More info → Run anyway. It copies itself to `%LOCALAPPDATA%\Programs\MyDock`, adds a
  Start menu entry and starts at sign-in (tray menu to turn that off). No administrator rights; remove it in
  Settings → Apps. On a new Windows 11 with Smart App Control on, unsigned apps are blocked until that is turned off.
- **Tray icon** (notification area): click for Customise; right-click for the menu.
- **Cable (Android):** works by itself: Google's USB tool (adb) is inside MyDock (Android Studio's is used when it is there).
  The phone needs a Windows USB driver: most phones get
  it from Windows Update; some (Xiaomi/Redmi among them) need the maker's or Google's USB driver. Turn on USB debugging on
  the phone and accept the PC's key.
- **Wi‑Fi:** as on the Mac. The first time Wi‑Fi is turned on, Windows Firewall asks whether MyDock may accept
  connections: allow it on private networks.
- Settings, paired phones, the certificate and the log are in `%LOCALAPPDATA%\MyDock`.
- Not on Windows yet: the PC's notifications on the phone. What has been tested is in `windows/STATUS.md`, and the
  steps to test it on a PC are in `windows/TESTING.md`.

## Build

```bash
tools/build-mac.sh     # build/MyDock.app (also builds the phone app when its files change)
tools/build-pkg.sh     # build/MyDock-<version>.pkg, carrying your current settings
tools/build-windows.sh # build/windows/{arm64,x64}/MyDock.exe (needs the .NET 9 SDK)
```

`tools/build-apk.sh` builds only the phone app (`build/MyDock.apk`), with the Android SDK's own tools (no Gradle).

The builds run on an Apple silicon Mac with Apple's command line tools (Xcode for the iPhone app), and the Android SDK with
Android Studio (for adb and its Java). The first build makes its own signing keys
in `signing/`. That folder is not in the repository: keep a copy of it, because updates need the same keys. How the phone and the
computer talk is in `PROTOCOL.md`.

## Parts

| Folder | What |
|---|---|
| `mac/Sources` | The Mac app (Swift): web server, encrypted USB link (adb), Running apps, Clipboard, notifications, Customise window |
| `windows` | The Windows app (C#, .NET 9): the same server, pairing and pages; Win32 tray, WebView2 Customise. `windows/dev` is a console build of the shared core for tests on the Mac |
| `web/phone` | The phone's page, shared by the Mac and Windows apps, which put it together into one document |
| `web/customise` | The Customise window, shared by the Mac and Windows apps |
| `web/defaults.json` | Settings a fresh install starts with (the installer replaces them with yours) |
| `android` | The phone app (Java): full screen, holds the page, waits for the Mac |
| `ios` | The iPhone app (Swift, Wi‑Fi only): full screen, holds the page, finds and pairs with the Mac |
| `signing` | Local signing keys for the Mac app and the phone app, made by the first build. Never commit them |

## Files on the Mac

`~/Library/Application Support/MyDock`: `config.json` (settings), `cable` (the cable's key), `wireless.json` (password hash, paired phones), `obs.json` (OBS connection), `tls/`, `mydock.log`, clipboard history, icons.

## Licences of included work

The icons are from Lucide (ISC) and the Android QR scanner uses ZXing (Apache 2.0): see `web/THIRD-PARTY.txt`.
