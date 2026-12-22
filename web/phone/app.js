// MyDock on the phone: one live stream from the Mac (Server-Sent Events), the pages side by side: Shortcuts, Running apps,
// Clipboard and Media, plus the pages the person made in Customise (their tiles are drawn by tiles.html).
(() => {
  'use strict';
  const UI = '__UI__';
  const ICONS = /*ICONS*/null;
  const PREVIEW = /[?&]preview=1/.test(location.search);
  // a tablet (600 or more across, the narrow way): a page's tablet layout, more rows and columns. The preview is told which it shows
  let TABLET = !PREVIEW && Math.min(screen.width, screen.height) >= 600;
  const NATIVE = !PREVIEW && window.MyDockNative ? window.MyDockNative : null;

  // ---------- the bridge the pages use: mydock.on('push', cb) and mydock.act(kind, n) ----------
  const push = {};           // key -> {at, data}; an unchanged key keeps its object, so pages can compare by reference
  const subs = [], cfgSubs = [];
  let emitQ = false, cfg = null;
  function emit() {
    if (emitQ) return;
    emitQ = true;
    queueMicrotask(() => { emitQ = false; for (const f of subs) { try { f(push); } catch (e) { console.error(e); } } });
  }
  const asked = {};          // what the visible page keeps asking for (n = 9), and when it last did
  let holdQ = Promise.resolve();
  const post = (u) => fetch(u, { method: 'POST', keepalive: true }).catch(() => {});
  window.mydock = {
    on(ev, cb) {
      if (ev === 'push') { subs.push(cb); if (Object.keys(push).length) emit(); }
      if (ev === 'config') { cfgSubs.push(cb); if (cfg && strip) cb(cfg); }
    },
    // in the Customise preview, only "the page is on screen" and list refreshes go to the Mac
    // k: what the page meant (an app's key), for a computer whose list may have moved on since the page drew it
    act(kind, n, k) { if (PREVIEW && !(n === 9 || (kind === 'pick' && (n === 3 || n === 4)))) return; if (n === 9) asked[kind] = Date.now(); post('/api/act/' + kind + '?n=' + (n | 0) + (k ? '&k=' + encodeURIComponent(k) : '')); },
    run(id) { if (!PREVIEW) post('/api/press?k=' + encodeURIComponent(id)); },
    // a key that holds: down and up in order (an up must never overtake its down)
    hold(id, down) { if (!PREVIEW) holdQ = holdQ.then(() => fetch('/api/press?k=' + encodeURIComponent(id) + '&d=' + (down ? 1 : 0), { method: 'POST', keepalive: true }).catch(() => {})); },
    ui: {},                // drawing helpers the pages share
    preview: PREVIEW,
    tablet: () => TABLET,
    buzz: (ms) => buzz(ms),
    icon: (name, cls) => icon(name, cls),
    anyIcon: (seed) => anyIcon(seed),
    keyHtml: (k, style, cls) => keyHtml(k, style, cls),
    keysHtml: (b) => keysHtml(b),
    tint: (hex) => tint(hex),
    // the Mac's lock cover or the rest clock is over every page: nothing under it needs drawing
    covered() { return resting || (!!lockEl && !lockEl.hidden); },
    // nobody is likely looking closely: the screen is dimmed for being left alone, or at night brightness
    quiet() { return dimmed || (bright !== null && bright >= 0); },
    still() { return !PREVIEW && Date.now() - lastTouch > 60000; }, // nobody touched it for a minute
  };
  // a colour the person chose, and what goes with it: ink = readable on it; lit = the same colour, light enough to read on black
  function tint(hex) {
    const c = /^#[0-9a-f]{6}$/i.test(hex || '') ? hex : '#f2ede4', v = [1, 3, 5].map((i) => parseInt(c.substr(i, 2), 16));
    const lum = (x) => { const [r, g, b] = x.map((n) => (n /= 255) <= .04045 ? n / 12.92 : Math.pow((n + .055) / 1.055, 2.4)); return .2126 * r + .7152 * g + .0722 * b; };
    let l = v, n = 0;
    while (lum(l) < .17 && n++ < 20) l = l.map((x) => x + (255 - x) * .1);
    return { c, ink: lum(v) > .22 ? '#17120c' : '#ffffff', lit: 'rgb(' + l.map(Math.round).join(',') + ')' };
  }
  function look(c) {
    const t = tint(c.look && c.look.accent), st = document.documentElement.style;
    st.setProperty('--acc', t.c); st.setProperty('--ink', t.ink); st.setProperty('--lit', t.lit);
    document.documentElement.classList.toggle('names', !!(c.look && c.look.names));
  }
  const buzz = (ms) => { if (NATIVE && cfg && cfg.phone && cfg.phone.vibrate) try { NATIVE.vibrate(ms); } catch (e) {} };

  // ---------- the stream ----------
  let es = null, lastMsg = 0, offT = 0, lookT = 0, lostT = 0, reloading = false, snapped = false;
  // the phone app can look for the Mac another way (cable or Wi-Fi) when this one stays away
  const lost = (why) => { if (NATIVE && NATIVE.lost) { try { NATIVE.lost(why); return true; } catch (e) {} } return false; };
  function connect() {
    if (es) es.close();
    es = new EventSource('/api/live');
    es.onopen = () => { lastMsg = Date.now(); setOff(false); };
    es.onmessage = (e) => { lastMsg = Date.now(); let m; try { m = JSON.parse(e.data); } catch (x) { return; } onMsg(m); };
    es.onerror = () => {
      // a pulled cable: the Android app looks for the other way at once, with this page still up; a Mac that is only
      // restarting answers again on its own
      if (!lookT && NATIVE && NATIVE.broke) lookT = setTimeout(() => { try { NATIVE.broke(); } catch (e) {} }, 400);
      if (!offT) offT = setTimeout(() => setOff(true), 1800);
      if (es.readyState === 2) { es.close(); es = null; setTimeout(check, 2000); } // refused: maybe the cookie is gone
    };
  }
  async function check() {
    try { const r = await fetch('/api/ok', { cache: 'no-store' }); if (r.status === 401) { if (!lost(401)) location.reload(); return; } } catch (e) {}
    connect();
  }
  // a stream that went quiet (the Mac pings every 20 s) is dead even if nobody said so
  setInterval(() => { if (es && lastMsg && Date.now() - lastMsg > 50000) { lastMsg = 0; connect(); } }, 10000);

  function onMsg(m) {
    switch (m.t) {
      case 'snap':
        if (m.ui && m.ui !== UI && !reloading) {
          // MyDock on the Mac was updated: load the new page (at most once a minute, so a mismatch cannot loop)
          const last = +sessionStorage.getItem('mydock-reload') || 0;
          if (Date.now() - last > 60000) { reloading = true; sessionStorage.setItem('mydock-reload', Date.now()); location.reload(); return; }
        }
        for (const k of Object.keys(push)) if (!(k in m.push)) delete push[k];
        for (const k in m.push) {
          const o = push[k], n = m.push[k];
          if (!o || o.at !== n.at) push[k] = { at: n.at, data: n.data };
        }
        if (!PREVIEW || !cfg) applyConfig(m.config);
        emit(); onPush();
        // a Mac that just restarted does not know which page is showing: ask again now, not at the page's next turn
        if (snapped) for (const k in asked) if (Date.now() - asked[k] < 31000) window.mydock.act(k, 9);
        snapped = true;
        break;
      case 'push': push[m.k] = { at: m.at, data: m.d }; emit(); onPush(m.k); break;
      case 'del': delete push[m.k]; emit(); onPush(m.k); break;
      case 'config': if (!PREVIEW) applyConfig(m.config); break;
      case 'notify': showNote(m); break;
    }
  }

  // ---------- once the page is there ----------
  let strip, keysEl, marksEl, offEl, dimEl, restEl, lockEl, noteEl, pkEl;
  let shown = [], cur = 0, home = 'apps';

  function setOff(on) {
    if (!on) { clearTimeout(lookT); lookT = 0; clearTimeout(offT); offT = 0; clearTimeout(lostT); lostT = 0; }
    else if (!lostT) lostT = setTimeout(() => lost(0), 5000);
    if (offEl) offEl.hidden = !on;
  }

  function applyConfig(c) {
    if (!c) return;
    const first = !cfg;
    cfg = c;
    if (!strip) return;
    look(c);
    const before = shown[cur];
    syncPages(c.pages || []);
    home = shown.includes(c.homePage) ? c.homePage : shown[0];
    renderKeys();
    for (const f of cfgSubs) { try { f(c); } catch (e) { console.error(e); } }
    markOpen();
    markObs();
    marksEl.innerHTML = shown.length > 1 ? shown.map(() => '<i></i>').join('') : '';
    goTo(first ? home : (shown.includes(before) ? before : home), true);
    night();
  }

  // one section per page, in the person's order. The built-in ones are always there (hidden when off); their own pages
  // come and go. A section is only moved when its place changed: moving one resets its scrolling.
  function syncPages(list) {
    const secs = {}, want = [];
    for (const s of strip.children) secs[s.dataset.page] = s;
    for (const p of list) {
      let s = secs[p.id];
      if (!s && p.custom) { s = document.createElement('section'); s.className = 'pg cp'; s.dataset.page = p.id; wireKeys(s); }
      if (s && !want.includes(s)) { want.push(s); s.hidden = p.enabled === false; }
    }
    for (const id in secs) if (!want.includes(secs[id])) { if (secs[id].classList.contains('cp')) secs[id].remove(); else want.push(secs[id]); }
    want.forEach((s, i) => { if (strip.children[i] !== s) strip.insertBefore(s, strip.children[i] || null); });
    shown = want.filter((s) => !s.hidden).map((s) => s.dataset.page);
    if (!shown.length) { secs.apps.hidden = false; shown = ['apps']; }
  }

  let pw = 0; // the strip's width when it last settled on a page
  function goTo(id, instant) {
    const i = Math.max(0, shown.indexOf(id));
    cur = i;
    pw = strip.clientWidth;
    strip.scrollTo({ left: i * pw, behavior: instant ? 'instant' : 'smooth' });
    showMark();
  }
  // the screen turned or the window changed size: stay on the same page (the old scroll offset points elsewhere now)
  function resnap() {
    if (!strip || !strip.clientWidth) return;
    pw = strip.clientWidth;
    if (Math.abs(strip.scrollLeft - cur * pw) > 1) strip.scrollTo({ left: cur * pw, behavior: 'instant' });
    keyGrid();
    if (mydock.ui.fitTiles) mydock.ui.fitTiles();
  }
  function showMark() {
    const ds = marksEl.children;
    for (let i = 0; i < ds.length; i++) ds[i].classList.toggle('on', i === cur);
  }
  let marksT = 0;
  function onScroll() {
    if (strip.clientWidth !== pw) { resnap(); return; } // a scroll caused by the resize, not by a finger
    const i = Math.round(strip.scrollLeft / Math.max(1, strip.clientWidth));
    if (i !== cur) { cur = i; showMark(); marksEl.classList.add('on'); clearTimeout(marksT); marksT = setTimeout(() => marksEl.classList.remove('on'), 1500); }
  }

  // ---------- Shortcuts ----------
  const esc = (s) => String(s == null ? '' : s).replace(/[&<>"]/g, (ch) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[ch]));
  function icon(name, cls) {
    const d = (ICONS && (ICONS[name] || ICONS.square)) || '';
    return '<svg class="' + (cls || '') + '" viewBox="0 0 24 24">' + d.split('|').map((p) => '<path d="' + p + '"/>').join('') + '</svg>';
  }
  // an app without an icon still gets a picture: one of these, always the same one for the same app
  const ANY = ['rocket', 'zap', 'compass', 'leaf', 'flame', 'target', 'package', 'puzzle', 'globe', 'flower-2', 'gamepad-2', 'coffee', 'sprout', 'umbrella', 'palette', 'lightbulb'];
  function anyIcon(seed) { let h = 7; for (const ch of String(seed || '')) h = (h * 31 + ch.codePointAt(0)) >>> 0; return ANY[h % ANY.length]; }
  const SOLID = new Set(['play', 'pause', 'skip-back', 'skip-forward', 'fast-forward']); // these read better filled
  let keySig = '';
  function renderKeys() {
    const sc = (cfg && cfg.shortcuts) || { columns: 4, keys: [] };
    const sig = JSON.stringify(sc);
    if (sig === keySig) return;
    keySig = sig;
    const keys = sc.keys || [];
    keyGrid();
    keysEl.innerHTML = keys.length ? keys.map((k) => keyHtml(k)).join('')
      : '<div class="empty">No shortcuts yet. Add some in MyDock’s Customise window on the __KIND__.</div>';
  }
  function keyHtml(k, style, cls) {
    const a = k.action || {}, t = a.type, hold = t === 'chrome' || t === 'vscode', src = keyImg(k), b = keyBundle(k);
    const sym = k.icon && k.icon !== 'square' && ICONS && ICONS[k.icon] ? k.icon : anyIcon(k.label || k.id);
    // what it shows, when the person chose: its icon, its name, the keys it presses (else the icon, and the name with look.names)
    const show = Array.isArray(k.show) && k.show.length ? k.show : null, on = (x) => !show || show.includes(x);
    const look = (show ? ' sh' + show.map((x) => ' sh-' + x).join('') : '') + (k.shape ? ' s-' + k.shape : '') + (k.fill ? ' fill' : '');
    if (k.fill) { const c = tint(k.color); style = (style ? style + ';' : '') + '--kc:' + c.c + ';--kci:' + c.ink; }
    const keys = a.keys && show && show.includes('keys') ? '<span class="k-keys">' + keysHtml(a.keys) + '</span>' : '';
    return '<div class="key' + (src ? ' img' : '') + look + (cls ? ' ' + cls : '') + '" data-id="' + esc(k.id) + '" data-t="' + esc(t) + '"' + (b ? ' data-b="' + esc(b) + '"' : '') +
      (a.page ? ' data-go="' + esc(a.page) + '"' : '') + (a.media ? ' data-m="' + esc(a.media) + '"' : '') + (a.hold ? ' data-h="1"' : t === 'keys' && REPEATS.test(String(a.keys || '').trim()) ? ' data-r="1"' : '') +
      (a.obs ? ' data-o="' + esc(a.obs) + '"' + (a.target ? ' data-tg="' + esc(a.target) + '"' : '') : '') +
      ' role="button" aria-label="' + esc(k.label || a.keys) + '"' + (style ? ' style="' + style + '"' : '') + '><div class="k-in">' +
      (on('icon') ? '<span class="k-pic">' + (src ? '<img class="k-app" alt="" decoding="async" draggable="false" src="' + esc(src) + '">' : '') + icon(sym, SOLID.has(sym) ? 'k-icon fl' : 'k-icon') + '</span>' : '') +
      (k.label && on('label') ? '<span class="k-label">' + esc(k.label) + '</span>' : '') + keys + '</div>' + (hold ? '<i class="k-hold"></i>' : '') + (b ? '<i class="k-on"></i>' : '') +
      (t === 'obs' ? '<i class="k-live"></i><i class="k-fill"></i><span class="k-hint">Hold to stop</span>' : '') + '</div>';
  }
  // a binding as this computer writes it: ⌘⇧P on a Mac, Ctrl+Shift+P on a PC; one cap per chord, waits left out
  const MAC = '__KIND__' === 'Mac';
  const KEYNAME = MAC ? { mod: '⌘', cmd: '⌘', ctrl: '⌃', alt: '⌥', shift: '⇧', enter: '↩', tab: '⇥', space: 'Space', esc: 'esc', backspace: '⌫', delete: '⌦',
      home: '↖', end: '↘', pageup: '⇞', pagedown: '⇟', up: '↑', down: '↓', left: '←', right: '→', insert: 'Ins' }
    : { mod: 'Ctrl', ctrl: 'Ctrl', alt: 'Alt', shift: 'Shift', cmd: 'Win', enter: 'Enter', tab: 'Tab', space: 'Space', esc: 'Esc', backspace: 'Backspace', delete: 'Del',
      home: 'Home', end: 'End', pageup: 'PgUp', pagedown: 'PgDn', up: '↑', down: '↓', left: '←', right: '→', insert: 'Ins' };
  const ARROW = { up: 'arrow-up', down: 'arrow-down', left: 'arrow-left', right: 'arrow-right' };
  // keys that go again while held, as on a keyboard; not a shortcut (a long press must not close ten tabs)
  const REPEATS = /^((ctrl|alt|shift|cmd|mod)\+)*(up|down|left|right|pageup|pagedown|backspace|delete)$/;
  const ORDER = MAC ? ['ctrl', 'alt', 'shift', 'cmd', 'mod'] : ['mod', 'ctrl', 'alt', 'shift', 'cmd']; // the order each one's menus write them in
  function keysHtml(binding) {
    return String(binding).split(' ').filter((s) => !/^\d+ms$/.test(s)).map((s) => {
      const p = s.split('+'), key = /^(mod|ctrl|alt|shift|cmd)$/.test(p[p.length - 1]) ? null : p.pop();
      const mods = ORDER.filter((m) => p.includes(m)).map((m) => KEYNAME[m]);
      if (!mods.length && ARROW[key]) return '<kbd class="ar">' + icon(ARROW[key]) + '</kbd>'; // an arrow alone: drawn, the ↑ of a font is tiny
      const kn = key == null ? [] : [KEYNAME[key] || key.toUpperCase()];
      // a long chord breaks after a +, in lines of even length: Ctrl+ / Shift+Z, not Ctrl+Sh…
      return '<kbd>' + [...new Set(mods)].concat(kn).map(esc).join(MAC ? '' : '+<wbr>') + '</kbd>';
    }).join('');
  }
  function keyGrid() {
    if (!keysEl) return;
    const sc = (cfg && cfg.shortcuts) || {}, n = (sc.keys || []).length, want = Math.max(1, sc.columns || 4);
    // the page's own box (its contents may not be laid out while it is off screen)
    const pg = keysEl.parentElement, cs = getComputedStyle(pg);
    const w = pg.clientWidth - parseFloat(cs.paddingLeft) - parseFloat(cs.paddingRight);
    const h = pg.clientHeight - parseFloat(cs.paddingTop) - parseFloat(cs.paddingBottom);
    let cols = want;
    if (n > 1 && w > 0 && h > w) {
      let best = Infinity;
      for (let c = 1; c <= want; c++) {
        const r = Math.ceil(n / c), off = Math.abs(Math.log((w / c) / (h / r) / 1.15));
        if (off < best - 1e-6) { best = off; cols = c; }
      }
    }
    const rows = Math.max(1, Math.ceil(n / cols)), tc = 'repeat(' + cols + ', minmax(0, 1fr))', tr = 'repeat(' + rows + ', minmax(0, 1fr))';
    if (keysEl.style.gridTemplateColumns !== tc) keysEl.style.gridTemplateColumns = tc;
    if (keysEl.style.gridTemplateRows !== tr) keysEl.style.gridTemplateRows = tr;
  }
  // a key shows the icon of the app it opens (the Mac draws it once; the phone keeps it); its symbol if the person chose that
  const KEY_APP = { chrome: 'com.google.Chrome', vscode: 'com.microsoft.VSCode' };
  function keyBundle(k) { const a = k.action || {}; return a.type === 'app' ? (a.bundle || '') : (KEY_APP[a.type] || ''); }
  function keyImg(k) {
    if (k.symbol) return '';
    const a = k.action || {}, b = keyBundle(k);
    if (b) return '/appicon?b=' + encodeURIComponent(b);
    if (a.type === 'app' && a.app) return '/appicon?a=' + encodeURIComponent(a.app);
    if (a.type === 'open' && a.path) return '/appicon?p=' + encodeURIComponent(a.path);
    return '';
  }
  // a bar under the key while its app is open, like the Dock
  function markOpen() {
    if (!strip) return;
    const d = push['open-apps'] && push['open-apps'].data, open = new Set((d && d.b) || []);
    for (const el of strip.querySelectorAll('.key[data-b]')) el.classList.toggle('open', open.has(el.dataset.b));
  }

  // an OBS key that is on: recording, streaming, paused, its scene showing, its input muted
  function obsOn(el) {
    const o = (push.obs && push.obs.data) || {}, d = el.dataset;
    switch (d.o) {
      case 'record': return !!(o.rec && o.rec.on);
      case 'pause': return !!(o.rec && o.rec.paused);
      case 'stream': return !!(o.stream && o.stream.on);
      case 'scene': return o.scene === d.tg;
      case 'mute': return !!(o.muted && o.muted[d.tg]);
    }
    return false;
  }
  function markObs() {
    if (!strip) return;
    for (const el of strip.querySelectorAll('.key[data-t="obs"]')) el.classList.toggle('live', obsOn(el));
  }
  // stopping a recording or a stream takes a hold, so a stray touch on a phone left on the desk cannot do it
  const obsHold = (el) => (el.dataset.o === 'record' || el.dataset.o === 'stream') && obsOn(el);

  const HOLD_MS = 500, MOVE_PX = 12;
  // one press per finger, so a key that holds (Shift, push to talk) works with other keys at the same time
  const presses = new Map();
  let press = null; // a finger on a key, for what only asks whether one is down
  const REPEAT_AFTER_MS = 400, REPEAT_MS = 75;
  const HOLD_AGAIN_MS = 10000; // a key held longer tells the computer it still is, before its 30 s safety lets go
  function keyDown(e) {
    const k = e.target.closest('.key');
    if (!k || presses.has(e.pointerId) || [...presses.values()].some((q) => q.k === k)) return;
    const p = press = { k, x: e.clientX, y: e.clientY, id: e.pointerId, held: false, t: 0 };
    presses.set(p.id, p);
    k.classList.add('down');
    if (!k.dataset.h) buzz(12); // felt as the finger lands, as on a keyboard (a key that holds buzzes below)
    if (k.dataset.h) { // its keys stay down until the finger lifts
      p.holding = true; buzz(12); mydock.hold(k.dataset.id, true);
      p.again = setInterval(() => mydock.hold(k.dataset.id, true), HOLD_AGAIN_MS);
      return;
    }
    if (k.dataset.r) { // held: again and again, after a moment
      p.t = setTimeout(() => {
        if (!presses.has(p.id)) return;
        p.held = true; buzz(8);
        const go = () => { buzz(6); mydock.run(k.dataset.id); }; // a light tick each time it goes
        mydock.run(k.dataset.id); p.again = setInterval(go, REPEAT_MS);
      }, REPEAT_AFTER_MS);
      return;
    }
    const t = k.dataset.t;
    if (t === 'chrome' || t === 'vscode') p.t = setTimeout(() => { if (!presses.has(p.id)) return; p.held = true; k.classList.remove('down'); buzz(25); openPicker(t); }, HOLD_MS);
    if (t === 'obs' && obsHold(k)) { // stopping takes a hold: the key fills, then it goes
      p.stop = true;
      k.classList.add('filling');
      p.t = setTimeout(() => { if (!presses.has(p.id)) return; p.held = true; k.classList.remove('down', 'filling'); buzz(30); mydock.run(k.dataset.id); }, 1000);
    }
  }
  function keyMove(e) {
    const p = presses.get(e.pointerId);
    if (p && !p.holding && Math.hypot(e.clientX - p.x, e.clientY - p.y) > MOVE_PX) keyEnd(p, false); // a held key stays held when the finger drifts
  }
  function keyEnd(p, ok) {
    if (!p || presses.get(p.id) !== p) return;
    presses.delete(p.id);
    press = presses.size ? [...presses.values()].pop() : null;
    clearTimeout(p.t); clearInterval(p.again);
    p.k.classList.remove('down', 'filling');
    if (p.holding) { mydock.hold(p.k.dataset.id, false); return; }
    if (ok && p.stop && !p.held) { p.k.classList.add('hinted'); clearTimeout(p.k._hn); p.k._hn = setTimeout(() => p.k.classList.remove('hinted'), 1400); return; }
    if (ok && !p.held) {
      p.k.classList.remove('ran'); void p.k.offsetWidth; p.k.classList.add('ran');
      const t = p.k.dataset.t;
      // a key can also move to another page or work the player: nothing for the Mac's own key runner
      if (t === 'page') { if (shown.includes(p.k.dataset.go)) goTo(p.k.dataset.go, false); }
      else if (t === 'media') { const n = MEDIA_ACT[p.k.dataset.m]; if (n) mydock.act('media', n); }
      else mydock.run(p.k.dataset.id);
    }
  }

  const MEDIA_ACT = { play: 1, next: 2, prev: 3, up: 4, down: 5, mute: 6 };
  // the page went away under a finger: let go of what it holds
  document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'hidden') for (const p of [...presses.values()]) keyEnd(p, false); });
  function wireKeys(el) {
    el.addEventListener('pointerdown', keyDown);
    el.addEventListener('pointermove', keyMove, { passive: true });
    el.addEventListener('pointerup', (e) => keyEnd(presses.get(e.pointerId), true));
    el.addEventListener('pointercancel', (e) => keyEnd(presses.get(e.pointerId), false));
    el.addEventListener('animationend', (e) => { if (e.animationName === 'ran') e.target.classList.remove('ran'); });
    el.addEventListener('contextmenu', (e) => e.preventDefault());
    el.addEventListener('error', (e) => { const k = e.target.closest && e.target.closest('.key'); if (k) k.classList.remove('img'); }, true); // no icon: the symbol
  }

  // ---------- picker popup ----------
  let pkKey = null, pkT = 0, pkTouched = false;
  const GLYPH = { folder: 'folder', remote: 'hard-drive' };
  function openPicker(t) {
    pkKey = t === 'chrome' ? 'picker-browser' : 'picker-vscode';
    mydock.act('pick', t === 'chrome' ? 3 : 4);
    renderPicker();
    pkTouched = false;
    pkEl.hidden = false;
    armPicker();
  }
  function armPicker() { clearTimeout(pkT); pkT = setTimeout(closePicker, 15000); }
  function closePicker() { clearTimeout(pkT); pkEl.hidden = true; pkKey = null; }
  function renderPicker() {
    if (!pkKey) return;
    const d = (push[pkKey] && push[pkKey].data) || {};
    pkEl.querySelector('.pk-hd b').textContent = d.title || (pkKey === 'picker-browser' ? 'Chrome profile' : 'Open in VS Code');
    const items = Array.isArray(d.items) ? d.items : [];
    pkEl.querySelector('.pk-list').innerHTML = items.length ? items.map((it) => {
      const av = it.icon ? '<img alt="" src="' + esc(it.icon) + '">' : it.glyph ? icon(GLYPH[it.glyph] || 'folder')
        : esc(String(it.label || '?').trim().charAt(0).toUpperCase());
      return '<div class="pk-it" data-v="' + (it.v | 0) + '"><div class="pk-av"' + (it.color && !it.icon ? ' style="background:' + esc(it.color) + '"' : '') + '>' + av + '</div>' +
        '<div class="pk-tx"><b>' + esc(it.label) + '</b>' + (it.sub ? '<span>' + esc(it.sub) + '</span>' : '') + '</div></div>';
    }).join('') : '<div class="pk-none">Loading…</div>';
  }

  // ---------- pushes the shell itself shows ----------
  let lockShift = 0, lockedAt = 0;
  function onPush(k) {
    if (!strip) return; // the Mac can answer before the page is ready: everything is drawn when it is
    if (!k || k === 'mac-lock') {
      const d = push['mac-lock'] && push['mac-lock'].data, on = !!(d && d.locked);
      if (lockEl.hidden === on) {
        lockEl.hidden = !on;
        clearInterval(lockShift);
        restEl.classList.toggle('lk', on);
        if (on) { closePicker(); lockedAt = Date.now(); lockShift = setInterval(shiftLock, 60000); }
        else if (k) { touched(); idle(); } // unlocked: the person is back, and so are the pages
      }
    }
    if (!k || k === 'open-apps') markOpen();
    if (!k || k === 'obs') markObs();
    if (pkKey && (!k || k === pkKey)) renderPicker();
  }
  function shiftLock() { // a few pixels every minute, so nothing stays in one place on the OLED for hours
    const lk = lockEl.firstChild;
    lk.style.transform = 'translate(' + Math.round(Math.random() * 40 - 20) + 'px,' + Math.round(Math.random() * 30 - 15) + 'px)';
  }
  let noteT = 0;
  function showNote(m) {
    if (!noteEl || (cfg && cfg.phone && cfg.phone.notifications === false)) return;
    const img = noteEl.querySelector('img');
    img.hidden = !m.icon;
    if (m.icon) img.src = m.icon;
    noteEl.querySelector('small').textContent = m.app || '';
    noteEl.querySelector('b').textContent = m.title || '';
    const sp = noteEl.querySelector('span');
    sp.textContent = (m.sub ? m.sub + ' — ' : '') + (m.text || '');
    noteEl.hidden = false;
    noteEl.style.animation = 'none'; void noteEl.offsetWidth; noteEl.style.animation = '';
    clearTimeout(noteT);
    noteT = setTimeout(() => { noteEl.hidden = true; }, (m.seconds || 3) * 1000);
  }

  // ---------- idle: back to the home page, then dim, then the rest clock; night brightness ----------
  let lastTouch = Date.now(), dimmed = false, resting = false;
  function touched() { lastTouch = Date.now(); }
  function idle() {
    if (PREVIEW || !cfg) return;
    const ph = cfg.phone || {}, quiet = Date.now() - lastTouch;
    if (ph.homeAfter > 0 && quiet > ph.homeAfter * 1000 && shown[cur] !== home && !press) { closePicker(); goTo(home, false); }
    const dim = ph.dimAfter > 0 && quiet > ph.dimAfter * 60000;
    if (dim !== dimmed) { dimmed = dim; dimEl.hidden = !dim; }
    // the clock comes after its own time, or a minute after the Mac was locked: the keys do nothing then anyway
    const locked = !lockEl.hidden && Date.now() - Math.max(lastTouch, lockedAt) > 60000;
    setRest(ph.restAfter > 0 && (locked || quiet > ph.restAfter * 60000));
    if (quiet > 2000 && !press) walk();
  }
  let underT = 0;
  function setRest(on, x, y) {
    if (on === resting) return;
    resting = on;
    clearTimeout(underT);
    if (on) { clock.start(); underT = setTimeout(() => { strip.style.visibility = 'hidden'; }, 1500); } // nobody sees the pages: nothing to draw there
    else { strip.style.visibility = ''; clock.stop(x, y); }
    if (NATIVE && NATIVE.rest) try { NATIVE.rest(on); } catch (e) {} // the Android app's corner label goes with the pages
    if (!on) emit(); // what came in meanwhile was not drawn
  }

  // OLED care: the whole picture, and the Android app's corner label with it, takes one step of a point every minute, row by row
  // through a field of 11 x 9 places and back. Too slow to see, and no edge or letter wears the same pixels all day.
  // The place follows from the time alone, so it goes on where it was after a reload.
  let walked = '';
  function walk() {
    let x = 0, y = 0;
    if (cfg.phone.shift !== false) {
      const n = 99, i = Math.floor(Date.now() / 60000) % (2 * n - 2), k = i < n ? i : 2 * n - 2 - i, row = Math.floor(k / 11), col = k % 11;
      x = (row % 2 ? 10 - col : col) - 5; y = row - 4;
    }
    if (walked === x + ',' + y) return;
    walked = x + ',' + y;
    strip.style.transform = x || y ? 'translate(' + x + 'px,' + y + 'px)' : '';
    if (NATIVE && NATIVE.shift) try { NATIVE.shift(x, y); } catch (e) {}
  }

  // ---------- the rest clock ----------
  // Two of them (phone.clock). "simple": the time and the day in thin letters, which fade out and come back somewhere else every minute.
  // "bats", the Bat theme:
  // The time is one clean line in the dark, and seven dark bats, each of its own colour, fly around it. Every 20 seconds the next one
  // swoops to its place and calls: the ring of its call runs over the screen, the clock takes its colour where it passes, and is pushed
  // away by it. On the minute a whole flock rushes by, and the ring turns the old time into the new one. The caller always sits on
  // the far side from where there is room, so the clock keeps crossing the screen and never ends up stuck in a corner.
  // Made for an OLED: 1 to 2% of the pixels are lit and nothing keeps its place. All of it follows from the time alone.
  const clock = (() => {
    const FLOCK = 70, EVERY = 20, RING = 3.6, AFTER = 5.4, SWOOP = 3; // seconds: between calls, a ring's way over the screen, until the clock is still again, a bat's way to its place
    // blood, venom, hex, rust, swamp, wine, pumpkin
    const DARK = [[150, 8, 22], [50, 88, 20], [74, 32, 112], [126, 42, 10], [8, 80, 68], [104, 12, 56], [130, 74, 6]];
    // each digit's strokes, in a box of 10 x 16
    const DIGIT = ['2,0 8,0 10,2 10,14 8,16 2,16 0,14 0,2 2,0', '2,3 5,0 5,16;2,16 8,16', '0,2 2,0 8,0 10,2 10,6 8,8 2,8 0,10 0,16 10,16', '0,2 2,0 8,0 10,2 10,6 8,8 10,10 10,14 8,16 2,16 0,14;3,8 8,8',
      '0,0 0,6 2,8 10,8;10,0 10,16', '10,0 0,0 0,7 8,7 10,9 10,14 8,16 2,16 0,14', '9,0 2,0 0,2 0,14 2,16 8,16 10,14 10,9 8,7 0,7', '0,0 10,0 10,3 4,10 4,16',
      '2,8 0,6 0,2 2,0 8,0 10,2 10,6 8,8 10,10 10,14 8,16 2,16 0,14 0,10 2,8 8,8', '1,16 8,16 10,14 10,2 8,0 2,0 0,2 0,7 2,9 10,9'].map((d) => d.split(';').map((l) => l.split(' ').map((q) => q.split(',').map(Number))));
    let g, W = 0, H = 0, T = 0, off = 0, minute = -1, since = 0, outAt = 0, outX = 0, outY = 0, old = null, cur = null, U = 1, acc = [242, 237, 228], style = 'simple';
    const h12 = (() => { try { return !!new Intl.DateTimeFormat([], { hour: 'numeric' }).resolvedOptions().hour12; } catch (e) { return false; } })();
    const calm = window.matchMedia && matchMedia('(prefers-reduced-motion: reduce)').matches;
    // numbers from 0 to 1 that never bunch up (a Halton sequence): the clock's places, and what makes one bat unlike the next
    const spread = (i, b) => { let f = 1, r = 0; while (i > 0) { f /= b; r += f * (i % b); i = Math.floor(i / b); } return r; };
    const clamp = (v) => Math.max(0, Math.min(1, v));

    // the time at this minute as line segments around its own middle
    function write(m) {
      const d = new Date(m * 60000), hr = h12 ? d.getHours() % 12 || 12 : d.getHours(), tall = H > W;
      const a = h12 ? String(hr) : String(hr).padStart(2, '0'), b = String(d.getMinutes()).padStart(2, '0'), wa = a.length * 14 - 4;
      const w = tall ? 24 : wa + 34, h = tall ? 37 : 16, segs = []; // upright, the minutes go under the hours
      const line = (pts, ox, oy) => {
        const q = pts.map((z) => [(ox + z[0] - w / 2) * U, (oy + z[1] - h / 2) * U]);
        for (let i = 1; i < q.length; i++) segs.push({ a: q[i - 1], b: q[i], pen: i === 1 });
      };
      const row = (s, ox, oy) => { for (const c of s) { for (const l of DIGIT[+c]) line(l, ox, oy); ox += 14; } };
      row(a, tall ? (24 - wa) / 2 : 0, 0);
      for (const c of tall ? [[8, 18.5], [15, 18.5]] : [[wa + 5, 4.5], [wa + 5, 10.5]]) line(tall ? [[0, 0], [1, 0]] : [[0, 0], [0, 1]], c[0], c[1]);
      row(b, tall ? 0 : wa + 10, tall ? 21 : 0);
      return { segs, w: w * U / 2 + 14, h: h * U / 2 + 14,
        s: d.toLocaleDateString([], { weekday: 'short' }).toUpperCase() + ' // ' + d.toLocaleDateString([], { day: 'numeric', month: 'short' }).toUpperCase() };
    }
    // where the clock's middle is after the k-th call: spread evenly over all the room there is
    function spot(k) {
      const tall = H > W, w = (tall ? 12 : 29) * U + 26, h = (tall ? 18.5 : 8) * U + 24, i = (k % 4096 + 4096) % 4096 + 1;
      return [w + spread(i, 2) * Math.max(0, W - 2 * w), h + spread(i, 3) * Math.max(0, H - 2 * h - 26)];
    }
    // where the k-th call comes from: behind the clock as seen from where it is to go. A flock calls from the very edge
    function caller(k) {
      const a = spot(k - 1), b = spot(k), l = Math.hypot(b[0] - a[0], b[1] - a[1]) || 1, x = (b[0] - a[0]) / l, y = (b[1] - a[1]) / l;
      const room = Math.min(x > 0 ? a[0] / x : x < 0 ? (W - a[0]) / -x : 1e9, y > 0 ? a[1] / y : y < 0 ? (H - a[1]) / -y : 1e9) * (k % 3 ? .82 : 1);
      return { at: [a[0] - x * room, a[1] - y * room], room, x, y, d: x < 0 ? -1 : 1 };
    }
    // how far a ring is after so many seconds, and the clock's place: it starts to move when the ring reaches it
    const reach = (sec) => Math.hypot(W, H) * 1.05 * (1 - Math.pow(1 - clamp(sec / RING), 1.6));
    function pushed(k, age) {
      const a = spot(k - 1), b = spot(k), c = caller(k);
      const hit = RING * (1 - Math.pow(1 - clamp(c.room * .6 / Math.hypot(W, H)), 1 / 1.6)), q = clamp((age - hit) / 3), e = 1 - Math.pow(1 - q, 3);
      const shake = age > hit ? 3 * Math.sin((age - hit) * 24) * Math.exp((hit - age) * 2.6) : 0;
      return [a[0] + (b[0] - a[0]) * e + c.x * shake, a[1] + (b[1] - a[1]) * e + c.y * shake];
    }
    function stroke(t, x, y) {
      g.beginPath();
      for (const q of t.segs) { if (q.pen) g.moveTo(q.a[0] + x, q.a[1] + y); g.lineTo(q.b[0] + x, q.b[1] + y); }
      g.stroke();
    }
    // a call's colour, and what the clock keeps of it: light enough to read
    const dark = (k) => DARK[(k % DARK.length + DARK.length) % DARK.length];
    const mix = (a, b, f) => a.map((v, i) => Math.round(v + (b[i] - v) * f));
    const kept = (k) => mix(dark(k), acc, .42);
    const shade = (k) => mix(dark(k), [46, 42, 44], .7); // the other bats: shadows, with a trace of their colour
    const css = (c, a) => 'rgba(' + c.join(',') + ',' + (a == null ? 1 : a) + ')';
    // a call that has come this far: three thin rings
    function rings(c, far, col, a) {
      g.lineWidth = 1.3; g.strokeStyle = css(mix(col, [255, 255, 255], .18));
      for (let k = 0; k < 3; k++) if (far > k * 13 + 1) { g.globalAlpha = Math.min(1, a * [.8, .45, .2][k]); g.beginPath(); g.arc(c[0], c[1], far - k * 13, 0, 6.3); g.stroke(); }
    }
    // how much the i-th bat is the caller now, 0 to 1: it comes to its place before its call, and leaves after it
    const called = (i, k, age) => { const w = (dark(k) === DARK[i] ? clamp(1 - age / SWOOP) : 0) + (dark(k + 1) === DARK[i] ? clamp(1 - (EVERY - age) / SWOOP) : 0); return w * w * (3 - 2 * w); };
    // where the i-th bat is: on its own round of the whole screen, or where it calls from
    function place(i, sec) {
      const k = Math.floor(sec / EVERY), age = sec - k * EVERY, q = sec * (.15 + .09 * spread(i + 1, 2)) + i * 2.4, w = called(i, k, age);
      const x = W * (.5 + .47 * Math.sin(q)), y = H * (.5 + .44 * Math.sin(q * 1.37 + i)) + 4 * Math.sin(sec * 3.8 + i);
      if (!w) return [x, y, 0];
      const c = caller(dark(k) === DARK[i] && age < EVERY / 2 ? k : k + 1).at;
      return [x + (c[0] - x) * w, y + (c[1] - y) * w, w];
    }
    // one bat, r = half its span; flap: 1 = wings up, -1 = wings down
    const WING = [[.1, -.34, 0], [.2, -.12, 0], [.55, -.18, .42], [1, 0, .62], [.74, .16, .34], [.52, .08, .2], [.3, .3, .06]];
    function bat(x, y, r, flap, tilt) {
      const c = Math.cos(tilt) * r, s = Math.sin(tilt) * r, wide = 1 - .22 * Math.abs(flap);
      const to = (px, py, first) => { const X = x + px * c - py * s, Y = y + px * s + py * c; if (first) g.moveTo(X, Y); else g.lineTo(X, Y); };
      g.beginPath();
      to(0, -.16, true);
      for (const w of WING) to(w[0] * wide, w[1] - w[2] * flap);
      to(0, .46);
      for (let k = WING.length - 1; k >= 0; k--) to(-WING[k][0] * wide, WING[k][1] - WING[k][2] * flap);
      g.fill();
    }
    function size() {
      const r = Math.min(3, window.devicePixelRatio || 1);
      W = window.innerWidth; H = window.innerHeight;
      restEl.width = Math.round(W * r); restEl.height = Math.round(H * r);
      g = restEl.getContext('2d');
      g.setTransform(r, 0, 0, r, 0, 0);
      g.lineJoin = g.lineCap = 'round';
      U = H > W ? Math.min(W * .5 / 24, H * .4 / 37) : Math.min(W * .54 / 58, H * .36 / 16);
      cur = write(minute); old = null;
    }
    function simple() {
      T = 0;
      const real = Date.now(), now = real + off, m = Math.floor(now / 60000), d = new Date(m * 60000), into = now % 60000 / 1000, gone = outAt ? (real - outAt) / 300 : 0;
      if (gone >= 1) { restEl.hidden = true; restEl.classList.remove('out'); outAt = 0; return; }
      const up = Math.min(into, (real - since) / 1000) / 1.4, a = (calm ? 1 : Math.min(clamp(up), clamp((60 - into) / 1.1))) * (1 - gone) * (bright !== null && bright >= 0 ? 1.5 : 1);
      const px = Math.min(W * .27, H * .36), font = (w, n) => w + ' ' + n + 'px Roboto, "Segoe UI", system-ui, sans-serif';
      const time = d.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }).replace(/\s?[AP]M$/i, ''), day = d.toLocaleDateString([], { weekday: 'long', day: 'numeric', month: 'long' });
      g.clearRect(0, 0, W, H);
      g.font = font(300, px);
      const w = g.measureText(time).width, i = m % 4096 + 1, x = 24 + spread(i, 2) * Math.max(0, W - w - 48), y = 20 + spread(i, 3) * Math.max(0, H - px * .74 - 76);
      g.fillStyle = css(acc);
      g.globalAlpha = Math.min(1, .62 * a); g.fillText(time, x, y + px * .74);
      g.font = font(400, 16); g.textAlign = 'center';
      g.globalAlpha = Math.min(1, .42 * a); g.fillText(day, x + w / 2, y + px * .74 + 34);
      g.textAlign = 'left';
      // only the fades move: the rest of the minute nothing is drawn at all
      T = -setTimeout(frame, !calm && (outAt || up < 1 || into > 58.8) ? 33 : Math.max(33, (calm ? 60 : 58.9) * 1000 - into * 1000));
    }
    const frame = () => (style === 'bats' ? bats : simple)();
    function bats() {
      T = 0;
      const real = Date.now(), now = real + off, m = Math.floor(now / 60000), sec = Math.floor(now % 60000 / 1000);
      const gone = outAt ? (real - outAt) / 650 : 0, fresh = calm ? 1e9 : (real - since) / 1000;
      if (gone >= 1) { restEl.hidden = true; restEl.classList.remove('out'); outAt = 0; return; }
      if (m !== minute && !outAt) { minute = m; old = cur; cur = write(m); }
      const k = Math.floor(now / 1000 / EVERY), age = calm ? 1e9 : now / 1000 - k * EVERY, night = bright !== null && bright >= 0 ? 1.5 : 1;
      if (age > RING) old = null;
      const p = pushed(k, age), x = p[0] + 5 * Math.sin(now / 21000), y = p[1] + 4 * Math.sin(now / 27000 + 1);
      g.clearRect(0, 0, W, H);

      // the clock's colour, by distance from the call: what it was outside the ring, bright at the ring, what it becomes inside it
      const lv = Math.min(1, (.8 + .06 * Math.sin(now / 2600)) * night), start = fresh < RING * .6, col = outAt ? dark(k + 1) : dark(k);
      let c = null, far = 0, inside = css(kept(k), lv), before = null;
      if (outAt) { c = [outX, outY]; far = reach(gone * RING); inside = css(col, 0); }        // a touch: its ring takes the clock away
      else if (start) { c = [W / 2, H / 2]; far = reach(fresh / .6); }                        // the first ring shows it
      else if (age < RING) { c = caller(k).at; far = reach(age); }
      if (c) {
        const hot = css(mix(col, [255, 255, 255], .25)), was = outAt ? kept(k) : kept(k - 1), r = far + 2;
        const paint = (into, at, out) => { const q = g.createRadialGradient(c[0], c[1], 0, c[0], c[1], r); q.addColorStop(0, into); q.addColorStop(clamp((far - 190) / r), into); q.addColorStop(clamp(far / r), at); q.addColorStop(1, out); return q; };
        const none = css(col, 0), outside = start ? none : css(was, lv);
        before = old ? paint(none, none, outside) : null;
        inside = paint(inside, hot, old ? none : outside);
      }
      const clockAt = (t, style) => {
        g.globalAlpha = 1; g.lineWidth = 2.6; g.strokeStyle = g.fillStyle = style;
        stroke(t, x, y);
        // four corners around it, the day, and the seconds in bits
        const l = x - t.w, r = x + t.w, u = y - t.h, b = y + t.h;
        g.globalAlpha = .55; g.lineWidth = 1;
        g.beginPath();
        for (const [cx, cy, sx, sy] of [[l, u, 12, 12], [r, u, -12, 12], [l, b, 12, -12], [r, b, -12, -12]]) { g.moveTo(cx + sx, cy); g.lineTo(cx, cy); g.lineTo(cx, cy + sy); }
        g.stroke();
        g.font = '600 12px ui-monospace, "Roboto Mono", Menlo, Consolas, monospace';
        g.globalAlpha = .7; g.fillText(t.s, l, b + 18);
        for (let i = 0; i < 6; i++) { g.globalAlpha = sec >> (5 - i) & 1 ? 1 : .22; g.fillRect(r - (6 - i) * 11 + 4, b + 10, 7, 7); }
      };
      if (before) clockAt(old, before);
      clockAt(cur, inside);
      if (c) rings(c, far, col, (outAt ? 1 - gone : 1 - Math.pow(far / reach(RING), 3)) * night);

      // the bats
      const fly = (i, c, bx, by, r, a, flap, tilt) => {
        if (outAt) { // off, away from the finger
          const vx = bx - outX, vy = by - outY, l = Math.hypot(vx, vy) || 1, e = gone * (2 - gone);
          bx += vx / l * 420 * e; by += vy / l * 420 * e; a *= 1 - gone; r += 4 * e; flap = Math.sin(real / 45 + i * 1.9); tilt = .4 * vx / l;
        }
        if (bx < -40 || bx > W + 40 || by < -40 || by > H + 40) return;
        g.globalAlpha = Math.min(1, a * night); g.fillStyle = css(c); bat(bx, by, r, flap, tilt);
      };
      // the seven that stay; the one that calls is bigger and shows its colour
      if (!calm) for (let i = 0; i < DARK.length; i++) {
        const s = now / 1000, q = place(i, s), z = place(i, s + .06), glide = !q[2] && Math.sin(s * .9 + i) > .5;
        fly(i, mix(shade(i), DARK[i], .45 + .55 * q[2]), q[0], q[1], 13 + 6 * spread(i + 1, 3) + 5 * q[2], 1, glide ? .25 : Math.sin(real / 80 + i * 1.9), Math.max(-.5, Math.min(.5, (z[1] - q[1]) * .1)) * (z[0] < q[0] ? -1 : 1));
      }
      // the flock on the minute, and when the clock comes up: it crosses the way its call pushes
      const t = fresh < RING ? fresh : k % 3 === 0 ? age : 1e9, rush = t < RING;
      if (rush && !outAt) for (let i = 0; i < FLOCK; i++) {
        const f = spread(i + 1, 2), v = spread(i + 1, 3), d = caller(k).d, q = (t - f * 1.5) / (1.4 + .7 * v);
        if (q <= 0 || q >= 1) continue;
        const big = v * v;
        fly(i, shade(i), W / 2 + d * (q - .5) * (W + 120), H * (.5 + .9 * (spread(i + 1, 5) - .5)) + H * .16 * Math.sin(q * 5 + m + v * 2), 5 + 14 * big, .6 + .4 * big, Math.sin(real / 48 + i * 1.9), .3 * d * Math.cos(q * 5 + m + v * 2));
      }

      // smooth while the flock goes by, 30 pictures a second around a call, 20 for the few that fly around in between
      const left = calm ? 1000 - now % 1000 : age < AFTER || EVERY - age < SWOOP ? 33 : 50;
      T = rush || outAt ? requestAnimationFrame(frame) : -setTimeout(frame, left);
    }
    const halt = () => { if (T > 0) cancelAnimationFrame(T); else if (T < 0) clearTimeout(-T); T = 0; };
    window.addEventListener('resize', () => { if (restEl && !restEl.hidden && minute >= 0) { halt(); size(); frame(); } });
    return {
      // show = in Customise: begin just before the minute turns, to see them fly
      start(show) {
        halt();
        const now = Date.now();
        off = show ? -(now % 60000) - 5000 : 0;
        style = (cfg && cfg.phone && cfg.phone.clock) || 'simple';
        outAt = 0; since = now; minute = Math.floor((now + off) / 60000);
        const c = (tint(cfg && cfg.look && cfg.look.accent).lit.match(/\d+/g) || []).map(Number);
        if (c.length === 3) acc = c;
        restEl.classList.remove('out'); restEl.hidden = false;
        size();
        frame();
      },
      stop(x, y) {
        if (restEl.hidden || outAt) return;
        halt();
        if (calm) { restEl.hidden = true; return; }
        outX = x == null ? W / 2 : x; outY = y == null ? H / 2 : y; outAt = Date.now();
        restEl.classList.add('out');
        frame();
      },
    };
  })();  let bright = null;
  function night() {
    if (!NATIVE || !cfg) return;
    const n = (cfg.phone && cfg.phone.evening) || {};
    let want = -1;
    if (n.on) {
      const m = (s) => { const p = String(s || '0:0').split(':'); return (+p[0]) * 60 + (+p[1] || 0); };
      const d = new Date(), now = d.getHours() * 60 + d.getMinutes(), a = m(n.from), b = m(n.to);
      if (a < b ? now >= a && now < b : now >= a || now < b) want = Math.max(0.01, +n.light || 0.04);
    }
    if (want !== bright) { bright = want; try { NATIVE.setBrightness(want); } catch (e) {} }
  }

  // ---------- start ----------
  document.addEventListener('DOMContentLoaded', () => {
    strip = document.getElementById('strip');
    keysEl = document.getElementById('keys');
    marksEl = document.getElementById('marks');
    offEl = document.getElementById('off');
    dimEl = document.getElementById('dim');
    restEl = document.getElementById('rest');
    lockEl = document.getElementById('lock');
    noteEl = document.getElementById('note');
    pkEl = document.getElementById('pk');

    strip.addEventListener('scroll', onScroll, { passive: true });
    window.addEventListener('resize', resnap);
    if ('ResizeObserver' in window) new ResizeObserver(resnap).observe(strip);
    wireKeys(keysEl);
    // the finger that held the key is still down when the list opens: lifting it must not choose what is under it
    pkEl.addEventListener('pointerdown', () => { pkTouched = true; });
    pkEl.addEventListener('click', (e) => {
      if (!pkTouched) return;
      armPicker();
      const it = e.target.closest('.pk-it');
      if (it) { buzz(12); mydock.act('pick', +it.dataset.v); closePicker(); return; }
      if (e.target === pkEl || e.target.closest('.pk-x')) closePicker();
    });
    noteEl.addEventListener('click', () => { noteEl.hidden = true; });
    let hintT = 0;
    lockEl.addEventListener('pointerdown', (e) => {
      e.preventDefault(); e.stopPropagation();
      lockEl.classList.add('hint'); clearTimeout(hintT); hintT = setTimeout(() => lockEl.classList.remove('hint'), 2500);
    });
    // the first touch on a dimmed screen only wakes it
    dimEl.addEventListener('pointerdown', (e) => { e.preventDefault(); e.stopPropagation(); touched(); dimmed = false; dimEl.hidden = true; });
    // so does the first touch on the rest clock
    restEl.addEventListener('pointerdown', (e) => {
      e.preventDefault(); e.stopPropagation(); touched();
      dimmed = false; dimEl.hidden = true;
      if (PREVIEW) clock.stop(e.clientX, e.clientY); else setRest(false, e.clientX, e.clientY);
    });
    if (NATIVE && NATIVE.rest) try { NATIVE.rest(false); } catch (e) {}
    document.addEventListener('pointerdown', touched, { capture: true, passive: true });
    document.addEventListener('contextmenu', (e) => e.preventDefault());

    if (cfg) { const c = cfg; cfg = null; applyConfig(c); }
    onPush();
    setInterval(idle, 5000);
    setInterval(night, 60000);

    if (PREVIEW) {
      // the Customise window shows unsaved changes here
      let restT = 0;
      window.addEventListener('message', (e) => {
        if (e.origin !== location.origin || !e.data) return;
        if (e.data.t === 'config') { if ('tablet' in e.data) TABLET = !!e.data.tablet; applyConfig(e.data.config); }
        if (e.data.t === 'page') goTo(e.data.id, false);
        if (e.data.t === 'rest') { clearTimeout(restT); clock.start(true); restT = setTimeout(() => clock.stop(), 32000); }
      });
    }
  });
  connect();
})();
