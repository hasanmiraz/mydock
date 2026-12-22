// MyDock on the phone: one full-screen page from the computer the person chose (a Mac or a Windows PC).
// The page comes through the USB cable (adb reverse tcp:8790) when that computer is at its other end, and otherwise over
// Wi-Fi if this phone is paired with it. Both are encrypted, and only that computer is accepted: its certificate is pinned
// (for the cable, adb brings it: CableKey). The phone never moves to another computer by itself: the label in the corner
// says which one it is on, and opens the list to switch (Switcher; the computers are kept in Computers).
// This app only holds the page, keeps it full screen, finds the computer, pairs with it, and lets the page
// set the brightness and vibrate.

package com.mydock.panel;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.res.Configuration;
import android.graphics.Color;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.net.http.SslError;
import android.net.nsd.NsdManager;
import android.net.nsd.NsdServiceInfo;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.Looper;
import android.os.VibrationEffect;
import android.os.Vibrator;
import android.os.VibratorManager;
import android.provider.Settings;
import android.text.InputType;
import android.util.TypedValue;
import android.view.Display;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.WindowManager;
import android.webkit.CookieManager;
import android.webkit.JavascriptInterface;
import android.webkit.RenderProcessGoneDetail;
import android.webkit.SslErrorHandler;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.Button;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.TextView;
import android.widget.Toast;
import android.window.OnBackInvokedDispatcher;

import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.util.ArrayDeque;
import java.util.HashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;

import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSocketFactory;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;

public class MainActivity extends Activity {
    static final int USB_PORT = 8790;
    static final String USB_HOME = "https://127.0.0.1:" + USB_PORT + "/";
    static final int LAN_PORT = 8791;
    static final String SERVICE = "_mydock._tcp";

    final Handler ui = new Handler(Looper.getMainLooper());
    HandlerThread probeThread;
    Handler probe;
    SharedPreferences prefs;
    Computers pcs;
    FrameLayout root;
    WebView web;
    LinearLayout waiting, btnRow;
    TextView waitText, note, who;
    View corner;
    Button switchBtn, scanBtn, wifiBtn, forgetBtn;
    Switcher sheet;
    boolean online = false;   // the page has loaded from the computer
    boolean resting = false;  // the page shows its rest clock: no label over it
    boolean resumed = false;
    boolean tried = false;    // the chosen computer was looked for at least once since the waiting screen came up
    int versionCode = 0;
    // where the page comes from: null = nowhere yet (waiting), "" = the USB cable, else the computer's Wi-Fi address
    volatile String via = null;
    volatile String on = null;      // the computer whose page is showing (its id)
    String base = "", pin = null;   // that page's address, and the only certificate accepted for it
    volatile String cableId = null; // the computer at the other end of the cable, when one answers there
    String cableSeen = null;        // the certificate it showed (probe thread)
    volatile int gen = 0;           // goes up when a search is over or no longer wanted: what it still finds is ignored

    @Override
    protected void onCreate(Bundle b) {
        super.onCreate(b);
        try { versionCode = (int) getPackageManager().getPackageInfo(getPackageName(), 0).getLongVersionCode(); } catch (Exception e) { }
        prefs = getSharedPreferences("mydock", MODE_PRIVATE);
        pcs = Computers.of(this);
        if (prefs.getString("device", null) == null) prefs.edit().putString("device", UUID.randomUUID().toString()).apply();

        getWindow().setDecorFitsSystemWindows(false);
        calmRefresh();
        root = new FrameLayout(this);
        root.setBackgroundColor(Color.BLACK);
        makeWaiting();
        setContentView(root);
        makeWeb();

        if (Build.VERSION.SDK_INT >= 33) {
            // the back gesture does nothing here: the panel is the only screen
            getOnBackInvokedDispatcher().registerOnBackInvokedCallback(OnBackInvokedDispatcher.PRIORITY_DEFAULT, () -> { });
        }

        probeThread = new HandlerThread("probe");
        probeThread.start();
        probe = new Handler(probeThread.getLooper());
        showWaiting();
    }

    /** The panel is mostly still: ask for the screen's 60 Hz mode (a 120 Hz phone otherwise draws scrolling
     *  and every small animation twice as often). Same resolution; the scanner screen is not affected. */
    void calmRefresh() {
        try {
            Display d = getDisplay();
            if (d == null) return;
            Display.Mode now = d.getMode(), best = null;
            for (Display.Mode m : d.getSupportedModes()) {
                if (m.getPhysicalWidth() != now.getPhysicalWidth() || m.getPhysicalHeight() != now.getPhysicalHeight()) continue;
                if (m.getRefreshRate() < 59f) continue;
                if (best == null || m.getRefreshRate() < best.getRefreshRate()) best = m;
            }
            // asked for even when the screen is at that rate already: it may sit at 60 Hz for now and go back up later
            WindowManager.LayoutParams lp = getWindow().getAttributes();
            if (best == null || lp.preferredDisplayModeId == best.getModeId()) return;
            lp.preferredDisplayModeId = best.getModeId();
            getWindow().setAttributes(lp);
        } catch (Exception e) { }
    }

    @Override
    public void onConfigurationChanged(Configuration c) {
        super.onConfigurationChanged(c);
        fitButtons(c);
        placeLabel(c);
        if (sheet != null) sheet.close();
    }

