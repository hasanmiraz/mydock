// The list that opens from the label in the corner: every computer this phone knows, how each can be reached right now,
// and the ones on this Wi-Fi it could pair with. A tap switches; holding a computer forgets it.

package com.mydock.panel;

import android.app.Dialog;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.Window;
import android.view.WindowInsets;
import android.view.WindowManager;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;

final class Switcher {
    static final String USB = "usb", WIFI = "wifi", NONE = "";

    final MainActivity a;
    final Dialog d;
    final LinearLayout rows;
    final Map<String, String> reach = new ConcurrentHashMap<>(); // computer id -> how it answers now (absent = still looking)
    volatile boolean open = true;
    String drawn = null;

    Switcher(MainActivity a) {
        this.a = a;
        d = new Dialog(a, android.R.style.Theme_DeviceDefault_Dialog_NoActionBar);
        LinearLayout box = new LinearLayout(a);
        box.setOrientation(LinearLayout.VERTICAL);
        box.setPadding(a.dp(16), a.dp(16), a.dp(16), a.dp(14));
        TextView h = text("Computers", 17, 0xFFF6F1E9);
        h.setTypeface(Typeface.DEFAULT_BOLD);
        h.setPadding(a.dp(4), 0, 0, a.dp(10));
        box.addView(h);
        rows = new LinearLayout(a);
        rows.setOrientation(LinearLayout.VERTICAL);
        box.addView(rows);

        LinearLayout add = new LinearLayout(a);
        add.setPadding(0, a.dp(8), 0, 0);
        add.addView(addButton("Scan QR code", () -> a.scan()), half(0));
        add.addView(addButton("Use a password", () -> a.startPair()), half(a.dp(6)));
        box.addView(add);
        TextView hint = text("Hold a computer to forget it", 12, 0xFF9A9288);
        hint.setGravity(Gravity.CENTER);
        hint.setPadding(0, a.dp(12), 0, 0);
        box.addView(hint);

        ScrollView sc = new ScrollView(a);
        sc.addView(box);
        d.setContentView(sc);
        d.setCanceledOnTouchOutside(true);
        d.setOnDismissListener(x -> { open = false; a.probe.removeCallbacks(look); a.sheetClosed(); });
        draw();

        Window w = d.getWindow();
        w.setBackgroundDrawable(block(0xFF1C1A18, 14));
        // shown without taking the focus first, so the system bars stay away
        w.addFlags(WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE);
        d.show();
        w.setLayout(Math.min(a.dp(440), a.getResources().getDisplayMetrics().widthPixels - a.dp(32)), ViewGroup.LayoutParams.WRAP_CONTENT);
        if (w.getInsetsController() != null) w.getInsetsController().hide(WindowInsets.Type.systemBars());
        w.clearFlags(WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE);
        a.probe.post(look);
    }

    void close() { if (open) { open = false; d.dismiss(); } }

    // which of them answer, and how; again every few seconds while the list is open
    final Runnable look = new Runnable() {
        @Override
        public void run() {
            if (!open) return;
            int g = a.gen;
            Computers.Computer cable = a.atCable();
            for (Computers.Computer c : a.pcs.all()) {
                if (!open) return;
                String how = cable != null && cable.id.equals(c.id) ? USB : a.atWifi(c, g) != null ? WIFI : NONE;
                if (g != a.gen) break; // the search was cut short: that says nothing about this one
                reach.put(c.id, how);
                a.ui.post(Switcher.this::draw);
            }
            if (open) a.probe.postDelayed(this, 3000);
        }
    };

