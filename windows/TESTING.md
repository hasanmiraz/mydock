# Testing MyDock on Windows

The Windows app builds without errors, and its server, pairing and settings were tested on a Mac. It has not run on real
Windows yet. The tray icon, windows, clipboard, media and USB parts only run there.

Work from top to bottom and write down what fails in [Results](#results). Stop if a step marked **STOP** fails: the rest
depends on it.

---

## 1. What you need

| | |
|---|---|
| **A PC** | Windows 11, or Windows 10 version 1809 or later. A virtual machine on the Mac also works: see [section 11](#11-using-a-virtual-machine-on-the-mac). |
| **The right file** | Most PCs: `build/windows/x64/MyDock.exe`. Arm PCs, and a VM on an Apple silicon Mac: `build/windows/arm64/MyDock.exe`. |
| **The Android phone** | With its USB cable. The phone app is inside `MyDock.exe`. |
| **Wi‑Fi** | The PC and the phone on the same network. A guest network often blocks devices from seeing each other. |

Not sure which file? On the PC: Settings → System → About → **System type** says "x64-based" or "ARM-based".

Copy the one `MyDock.exe` to the PC (USB stick, shared folder or cloud drive). Nothing else is needed.

**If MyDock also runs on a Mac, quit it there first** (menu bar icon → Quit) and unplug the phone from it. With both computers
running, the phone prefers the Mac, and you could end up pairing with the wrong one.

---

## 2. Install (STOP if this fails)

1. Double-click `MyDock.exe`.
2. Windows warns that the app is unknown, because it isn't signed. Click **More info → Run anyway**.
3. MyDock installs itself, then Windows asks for your face, finger, PIN or password, and the **Customise** window opens.
   It doesn't ask for administrator rights.

> If Windows blocks it with no "Run anyway" option, **Smart App Control** is on. It blocks all unsigned apps. It can be
> turned off in Windows Security → App & browser control, but that lowers the protection of the whole PC, and some Windows
> versions can't turn it back on without a reset. On a PC you care about, use a different PC or a VM instead.

- [ ] Windows asks who you are, in front of the other windows, and the Customise window opens after that
- [ ] It shows its settings, **not** just "Open this from MyDock on your computer."
- [ ] An orange MyDock icon is near the clock (it may be behind the **^** arrow)
- [ ] MyDock is in the Start menu
- [ ] Left-clicking the tray icon opens Customise; right-clicking opens a menu
- [ ] Opening MyDock again from the Start menu shows Customise, not a second tray icon

---

## 3. Customise

- [ ] The text says "PC", not "Mac"
- [ ] The phone preview on the left shows the pages
- [ ] **Look:** pick another colour, then **Save**. The window and the preview change colour
- [ ] Close and reopen Customise: it asks again, and the colour is still there
- [ ] Cancel the question: Customise stays closed
- [ ] On a PC without Windows Hello: a box asks for the Windows password; a wrong one is refused, the right one opens it
- [ ] **Pages → New page → At a glance → Add**, then Save. The new page appears in the preview
- [ ] **Shortcuts:** click a key, change its name and colour, Save
- [ ] When you choose an app for a key, the list shows your PC's apps with their icons
- [ ] The window resizes properly, and the text is sharp

There is no row for PC notifications. That is expected: it isn't built for Windows yet.

---

## 4. Phone over Wi‑Fi (STOP if this fails)

Try this before the cable, because it needs no drivers.

1. If MyDock isn't on the phone, put it there first: do section 5, or copy `build/MyDock.apk` from the Mac.
2. On the PC: Customise → **Wi‑Fi** → type a **new password** (6 or more characters) → **Set password**.
3. Turn on **Allow phones over Wi‑Fi** and press **Save**.
4. Windows Firewall asks about MyDock. Allow it on **private networks** only.
5. Still under Wi‑Fi, click **Show QR code**. It works once, for 2 minutes.
6. Open MyDock on the phone. If it says "Waiting for" the Mac's name, tap **Forget** first (you pair with the Mac again
   afterwards). Then tap **Scan QR code** and point it at the PC's screen.

- [ ] The firewall question appeared
- [ ] Status in Customise shows Wi‑Fi is on
- [ ] The QR code appears and the phone pairs
- [ ] The phone shows the PC's pages
- [ ] The phone is listed under **Paired phones**
- [ ] Close and reopen the phone app: it connects by itself

**Then pair with the password:** in Customise, remove the phone under Paired phones. On the phone, tap the **Password**
button, check that the code it shows matches the one in Customise, and type the password.

- [ ] The button names the PC (if it says "Use the password", the phone didn't find the PC by itself: note that)
- [ ] The codes match
- [ ] The password pairs the phone

> **3 wrong passwords lock pairing for 30 minutes**, even after a restart. Test that last, if at all.

The phone's own messages still say "the Mac" in some places. That is a known leftover.

**If the phone can't find the PC:** check that Settings → Network & internet → your Wi‑Fi → Network profile is **Private**,
and that no VPN is on. Then look in Settings → "Allow an app through Windows Firewall" and check that MyDock is ticked for
Private.

---

## 5. Phone over the cable (Android)

1. Right-click the tray icon. If there is an entry **Get the USB tool (Google's adb)…**, click it. It asks you to agree to
   Google's terms and downloads about 7 MB.
2. On the phone, turn on **USB debugging**. On Xiaomi and Redmi phones also turn on **Install via USB** (both are in Developer options).
3. Plug the phone in and accept **Allow USB debugging** on the phone.
4. Right-click the tray icon. Its first line says what the cable is doing.

- [ ] The USB tool downloads
- [ ] The first line of the menu shows the phone as connected
- [ ] The phone app installs or opens by itself
- [ ] The log (tray menu) has no line saying the phone app did not take the cable's key
- [ ] The phone shows the PC's pages with Wi‑Fi turned off on the phone
- [ ] Turn the phone's Wi‑Fi back on and unplug the cable: it carries on over Wi‑Fi
- [ ] Plug it back in: it goes back to the cable

**If the PC doesn't see the phone:** it needs a USB driver. Look in Windows Update → Advanced options → Optional updates
first. Xiaomi/Redmi phones often need Xiaomi's or Google's own USB driver.

---

## 6. Running apps

Open a few apps first: a browser with two windows, File Explorer, Notepad, and one app from the Microsoft Store (such as
Calculator).

- [ ] Every open app is there once, with the right icon
- [ ] The app in front has the coloured mark on its left edge
- [ ] Tapping an app brings it to the front
- [ ] The number on an app opens its list of windows, and tapping one brings that window forward
- [ ] Opening or closing an app on the PC shows on the phone within a second or two
- [ ] Press and hold an app: five buttons appear (pin, bring forward, hide, full size, close)
- [ ] Each of the five buttons works. Close asks first: the tick closes the app, the yellow lightning bolt **force-quits it
      and loses unsaved work**. Try it on an empty Notepad
- [ ] CPU, memory and network move and look right next to Task Manager
- [ ] Weather shows (it needs a location, so it may stay empty without the cable)

GPU stays empty on Windows. That is expected.

---

## 7. Shortcuts

| Key | Should | Works? |
|---|---|---|
| Explorer | open your home folder | |
| Settings | open Windows Settings | |
| Terminal | open Windows Terminal | |
| Browser | open Chrome's profile picker (needs Chrome) | |
| Browser, held | list your Chrome profiles on the phone | |
| VS Code | start a Claude Code session in VS Code | |
| VS Code, held | list your recent folders on the phone | |
| Play / pause | play or pause what is playing on the PC | |
| Next | skip to the next song | |
| An app you don't have | do nothing, without crashing | |

- [ ] Keys show the app's own icon, if the app is installed
- [ ] Keys for open apps have the coloured mark on the left edge
- [ ] A new key with the **Command** `start notepad` opens Notepad, without a black window flashing up

---

## 8. Clipboard

- [ ] Copied text shows up on the phone
- [ ] A copied picture shows up as a picture
- [ ] Files copied in Explorer show up with their names
- [ ] A screenshot with **Win+PrtScn** shows up
- [ ] Open Notepad, then tap a text on the phone: it is pasted into Notepad
- [ ] Press and hold a card: **Copy** and **Delete** work
- [ ] Press and hold a picture: **Paste** and the show-in-folder button work too
- [ ] **Clear** empties the list
- [ ] A password copied from a password manager does **not** show up (use a made-up one)

---

## 9. Media, custom page and lock

**Media** (play something in a browser or Spotify)
- [ ] The title and artist show
- [ ] Play/pause, next and previous work
- [ ] The volume slider moves the PC's volume, and mute works
- [ ] Changing the volume on the PC moves the slider on the phone
- [ ] Switching to headphones: the phone shows the new output

**Custom page** (the "At a glance" page from section 3)
- [ ] Clock, weather, usage, now playing and last copies all fill in
- [ ] The play button on it works

**Lock** (Win+L)
- [ ] The phone covers its page while the PC is locked
- [ ] After unlocking, it comes back by itself

---

## 10. Restart and remove

- [ ] Restart the PC: MyDock starts by itself and the phone reconnects
- [ ] The tray menu's **Start MyDock when I sign in** turns that off and on
- [ ] Run the same `MyDock.exe` again while MyDock is running: it updates itself and your settings stay

Do this one last:
- [ ] Settings → Apps → Installed apps → MyDock → Uninstall: the tray icon and Start menu entry go away

Uninstalling keeps your settings and paired phones in `%LOCALAPPDATA%\MyDock`. Delete that folder to start clean.

When you're done, open MyDock on the Mac again. If you tapped Forget in section 4, pair the phone with the Mac again.

---

## 11. Using a virtual machine on the Mac

In UTM, create a Windows 11 on Arm machine and use the **arm64** file. Two settings matter:

- **Network:** set it to **Bridged**. With the default (Shared), the phone can't reach the VM, so Wi‑Fi pairing fails.
- **Cable:** quit MyDock on the Mac, then run the command below so the Mac lets go of the phone. Plug the phone in and
  connect it to the VM with the USB button in UTM's window.

```bash
~/Library/Android/sdk/platform-tools/adb kill-server
```

Media, speed and USB can behave differently in a VM. If one of those fails there, try it on a real PC before counting it
as a bug.

---

## Results

| | |
|---|---|
| Date | |
| Windows version (Settings → System → About) | |
| Real PC or VM | |
| File used (x64 / arm64) | |
| Phone | |

| Section | Step | What happened | Time |
|---|---|---|---|
| | | | |
| | | | |
| | | | |

**Note the time:** it helps to find the moment in the log.

### What to keep for a bug report

1. The results table above.
2. The log: tray icon → **Show log**. If MyDock doesn't start, open the file directly:
   `%LOCALAPPDATA%\MyDock\mydock.log` (paste that into File Explorer's address bar).
3. A screenshot of anything that looks wrong.

The log has app names, file paths, your phone's name and local network addresses. Don't post it
publicly. Never share `wireless.json` or the `tls` folder: they hold the pairing secrets.
