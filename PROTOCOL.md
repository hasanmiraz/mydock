# MyDock protocol

What a computer app (Mac: `mac/Sources`, Windows: `windows/src`) must do so the shared pages (`web/phone`, `web/customise`)
and the phone apps (`android/`, `ios/`) work with it. The Mac app is the reference: when this file and the Swift
disagree, the Swift wins and this file gets fixed.

Contents: [Ports](#1-ports-and-transports) · [HTTP](#2-http-server) · [Auth](#3-auth) · [Routes](#4-routes) ·
[Events](#5-the-event-stream-apievents) · [Push keys](#6-push-keys) · [Actions](#7-actions-apiact) ·
[Config](#8-config) · [Wi‑Fi pairing](#9-wifi-pairing) · [Cable](#10-cable-adb) · [Customise bridge](#11-customise-bridge) ·
[Phone page](#12-how-the-phone-page-is-put-together) · [Files](#13-files-on-the-computer) · [Host differences](#14-host-differences) ·
[Open points](#15-open-points)

---

## 1. Ports and transports

| Port | Bound to | What | Who uses it |
|---|---|---|---|
| 8790 | `127.0.0.1` only | plain HTTP/1.1 | the Customise window |
| 8792 | `127.0.0.1` only | HTTP/1.1 inside TLS, the same certificate as 8791 | the phone over the cable: `adb reverse tcp:8790 tcp:8792`, so the phone opens `https://127.0.0.1:8790` |
| 8791 | all interfaces | HTTP/1.1 inside TLS (1.2 or newer) with MyDock's own certificate | phones over Wi‑Fi; only while Wi‑Fi is on **and** a pairing password is set |

All ports feed the same request handler. Each connection knows which way it came (window, cable, Wi‑Fi), which decides its
key (§3) and a few routes (§4).

DNS‑SD / Bonjour advert while 8791 listens: service type `_mydock._tcp`, instance name = the computer's name, port 8791,
TXT `id=<hostId>`, `fp=<sha256 hex of the certificate>`, `v=1`, `os=mac|windows` (the iPhone app uses it
to label each computer in its list, and older hosts leave it out). No peer‑to‑peer interfaces.

## 2. HTTP server

A small hand‑written HTTP/1.1 server (no framework), same rules on every port:

- **Request head** ends at `\r\n\r\n`; more than 16 384 bytes without it closes the connection. First line `METHOD TARGET ...`.
  Header names are lower‑cased; a repeated header keeps the last value.
- **Body:** `Content-Length` only (no chunked). More than 2 000 000 bytes closes the connection.
- **Target:** split at the first `?`. The path is percent‑decoded. The query is split on `&` and `=`; `+` becomes a space in
  values; both are percent‑decoded; a repeated name keeps the last value.
- **Keep‑alive:** every answer says `Connection: keep-alive`; several requests can follow on one connection (pipelined requests
  are answered in order). An idle non‑stream connection is closed after **75 s**. At most **64** connections at once (more are
  refused at accept).
- **Answers:** `HTTP/1.1 <code> <OK|Not Modified|Error>` (the reason is `OK` for 200, `Not Modified` for 304, `Error` for
  everything else), `Content-Type`, `Content-Length`, `Cache-Control: no-store` unless the route sets its own, any extra
  headers, `Connection: keep-alive`.
- Helpers: `ok` = `200 application/json {"ok":true}`; `fail(code, msg)` = `text/plain; charset=utf-8` with the message;
  `json(obj, status)` = `application/json` with the object, keys sorted.
- **Host check (window and cable):** the `Host` header must be exactly `127.0.0.1:8790` or `localhost:8790`
  (case‑insensitive), else `421 wrong host`. This stops DNS rebinding. Wi‑Fi requests are not checked (they are proved by the
  device key instead).

## 3. Auth

Every way in has its own key. A request carries it as the header `X-MyDock-Device: <key>` (the first load) or as the
`mydock` cookie; `GET /` with a good key sets that cookie, so the page's own requests carry it. Without a good key no page is
served and no cookie is set. Keys are compared in constant time. SameSite=Strict keeps other web pages from using the
cookie, HttpOnly from reading it.

**The Customise window (port 8790):** a random 32‑byte key, new each time MyDock starts and only in its memory. The window
sends it with its first load of `/customise`. No other program on the computer gets a page or a key from this port.

```
Set-Cookie: mydock=<key>; Path=/; SameSite=Strict; HttpOnly
```

**Cable (port 8792):** 32 random bytes as 64 hex digits, made once and kept in `cable` in the data folder (readable by the
user only), so an open page carries on when MyDock restarts. The phone app gets it, with the certificate's fingerprint,
through adb (§10). TLS and the key are needed because any app on the phone can open `127.0.0.1:8790` there.

**Wi‑Fi (port 8791):** a paired phone's own key (from `/api/join`). The host keeps only `sha256hex(key)` per device; a key of fewer than 20
or more than 100 characters is never looked up. A good key also tags the connection with the device id (for "online" in
Customise and for cutting a removed phone off). Over the cable and Wi‑Fi the cookie is:

```
Set-Cookie: mydock=<key>; Path=/; Secure; SameSite=Strict; HttpOnly; Max-Age=315360000
```

The phone's `seen` time is written to disk at most once an hour.

## 4. Routes

Routes that come before the general check:

| Route | Method | Answer |
|---|---|---|
| `/` , `/index.html` | any | The assembled phone page (§12), `text/html; charset=utf-8`, with the `Set-Cookie` above. Without a good key: `401` (`not allowed`; over Wi‑Fi `pair this phone with MyDock first`). |
| `/customise` | any | The window's port only: `web/customise/customise.html` with its cookie; `401` without the window's key. Any other way: `404 not here`. |
| `/favicon.ico` | any | `204`, empty. |
| `/api/hello` | any | No key needed. JSON (below). Also makes the Wi‑Fi certificate if there is none yet, so the phone can learn `fp` over the cable before it ever uses Wi‑Fi. |
| `/api/join` | POST | Wi‑Fi only, no key needed: pairing (§9). Any other way: `404 not here`. |

`/api/hello`:

```json
{"fp":"<64 hex>","host":"My Mac","id":"<hostId>","name":"My Mac","os":"mac","port":8791,"wireless":true}
```

`os` is `"mac"` or `"windows"`. `host` and `name` are the same (the computer's name); `name` stays for older phone apps.
`wireless` = the Wi‑Fi listener is up.

Everything below needs auth (§3), else `401 not allowed`:

| Route | Method | Answer |
|---|---|---|
| `/api/live` | GET | The event stream (§5). |
| `/api/ok` | any | `{"ok":true}`: lets a phone check its key or cookie. |
| `/api/press?k=<key id>` | POST | Runs a Shortcuts key (§7). Always `{"ok":true}`. With `&d=1` / `&d=0`: a `keys` key that holds is pressed / let go. |
| `/api/act/apps?n=<int>` | POST | Running apps action (§7). |
| `/api/act/clip?n=<int>` | POST | Clipboard action. |
| `/api/act/pick?n=<int>` | POST | Chrome / VS Code picker action. |
| `/api/act/media?n=<int>` | POST | Media action. |
| `/api/act/obs?n=<int>` | POST | OBS action (§7). |
| `/obs/frame.jpg?w=<px>` | GET | OBS's program picture as one JPEG, at most `w` (64–1920, default 960) pixels wide, and the header `X-Wait: <ms>`: how long the page waits before it asks for the next. `503` (with `X-Wait`) when there is none: OBS not connected, no answer, or the computer is locked. |
| `/api/act/audio?n=<int>` | POST | Apps with sound (§7). |
| other `/api/*` | | non‑POST: `405 POST only`; unknown: `404 no such thing`. A missing or bad `n` counts as 0. |
| `/appicon?b=…` / `?a=…` / `?p=…` | GET | PNG icon for a Shortcuts key (below). `Cache-Control: max-age=86400`. `404 no icon` if none. |
| `/icon/<name>.png` | GET | An app icon file (`^[a-z0-9]+\.png$`), from `icons/`. `max-age=86400`. |
| `/clip/<id>.thumb.(jpg|png)` | GET | A clipboard thumbnail (`^[0-9]+\.thumb\.(jpg|png)$`). JPEG for `.jpg`. `max-age=604800`. Only thumbnails are ever served, never the copied data. |
| `/pick/<name>.jpg` | GET | A Chrome profile picture (`^[a-z0-9]+\.jpg$`). `max-age=604800`. |
| anything else | | `404 not found`. |

`/appicon` picks the target, first match wins:

- `b` = an app id (Mac: bundle id `^[A-Za-z0-9._-]{1,200}$`; Windows: see §14) → that app's icon.
- `a` = an app name (no `/`, under 200 characters) → the app of that name in the usual app folders.
- `p` = a path or URL (under 2000 characters). A URL (`^[a-zA-Z][a-zA-Z0-9+.-]*://`) gives the icon of the app that opens
  it. A folder gives the file manager's icon (Finder / Explorer). A file gives its own icon. `~` is expanded.

The icon is drawn once at 256 px and kept as `icons/k<hash>.png`.

## 5. The event stream (`/api/live`)

Server‑Sent Events, one stream per open phone page:

```
HTTP/1.1 200 OK
Content-Type: text/event-stream
Cache-Control: no-store
X-Accel-Buffering: no
Connection: keep-alive

retry: 1500

```

Then messages, each `data: <one line of JSON>\n\n`. The stream has no idle timeout. Anything the phone sends on it is
ignored; the stream ends when the socket closes. Every **20 s** each stream gets a ping `{"t":"p"}` (the page reconnects
when nothing arrives for 50 s).

Messages (`t`):

| `t` | Shape | When |
|---|---|---|
| `snap` | `{"t":"snap","ui":"<page hash>","config":{…config…},"push":{"<key>":{"at":<ms>,"data":<value>},…}}` | First message of every stream: everything the hub holds. |
| `push` | `{"t":"push","k":"<key>","at":<ms>,"d":<value>}` | A key changed. |
| `del` | `{"t":"del","k":"<key>"}` | A key was removed (or ran out, see TTL). |
| `config` | `{"t":"config","config":{…}}` | Settings saved (Customise, or a pin from the phone). |
| `notify` | `{"t":"notify","title":"…","text":"…","app":"…","seconds":3,"sub":"…"?,"icon":"/icon/x.png"?}` | A computer notification banner (Mac only so far). Not kept. |
| `p` | `{"t":"p"}` | Keep‑alive ping. |

`ui` is the phone page's hash (§12). A page whose own hash differs reloads itself (at most once a minute).

**The hub.** Named values (push keys), each with the time it last changed (`at`, ms since 1970) and an optional time to live.
`set(key, value, ttl)` serialises the value with **sorted keys**; if the bytes equal the stored ones only the expiry is
refreshed and nothing is sent; otherwise it is stored and broadcast as `push`. Every 30 s keys past their expiry are
removed and broadcast as `del`. The snapshot holds every key still stored.

**Phones online.** The host counts open streams: when the first opens it refreshes the Chrome/VS Code lists; the count
(and whether any is over Wi‑Fi) switches notifications and the clipboard's fast check.

## 6. Push keys

All numbers are JSON numbers; `at` and `t` are ms since 1970.

### `running-apps` (no TTL)
Sent only while the Running apps page is on the phone's screen (§7, apps 9), and only when the list changed.

```json
{"value":"5","at":1765800000000,"apps":[
  {"pid":512,"key":"com.google.Chrome","name":"Google Chrome","icon":"/icon/1b2c3.png",
   "active":true,"hidden":false,"pinned":0,"fullscreen":false,"instance":2,
   "windows":[{"slot":1,"title":"Inbox","here":true,"front":true,"min":false,"full":false}]}]}
```

- `value` = number of apps, as a string. `key` = the app's id (Mac: bundle id or name; pins use it). `pinned` = 1‑based place
  in `apps.pins`, 0 = not pinned. `instance` only when two apps have the same name (1, 2, …).
- `icon` = `/icon/<hash>.png` or `""`.
- `windows`: at most 12. `slot` = 1‑based position (actions name windows by slot). `here` = on the current Space / virtual
  desktop. `front` = the app's front window. `min` = minimised. `full` = full screen.
- Order: pinned first in pin order, then the active app, then by name, then pid.

### `running-apps-stats` (TTL 90 s)
Every 2 s while the list is wanted (`apps` action 9, §7) and `apps.stats` is on or a custom page has a `stat` tile.

```json
{"cpu":12,"gpu":3,"mt":16,"ma":7.2,"mw":2.1,"mc":1.3,"sw":0.5,"pr":1,"rx":10240,"tx":2048,"at":1765800000000}
```

`cpu`, `gpu`: % 0–100 or `null` (first sample, or not available). `mt` total memory GB; `ma` app memory GB; `mw` wired GB;
`mc` compressed GB; `sw` swap used GB (all one decimal). `pr` memory pressure 1 normal, 2 warning, 4 critical. `rx`/`tx`:
network bytes per second down/up, or `null`. The page draws `ma + mw + mc` as used of `mt`.

### `running-apps-weather` (TTL 10 800 s)
```json
{"t":7,"feels":5,"code":3,"day":1,"hi":9,"lo":2,"place":"Dhaka","tz":"Asia/Dhaka","src":"phone","at":1765800000000}
```
°C, rounded. `code` = WMO weather code (Open‑Meteo). `day` 1/0. `src` = `phone` | `ip`. Fetched only while the Running apps
page is on screen and `apps.weather` is on (or a custom page has a `weather` tile), at most every 10 min (sooner after moving > 1.5 km), first try at most once a
minute. Location: the cable phone's newest last‑known fix (`adb shell dumpsys location`, at most every 30 min), else the last
one kept, else from the IP (`https://ipapi.co/json/`). Coordinates rounded to 2 decimals. Place:
`https://api.bigdatacloud.net/data/reverse-geocode-client?latitude=…&longitude=…&localityLanguage=en` (`city`, `locality`,
`principalSubdivision`, then the IP city). Weather:
`https://api.open-meteo.com/v1/forecast?latitude=…&longitude=…&current=temperature_2m,apparent_temperature,weather_code,is_day&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1`.
`User-Agent: MyDock/1`, 8 s per request. Kept in `weather.json`; a value under 3 h old is pushed at start.

### `open-apps` (no TTL)
```json
{"b":["com.apple.Safari","com.google.Chrome"]}
```
Sorted, unique ids of running GUI apps. Sent when an app opens or quits. The Shortcuts page puts a dot under a key whose
`data-b` (its `action.bundle`, or `com.google.Chrome` for `chrome` keys and `com.microsoft.VSCode` for `vscode` keys) is in
the list.

### `clipboard` (no TTL)
```json
{"at":1765800000000,"items":[
  {"id":41,"t":1765800000000,"kind":"text","text":"first 600 chars","info":"3 lines · 120 chars"},
  {"id":40,"t":1765799000000,"kind":"image","info":"1920 × 1080","thumb":"/clip/40.thumb.jpg"},
  {"id":39,"t":1765798000000,"kind":"files","name":"Report.pdf","n":1,"dir":true,"shot":true,"info":"~/Desktop","thumb":"/clip/39.thumb.png"}]}
```
Newest first, at most `clipboard.keep`. `kind` = `text` | `image` | `files`. `info`: text = `"N chars"` or
`"L lines · N chars"`; image = `"W × H"`; files = parent folder with `~`, or `"N items · <parent>"`, or for one picture file
`"W × H · <parent>"`. `name`/`n`/`dir` only for files (`dir` only when the first is a folder). `shot` only when true.
`thumb` only if the file exists. **The page treats a file item with one file and a `.jpg` thumb as a picture**, so pictures
get `.jpg` thumbnails (360 px, quality 0.72) and other files their icon as `.png` (96 px). Sent only when it changed.

Recording rules: items marked concealed or transient by password managers are skipped; a copy that carries MyDock's own
marker (`com.mydock.clipid` = item id) only moves that item to the top; files first, then images (< 60 MB), then text
(non‑blank, < 20 MB; RTF and HTML kept alongside if < 5 MB). The same content (hash) moves up instead of being added.
Every 10 s files that were deleted or moved to the Trash drop out (moved or renamed ones are followed). New screenshots
(younger than 2 min) are added as `files` items with `shot: true` when `clipboard.screenshots` is on.

### `media` (no TTL)
```json
{"out":"MacBook Pro Speakers","vol":45,"muted":false,"canVol":true,"canMute":true,
 "track":{"title":"…","artist":"…","album":"…","app":"com.spotify.client","playing":true}}
```
`vol` 0–100 or `null`. `track` is `null` when nothing is known. `track.app` is an app id the page shows with
`/appicon?b=<app>`. Sent on change only (several changes within 50 ms make one message).

### `obs` (no TTL)
Only while a tile or key needs OBS (`Config.obsUsed`: a tile whose `type` starts with `obs`, or a key with `action.type` `obs`).

```json
{"state":"on","control":true,"q":1,"scene":"Main","scenes":["Main","Camera","BRB"],
 "audio":[{"n":"Mic/Aux","k":"mic","m":false},{"n":"Desktop Audio","k":"desktop","m":false}],"muted":{"Mic/Aux":false,"Desktop Audio":false},
 "rec":{"on":true,"paused":false,"ms":125000,"t":1765800000000},"stream":{"on":false,"ms":0,"t":1765800000000},
 "stats":{"fps":60,"cpu":12,"render":2.1,"drop":0.0,"disk":201.5}}
```
- `state`: `connecting`, `on`, `noobs` (nothing answers: OBS closed or its WebSocket server off), `auth` (OBS wants a password and
  the one set is wrong or missing). Everything below `q` is empty or off unless `on`.
- `control`: Customise's "Phones can control OBS". Off: actions (except 9) and OBS keys do nothing, and the page greys its controls.
- `q`: the picture's level, 0–4 (below).
- `scenes`: OBS's scene list, top first as OBS shows it (OBS numbers them from the bottom), at most 24. `scene`: the program scene.
- `audio`: OBS's own audio inputs (`GetSpecialInputs`: mic 1–4, then desktop 1–2) with `k` `mic`|`desktop` and `m` muted. `muted`:
  those, and the inputs OBS keys mute, by name.
- `rec`, `stream`: `ms` is the output's duration when it was read, at `t` (ms since 1970, the computer's clock); the page counts on from
  there while `on` and not `paused`.
- `stats`: only while an OBS tile is on the phone's screen; else `{}`. `fps` OBS's frame rate, `cpu` OBS's CPU %, `render` average
  render time (ms), `drop` output frames skipped (% of all), `disk` free space where OBS records (GB).

How it is kept: OBS's events (scene, scene list, mute, recording and streaming state, inputs renamed) update it, nothing polls. While
an OBS tile is on the phone's screen (act 9 in the last 25 s, or a picture asked for): `GetRecordStatus`, `GetStreamStatus` and
`GetStats` every 2 s, and the audio meters.

### `obs-meters` (TTL 3 s)
```json
{"Mic/Aux":-18,"Desktop Audio":-60}
```
The loudest channel of each of `audio`'s inputs, dB rounded, −60 to 0, at most 8 a second. Only while an OBS tile is on the phone's
screen (the host subscribes to OBS's `InputVolumeMeters` only then).

### `media-apps` (no TTL)
Every app with sound, for the Media page's tabs. Sent only while the Media page is on the phone's screen (§7, audio 9), every
1.5 s (Windows) or 2 s (Mac; browser tabs every 4 s), and only when it changed.

```json
{"apps":[{"key":"com.google.Chrome","name":"Google Chrome","icon":"com.google.Chrome","sound":true,"vol":null,"muted":false,
  "items":[{"title":"Lo-fi beats - YouTube","sub":"","can":"pvm","playing":true,"vol":80,"muted":false}]}],
 "hint":"To see Google Chrome’s tabs: in Google Chrome, View → Developer → Allow JavaScript from Apple Events"}
```
- `apps`: at most 24, in the order they were first listed (an app keeps its place while it stays), new ones by name. An app is listed while it makes sound or has an item.
  `key` its id; `icon` an id for `/appicon?b=` or `""`; `sound` it is making sound now; `vol` 0–100 and `muted` its own (`null`:
  the computer cannot set them for it).
- `items`: at most 12: what plays in the app (a track, a browser tab). `can`: `p` play/pause, `n` next, `b` previous, `v` volume,
  `m` mute; `playing`, `vol`, `muted`: `null` when not known.
- `hint`: a sentence for the person when a permission is missing (Mac: Automation, JavaScript from Apple Events, audio recording).

| | Mac | Windows |
|---|---|---|
| making sound | Core Audio's process list, `IsRunningOutput` (macOS 14.2+); a helper counts for the app whose bundle id starts its own, WebKit's processes for Safari | the app's audio sessions on the default output: active, level above 0.001 |
| app volume | Music and Spotify (`sound volume`, AppleScript); else none | every app (`ISimpleAudioVolume` of each of its sessions) |
| app mute | a process tap with `muteBehavior` muted on its processes (macOS 14.2+) | every app (its sessions' mute) |
| items | Music, Spotify: the current track (`pnb`); browser tabs with media (Chrome, Brave, Edge, Vivaldi, Safari), through JavaScript run by AppleScript (`pvm`) | Windows' media sessions (`GlobalSystemMediaTransportControlsSession`), one per Chrome or Edge tab that plays (`p`, `n`, `b` as each allows), matched to an app by id, program file or Start menu name |

### `mac-lock` (TTL 180 s)
```json
{"value":"locked","locked":true,"since":1765800000000}
```
`value` `"locked"`/`"unlocked"`, `since` = when it locked, or `null`. Sent on every lock and unlock and refreshed every
60 s, so the phone's lock cover goes away by itself if MyDock stops. (The name stays `mac-lock` on Windows too.)

### `picker-browser`, `picker-vscode` (no TTL)
```json
{"value":"3","title":"Chrome profile","refresh":3,"items":[
  {"v":15,"label":"Work","sub":"me@work.com","color":"#1a73e8","icon":"/pick/abc.jpg"}]}
{"value":"2","title":"Open in VS Code","refresh":4,"items":[
  {"v":16,"label":"mydock","sub":"~/develop/mydock","glyph":"folder"}]}
```
At most 12 items. `v` is the action code to send back (`10*i + 5` Chrome profile i, `10*i + 6` VS Code folder i,
1‑based). `color` only when there is no picture. `glyph` = `folder` | `remote`.

## 7. Actions (`/api/act/*`)

`n` is an integer. All answer `{"ok":true}` at once; the work happens after. While the computer is locked, Shortcuts keys,
Running apps actions (except pin) and clipboard *paste* are refused (logged).

**`/api/press?k=<id>`** runs key `id`, from the Shortcuts page or a key tile on a custom page, by its `action.type`:
- `app`: open the app by `bundle`, else by `app` (name).
- `open`: a URL (`scheme://…`) opens in its app; anything else is a path (`~` expanded) opened in its default app.
- `command`: runs in the shell (`/bin/sh -c` on the Mac; Windows: §14) from the home folder, no window, output dropped.
- `page`, `media`: the phone page does these itself (it moves to `action.page`, or sends the **media** action below); it never
  asks for them here, and the computer ignores them.
- `chrome`: Chrome's profile picker (as pick 1). `vscode`: a new Claude Code session in VS Code (as pick 2).
- `obs`: `action.obs` = `record` (start, or stop if recording), `pause` (pause or resume, while recording), `chapter`, `stream` (start or
  stop), `replay` (save the replay buffer), `scene` (switch to the scene named `action.target`), `mute` (mute or unmute the input named
  `action.target`). Not when `control` is off. On the phone, a `record` or `stream` key that is on needs a one-second hold, and an
  OBS key shows a dot while what it does is on (recording, paused, streaming, its scene showing, its input muted).
- `keys`: presses `action.keys` (§8) as a keyboard would: per chord the modifiers go down in order, the key down and up, the
  modifiers up in reverse, about 3 ms apart; waits as written. A letter, digit or sign is the key that types it on the keyboard
  layout in use (Mac: the current layout; Windows: the layout of the window in front), else its place on a US keyboard; the rest by
  their key codes. `mod` is Cmd on the Mac and Ctrl on Windows; `cmd` is Cmd on the Mac and the Windows key on Windows. Mac: needs
  Accessibility. Windows: a window that runs as administrator does not get the keys (Windows' rule).
  With `action.hold` the phone sends `d=1` when the key is pressed and `d=0` when it is let go (or the finger slides off, or the page
  is hidden); the down is sent only after the up before it has gone. Down presses the chord's keys and keeps them down; up lets them
  go. A held key is let go anyway after 30 s, and every held key when the last phone page goes away. Letting go is never refused;
  pressing is refused while the computer is locked.

**apps** — `n = (pid * 100 + slot) * 10 + action`; `slot` 0 = the whole app. `n = 9`: the page is on screen (keeps the list,
stats and weather running for 25 s; the page repeats it every 8 s).

| action | app (slot 0) | window (slot ≥ 1) |
|---|---|---|
| 1 | bring to front | bring to front (switching Space / desktop) |
| 2 | hide | |
| 3 | full screen on/off | full screen on/off |
| 4 | quit | close |
| 5 | force quit | |
| 6 | | minimise |
| 7 | pin / unpin (saves `apps.pins`, sends `config`) | |

Window slots refer to the list last sent. After an action the list is rebuilt.

List rebuilds: an event marks the list dirty; while the page is on screen a rebuild runs 50 ms after the last event, at
most 300 ms after the first, never more than one per 400 ms. While the page is on screen, a rebuild also runs if none ran
for 15 s.

**clip** — `9` the page is on screen (check files, resend); `8` clear all; else `id * 10 + a`: `1` put back and paste
(Cmd‑V / Ctrl‑V), `2` put back (copy only), `3` delete, `4` show in the file manager (an image without a file is saved once
as a file in the screenshots folder, named `Clipboard picture <yyyy-MM-dd at HH.mm.ss>.<ext>`, then shown).

**pick** — `1` Chrome profile picker, `2` VS Code (`vscode://anthropic.claude-code/open`), `3` refresh the Chrome list,
`4` refresh the VS Code list, `10*i + 5` open Chrome profile i (`--profile-directory=<dir>`), `10*i + 6` open VS Code folder i
(`code --folder-uri <uri>`).

**obs** — `9` the page is on screen (stats, meters and pictures for 25 s; the page repeats it every 8 s); `1` start recording,
`2` stop recording, `3` pause or resume, `4` chapter marker (`CreateRecordChapter`: OBS 30.2+, recording to Hybrid MP4), `5` start
streaming, `6` stop streaming, `7` save the replay buffer, `100 + i` switch to scene `i` of `scenes`, `200 + i` mute or unmute input
`i` of `audio` (both in the list last sent). Refused while the computer is locked (except 9) and when `control` is off. The phone page
asks for a one-second hold before it sends `2` or `6`.

**The picture** (`/obs/frame.jpg`): OBS makes it (`GetSourceScreenshot` of the program scene, `jpg`), one at a time. The level `q`
sets its width (at most), JPEG quality and pictures a second: `0` 1280/65/5, `1` 960/55/5 (the start), `2` 960/45/3, `3` 640/40/2,
`4` 480/35/1. Every 2 s (with the stats) the level goes one down when, since the last look, OBS lagged (render) or skipped (output)
frames, its average render time is over 60 % of a frame, its CPU is over 80 %, or pictures took over 150 ms on average; and one up
after 15 s with none of these. `X-Wait` = one picture's time at that level less the time this one took. The page waits at least 1 s
on a dimmed screen, and stops asking while the page is off screen, under the lock cover or the rest clock, or OBS is not `on`.

**OBS connection.** obs-websocket 5 (inside OBS 28 and newer), `ws://127.0.0.1:<port>`, RPC version 1, only while a tile or key needs
it. Authentication as obs-websocket defines it: `base64(sha256(base64(sha256(password + salt)) + challenge))`. Events: every
non-high-volume one (4095), plus `InputVolumeMeters` (1 << 16) while an OBS tile is on screen (`Reidentify`). Lost: tried again after
5 s; after a refused password (close code 4009) after 60 s, or at once when Customise changes the settings. Requests give up after 5 s.

**audio** — `9` the Media page is on screen (keeps `media-apps` fresh for 25 s; the page repeats it every 8 s while `media.apps` is
on). Else `n = app * 100000 + item * 1000 + code`: `app` 1-based in the list last sent, `item` 0 for the app itself or 1-based in
its items; `code` `1` play/pause, `2` next, `3` previous, `6` mute on/off, `100…200` volume 0…100 %. The app's own `1`–`3` go to
its first item. With `&k=<app key>` the app is the one with that key, wherever it now is in the list (nothing if it has gone);
the page always sends it. Volumes sent faster than they can be set are merged: only the latest is set. Refused while the computer
is locked (except 9). After an action the list is sent again.

**media** — `1` play/pause, `2` next, `3` previous, `4` volume up, `5` volume down (Mac: sixteenths), `6` mute on/off,
`1000…1100` volume 0…100 %. Setting a volume above 0 unmutes.

## 8. Config

`config.json` in the data folder. A fresh install copies `defaults.json` from the app. Every write goes through `clean`,
so what is stored and sent always has this shape (keys sorted when sent):

```json
{
  "version": 1,
  "pages": [{"id":"mine","title":"My desk","enabled":true,"custom":true,"columns":4,"rows":3,"tiles":[
               {"id":"t1","type":"clock","w":2,"h":1},
               {"id":"t2","type":"stat","stat":"cpu","w":1,"h":1,"color":"#3a78d8"},
               {"id":"t3","type":"key","w":1,"h":1,"label":"Mute","icon":"volume-x","color":"#7f8ea3",
                "action":{"type":"media","media":"mute"}}]},
            {"id":"shortcuts","title":"Shortcuts","enabled":true},{"id":"apps","title":"Running apps","enabled":true},
            {"id":"clipboard","title":"Clipboard","enabled":true},{"id":"media","title":"Media","enabled":true}],
  "homePage": "apps",
  "look": {"accent": "#f2ede4", "names": false},
  "shortcuts": {"columns": 4, "keys": [
     {"id":"claude","label":"Claude","icon":"asterisk","color":"#c9643f","symbol":true,
      "action":{"type":"app","app":"Claude","bundle":"com.anthropic.claudefordesktop"}}]},
  "apps": {"pins": [], "stats": true, "meters": ["cpu","gpu","mem","net"], "weather": true, "clock": true},
  "clipboard": {"keep": 20, "screenshots": true, "kinds": ["text","image","files"], "size": "medium"},
  "media": {"playing": true, "volume": true, "output": true, "apps": true},
  "phone": {"homeAfter": 120, "dimAfter": 10, "restAfter": 30, "clock": "simple", "shift": true, "notifications": true, "vibrate": true,
            "evening": {"on": true, "from": "23:00", "to": "07:00", "light": 0.04}},
  "wireless": {"on": false}
}
```

`clean` rules:
- **ids** (pages, keys, tiles, `action.page`): lower‑cased, only ASCII letters, digits and `-`, cut to 40.
- `pages`: the person's order is kept. The built‑in four (`shortcuts apps clipboard media`) are always there; a missing one
  goes last, enabled. `title`: spaces trimmed, cut to 24, the usual name when empty. `enabled` default true. A page with
  `custom: true` (at most 12) is the person's own: `title` default `My page`, `columns` 1–8 (4), `rows` 1–6 (3), `tiles` at
  most 48; an empty or repeated id → `p` + a new random hash. Any other page, and a second copy of a built‑in one, is dropped.
  If none is enabled, `apps` is. `homePage`: kept if it is the id of an enabled page (custom ones too); else the first enabled
  page.
- `shortcuts.columns`: 1–8 (default 4). `keys`: at most 48. `id`: unique over `shortcuts.keys` **and** every custom page's
  tiles, since a key is run by its id alone; empty or repeated → `k` + a new random hash. Shortcuts are cleaned before the pages,
  so their ids stay. A key needs `action.type` ∈ `app open command chrome vscode page media obs keys`. `action` keeps only the string
  fields `app`, `bundle`, `path`, `command` (non‑empty, cut to 2000), plus `page` / `media` for those two types, and `obs` / `target` for `obs`. `app` needs
  `app` or `bundle`; `open` needs `path`; `command` needs `command`; `page` needs `page` (an id; whether that page exists is not
  checked), else the key is dropped. `media` ∈ `play next prev up down mute` (default `play`). `obs` ∈ `record pause chapter stream
  replay scene mute` (default `record`); `scene` and `mute` need `target` (non-empty, cut to 200), else the key is dropped. `keys` needs `keys`, a binding
  (below), kept in its canonical form; else the key is dropped. `hold: true` is kept only when the binding is one chord.
  A key may also have `show`: those of `icon label keys` that were given, in that order (an empty list, or none of them: not kept;
  absent: the icon, and the name when `look.names`); `shape` ∈ `square round cap hex` (absent: rounded); `fill: true` (drawn in
  its `color`, with ink that reads on it). `color` must match
  `^#[0-9a-fA-F]{6}$` (else `#7f8ea3`). `label` cut to 40, `icon` cut to 40 (default `square`). `symbol: true` (show the
  symbol instead of the app's icon) only when true.
- **Bindings** (`action.keys`): steps separated by spaces (tab and line breaks count too), at most 16, at least one a chord. A step
  is a wait, `<1–4 digits>ms` (1–5000), or a chord: parts joined by `+`, each a modifier (`mod ctrl alt shift cmd`, each once) or
  the one key (`a`–`z`, `0`–`9`, `f1`–`f20`, `enter tab space esc backspace delete home end pageup pagedown up down left right insert`,
  `` - = [ ] \ ; ' , . / ` ``). Case does not count. Aliases: `control`→`ctrl`, `option`/`opt`→`alt`, `command`/`meta`/`win`/`super`→`cmd`,
  `return`→`enter`, `escape`→`esc`, `del`→`delete`, `pgup`/`pgdn`, `ins`, `arrowup`… and `minus equal(s) comma period dot slash
  backslash semicolon quote apostrophe bracketleft bracketright backquote grave backtick` for the signs. Canonical form: lower case,
  modifiers in the order `mod ctrl alt shift cmd` then the key, one space between steps (`Command+Shift+P` → `shift+cmd+p`).
  Mac: `KeyBinding` in `mac/Sources/Keys.swift`; Windows: `windows/src/Core/KeyBinding.cs`; Customise checks the same rules.
- `tiles`: `type` ∈ `key clock weather stat media volume clipboard apps note space obs obs-rec obs-scenes obs-audio` (others are dropped), `w` 1–`columns` (1),
  `h` 1–6 (1), `id` as above. On a page with `free: true` (free placement, kept only when true) `columns` is 1–24 (4) and `rows`
  1–16 (3), and each tile also has its place: `x` 0–`columns`−1 (0), `y` 0–`rows`−1 (0), then `w` 1–`columns`−`x` and `h`
  1–`rows`−`y` (1). Overlaps are not checked here (Customise does not make them); the phone draws the page exactly as placed, on an
  upright screen too. A `key` tile has the fields and rules of a Shortcuts key. The others have `color`
  only when a valid one was given (without it the phone page uses the accent); `stat` has `stat` ∈ `cpu gpu mem net` (`cpu`);
  `note` has `text` (cut to 500) and `size`, only when `small` or `large`.
- `tablet` (optional, kept only when an object): the page on a tablet, which the phone page takes to be a screen 600 or more CSS px across
  its narrow side. `columns` 1–24 on a free page, else 1–12 (the page's own), `rows` 1–16, else 1–8 (the page's own). On a free page also `at`: each tile's place there
  by its `id`, `[x, y, w, h]` with the same bounds as above against the tablet's columns and rows; places of tiles not on the page
  are dropped. A tile without one gets the first room, row by row (its size, else one cell; none left: not shown on the tablet). A
  page without `tablet` is drawn on a tablet as on a phone, except that a page that flows gets half as many columns and rows again
  (up to 12 and 8), so its tiles stay about their size. Customise edits it with the page's Phone / Tablet switch.
- `look.accent`: the accent of the phone's pages and of the Customise window, by the same colour rule (else `#f2ede4`).
  `look.names` (false): keys show their names under their icons. A key shows its app's own icon, or its symbol in the
  accent; its `color` is kept but not drawn.
- `apps.pins`: strings, at most 50. `stats`, `weather`, `clock`: default true. `meters`: those of `cpu gpu mem net` that were
  given, in that order; all when not given (an empty list stays empty).
- `clipboard.keep`: 5–100 (default 20). `screenshots`: default true. `kinds`: as `meters`, of `text image files`. `size`:
  `small`, `medium` (default) or `large`. `kinds` and `size` are only what the phone shows: the computer keeps every kind.
- `media.playing`, `volume`, `output`: which parts the Media page shows, default true. `media.apps` (true): a tab for each app with sound.
- `phone.homeAfter` (seconds) 0–3600 (120), `dimAfter` (minutes) 0–240 (10), `restAfter` (minutes until the
  rest clock, which also comes a minute after the computer locks; 0 = never) 0–240 (30), `clock`: `simple` (default) or `bats` (the Bat theme), `shift` (the picture moves a step a minute) (true), `notifications` (true), `vibrate` (true), `evening.on` (true),
  `evening.from`/`to` `HH:MM` 00:00–23:59 (23:00 / 07:00), `evening.light` (brightness) 0–1 (0.04).
- `wireless.on` (false). The password and paired phones are **not** in the config (§9).
- Types, as Swift casts them: a list with one element of the wrong kind counts as not given (a whole `tiles` or `pins` list
  too); `1`/`0` count as true/false and the reverse; a number with a fraction counts as not given where a whole one is needed;
  of two equal names in an object the first counts. "Cut to n" counts whole characters (an emoji is one).

`windows/dev` prints a file's cleaned settings (`dotnet run --project windows/dev -- --clean a.json`), to compare hosts.

Saving broadcasts `{"t":"config"}` to every stream and switches Wi‑Fi on or off to match `wireless.on`.

## 9. Wi‑Fi pairing

`wireless.json` in the data folder, mode 600:

```json
{"macId":"<12 base64url chars>","devices":[{"id":"<phone id>","name":"Redmi Note 12 Pro 5G","th":"<sha256 hex of key>",
 "added":<ms>,"seen":<ms>}],"fails":0,"lastFail":0,"lockedUntil":0,
 "password":{"salt":"<base64 16 bytes>","hash":"<base64 32 bytes>","iter":200000}}
```

`macId` (the host id; the name stays for compatibility) = 9 random bytes, base64url. Times `lastFail`/`lockedUntil` are
seconds since 1970 (floating point).

- **Certificate:** RSA 2048, SHA‑256, self‑signed, CN `MyDock <hostId>`, 10 years. Made once, kept in `tls/` (Mac: `id.p12`
  plus `pass`; Windows: `id.pfx` plus `pass`), never put in a system store. `fp` = lower‑case hex SHA‑256 of the
  certificate's DER bytes. The **code** people compare = first 8 hex of `fp` as one number, in ten digits: `01234 56789`.
- **Listener:** runs only while `wireless.on` and a password is set. Stopping it drops every Wi‑Fi connection.
- **Password:** 6–128 characters (else `"Use at least 6 characters."` / `"That is too long."`). Stored as PBKDF2‑HMAC‑SHA256,
  16‑byte random salt, 200 000 rounds, 32 bytes. Checked in constant time. Setting a password clears the lock and the fails.
- **`POST /api/join`**, either port, body JSON only (`Content-Type` must start with `application/json`):
  `{"id":"<phone id ^[A-Za-z0-9-]{8,64}$>","name":"<phone name>","password":"…"}` or `{…,"ticket":"…"}`. Anything else:
  `400 {"error":"bad"}`. `name` trimmed, default `Phone`, kept to 60.

  | Result | Status | Body |
  |---|---|---|
  | paired | 200 | `{"token":"<key: 32 random bytes base64url>","mac":{"id":"<hostId>","name":"<name>"},"fp":"…","port":8791,"ips":["192.168.1.20"]}` |
  | wrong password | 403 | `{"error":"wrong","left":2}` |
  | locked | 429 | `{"error":"locked","until":<ms>,"minutes":<≥1>}` |
  | Wi‑Fi off or no password | 409 | `{"error":"off"}` |
  | used / run‑out QR ticket | 410 | `{"error":"expired"}` |

  Order of checks: off → ticket (the live ticket pairs even while locked; a used or old ticket is `expired`) → locked → if
  the lock or the last fail is over 30 min old, fails reset → password. A wrong password, or an unknown ticket, is a fail:
  the 3rd fail in a row locks pairing for 30 min for everyone (kept across restarts). A good password resets the fails.
  Pairing replaces any earlier entry with the same phone id.
- **QR code** (Customise → Wi‑Fi → Show QR code): only while listening, with a password, and an address. A new ticket (18
  random bytes base64url) retires the previous one; it works once, for 120 s. The host keeps only the ticket's hash and the
  last 20 retired hashes (so a late scan is told `expired`, not counted as a guess). Closing Customise retires the ticket.

  ```
  mydock://join?link=2&id=<hostId>&n=<name>&ips=<ip>,<ip>&p=8791&cert=<64 hex>&t=<ticket>
  ```
  `ips` = up to 4 LAN IPv4 addresses. Query values percent‑encoded as URL query items. The QR image: error correction M,
  black on white, 8 px per module, as a PNG data URL.
- **Addresses** (`ips`, Customise): the computer's IPv4 addresses on its LAN interfaces (Mac: `en*`, up). Never loopback.
- **Remove a phone:** drops its entry and closes its open Wi‑Fi connections at once.

## 10. Cable (adb)

- The host follows adb's own device list (`host:track-devices` on `127.0.0.1:5037`: hex length + `serial\tstate` lines),
  restarting adb's server with growing waits (1 s doubling to 30 s) when it is not there. Nothing polls.
- For each phone that becomes `device`: `adb -s <serial> reverse tcp:8790 tcp:8792`; read the installed version
  (`pm list packages --show-versioncode com.mydock.panel` → `versionCode:N`); if the bundled APK's version
  (`apk-version.txt`) is newer, or Reinstall was asked, `adb install -r MyDock.apk` (180 s); then give it
  the cable's key (below) and `am start -n com.mydock.panel/.MainActivity`.
- **The key:** `am broadcast -f 268435488 -n com.mydock.panel/.CableKey --es fp <certificate fingerprint> --es key <key>`,
  written to the input of `adb shell` so that it never shows in a list of running programs. The receiver asks its caller for
  `android.permission.DUMP`, which adb's shell has and other apps do not get. It answers `result=1` when it has kept them; if
  not, the host tries up to three more times after starting the app. Both are 64 lower‑case hex digits.
- The phone app uses the cable only when `https://127.0.0.1:8790/api/ok` shows that certificate and takes the key, so nothing
  else on the phone can pass for the computer.
- Status strings (shown in Customise and the menu): `Looking for the phone`, `adb is missing`, `Phone not connected`,
  `Allow USB debugging on the phone`, `Phone: <state>`, `Setting up the phone`, `Could not reach the phone`,
  `Installing MyDock on the phone — confirm on the phone if it asks`, `Phone connected`,
  `Phone connected — MyDock app not installed`,
  `The MyDock app on the phone is too old: Reinstall the phone app`,
  `Install refused by the phone: turn on “Install via USB” in Developer options, then Reinstall`,
  `The phone app could not be installed (<code>)`.

## 11. Customise bridge

Before the window opens, the person shows that the computer is theirs: Touch ID, Apple Watch or the Mac's password; on Windows
Windows Hello, or else the Windows password. An account without a password opens it directly. It is asked each time the window
is opened, not when an open one is brought to the front.

The Customise window shows `http://127.0.0.1:8790/customise`, loaded with its own key (§3), so its preview iframe,
`/?preview=1`, shares its cookie. Only the main frame of that page can use the bridge; no web page can change settings over HTTP. Only
`127.0.0.1:8790` may load in the window; links the person clicks open in the default browser.

The page calls `call(op, data)` and expects a Promise:
- Mac: `window.webkit.messageHandlers.mydock.postMessage({op, data})` (WKScriptMessageHandlerWithReply).
- Windows: the app injects `window.mydockHost = {call(op, data)}` before the page's scripts run; it posts
  `{id, op, data}` with `chrome.webview.postMessage` and resolves when the app posts back `{id, ok, value | error}`.

The host pushes into the page with `window.wirelessChanged && window.wirelessChanged()` whenever Wi‑Fi changes (a phone
paired or removed, the lock, the listener), and `window.obsChanged && window.obsChanged()` when the OBS connection's state changes.

| op | data | resolves with |
|---|---|---|
| `host` | | JSON string `{"os":"mac"|"windows","name":"<computer name>","features":[…]}`. Feature ids: `ax`, `chromeProfiles`, `vscode`, `notifications`, `media`, `usb`, `wifi`, `obs`, `appAudio`. Elements with `data-feat` not in the list are removed. |
| `getConfig` | | JSON string of the config. |
| `saveConfig` | JSON string | JSON string of the cleaned, saved config (rejects with `bad settings`). |
| `defaults` | | JSON string: `clean(defaults.json)`. |
| `icons` | | the text of `web/phone/icons.json`. |
| `status` | | JSON string `{"phone":"<adb status>","connected":bool,"ax":bool,"version":"1.0.0"}`. Polled every 4 s. |
| `listApps` | | JSON string `[{"name","bundle","file"}]`, sorted by name (kept while the window is open). The page saves `action = {type:"app", app: file, bundle}`. |
| `appIcon` | app id | `data:image/png;base64,…` (64 px) or `""`. |
| `chooseFile` | | the chosen path (`~`‑relative under home) or `""`. |
| `wireless` | | JSON string `{"listening","hasPassword","code","name","port","lockedUntil":<ms or 0>,"qr":<ticket live>,"problem":"","addresses":[…],"devices":[{"id","name","added","seen","online"}]}`. |
| `setPassword` | password | `""` when set, else the message. |
| `qr` | | JSON string `{"img":"data:image/png;base64,…","until":<ms>}` or `{"error":"Turn on Wi‑Fi first" | "This <Mac|PC> has no Wi‑Fi address"}`. |
| `qrDone` | | `true` (retires the ticket). |
| `removeDevice` | phone id | `true`. |
| `openAX` | | `true` (Mac: opens Accessibility settings). |
| `obs` | | JSON string `{"port","hasPassword","control","state","used","scenes":[…],"inputs":[…]}`: the OBS connection (`state` as in the `obs` push key, `off` when nothing needs OBS); `scenes` and `inputs` are what OBS has, while connected, for keys to pick from. |
| `obsSet` | JSON string with any of `port` (1–65535), `password` (cut to 200), `control` (bool) | as `obs`, after saving them to `obs.json` and connecting again. |
| unknown | | rejects `unknown`. |

## 12. How the phone page is put together

Parts, in this order: `index.html`, `app.css`, `app.js`, `apps.html`, `clip.html`, `icons.json`, `media.html`,
`tiles.html` (from `web/phone`). Rebuilt when any part's modification time changes.

1. `ui` hash = FNV‑1a 64‑bit over the UTF‑8 of all eight texts, in that order, joined with `\0` (offset `0xcbf29ce484222325`, prime
   `0x100000001b3`), printed in base 36, lower case.
2. In `index.html`: `/*CSS*/` ← `app.css`; `<!--APPS-->` ← `apps.html`; `<!--CLIP-->` ← `clip.html`;
   `<!--MEDIA-->` ← `media.html`; `<!--TILES-->` ← `tiles.html`; `/*JS*/` ← `app.js` in which `/*ICONS*/null` ← `icons.json` (or `{}` if empty) and `__UI__` ←
   the hash. Replacements are plain text, every occurrence, in that order.
3. Then everywhere: `__KIND__` ← `Mac` / `PC`, `__FILES__` ← `Finder` / `Explorer`.

The hash is taken before step 3, so Mac and PC serve the same `ui` for the same files.

The page reads `window.MyDockNative` (phone apps: `version()`, `setBrightness(v)`, `vibrate(ms)`, `lost(why)`; Android also `broke()`: the stream
just broke, look for another way while the page stays up, `shift(x, y)`: the picture sits this many points off its place, and
`rest(on)`: the rest clock is showing, both for the corner label) and runs in
preview mode with `?preview=1` (Customise posts `{t:"config"}`, `{t:"page"}` and `{t:"rest"}` to it).

## 13. Files on the computer

| | Mac | Windows |
|---|---|---|
| data folder | `~/Library/Application Support/MyDock` | `%LOCALAPPDATA%\MyDock` |
| app | `/Applications/MyDock.app` | `%LOCALAPPDATA%\Programs\MyDock\MyDock.exe` |
| in the data folder | `config.json`, `cable` (the cable's key), `wireless.json`, `obs.json` (`{"port","password","control"}`, mode 600 on the Mac; the password as it is, since OBS's challenge needs it), `tls/`, `mydock.log` (cut to 400 KB past 1 MB), `icons/`, `clip/` (`clip.json`, `blobs/`), `pick/`, `weather.json` | the same, `platform-tools/` (adb) and `THIRD-PARTY.txt` (licences: `web/THIRD-PARTY.txt` + `windows/THIRD-PARTY.txt`) |

## 14. Host differences

What each host means by the OS‑specific parts of the protocol.

| | Mac | Windows |
|---|---|---|
| `os` | `mac` | `windows` |
| `features` | `ax chromeProfiles vscode notifications media usb wifi obs appAudio` | `chromeProfiles vscode media usb wifi obs appAudio` |
| page words | `__KIND__` Mac, `__FILES__` Finder | PC, Explorer |
| app id (`key`, `bundle`, `open-apps`, `/appicon?b`, `track.app`) | bundle id (`com.google.Chrome`) | AppUserModelID as the Start menu's app list (`shell:AppsFolder`) gives it: packaged apps `Family!App`; desktop apps with their own id (`Chrome`, `com.squirrel.Discord.Discord`). A program without one is its full exe path in lower case (`c:\program files\…\app.exe`; the Start menu's `{KnownFolderGUID}\…` form is expanded). Windows are grouped by the same id, as the taskbar does. The aliases `com.google.Chrome` and `com.microsoft.VSCode` also appear in `open-apps` and work in `/appicon?b`, so `chrome`/`vscode` keys get icons and dots. A media session's id may be a bare exe name (`Spotify.exe`): `/appicon` finds the Start‑menu app with that exe. `/appicon?b` accepts any id without control characters or `/`, up to 400 characters. |
| `app` (name) fallback | `open -a <name>` | the Start‑menu app of that name, else `<name>` via App Paths / `PATH` |
| `command` | `/bin/sh -c` | `cmd.exe /d /c`, no window |
| `open` folders | Finder | Explorer |
| Space / desktop (`here`) | macOS Space | Windows virtual desktop (`IVirtualDesktopManager`) |
| app hide (2) | hide | minimise all its windows |
| full screen (3) | macOS full screen | maximise / restore |
| app quit (4) | quit | close every window (`WM_CLOSE`) |
| force quit (5) | force terminate | end its processes (`TerminateProcess`) |
| `pid` in running-apps | process id | a small number per app id, kept while MyDock runs (one app can be many processes) |
| locked | `CGSessionCopyCurrentDictionary` + lock notifications | session lock/unlock notifications |
| stats `gpu` | IOAccelerator utilisation | `null` (not yet) |
| stats `mw`, `mc`, `pr` | wired, compressor, memory pressure | 0, 0, from the memory load (≥ 90 % → 4, ≥ 80 % → 2, else 1); `ma` = used physical memory, `sw` = page file in use |
| clipboard check | change count every 0.5 s (phone on) / 1 s | `WM_CLIPBOARDUPDATE` (no polling) |
| skipped clipboard data | `org.nspasteboard.ConcealedType` and friends | `ExcludeClipboardContentFromMonitorProcessing`, `Clipboard Viewer Ignore`, `CanIncludeInClipboardHistory = 0` |
| screenshots | macOS screenshot folder + the screenshot tag | `Pictures\Screenshots` (Win+PrtScn and Snipping Tool) |
| media title | Music and Spotify notes | any app on Windows' media sessions (`GlobalSystemMediaTransportControlsSessionManager`) |
| media keys | media key events (Accessibility) | the media session's own controls; volume via Core Audio |
| notifications | `usernoted` log + Accessibility | not yet (needs package identity) |
| adb | Homebrew / SDK / bundled `adb` | SDK (`%LOCALAPPDATA%\Android\Sdk`, `ANDROID_HOME`), or Google's own files inside the exe, unpacked into `platform-tools/` in the data folder |

## 15. Open points

1. **Defaults per computer.** `web/defaults.json` holds the Mac's apps; the Windows ones are in
   `windows/defaults.windows.json`. The Windows build uses `web/defaults.windows.json` instead if that file exists.
2. **Expired QR codes count as a wrong try.** A ticket is 24 random characters and cannot be guessed, so an unknown one could
   answer `403 {"error":"wrong"}` without counting. Both computer apps count it today.
3. **Several computers per Android phone.** The Android app keeps a list, each computer with its own key, and shows the one the
   person chose; it never moves to another by itself. It tells them apart by `id` and labels them with `os` and `name`
   (`/api/hello`). Over the cable every computer has the same address, so the app empties its cache when the computer changes.
4. **`mac-lock` and `macId`** are names on the wire and are the same on Windows. Renaming them has to happen everywhere at once.
5. **Features a computer lacks.** Customise hides the rows whose `data-feat` is not in `host.features`. They stay in the page,
   because `render()` still sets their fields; only `<option>`s are removed. `status.ax` means nothing on Windows, which
   sends `true`.
6. **"Choose…" on Windows** opens a file picker, as Windows has no single picker for files and folders. A folder can be typed or
   pasted into the field.
7. **Colours:** the check in `clean` accepts a line break after the six digits. Harmless; `\z` instead of `$` would close it.
