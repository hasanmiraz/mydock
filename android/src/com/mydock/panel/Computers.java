// The computers this phone knows (Macs and PCs), each with its own keys, and the one the person chose to control.
// Kept in the app's own preferences: "computers" (a JSON list), "cables" (what adb brought) and "chosen" (an id, or none
// yet). The keys in them are sealed (Vault); opened, they are only in memory.

package com.mydock.panel;

import android.content.Context;
import android.content.SharedPreferences;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.List;
import java.util.function.Consumer;

final class Computers {
    static final class Computer implements Cloneable {
        String id = "", name = "", os = "";
        String fp = "";       // its certificate (the same one over the cable and over Wi-Fi)
        String token = "";    // this phone's key for it over Wi-Fi; empty = not paired (the cable only)
        String host = "", ips = ""; // where it last answered, and the addresses it gave when it was paired
        int port = MainActivity.LAN_PORT;

        boolean paired() { return !token.isEmpty() && !fp.isEmpty(); }
        String title() { return name.isEmpty() ? "the computer" : name; }
        String kind() { return "mac".equals(os) ? "Mac" : "windows".equals(os) ? "Windows" : ""; }

        Computer copy() { try { return (Computer) clone(); } catch (CloneNotSupportedException e) { throw new AssertionError(e); } }
    }

    private static final int MAX_CABLES = 6;
    private static Computers one;

    /** One for the whole app: the page and the cable's receiver see the same list. */
    static synchronized Computers of(Context c) {
        if (one == null) one = new Computers(c.getApplicationContext().getSharedPreferences("mydock", Context.MODE_PRIVATE));
        return one;
    }

    private final SharedPreferences prefs;
    private List<Computer> list = new ArrayList<>();      // a listed computer is never changed, only replaced
    private final List<String[]> cables = new ArrayList<>(); // {certificate, key} of each computer adb told us about, the last one first

    private Computers(SharedPreferences p) {
        prefs = p;
        if (p.contains("computers")) read(); else adoptOld();
    }

    private void read() {
        try {
            JSONArray a = new JSONArray(prefs.getString("computers", "[]"));
            for (int i = 0; i < a.length(); i++) {
                JSONObject o = a.getJSONObject(i);
                Computer c = new Computer();
                c.id = o.optString("id");
                c.name = o.optString("name");
                c.os = o.optString("os");
                c.fp = o.optString("fp");
                c.token = Vault.open(o.optString("key"), "wifi:" + c.id);
                c.host = o.optString("host");
                c.ips = o.optString("ips");
                c.port = o.optInt("port", MainActivity.LAN_PORT);
                if (!c.id.isEmpty()) list.add(c);
            }
        } catch (Exception e) { }
        try {
            JSONArray a = new JSONArray(prefs.getString("cables", "[]"));
            for (int i = 0; i < a.length(); i++) {
                JSONObject o = a.getJSONObject(i);
                String fp = o.optString("fp"), key = Vault.open(o.optString("key"), "cable:" + fp);
                if (!key.isEmpty()) cables.add(new String[] { fp, key });
            }
        } catch (Exception e) { }
    }

    /** Before there was a list, the phone kept one computer, unsealed, in single fields: it stays paired, sealed. */
    private void adoptOld() {
        String id = prefs.getString("macId", "");
        if (!id.isEmpty()) {
            Computer c = new Computer();
            c.id = id;
            c.name = prefs.getString("macName", "");
            c.fp = prefs.getString("fp", "");
            c.token = prefs.getString("token", "");
            c.host = prefs.getString("host", "");
            c.ips = prefs.getString("ips", "");
            c.port = prefs.getInt("port", MainActivity.LAN_PORT);
            list.add(c);
        }
        String fp = prefs.getString("cableFp", null), key = prefs.getString("cableKey", null);
        if (fp != null && key != null) cables.add(new String[] { fp, key });
        SharedPreferences.Editor e = prefs.edit();
        for (String k : new String[] { "macId", "macName", "fp", "token", "host", "ips", "port", "cableFp", "cableKey" }) e.remove(k);
        put(e);
        putCables(e);
        e.commit();
    }

    /** Writes the list; a key that cannot be sealed is left out (it works until the app closes, then the phone pairs again). */
    private SharedPreferences.Editor put(SharedPreferences.Editor e) {
        JSONArray a = new JSONArray();
        try {
            for (Computer c : list) {
                String key = c.token.isEmpty() ? null : Vault.seal(c.token, "wifi:" + c.id);
                a.put(new JSONObject().put("id", c.id).put("name", c.name).put("os", c.os).put("fp", c.fp).put("key", key == null ? "" : key)
                        .put("host", c.host).put("ips", c.ips).put("port", c.port));
            }
        } catch (Exception x) { return e; }
        return e.putString("computers", a.toString());
    }

    private boolean putCables(SharedPreferences.Editor e) {
        boolean all = true;
        JSONArray a = new JSONArray();
        try {
            for (String[] k : cables) {
                String key = Vault.seal(k[1], "cable:" + k[0]);
                if (key == null) all = false; else a.put(new JSONObject().put("fp", k[0]).put("key", key));
            }
        } catch (Exception x) { return false; }
        e.putString("cables", a.toString());
        return all;
    }

    synchronized List<Computer> all() { return new ArrayList<>(list); }

    Computer get(String id) {
        if (id != null) for (Computer c : all()) if (c.id.equals(id)) return c;
        return null;
    }

    /** Changes one computer (a new one is added at the end) and returns it as it now is. */
    synchronized Computer update(String id, Consumer<Computer> f) {
        int at = -1;
        for (int i = 0; i < list.size(); i++) if (list.get(i).id.equals(id)) at = i;
        Computer c = at < 0 ? new Computer() : list.get(at).copy();
        c.id = id;
        f.accept(c);
        if (at < 0) list.add(c); else list.set(at, c);
        put(prefs.edit()).apply();
        return c;
    }

    /** Forgets a computer and every key this phone has for it. */
    synchronized void remove(String id) {
        Computer c = get(id);
        if (c == null) return;
        list.removeIf(x -> x.id.equals(id));
        cables.removeIf(k -> k[0].equals(c.fp));
        SharedPreferences.Editor e = prefs.edit().remove("known:" + id);
        if (id.equals(chosen())) e.remove("chosen");
        put(e);
        putCables(e);
        e.apply();
    }

    /** adb brought a computer's certificate and its cable key. True once they are safely written down. */
    synchronized boolean addCable(String fp, String key) {
        cables.removeIf(k -> k[0].equals(fp));
        cables.add(0, new String[] { fp, key });
        while (cables.size() > MAX_CABLES) cables.remove(cables.size() - 1);
        SharedPreferences.Editor e = prefs.edit();
        return putCables(e) & e.commit();
    }

    synchronized List<String[]> cables() { return new ArrayList<>(cables); }

    String cableKey(String fp) {
        for (String[] k : cables()) if (k[0].equals(fp)) return k[1];
        return "";
    }

    /** The computer the person controls; null until the first one connects. Only the person changes it after that. */
    String chosen() { return prefs.getString("chosen", null); }
    void choose(String id) { prefs.edit().putString("chosen", id).apply(); }
}