    void draw() {
        if (!open) return;
        StringBuilder sig = new StringBuilder();
        java.util.List<View> v = new java.util.ArrayList<>();
        for (Computers.Computer c : a.pcs.all()) {
            boolean now = c.id.equals(a.on) && a.via != null;
            String how = now ? (a.via.isEmpty() ? USB : WIFI) : reach.get(c.id);
            String state = now ? (a.via.isEmpty() ? "Connected by USB cable" : "Connected over Wi‑Fi")
                    : how == null ? "Looking…" : how.equals(USB) ? "Ready by USB cable" : how.equals(WIFI) ? "Ready over Wi‑Fi"
                    : c.paired() ? "Not found now" : "Not paired for Wi‑Fi";
            String sub = (c.kind().isEmpty() ? "" : c.kind() + "  ·  ") + state;
            sig.append(c.id).append(c.title()).append(sub).append(now).append('\n');
            View r = row(c.title(), sub, now, now || USB.equals(how) || WIFI.equals(how));
            r.setOnClickListener(x -> { close(); a.switchTo(c.id); });
            r.setOnLongClickListener(x -> { close(); a.confirmForget(c); return true; });
            v.add(r);
        }
        for (String[] m : a.found.values()) {
            if (a.pcs.get(m[1]) != null) continue;
            String kind = "mac".equals(m[5]) ? "Mac  ·  " : "windows".equals(m[5]) ? "Windows  ·  " : "";
            sig.append(m[1]).append(m[4]).append(kind).append("new\n");
            View r = row(m[4], kind + "On this Wi‑Fi, tap to pair", false, true);
            r.setOnClickListener(x -> { close(); a.hello(m[0], MainActivity.parsePort(m[3])); });
            v.add(r);
        }
        if (sig.toString().equals(drawn)) return; // redrawing under a finger would lose the tap
        drawn = sig.toString();
        rows.removeAllViews();
        if (v.isEmpty()) {
            TextView t = text("None yet. Connect the USB cable, or pair below.", 14, 0xFF9A9288);
            t.setPadding(a.dp(4), a.dp(6), 0, a.dp(8));
            rows.addView(t);
        }
        for (View r : v) {
            LinearLayout.LayoutParams p = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
            p.bottomMargin = a.dp(6);
            rows.addView(r, p);
        }
    }

    View row(String name, String sub, boolean now, boolean ready) {
        LinearLayout r = new LinearLayout(a);
        r.setGravity(Gravity.CENTER_VERTICAL);
        r.setMinimumHeight(a.dp(60));
        r.setPadding(a.dp(14), a.dp(9), a.dp(14), a.dp(9));
        r.setBackground(block(now ? 0xFF3B3732 : 0xFF2C2925, 10));
        LinearLayout t = new LinearLayout(a);
        t.setOrientation(LinearLayout.VERTICAL);
        TextView n = text(name, 15, ready ? 0xFFF6F1E9 : 0xFF9A9288);
        n.setSingleLine(true);
        n.setEllipsize(android.text.TextUtils.TruncateAt.END);
        t.addView(n);
        t.addView(text(sub, 12.5f, 0xFF9A9288));
        r.addView(t, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1));
        if (now) r.addView(text("✓", 18, 0xFFFF8A3D));
        r.setContentDescription(name + ", " + sub);
        return r;
    }

    TextView addButton(String s, Runnable then) {
        TextView b = text(s, 14, 0xFFD9D4CC);
        b.setGravity(Gravity.CENTER);
        b.setBackground(block(0xFF2C2925, 10));
        b.setOnClickListener(v -> { close(); then.run(); });
        return b;
    }

    LinearLayout.LayoutParams half(int left) {
        LinearLayout.LayoutParams p = new LinearLayout.LayoutParams(0, a.dp(46), 1);
        p.leftMargin = left;
        return p;
    }

    TextView text(String s, float size, int color) {
        TextView t = new TextView(a);
        t.setText(s);
        t.setTextSize(size);
        t.setTextColor(color);
        return t;
    }

    GradientDrawable block(int color, int r) {
        GradientDrawable g = new GradientDrawable();
        g.setColor(color);
        g.setCornerRadius(a.dp(r));
        return g;
    }
}