    /** Upright phone: the buttons go one under the other, the same width, instead of running off the sides. */
    void fitButtons(Configuration c) {
        if (btnRow == null) return;
        boolean narrow = c.screenWidthDp < 520;
        btnRow.setOrientation(narrow ? LinearLayout.VERTICAL : LinearLayout.HORIZONTAL);
        for (int i = 0; i < btnRow.getChildCount(); i++) {
            View v = btnRow.getChildAt(i);
            LinearLayout.LayoutParams p = (LinearLayout.LayoutParams) v.getLayoutParams();
            p.width = narrow ? Math.min(dp(280), dp(c.screenWidthDp) - dp(48)) : ViewGroup.LayoutParams.WRAP_CONTENT;
            if (narrow) p.setMargins(0, dp(5), 0, dp(5)); else p.setMargins(dp(6), 0, dp(6), 0);
            v.setLayoutParams(p);
        }
    }

    int dp(float v) { return (int) TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, getResources().getDisplayMetrics()); }

    void makeWaiting() {
        waiting = new LinearLayout(this);
        waiting.setOrientation(LinearLayout.VERTICAL);
        waiting.setGravity(Gravity.CENTER);
        waiting.setPadding(dp(24), 0, dp(24), 0);
        waitText = new TextView(this);
        waitText.setTextColor(0xFF9A9288);
        waitText.setTextSize(15);
        waitText.setGravity(Gravity.CENTER);
        waitText.setLineSpacing(0, 1.2f);
        waiting.addView(waitText);

        LinearLayout row = btnRow = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER);
        switchBtn = button("Switch computer", true);
        switchBtn.setOnClickListener(v -> {
            String c = cableId, want = pcs.chosen();
            if (c != null && !c.equals(want)) switchTo(c); else openSwitcher();
        });
        scanBtn = button("Scan QR code", true);
        scanBtn.setOnClickListener(v -> scan());
        wifiBtn = button("", false);
        wifiBtn.setOnClickListener(v -> startPair());
        LinearLayout.LayoutParams bp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, dp(46));
        bp.setMargins(dp(6), 0, dp(6), 0);
        row.addView(switchBtn, bp);
        row.addView(scanBtn, new LinearLayout.LayoutParams(bp));
        row.addView(wifiBtn, new LinearLayout.LayoutParams(bp));
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        lp.topMargin = dp(22);
        waiting.addView(row, lp);
        fitButtons(getResources().getConfiguration());

        note = new TextView(this);
        note.setTextColor(0xFFFFD257);
        note.setTextSize(13);
        note.setGravity(Gravity.CENTER);
        LinearLayout.LayoutParams np = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        np.topMargin = dp(14);
        waiting.addView(note, np);

        forgetBtn = new Button(this, null, android.R.attr.borderlessButtonStyle);
        forgetBtn.setAllCaps(false);
        forgetBtn.setTextSize(13);
        forgetBtn.setTextColor(0xFF9A9288);
        forgetBtn.setOnClickListener(v -> { Computers.Computer c = pcs.get(pcs.chosen()); if (c != null) confirmForget(c); });
        waiting.addView(forgetBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        root.addView(waiting, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
        makeLabel();
    }

    // ---------- the label in the corner: which computer this is; a tap opens the list ----------
    void makeLabel() {
        who = new TextView(this);
        who.setTextColor(0xFF9A9288);
        who.setTextSize(TypedValue.COMPLEX_UNIT_DIP, 10.5f); // it has to fit the page's margin whatever the font size
        who.setIncludeFontPadding(false);
        who.setGravity(Gravity.CENTER);
        who.setSingleLine(true);
        who.setEllipsize(android.text.TextUtils.TruncateAt.MIDDLE);
        who.setOnClickListener(v -> openSwitcher());
        corner = new View(this);
        corner.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        corner.setOnClickListener(v -> openSwitcher());
        root.addView(corner);
        root.addView(who);
        placeLabel(getResources().getConfiguration());
        showLabel();
    }

    /** In the margin every page leaves free (.pg in app.css): upright 36 at the top, on its side 18 along the bottom, where
     *  the 36 wide margin beside it takes the tap too. */
    void placeLabel(Configuration c) {
        if (who == null) return;
        boolean tall = c.orientation != Configuration.ORIENTATION_LANDSCAPE;
        FrameLayout.LayoutParams p = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, dp(tall ? 36 : 18), (tall ? Gravity.TOP : Gravity.BOTTOM) | Gravity.END);
        p.setMarginEnd(dp(tall ? 14 : 36));
        who.setMaxWidth(dp(tall ? c.screenWidthDp / 2f - 34 : 280)); // upright: clear of the camera hole in the middle
        who.setLayoutParams(p);
        corner.setLayoutParams(new FrameLayout.LayoutParams(dp(36), dp(tall ? 0 : 64), Gravity.BOTTOM | Gravity.END));
    }

    void showLabel() {
        Computers.Computer c = online && via != null ? pcs.get(on) : null;
        who.setVisibility(c == null || resting ? View.GONE : View.VISIBLE);
        corner.setVisibility(c == null || resting ? View.GONE : View.VISIBLE);
        if (c == null) return;
        String k = c.kind();
        String how = via.isEmpty() ? "USB" : "Wi‑Fi";
        who.setText((k.isEmpty() || c.title().contains(k) ? "" : k + " · ") + c.title() + " · " + how + "  ›");
        who.setContentDescription("Connected to " + c.title() + " by " + how + ". Switch computer");
    }

    void openSwitcher() {
        if (sheet != null || !resumed) return;
        startDiscovery();
        sheet = new Switcher(this);
    }

    void sheetClosed() {
        sheet = null;
        if (via != null) stopDiscovery();
        immersive();
    }

    /** The person chose a computer: leave the one on screen and look for that one, by cable or Wi-Fi. */
    void switchTo(String id) {
        pcs.choose(id);
        if (via != null && id.equals(on)) return;
        setNote("");
        showWaiting();
    }

    void scan() { setNote(""); startActivityForResult(new Intent(this, ScanActivity.class), 7); }

    Button button(String text, boolean main) {
        Button b = new Button(this);
        b.setText(text);
        b.setAllCaps(false);
        b.setTextSize(15);
        b.setTextColor(main ? 0xFF17120C : 0xFFD9D4CC);
        GradientDrawable bg = new GradientDrawable();
        bg.setColor(main ? 0xFFF2EDE4 : 0xFF2C2925);
        bg.setCornerRadius(dp(10));
        b.setBackground(bg);
        b.setPadding(dp(22), 0, dp(22), 0);
        return b;
    }

    void makeWeb() {
        web = new WebView(this);
        web.setBackgroundColor(Color.BLACK);
        web.setOverScrollMode(View.OVER_SCROLL_NEVER);
        web.setVerticalScrollBarEnabled(false);
        web.setHorizontalScrollBarEnabled(false);
        web.setHapticFeedbackEnabled(false);
        web.setLongClickable(false);
        web.setOnLongClickListener(v -> true);

        WebSettings s = web.getSettings();
        s.setJavaScriptEnabled(true);
        s.setDomStorageEnabled(true);
        s.setAllowFileAccess(false);
        s.setAllowContentAccess(false);
        s.setGeolocationEnabled(false);
        s.setSupportZoom(false);
        s.setBuiltInZoomControls(false);
        s.setDisplayZoomControls(false);
        s.setTextZoom(100);
        s.setMediaPlaybackRequiresUserGesture(true);
        s.setSafeBrowsingEnabled(false); // only the Mac's own page is ever loaded
        s.setCacheMode(WebSettings.LOAD_DEFAULT);
        s.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
        if (Build.VERSION.SDK_INT >= 33) s.setAlgorithmicDarkeningAllowed(false);
        CookieManager.getInstance().setAcceptCookie(true);

        web.addJavascriptInterface(new Native(), "MyDockNative");
        web.setWebViewClient(new WebViewClient() {
            @Override
            public boolean shouldOverrideUrlLoading(WebView v, WebResourceRequest r) {
                return !ours(r.getUrl()); // nothing but the computer's page
            }
            @Override
            public void onPageFinished(WebView v, String url) {
                if (via != null && url != null && url.startsWith(base)) setOnline(true);
            }
            @Override
            public void onReceivedError(WebView v, WebResourceRequest r, WebResourceError e) {
                if (r.isForMainFrame() && ours(r.getUrl())) showWaiting(); // not for a page that was already left
            }
            @Override
            public void onReceivedHttpError(WebView v, WebResourceRequest r, WebResourceResponse e) {
                // the computer (pinned, so it is the real one) no longer knows this phone
                if (!r.isForMainFrame() || !ours(r.getUrl()) || e.getStatusCode() != 401) return;
                if (via.isEmpty()) showWaiting(); else unpair(on);
            }
            @Override
            public void onReceivedSslError(WebView v, SslErrorHandler h, SslError e) {
                // the computer's certificate is its own (not from an authority): accept exactly the one this page was opened for
                X509Certificate c = e.getCertificate() == null ? null : e.getCertificate().getX509Certificate();
                Uri u = Uri.parse(e.getUrl());
                boolean mine = ours(u), ok = false;
                try { ok = mine && pin != null && c != null && pin.equals(sha256(c.getEncoded())); } catch (Exception x) { }
                if (ok) { h.proceed(); return; }
                h.cancel();
                if (!mine) return;
                if (!via.isEmpty()) setNote("The computer at " + via + " is not the one this phone paired with.");
                showWaiting();
            }
            @Override
            public boolean onRenderProcessGone(WebView v, RenderProcessGoneDetail d) {
                // the page's process died (out of memory, or a crash): start again with a new view
                root.removeView(web);
                web.destroy();
                makeWeb();
                showWaiting();
                return true;
            }
        });
        web.setVisibility(View.INVISIBLE);
        root.addView(web, 0, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
    }

    boolean ours(Uri u) {
        if (via == null || u == null) return false;
        Uri b = Uri.parse(base);
        return "https".equals(u.getScheme()) && u.getPort() == b.getPort() && b.getHost() != null && b.getHost().equals(u.getHost());
    }

    // ---------- waiting for the computer ----------
    void showWaiting() {
        via = null;
        on = null;
        tried = false;
        setOnline(false);
        web.stopLoading();
        web.loadUrl("about:blank"); // the old page stops its timers and its stream
        CookieManager.getInstance().removeAllCookies(null); // the page's cookie holds the key: it goes with the page
        web.setVisibility(View.INVISIBLE);
        waiting.setVisibility(View.VISIBLE);
        updateWaiting();
        stopProbe();
        startProbe();
        startDiscovery();
    }

    void updateWaiting() {
        if (sheet != null) sheet.draw();
        if (via != null) return;
        Computers.Computer c = pcs.get(pcs.chosen());
        boolean pairable = c == null || !c.paired();
        if (c == null) waitText.setText("MyDock\n\nWaiting for a computer…\nConnect the USB cable and open MyDock on the computer.");
        else if (!tried) waitText.setText("MyDock\n\nConnecting to " + c.title() + "…");
        else waitText.setText("MyDock\n\nWaiting for " + c.title() + "…\n" + (c.paired()
                    ? "Connect its USB cable, or be on the same Wi‑Fi."
                    : "Connect its USB cable, or pair with it over Wi‑Fi."));

        // another computer is on the cable: one tap away
        Computers.Computer plugged = c == null ? null : pcs.get(cableId);
        boolean other = plugged != null && !plugged.id.equals(c.id);
        switchBtn.setText(other ? "Switch to " + plugged.title() + " (USB)" : pcs.all().size() > 1 ? "Switch computer" : "Other computers");
        switchBtn.setVisibility(c != null && (other || c.paired() || pcs.all().size() > 1) ? View.VISIBLE : View.GONE);
        boolean pairing = pairable && (c == null || tried);
        String[] m = foundMac();
        wifiBtn.setText(m != null ? "Password for " + m[4] : "Use the password");
        wifiBtn.setVisibility(pairing ? View.VISIBLE : View.GONE);
        scanBtn.setVisibility(pairing ? View.VISIBLE : View.GONE);
        if (c != null) forgetBtn.setText("Forget " + c.title());
        forgetBtn.setVisibility(c != null && tried ? View.VISIBLE : View.GONE);
    }

    /** A word to the person: on the waiting screen, or over the page when one is showing. */
    void setNote(String s) {
        ui.post(() -> {
            boolean none = s == null || s.isEmpty();
            if (!none && via != null) { Toast.makeText(this, s, Toast.LENGTH_LONG).show(); return; }
            note.setText(none ? "" : s);
            note.setVisibility(none ? View.GONE : View.VISIBLE);
        });
    }

    void setOnline(boolean yes) {
        online = yes;
        if (!yes) { resting = false; who.setTranslationX(0); who.setTranslationY(0); } // the page that asked for it is gone
        showLabel();
        // the screen stays on only while the panel is showing; while waiting the phone may sleep as usual
        if (yes) getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        else getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
    }

    /** Shows a computer's page from the cable ("") or from its Wi-Fi address. */
    void load(String id, String host) {
        Computers.Computer c = pcs.get(id);
        if (!resumed || c == null) return;
        boolean usb = host.isEmpty();
        stopProbe();
        if (sheet == null) stopDiscovery();
        if (pcs.chosen() == null) pcs.choose(id); // the first computer to answer is the one, until the person switches
        via = host;
        on = id;
        base = usb ? USB_HOME : "https://" + host + ":" + c.port + "/";
        pin = c.fp;
        setNote("");
        showLabel();
        // over the cable every computer has the same address, so the kept icons and clipboard pictures could be another's
        if (!id.equals(prefs.getString("cacheOf", null))) { web.clearCache(true); prefs.edit().putString("cacheOf", id).apply(); }
        waiting.setVisibility(View.GONE);
        web.setVisibility(View.VISIBLE);
        Map<String, String> h = new HashMap<>();
        h.put("X-MyDock-Device", usb ? pcs.cableKey(c.fp) : c.token);
        web.loadUrl(base, h);
        if (usb) return;
        if (!host.equals(c.host)) pcs.update(id, x -> x.host = host);
        probe.postDelayed(usbWatch, 5000);
    }

    /** From the probe thread: show that computer, unless the search has been called off meanwhile. */
    void go(String id, String host, int g) { ui.post(() -> { if (g == gen) load(id, host); }); }

    // while waiting: the chosen computer, by cable first and then over Wi-Fi (before there is a choice: whichever answers)
    final Runnable check = new Runnable() {
        @Override
        public void run() {
            int g = gen;
            Computers.Computer c = atCable();
            String want = pcs.chosen();
            if (c != null && (want == null || want.equals(c.id))) { go(c.id, "", g); return; }
            for (Computers.Computer x : pcs.all()) {
                if (want != null && !want.equals(x.id)) continue;
                String h = atWifi(x, g);
                if (h != null) { go(x.id, h, g); return; }
            }
            ui.post(() -> { if (g == gen) { tried = true; updateWaiting(); } });
            if (g == gen) { probe.removeCallbacks(this); probe.postDelayed(this, 2000); }
        }
    };

    // while on Wi-Fi: the cable is quicker, so it takes over as soon as it is plugged into the same computer
    final Runnable usbWatch = new Runnable() {
        @Override
        public void run() {
            int g = gen;
            Computers.Computer c = atCable();
            if (c != null && c.id.equals(on)) go(c.id, "", g);
            else if (g == gen) { probe.removeCallbacks(this); probe.postDelayed(this, 5000); }
        }
    };

    /** The page's stream broke (a pulled cable, weak Wi-Fi): look for the same computer the other way while the page stays
     *  up. If it still answers the way the page came, the page reconnects by itself. Runs on the probe thread. */
    void lookElsewhere(String id, String now, int g) {
        Computers.Computer c = atCable();
        if (c != null && c.id.equals(id)) { if (!now.isEmpty()) go(id, "", g); return; }
        Computers.Computer me = pcs.get(id);
        String h = me == null ? null : atWifi(me, g);
        if (h != null && !h.equals(now)) go(id, h, g);
    }

    void startProbe() {
        if (probe == null || !resumed) return;
        probe.removeCallbacks(check);
        probe.post(check);
    }

    void stopProbe() { gen++; if (probe != null) { probe.removeCallbacks(check); probe.removeCallbacks(usbWatch); } }

    /** The computer at the other end of the cable: it has a certificate adb told us, and knows the key that came with it.
     *  Null when there is none. Over the cable it is surely itself, so what it says about itself is kept. Probe thread. */
    Computers.Computer atCable() {
        for (String[] k : pcs.cables()) { // each computer has its own key; with no cable in, every try is refused at once
            String fp = k[0];
            if (https("127.0.0.1", USB_PORT, null, "/api/ok", null, fp, k[1], 1200).code != 200) continue;
            if (cableId != null && fp.equals(cableSeen)) { Computers.Computer c = pcs.get(cableId); if (c != null) return c; }
            try {
                JSONObject j = new JSONObject(https("127.0.0.1", USB_PORT, null, "/api/hello", null, fp, k[1], 1200).body);
                String id = j.optString("id");
                if (id.isEmpty()) break;
                prefs.edit().putString("known:" + id, fp).apply();
                Computers.Computer c = pcs.update(id, x -> { x.fp = fp; x.name = j.optString("name", x.name); x.os = j.optString("os", x.os); });
                cableSeen = fp;
                cableId = id;
                return c;
            } catch (Exception e) { break; }
        }
        cableId = null;
        return null;
    }

    /** The Wi-Fi address this paired computer answers at now, or null. Stops early when the search g is over. Probe thread. */
    String atWifi(Computers.Computer c, int g) {
        if (!c.paired()) return null;
        for (String h : candidates(c)) {
            if (g != gen) return null;
            int code = https(h, c.port, null, "/api/ok", null, c.fp, c.token, 1200).code;
            if (code == 401) { unpair(c.id); return null; }
            if (code < 200 || code >= 300) continue;
            if (c.os.isEmpty()) learnOs(c.id, h, c.port, c.fp);
            return h;
        }
        return null;
    }

    /** Whether it is a Mac or a PC (pairings made by an older MyDock did not keep that). */
    void learnOs(String id, String host, int port, String fp) {
        try {
            JSONObject j = new JSONObject(https(host, port, null, "/api/hello", null, fp, null, 1200).body);
            pcs.update(id, x -> { x.os = j.optString("os", x.os); x.name = j.optString("name", x.name); });
        } catch (Exception e) { }
    }

    LinkedHashSet<String> candidates(Computers.Computer c) {
        LinkedHashSet<String> out = new LinkedHashSet<>();
        for (String[] m : found.values()) if (c.id.equals(m[1])) out.add(m[0]);
        if (!c.host.isEmpty()) out.add(c.host);
        for (String ip : c.ips.split(",")) if (!ip.isEmpty()) out.add(ip);
        return out;
    }

    // ---------- finding computers on the Wi-Fi (Bonjour) ----------
    NsdManager nsd;
    NsdManager.DiscoveryListener disc;
    final Map<String, String[]> found = new ConcurrentHashMap<>(); // service name -> {address, id, fingerprint, port, name, os}
    final ArrayDeque<NsdServiceInfo> toResolve = new ArrayDeque<>();
    boolean resolving = false;

    void startDiscovery() {
        if (disc != null || !resumed) return;
        if (nsd == null) nsd = (NsdManager) getSystemService(NSD_SERVICE);
        if (nsd == null) return;
        disc = new NsdManager.DiscoveryListener() {
            public void onStartDiscoveryFailed(String t, int e) { ui.post(() -> disc = null); }
            public void onStopDiscoveryFailed(String t, int e) { }
            public void onDiscoveryStarted(String t) { }
            public void onDiscoveryStopped(String t) { }
            public void onServiceFound(NsdServiceInfo s) { synchronized (toResolve) { toResolve.add(s); } resolveNext(); }
            public void onServiceLost(NsdServiceInfo s) { found.remove(s.getServiceName()); ui.post(MainActivity.this::updateWaiting); }
        };
        try { nsd.discoverServices(SERVICE, NsdManager.PROTOCOL_DNS_SD, disc); } catch (Exception e) { disc = null; }
    }

    void stopDiscovery() {
        if (disc == null) return;
        try { nsd.stopServiceDiscovery(disc); } catch (Exception e) { }
        disc = null;
        synchronized (toResolve) { toResolve.clear(); }
    }

    // one at a time: older Androids refuse a second resolve while one is running
    @SuppressWarnings("deprecation")
    void resolveNext() {
        NsdServiceInfo s;
        synchronized (toResolve) {
            if (resolving || toResolve.isEmpty()) return;
            s = toResolve.poll();
            resolving = true;
        }
        try {
            nsd.resolveService(s, new NsdManager.ResolveListener() {
                void done() { synchronized (toResolve) { resolving = false; } resolveNext(); }
                public void onResolveFailed(NsdServiceInfo i, int e) { done(); }
                public void onServiceResolved(NsdServiceInfo i) {
                    String addr = null;
                    if (Build.VERSION.SDK_INT >= 34) {
                        List<InetAddress> l = i.getHostAddresses();
                        for (InetAddress a : l) if (a instanceof Inet4Address) { addr = a.getHostAddress(); break; }
                    } else if (i.getHost() instanceof Inet4Address) addr = i.getHost().getHostAddress();
                    Map<String, byte[]> t = i.getAttributes();
                    String id = txt(t, "id"), fp = txt(t, "fp");
                    if (addr != null && !id.isEmpty()) {
                        found.put(i.getServiceName(), new String[] { addr, id, fp, String.valueOf(i.getPort()), i.getServiceName(), txt(t, "os") });
                        ui.post(MainActivity.this::updateWaiting);
                    }
                    done();
                }
            });
        } catch (Exception e) { synchronized (toResolve) { resolving = false; } }
    }

    static String txt(Map<String, byte[]> t, String k) {
        byte[] v = t == null ? null : t.get(k);
        return v == null ? "" : new String(v, StandardCharsets.UTF_8);
    }

    /** A computer found on the Wi-Fi that is still to be paired: the one known from the cable first. */
    String[] foundMac() {
        String[] any = null;
        for (String[] m : found.values()) {
            Computers.Computer c = pcs.get(m[1]);
            if (c != null && c.paired()) continue;
            if (prefs.getString("known:" + m[1], null) != null) return m;
            if (any == null) any = m;
        }
        return any;
    }

    // ---------- pairing ----------
    void startPair() {
        setNote("");
        String[] m = foundMac();
        if (m != null) { hello(m[0], parsePort(m[3])); return; }
        EditText e = field("Address, like 192.168.1.20", InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        ask("Connect over Wi‑Fi", "No new computer has shown up on this Wi‑Fi yet. Type its address: MyDock on the computer shows it in Customise → Wi‑Fi.",
                e, "Next", () -> {
                    String h = e.getText().toString().trim();
                    if (h.matches("^[0-9]{1,3}(\\.[0-9]{1,3}){3}$")) hello(h, LAN_PORT);
                    else setNote("That is not an address like 192.168.1.20");
                });
    }

    static int parsePort(String s) { try { return Integer.parseInt(s); } catch (Exception e) { return LAN_PORT; } }

    void hello(String host, int port) {
        setNote("Looking for the computer…");
        probe.post(() -> {
            Resp r = https(host, port, null, "/api/hello", null, null, null, 3000);
            if (r.code != 200 || r.fp == null) { setNote("No MyDock at " + host + ". Is Wi‑Fi on in Customise on the computer?"); return; }
            try {
                JSONObject j = new JSONObject(r.body);
                String id = j.optString("id"), name = j.optString("name", "the computer");
                if (!r.fp.equals(j.optString("fp"))) { setNote("Something between this phone and the computer does not look right. Try again."); return; }
                String known = prefs.getString("known:" + id, null);
                if (known != null && !known.equals(r.fp)) { setNote("This is not the computer this phone knows from the cable. Connect the cable once, then try again."); return; }
                setNote("");
                ui.post(() -> askPassword(host, port, id, name, r.fp, known != null));
            } catch (Exception e) { setNote("The computer answered with something unexpected."); }
        });
    }

    void askPassword(String host, int port, String id, String name, String fp, boolean checked) {
        EditText e = field("Password", InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        String d = String.format(java.util.Locale.ROOT, "%010d", Long.parseLong(fp.substring(0, 8), 16)), code = d.substring(0, 5) + " " + d.substring(5);
        ask("Pair with " + name, "Code  " + code + "\n" + (checked ? "Checked over the cable." : "Check that MyDock on the computer shows the same code (Customise → Wi‑Fi).")
                + "\n\nType the Wi‑Fi password you set on the computer. After 3 wrong tries pairing is locked for 30 minutes.",
                e, "Pair", () -> { String pw = e.getText().toString(); if (!pw.isEmpty()) pair(new String[] { host }, port, id, name, fp, pw, null); });
    }

    /** The link in the computer's QR code: where it is, its certificate, and a ticket that works once. */
    void pairFromQr(Uri u) {
        String id = u.getQueryParameter("id"), name = u.getQueryParameter("n"), hs = u.getQueryParameter("ips"),
               fp = u.getQueryParameter("cert"), t = u.getQueryParameter("t");
        if (id == null || hs == null || t == null || fp == null || !fp.matches("^[0-9a-f]{64}$")) { setNote("That QR code is not a MyDock pairing code."); return; }
        String known = prefs.getString("known:" + id, null);
        if (known != null && !known.equals(fp)) { setNote("This QR code is not from the computer this phone knows from the cable."); return; }
        String[] hosts = hs.split(",");
        pair(hosts, parsePort(u.getQueryParameter("p")), id, name == null ? "the computer" : name, fp, null, t);
    }

    @Override
    protected void onActivityResult(int req, int res, Intent data) {
        super.onActivityResult(req, res, data);
        if (req == 7 && res == RESULT_OK && data != null && data.getData() != null) pairFromQr(data.getData());
    }

    void pair(String[] hosts, int port, String id, String name, String fp, String password, String ticket) {
        setNote("Pairing…");
        probe.post(() -> {
            String body;
            try {
                JSONObject b = new JSONObject().put("id", prefs.getString("device", "")).put("name", deviceName());
                body = (ticket != null ? b.put("ticket", ticket) : b.put("password", password)).toString();
            } catch (Exception e) { return; }
            // the first of its addresses that answers (a computer can be on more than one network)
            Resp r = new Resp();
            String host = hosts[0];
            for (String h : hosts) {
                if (!h.matches("^[0-9]{1,3}(\\.[0-9]{1,3}){3}$")) continue;
                r = https(h, port, "POST", "/api/join", body, fp, null, 4000);
                host = h;
                if (r.code != -1) break;
            }
            final String at = host;
            JSONObject j;
            try { j = new JSONObject(r.body == null ? "{}" : r.body); } catch (Exception e) { j = new JSONObject(); }
            if (r.code == 200 && !j.optString("token").isEmpty()) {
                StringBuilder ips = new StringBuilder();
                org.json.JSONArray a = j.optJSONArray("ips");
                for (int i = 0; a != null && i < a.length() && i < 6; i++) { if (ips.length() > 0) ips.append(','); ips.append(a.optString(i)); }
                JSONObject mac = j.optJSONObject("mac");
                prefs.edit().putString("known:" + id, fp).apply();
                final JSONObject got = j;
                pcs.update(id, x -> {
                    x.token = got.optString("token");
                    x.fp = fp;
                    x.name = mac != null ? mac.optString("name", name) : name;
                    x.port = got.optInt("port", port);
                    x.host = at;
                    x.ips = ips.toString();
                });
                learnOs(id, at, port, fp);
                setNote("");
                ui.post(() -> switchTo(id)); // already on it by cable: it stays there, and has Wi-Fi from now on
            } else if (r.code == 410) {
                setNote("That QR code ran out or was already used. Show a new one on the computer.");
            } else if (r.code == 403 && ticket != null) {
                setNote("That QR code is not from this computer.");
            } else if (r.code == 403) {
                int left = j.optInt("left", 0);
                setNote(left > 0 ? "Wrong password. " + left + (left == 1 ? " try" : " tries") + " left." : "Wrong password.");
                if (left > 0) ui.post(() -> askPassword(at, port, id, name, fp, prefs.getString("known:" + id, null) != null));
            } else if (r.code == 429) {
                int min = j.optInt("minutes", 30);
                setNote("Too many wrong passwords. Pairing is locked for " + min + (min == 1 ? " minute." : " minutes."));
            } else if (r.code == 409) {
                setNote("Wi‑Fi is off on the computer. Turn it on in Customise → Wi‑Fi.");
            } else {
                setNote("Could not reach the computer. Try again.");
            }
        });
    }

    String deviceName() {
        String n = null;
        try { n = Settings.Global.getString(getContentResolver(), Settings.Global.DEVICE_NAME); } catch (Exception e) { }
        if (n == null || n.trim().isEmpty()) n = Build.MANUFACTURER + " " + Build.MODEL;
        return n.length() > 60 ? n.substring(0, 60) : n;
    }

    /** That computer removed this phone: its key is no use any more. The others stay paired. */
    void unpair(String id) {
        Computers.Computer c = pcs.get(id);
        if (c == null || !c.paired()) return;
        pcs.update(id, x -> x.token = "");
        ui.post(() -> {
            boolean here = id.equals(on) && via != null && !via.isEmpty();
            if (here) showWaiting();
            setNote(c.title() + " removed this phone. Pair it again to use Wi‑Fi.");
            updateWaiting();
        });
    }

    void confirmForget(Computers.Computer c) {
        new AlertDialog.Builder(this, android.R.style.Theme_DeviceDefault_Dialog_Alert)
                .setTitle("Forget " + c.title() + "?")
                .setMessage("This phone will need its Wi‑Fi password to connect again. The cable keeps working.")
                .setPositiveButton("Forget", (d, w) -> {
                    setNote("");
                    if (c.id.equals(on) && "".equals(via)) { // on its cable: only the Wi-Fi pairing goes
                        pcs.update(c.id, x -> { x.token = ""; x.host = ""; x.ips = ""; });
                        return;
                    }
                    pcs.remove(c.id);
                    if (c.id.equals(on)) showWaiting(); else updateWaiting();
                })
                .setNegativeButton("Cancel", null)
                .show();
    }

    EditText field(String hint, int type) {
        EditText e = new EditText(this);
        e.setHint(hint);
        e.setInputType(type);
        e.setSingleLine(true);
        return e;
    }

    void ask(String title, String msg, EditText e, String ok, Runnable then) {
        FrameLayout box = new FrameLayout(this);
        box.setPadding(dp(22), dp(4), dp(22), 0);
        box.addView(e);
        AlertDialog d = new AlertDialog.Builder(this, android.R.style.Theme_DeviceDefault_Dialog_Alert)
                .setTitle(title).setMessage(msg).setView(box)
                .setPositiveButton(ok, (x, w) -> then.run())
                .setNegativeButton("Cancel", null)
                .create();
        d.getWindow().setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_VISIBLE);
        e.setOnEditorActionListener((v, a, k) -> { d.dismiss(); then.run(); return true; });
        d.show();
        e.requestFocus();
    }

    // ---------- HTTPS to the computer, trusting only its own certificate ----------
    static final class Resp { int code = -1; String body; String fp; }
    final Map<String, SSLSocketFactory> factories = new ConcurrentHashMap<>();

    /** pin = the certificate fingerprint to accept; null accepts any and reports it (first contact, before pairing). */
    Resp https(String host, int port, String method, String path, String json, String pin, String token, int timeout) {
        Resp r = new Resp();
        if (pin == null && token != null) return r; // a key goes only to the Mac it is for
        HttpsURLConnection c = null;
        final String[] seen = new String[1];
        try {
            c = (HttpsURLConnection) new URL("https", host, port, path).openConnection();
            SSLSocketFactory f = pin == null ? null : factories.get(pin);
            if (f == null) {
                X509TrustManager tm = new X509TrustManager() {
                    public void checkClientTrusted(X509Certificate[] ch, String a) throws CertificateException { throw new CertificateException("no"); }
                    public void checkServerTrusted(X509Certificate[] ch, String a) throws CertificateException {
                        if (ch == null || ch.length == 0) throw new CertificateException("no certificate");
                        String got = sha256(ch[0].getEncoded());
                        seen[0] = got;
                        if (pin != null && !pin.equals(got)) throw new CertificateException("not the paired computer");
                    }
                    public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
                };
                SSLContext ctx = SSLContext.getInstance("TLS");
                ctx.init(null, new TrustManager[] { tm }, null);
                f = ctx.getSocketFactory();
                if (pin != null) factories.put(pin, f);
            }
            c.setSSLSocketFactory(f);
            c.setHostnameVerifier((h, s) -> true); // the certificate itself is pinned: names do not matter
            c.setConnectTimeout(timeout);
            c.setReadTimeout(timeout + 1000);
            c.setUseCaches(false);
            c.setInstanceFollowRedirects(false);
            if (token != null) c.setRequestProperty("X-MyDock-Device", token);
            if (json != null) {
                c.setRequestMethod(method == null ? "POST" : method);
                c.setDoOutput(true);
                c.setRequestProperty("Content-Type", "application/json");
                byte[] b = json.getBytes(StandardCharsets.UTF_8);
                c.setFixedLengthStreamingMode(b.length);
                try (OutputStream o = c.getOutputStream()) { o.write(b); }
            }
            r.code = c.getResponseCode();
            InputStream in = r.code >= 400 ? c.getErrorStream() : c.getInputStream();
            r.body = in == null ? "" : read(in);
            r.fp = pin != null ? pin : seen[0];
        } catch (Exception e) {
            r.code = -1;
        } finally {
            if (c != null) c.disconnect();
        }
        return r;
    }

    static String read(InputStream in) throws java.io.IOException {
        try (InputStream i = in) {
            ByteArrayOutputStream o = new ByteArrayOutputStream();
            byte[] b = new byte[4096];
            int n;
            while ((n = i.read(b)) > 0 && o.size() < 65536) o.write(b, 0, n);
            return o.toString("UTF-8");
        }
    }

    static String sha256(byte[] b) {
        try {
            byte[] d = MessageDigest.getInstance("SHA-256").digest(b);
            StringBuilder s = new StringBuilder();
            for (byte x : d) s.append(String.format("%02x", x));
            return s.toString();
        } catch (Exception e) { return ""; }
    }

    // ---------- full screen ----------
    void immersive() {
        WindowInsetsController c = getWindow().getInsetsController();
        if (c == null) return;
        c.hide(WindowInsets.Type.systemBars());
        c.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
    }

    @Override
    public void onWindowFocusChanged(boolean has) {
        super.onWindowFocusChanged(has);
        if (has) immersive();
    }

    // ---------- life cycle: nothing runs while the panel is not on screen ----------
    @Override
    protected void onResume() {
        super.onResume();
        resumed = true;
        immersive();
        web.onResume();
        web.resumeTimers();
        if (via == null) { startProbe(); startDiscovery(); }
        else if (!via.isEmpty()) { probe.removeCallbacks(usbWatch); probe.post(usbWatch); }
    }

    @Override
    protected void onPause() {
        resumed = false;
        if (sheet != null) sheet.close();
        stopProbe();
        stopDiscovery();
        web.onPause();
        web.pauseTimers();
        super.onPause();
    }

    @Override
    protected void onNewIntent(Intent i) {
        super.onNewIntent(i);
        if (via == null) startProbe(); // the computer opened MyDock again: look for it now
        else if (!via.isEmpty()) { probe.removeCallbacks(usbWatch); probe.post(usbWatch); } // the cable may be back
    }

    @Override
    @SuppressWarnings("deprecation")
    public void onBackPressed() { }

    @Override
    protected void onDestroy() {
        stopProbe();
        stopDiscovery();
        if (probeThread != null) probeThread.quit();
        if (web != null) { root.removeView(web); web.destroy(); }
        super.onDestroy();
    }

    // ---------- what the page may ask of the phone ----------
    final class Native {
        @JavascriptInterface
        public void setBrightness(float v) {
            ui.post(() -> {
                WindowManager.LayoutParams lp = getWindow().getAttributes();
                lp.screenBrightness = v < 0 ? WindowManager.LayoutParams.BRIGHTNESS_OVERRIDE_NONE : Math.max(0.01f, Math.min(1f, v));
                getWindow().setAttributes(lp);
            });
        }

        @JavascriptInterface
        public void vibrate(int ms) {
            try {
                Vibrator v = Build.VERSION.SDK_INT >= 31
                        ? ((VibratorManager) getSystemService(VIBRATOR_MANAGER_SERVICE)).getDefaultVibrator()
                        : (Vibrator) getSystemService(VIBRATOR_SERVICE);
                if (v == null || !v.hasVibrator()) return;
                // a key: the crisp click of the phone's own keyboard (a tick when it repeats); longer ones as asked
                if (ms <= 8) v.vibrate(VibrationEffect.createPredefined(VibrationEffect.EFFECT_TICK));
                else if (ms <= 15) v.vibrate(VibrationEffect.createPredefined(VibrationEffect.EFFECT_CLICK));
                else v.vibrate(VibrationEffect.createOneShot(Math.min(ms, 200), VibrationEffect.DEFAULT_AMPLITUDE));
            } catch (Exception e) { }
        }

        @JavascriptInterface
        public int version() { return versionCode; }

        /** The page moves its picture a step a minute so nothing burns in: the label goes along. In the page's points. */
        @JavascriptInterface
        public void shift(float x, float y) {
            ui.post(() -> { if (online) { who.setTranslationX(dp(Math.max(-8, Math.min(8, x)))); who.setTranslationY(dp(Math.max(-8, Math.min(8, y)))); } });
        }

        /** The page's rest clock came up (or went): the label would stay lit in one place over it. */
        @JavascriptInterface
        public void rest(boolean on) { ui.post(() -> { resting = on && online; showLabel(); }); }

        /** The page's stream just broke: see if there is another way to the computer while the page waits for this one. */
        @JavascriptInterface
        public void broke() { ui.post(() -> { String now = via, id = on; int g = gen; if (now != null) probe.post(() -> lookElsewhere(id, now, g)); }); }

        /** The page lost the computer (0) or was refused (401): look for it again, by cable or Wi-Fi. */
        @JavascriptInterface
        public void lost(int why) {
            ui.post(() -> {
                Computers.Computer c = via == null ? null : pcs.get(on);
                if (c == null) return;
                if (why == 401 && !via.isEmpty()) {
                    String h = via;
                    int g = gen;
                    probe.post(() -> {
                        if (https(h, c.port, null, "/api/ok", null, c.fp, c.token, 2000).code == 401) unpair(c.id);
                        else ui.post(() -> { if (g == gen) showWaiting(); });
                    });
                    return;
                }
                showWaiting();
            });
        }
    }
}
