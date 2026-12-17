// MyDock on the phone: one live stream from the Mac (Server-Sent Events), the pages side by side: Shortcuts, Running apps,
// Clipboard and Media, plus the pages the person made in Customise (their tiles are drawn by tiles.html).
(() => {
  'use strict';
  const UI = '__UI__';
  const ICONS = /*ICONS*/null;
  const PREVIEW = /[?&]preview=1/.test(location.search);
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
  const post = (u) => fetch(u, { method: 'POST', keepalive: true }).catch(() => {});
  window.mydock = {
    on(ev, cb) {
      if (ev === 'push') { subs.push(cb); if (Object.keys(push).length) emit(); }
      if (ev === 'config') { cfgSubs.push(cb); if (cfg && strip) cb(cfg); }
    },
    // in the Customise preview, only "the page is on screen" and list refreshes go to the Mac
    act(kind, n) { if (PREVIEW && !(n === 9 || (kind === 'pick' && (n === 3 || n === 4)))) return; if (n === 9) asked[kind] = Date.now(); post('/api/act/' + kind + '?n=' + (n | 0)); },
    run(id) { if (!PREVIEW) post('/api/press?k=' + encodeURIComponent(id)); },
    ui: {},                // drawing helpers the pages share
    preview: PREVIEW,
    buzz: (ms) => buzz(ms),
    icon: (name, cls) => icon(name, cls),
    anyIcon: (seed) => anyIcon(seed),
    keyHtml: (k, style, cls) => keyHtml(k, style, cls),
    tint: (hex) => tint(hex),
    // the Mac's lock cover is over every page: nothing under it needs drawing
    covered() { return !!lockEl && !lockEl.hidden; },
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
  let strip, keysEl, marksEl, offEl, dimEl, lockEl, noteEl, pkEl;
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
    return '<div class="key' + (src ? ' img' : '') + (cls ? ' ' + cls : '') + '" data-id="' + esc(k.id) + '" data-t="' + esc(t) + '"' + (b ? ' data-b="' + esc(b) + '"' : '') +
      (a.page ? ' data-go="' + esc(a.page) + '"' : '') + (a.media ? ' data-m="' + esc(a.media) + '"' : '') + ' role="button" aria-label="' + esc(k.label) + '"' + (style ? ' style="' + style + '"' : '') + '><div class="k-in"><span class="k-pic">' +
      (src ? '<img class="k-app" alt="" decoding="async" draggable="false" src="' + esc(src) + '">' : '') + icon(sym, SOLID.has(sym) ? 'k-icon fl' : 'k-icon') + '</span>' +
      (k.label ? '<span class="k-label">' + esc(k.label) + '</span>' : '') + '</div>' + (hold ? '<i class="k-hold"></i>' : '') + (b ? '<i class="k-on"></i>' : '') + '</div>';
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

  const HOLD_MS = 500, MOVE_PX = 12;
  let press = null;
  function keyDown(e) {
    const k = e.target.closest('.key');
    if (!k || press) return;
    press = { k, x: e.clientX, y: e.clientY, id: e.pointerId, held: false, t: 0 };
    k.classList.add('down');
    const t = k.dataset.t;
    if (t === 'chrome' || t === 'vscode') press.t = setTimeout(() => { if (!press) return; press.held = true; k.classList.remove('down'); buzz(25); openPicker(t); }, HOLD_MS);
  }
  function keyMove(e) {
    if (press && e.pointerId === press.id && Math.hypot(e.clientX - press.x, e.clientY - press.y) > MOVE_PX) keyEnd(false);
  }
  function keyEnd(ok) {
    if (!press) return;
    const p = press;
    press = null;
    clearTimeout(p.t);
    p.k.classList.remove('down');
    if (ok && !p.held) {
      buzz(12);
      p.k.classList.remove('ran'); void p.k.offsetWidth; p.k.classList.add('ran');
      const t = p.k.dataset.t;
      // a key can also move to another page or work the player: nothing for the Mac's own key runner
      if (t === 'page') { if (shown.includes(p.k.dataset.go)) goTo(p.k.dataset.go, false); }
      else if (t === 'media') { const n = MEDIA_ACT[p.k.dataset.m]; if (n) mydock.act('media', n); }
      else mydock.run(p.k.dataset.id);
    }
  }

  const MEDIA_ACT = { play: 1, next: 2, prev: 3, up: 4, down: 5, mute: 6 };
  function wireKeys(el) {
    el.addEventListener('pointerdown', keyDown);
    el.addEventListener('pointermove', keyMove, { passive: true });
    el.addEventListener('pointerup', (e) => { if (press && e.pointerId === press.id) keyEnd(true); });
    el.addEventListener('pointercancel', (e) => { if (press && e.pointerId === press.id) keyEnd(false); });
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
  let lockT = 0, lockShift = 0;
  function onPush(k) {
    if (!strip) return; // the Mac can answer before the page is ready: everything is drawn when it is
    if (!k || k === 'mac-lock') {
      const d = push['mac-lock'] && push['mac-lock'].data, on = !!(d && d.locked);
      if (lockEl.hidden === on) {
        lockEl.hidden = !on;
        clearInterval(lockShift);
        if (on) { closePicker(); lockShift = setInterval(shiftLock, 60000); }
      }
    }
    if (!k || k === 'open-apps') markOpen();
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

  // ---------- idle: back to the home page, then dim; night brightness ----------
  let lastTouch = Date.now(), dimmed = false;
  function touched() { lastTouch = Date.now(); }
  function idle() {
    if (PREVIEW || !cfg) return;
    const ph = cfg.phone || {}, quiet = Date.now() - lastTouch;
    if (ph.homeAfter > 0 && quiet > ph.homeAfter * 1000 && shown[cur] !== home && !press) { closePicker(); goTo(home, false); }
    const dim = ph.dimAfter > 0 && quiet > ph.dimAfter * 60000;
    if (dim !== dimmed) { dimmed = dim; dimEl.hidden = !dim; }
  }
  let bright = null;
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
    document.addEventListener('pointerdown', touched, { capture: true, passive: true });
    document.addEventListener('contextmenu', (e) => e.preventDefault());

    if (cfg) { const c = cfg; cfg = null; applyConfig(c); }
    onPush();
    setInterval(idle, 5000);
    setInterval(night, 60000);

    if (PREVIEW) {
      // the Customise window shows unsaved changes here
      window.addEventListener('message', (e) => {
        if (e.origin !== location.origin || !e.data) return;
        if (e.data.t === 'config') applyConfig(e.data.config);
        if (e.data.t === 'page') goTo(e.data.id, false);
      });
    }
  });
  connect();
})();
