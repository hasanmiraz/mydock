# MyDock for Windows: status

Built on the Mac with `tools/build-windows.sh` (no errors), as one self-contained exe per architecture:

| | size | |
|---|---|---|
| `build/windows/arm64/MyDock.exe` | 12.8 MB | Windows 11 on Arm (and the UTM VM on Apple silicon) |
| `build/windows/x64/MyDock.exe` | 12.3 MB | every other Windows 10 (1809+) / 11 PC |

Nothing else to install: .NET is inside (trimmed, compressed), and WebView2 comes with Windows 11. A framework-dependent
build would be ~0.7 MB but needs the .NET 9 Desktop Runtime, which a clean Windows 11 does not have; Native AOT is not
possible with WebView2's COM wrapper. Idle cost: no polling. Windows wakes MyDock for window, clipboard, media, volume and
lock events; Running apps and its stats run only while that page is on the phone's screen (as on the Mac).

## Tested

On the Mac, with the same core code (`windows/dev`, a console build; scratch data folder, ports 18790 to 18792, no network
announcement, made-up test password), both normally and **trimmed like the Windows exe**:

- The window's and the cable's keys: each opens only its own port, nothing but `/api/hello` without one (401/404), plain HTTP
  on the cable port refused; the cable's key stays the same over a restart, the window's is new; the key was handed to a real
  phone with this code.
- `/api/hello` (`os: windows`), Host check (421), phone page assembly
  (no placeholders left, "PC" in it, UI hash equal to an independent FNV-1a computation), `/api/live` snapshot.
- Settings rules (`Config.Clean`, with custom pages, page options and the accent colour): 3,072 settings files (72
  hand-written awkward ones, 3,000 random) through the Mac's own rules and these gave the same settings in all but 5.
  Those five need text the Customise window does not send: labels past its length limit in Hindi or Bengali (Swift counts a joined consonant group as
  one character, .NET as several), a text starting with an invisible byte-order mark, and a colour with a line break after it.
- Custom pages: saved, sent to the open page, key tiles run by id, other tiles' ids refused; the page drawn in a browser, a
  "go to page" key and a "mute" key tapped.
- Customise bridge ops through a test route: `host`, `status`, `getConfig`, `saveConfig`, `defaults`, `setPassword`,
  `wireless`, `qr` (PNG data URL), `qrDone`.
- Accent: saved and read back; a bad or missing one becomes `#ff8a3d`; a widget tile without a colour (or with a bad one) is
  stored without one and follows the accent on the page.
- Customise in a browser with a stand-in for the window's bridge: PC wording, the
  Accessibility and notifications rows gone, an accent picked and saved.
- Licences written to `THIRD-PARTY.txt` in the data folder; the new icon and the current web files are inside both exes.
- Wi‑Fi pairing: wrong password counts down (403, 2 left, 1 left), third wrong locks for 30 min (429), right password while
  locked is refused (429), non-JSON 400, pairing off 409; QR ticket pairs while locked, a used ticket is 410, an unknown
  ticket counts as a wrong try. TLS certificate fingerprint equals `fp`; over Wi‑Fi: 401 without a device key, page with
  the key, Secure cookie, `/customise` 404, event stream works.

## Not tested yet (needs a real PC or a VM)

The steps are in `TESTING.md`.

Everything in `windows/src/Win`, which only runs on Windows:

- **Install:** first run copies itself to `%LOCALAPPDATA%\Programs\MyDock`, Start menu shortcut, Settings > Apps entry,
  start at sign-in, update over a running copy, `--uninstall`.
- **Tray:** icon (and after Explorer restarts), left click opens Customise, menu items, single instance (opening again
  shows Customise).
- **Customise window:** Windows Hello or the password box before it opens (and in front), WebView2 loads with the window's key, `window.mydockHost` bridge, links open in the browser, DPI and minimum size, title
  bar in the window's own warm black (Windows 11; dark grey on 10), app list from the Start menu with icons, "Choose…" file picker, live Wi‑Fi updates, QR code.
- **Running apps:** window list and grouping (Store apps inside ApplicationFrameHost, Electron apps with their own ids),
  icons, virtual desktops (`here`), focus / minimise / maximise / close / end, pins, stats (CPU, memory, page file,
  network), the open-apps dots on Shortcuts keys.
- **Clipboard:** text with HTML/RTF, pictures (PNG and DIB), files and folders, private copies skipped (password
  managers), paste (Ctrl+V into the front app) and copy back, delete, clear, show in Explorer, new screenshots from
  `Pictures\Screenshots`, items dropping out when files go to the Recycle Bin.
- **Media:** title/artist from Windows' media sessions, play/pause/next/previous, volume and mute on the default output,
  following a device change.
- **Lock:** the phone's cover while the PC is locked; keys, paste and app actions refused while locked.
- **Custom pages:** what their tiles show from Windows (stats, weather, media, volume, clipboard, open apps), key tiles of every
  kind, and stats / weather kept running by a tile when they are off on the Running apps page.
- **Shortcuts keys:** apps by id and by name, `open` (paths, `ms-settings:`, URLs, `taskmgr.exe`), `command`
  (`cmd /c`, no window), Chrome profile picker and profiles, VS Code (Claude Code link, recent folders), key icons.
- **Cable:** finding adb (Android Studio's, else the one inside the exe, unpacked at the start), `adb reverse`, installing the phone app
  when its version changes, handing it the cable's key from Windows, the phone's location for weather. Phones need a USB driver on Windows (see README).
- **Wi‑Fi:** listening on 8791 (Windows Firewall asks once: the user's to accept), the DNS-SD announcement through
  Windows' own mDNS (`DnsServiceRegister`), phones finding and pairing with the PC.

## Not done (on purpose or for later)

- **Notifications** from the PC on the phone: not on Windows yet (reading them needs package identity / a user prompt);
  the `notifications` feature is left out, so Customise hides that row.
- **GPU** usage in stats: `null` (the phone hides it).
- **Code signing:** none. SmartScreen warns once ("More info → Run anyway"). On a fresh Windows 11 with **Smart App
  Control** on, unsigned apps are blocked outright; it has to be turned off (Windows Security → App & browser control)
  or the exe signed.
- **Open points** shared with the other apps: PROTOCOL.md §15.
