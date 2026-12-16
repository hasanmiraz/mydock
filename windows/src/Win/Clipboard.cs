// MyDock for Windows: the Clipboard page (the PC's last copies: text, pictures, files and folders, plus new screenshots)
// and the lock state (the phone covers its pages while the PC is locked). Mirrors mac/Sources/Clipboard.swift.
//
// Windows says when the clipboard changes (AddClipboardFormatListener), so nothing polls. The history lives in
// %LOCALAPPDATA%\MyDock\clip (clip.json plus blobs\). Copies an app marks as private (password managers: "exclude from
// monitoring" or "not for clipboard history") are never recorded. A file that is deleted or put in the Recycle Bin drops
// out. Thumbnails are served as files.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MyDock.Win;

public sealed class Clipboard
{
    readonly App app;
    readonly WinPlatform pf;
    readonly string dir = K.P("clip"), blobs = K.P("clip", "blobs"), storeFile = K.P("clip", "clip.json");
    JsonObject s = new() { ["next"] = 1, ["items"] = new JsonArray() };
    string lastSent = "";
    uint lastSeq;
    Tick? captureT;
    string shotsAt = "";
    HashSet<string> seenShots = new(StringComparer.OrdinalIgnoreCase);
    FileSystemWatcher? shotWatch;
    Tick? shotT;
    static readonly uint fmtMarker = N.RegisterClipboardFormat("com.mydock.clipid"), fmtPng = N.RegisterClipboardFormat("PNG"),
        fmtHtml = N.RegisterClipboardFormat("HTML Format"), fmtRtf = N.RegisterClipboardFormat("Rich Text Format"),
        fmtDropEffect = N.RegisterClipboardFormat("Preferred DropEffect"),
        fmtExclude = N.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"),
        fmtIgnore = N.RegisterClipboardFormat("Clipboard Viewer Ignore"), fmtHistory = N.RegisterClipboardFormat("CanIncludeInClipboardHistory");
    static readonly HashSet<string> pictureExt = ["png", "jpg", "jpeg", "heic", "gif", "tiff", "tif", "webp", "bmp"];

    public Clipboard(App app, WinPlatform pf)
    {
        this.app = app; this.pf = pf;
        Util.EnsureDir(dir); Util.EnsureDir(blobs);
        if (J.Obj(J.ReadFile(storeFile)) is JsonObject st && J.Arr(st["items"]) != null) s = st;
    }

    JsonArray Items => (JsonArray)s["items"]!;
    IEnumerable<JsonObject> All => Items.OfType<JsonObject>();

    public void Start()
    {
        lastSeq = N.GetClipboardSequenceNumber(); // what is on the clipboard now was already seen (or is old)
        N.AddClipboardFormatListener(Program.Hwnd);
        Program.Listen((m, _, _) =>
        {
            if (m != N.WM_CLIPBOARDUPDATE) return;
            // apps often put several formats on one after another: look once they are done
            captureT?.Dispose();
            captureT = Main.After(0.08, () => { captureT = null; Capture(0); });
        });
        shotsAt = ShotDir();
        seenShots = new HashSet<string>(ListShots(), StringComparer.OrdinalIgnoreCase);
        CheckFiles();
        Send(force: true);
        int tick = 0;
        Main.Every(10, () =>
        {
            CheckFiles();
            if (++tick % 6 == 0) { var d = ShotDir(); if (d != shotsAt) { shotsAt = d; seenShots = new(ListShots(), StringComparer.OrdinalIgnoreCase); WatchShots(); } }
        });
        WatchShots();
    }

    // ---------- the store ----------
    void Save() => Util.WriteAtomic(storeFile, J.Bytes(s));
    string Blob(string name) => Path.Combine(blobs, name);
    void WriteBlob(string name, byte[] d) => Util.WriteAtomic(Blob(name), d);
    void DropBlobs(int id)
    {
        try { foreach (var f in Directory.GetFiles(blobs, id + ".*")) File.Delete(f); } catch { }
    }
    static string Sha(byte[] d) => Convert.ToHexString(SHA256.HashData(d))[..24].ToLowerInvariant();
    static string Tilde(string p) => Util.Tilde(p);
    static bool InBin(string p) => p.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase);

    void Send(bool force = false)
    {
        var outl = new JsonArray();
        foreach (var it in All)
        {
            var o = new JsonObject { ["id"] = J.L(it["id"]), ["t"] = J.D(it["t"]), ["kind"] = J.S(it["kind"]) };
            if (J.S(it["text"]) is string x) o["text"] = x;
            if (J.S(it["info"]) is string i) o["info"] = i;
            if (J.B(it["shot"]) == true) o["shot"] = true;
            if (J.Arr(it["files"]) is JsonArray f)
            {
                o["name"] = f.Count > 0 ? Path.GetFileName(J.S(f[0]) ?? "") : "";
                o["n"] = f.Count;
                if (J.B(J.Arr(it["dirs"])?.FirstOrDefault()) == true) o["dir"] = true;
            }
            if (J.S(it["thumb"]) is string th && File.Exists(Blob(th))) o["thumb"] = "/clip/" + th;
            outl.Add((JsonNode?)(o));
        }
        var sig = J.Str(outl);
        if (!force && sig == lastSent) return;
        lastSent = sig;
        app.Hub.Set("clipboard", new JsonObject { ["items"] = outl, ["at"] = Util.NowMs() });
    }

    /// Adds a copy (or moves the same one up). fill runs off the main loop for a new item (blobs, thumbnails).
    void Add(JsonObject cand, Action<JsonObject>? fill)
    {
        var now = (double)Util.NowMs();
        var hash = J.S(cand["hash"]);
        if (All.FirstOrDefault(x => J.S(x["hash"]) == hash) is JsonObject old)
        {
            Items.Remove(old);
            old["t"] = now;
            if (J.B(cand["shot"]) == true) old["shot"] = true;
            Items.Insert(0, old);
            Save(); Send();
            return;
        }
        int id = J.I(s["next"]) ?? 1;
        s["next"] = id + 1;
        cand["id"] = id; cand["t"] = now;
        Items.Insert(0, cand);
        while (Items.Count > app.Config.ClipKeep)
        {
            var last = (JsonObject)Items[^1]!;
            Items.RemoveAt(Items.Count - 1);
            DropBlobs(J.I(last["id"]) ?? 0);
        }
        Save(); Send();
        if (fill == null) return;
        // the item shows at once; its thumbnail (and size) follow
        var work = (JsonObject)cand.DeepClone();
        Main.Background(() =>
        {
            fill(work);
            Main.Post(() =>
            {
                if (All.FirstOrDefault(x => J.I(x["id"]) == id) is not JsonObject it) { DropBlobs(id); return; }
                foreach (var k in new[] { "thumb", "info", "reps", "saved" }) if (work[k] != null) it[k] = work[k]!.DeepClone();
                Save(); Send();
            });
        });
    }

    /// a file item's thumbnail: the picture itself for an image file, otherwise the first file's icon (off the main loop)
    void FileThumb(JsonObject it)
    {
        var files = (J.Arr(it["files"]) ?? []).Select(J.S).OfType<string>().ToList();
        if (files.Count == 0) return;
        var first = files[0];
        int id = J.I(it["id"]) ?? 0;
        var ext = Path.GetExtension(first).TrimStart('.').ToLowerInvariant();
        if (pictureExt.Contains(ext) && Util.ReadBytes(first) is byte[] d && Img.Thumb(d, 360) is var (jpg, dims))
        {
            WriteBlob($"{id}.thumb.jpg", jpg); it["thumb"] = $"{id}.thumb.jpg";
            if (files.Count == 1) it["info"] = dims + " · " + Tilde(Path.GetDirectoryName(first) ?? "");
            return;
        }
        if (Img.ShellIcon(first, 96) is byte[] png) { WriteBlob($"{id}.thumb.png", png); it["thumb"] = $"{id}.thumb.png"; }
    }

    static JsonObject FileItem(List<string> paths, bool shot)
    {
        var f = new JsonArray(); var dirs = new JsonArray();
        foreach (var p in paths) { f.Add((JsonNode?)(p)); dirs.Add((JsonNode?)(Directory.Exists(p))); }
        var parent = Tilde(Path.GetDirectoryName(paths[0]) ?? "");
        var o = new JsonObject
        {
            ["kind"] = "files", ["hash"] = "f" + Sha(Encoding.UTF8.GetBytes(string.Join("\n", paths))),
            ["info"] = paths.Count > 1 ? $"{paths.Count} items · {parent}" : parent, ["files"] = f, ["dirs"] = dirs,
        };
        if (shot) o["shot"] = true;
        return o;
    }

    // ---------- reading the clipboard ----------
    static bool Open()
    {
        for (int i = 0; i < 8; i++)
        {
            if (N.OpenClipboard(Program.Hwnd)) return true;
            Thread.Sleep(15); // another app has it open for a moment
        }
        return false;
    }
    static byte[]? Data(uint f)
    {
        var h = N.GetClipboardData(f);
        if (h == IntPtr.Zero) return null;
        var p = N.GlobalLock(h);
        if (p == IntPtr.Zero) return null;
        try
        {
            long n = (long)N.GlobalSize(h).ToUInt64();
            if (n <= 0 || n > 60_000_000) return null;
            var d = new byte[n];
            Marshal.Copy(p, d, 0, (int)n);
            return d;
        }
        finally { N.GlobalUnlock(h); }
    }
    static string? Text(uint f)
    {
        if (Data(f) is not byte[] d) return null;
        var s = Encoding.Unicode.GetString(d);
        int z = s.IndexOf('\0');
        return z >= 0 ? s[..z] : s;
    }
    static List<string>? Files()
    {
        var h = N.GetClipboardData(N.CF_HDROP);
        if (h == IntPtr.Zero) return null;
        uint n = N.DragQueryFile(h, 0xFFFFFFFF, null, 0);
        var l = new List<string>();
        for (uint i = 0; i < n; i++)
        {
            uint len = N.DragQueryFile(h, i, null, 0);
            var sb = new StringBuilder((int)len + 1);
            N.DragQueryFile(h, i, sb, (uint)sb.Capacity);
            l.Add(sb.ToString());
        }
        return l;
    }

    void Capture(int again)
    {
        var seq = N.GetClipboardSequenceNumber();
        if (seq == lastSeq && again == 0) return;
        if (!Open())
        {
            if (again < 5) Main.After(0.2, () => Capture(again + 1));
            return;
        }
        lastSeq = seq;
        JsonObject? cand = null; Action<JsonObject>? fill = null;
        try
        {
            if (N.IsClipboardFormatAvailable(fmtExclude) || N.IsClipboardFormatAvailable(fmtIgnore)) return;
            if (N.IsClipboardFormatAvailable(fmtHistory) && Data(fmtHistory) is { Length: >= 4 } hd && BitConverter.ToInt32(hd, 0) == 0) return;
            // put back from the phone: move it up
            if (N.IsClipboardFormatAvailable(fmtMarker))
            {
                if (int.TryParse(Text(fmtMarker), out var mid) && All.FirstOrDefault(x => J.I(x["id"]) == mid) is JsonObject it)
                {
                    Items.Remove(it); it["t"] = (double)Util.NowMs(); Items.Insert(0, it);
                    Save(); Send();
                }
                return;
            }
            if (N.IsClipboardFormatAvailable(N.CF_HDROP) && Files() is { Count: > 0 } files)
            {
                cand = FileItem(files, false); fill = FileThumb;
                return;
            }
            byte[]? png = N.IsClipboardFormatAvailable(fmtPng) ? Data(fmtPng) : null;
            byte[]? dib = N.IsClipboardFormatAvailable(N.CF_DIB) ? Data(N.CF_DIB) : null;
            if (png is { Length: > 0 } || dib is { Length: > 40 })
            {
                cand = new JsonObject { ["kind"] = "image", ["hash"] = "i" + Sha(png ?? dib!) };
                fill = it =>
                {
                    int id = J.I(it["id"]) ?? 0;
                    var reps = new JsonObject();
                    var pic = png;
                    if (dib != null) { WriteBlob($"{id}.dib", dib); reps["DIB"] = $"{id}.dib"; pic ??= Img.ToPng(Img.DibToBmp(dib)); }
                    if (pic != null) { WriteBlob($"{id}.png", pic); reps["PNG"] = $"{id}.png"; }
                    it["reps"] = reps;
                    if (pic != null && Img.Thumb(pic, 360) is var (jpg, dims)) { WriteBlob($"{id}.thumb.jpg", jpg); it["thumb"] = $"{id}.thumb.jpg"; it["info"] = dims; }
                };
                return;
            }
            if (N.IsClipboardFormatAvailable(N.CF_UNICODETEXT) && Text(N.CF_UNICODETEXT) is string str && str.Trim().Length > 0)
            {
                var d = Encoding.UTF8.GetBytes(str);
                if (d.Length > 20_000_000) return;
                byte[]? html = N.IsClipboardFormatAvailable(fmtHtml) ? Data(fmtHtml) : null, rtf = N.IsClipboardFormatAvailable(fmtRtf) ? Data(fmtRtf) : null;
                int chars = new StringInfo(str).LengthInTextElements, lines = str.Split('\n').Length;
                cand = new JsonObject
                {
                    ["kind"] = "text", ["hash"] = "t" + Sha(d), ["text"] = Config.Cut(str, 600),
                    ["info"] = lines > 1 ? $"{lines} lines · {chars} chars" : $"{chars} chars",
                };
                fill = it =>
                {
                    int id = J.I(it["id"]) ?? 0;
                    var reps = new JsonObject { ["text"] = $"{id}.txt" };
                    WriteBlob($"{id}.txt", d);
                    if (html is { Length: < 5_000_000 }) { WriteBlob($"{id}.html", html); reps["html"] = $"{id}.html"; }
                    if (rtf is { Length: < 5_000_000 }) { WriteBlob($"{id}.rtf", rtf); reps["rtf"] = $"{id}.rtf"; }
                    it["reps"] = reps;
                };
            }
        }
        finally
        {
            N.CloseClipboard();
            if (cand != null) Add(cand, fill);
        }
    }

    /// files deleted or put in the Recycle Bin drop out
    public void CheckFiles()
    {
        bool changed = false;
        foreach (var it in All.ToList())
        {
            if (J.S(it["kind"]) != "files" || J.Arr(it["files"]) is not JsonArray refs) continue;
            var paths = refs.Select(J.S).OfType<string>().ToList();
            var dirs = (J.Arr(it["dirs"]) ?? []).Select(J.B).ToList();
            var alive = new List<(string, bool)>();
            for (int k = 0; k < paths.Count; k++)
                if ((File.Exists(paths[k]) || Directory.Exists(paths[k])) && !InBin(paths[k])) alive.Add((paths[k], k < dirs.Count && dirs[k] == true));
            if (alive.Count == paths.Count) continue;
            changed = true;
            if (alive.Count == 0) { Items.Remove(it); DropBlobs(J.I(it["id"]) ?? 0); continue; }
            var f = new JsonArray(); var dd = new JsonArray();
            foreach (var (p, isDir) in alive) { f.Add((JsonNode?)(p)); dd.Add((JsonNode?)(isDir)); }
            it["files"] = f; it["dirs"] = dd;
            var parent = Tilde(Path.GetDirectoryName(alive[0].Item1) ?? "");
            it["info"] = alive.Count > 1 ? $"{alive.Count} items · {parent}" : parent;
        }
        if (changed) { Save(); Send(); }
    }

    // ---------- screenshots (Win+PrtScn and the Snipping Tool save them in Pictures\Screenshots) ----------
    static string ShotDir() => N.KnownFolder(new Guid("b7bede81-df94-4682-a7d8-57a52620b86f"))
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots");
    IEnumerable<string> ListShots()
    {
        try { return Directory.Exists(shotsAt) ? Directory.EnumerateFiles(shotsAt).Where(f => !Path.GetFileName(f).StartsWith('.')).ToList() : []; }
        catch { return []; }
    }
    void ScanShots()
    {
        if (!app.Config.Screenshots) { seenShots = new(ListShots(), StringComparer.OrdinalIgnoreCase); return; }
        var now = DateTime.UtcNow;
        foreach (var p in ListShots())
        {
            if (seenShots.Contains(p)) continue;
            seenShots.Add(p);
            if (!pictureExt.Contains(Path.GetExtension(p).TrimStart('.').ToLowerInvariant())) continue;
            DateTime m;
            try { m = File.GetLastWriteTimeUtc(p); } catch { continue; }
            if ((now - m).TotalSeconds < 120) Add(FileItem([p], true), FileThumb);
        }
        if (seenShots.Count > 5000) seenShots = new(ListShots(), StringComparer.OrdinalIgnoreCase);
    }
    void WatchShots()
    {
        shotWatch?.Dispose(); shotWatch = null;
        if (!Directory.Exists(shotsAt)) { Log.W($"clipboard: no screenshots folder ({Tilde(shotsAt)}) yet"); return; }
        try
        {
            var w = new FileSystemWatcher(shotsAt) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite, IncludeSubdirectories = false };
            FileSystemEventHandler h = (_, _) => Main.Post(() =>
            {
                shotT?.Dispose();
                shotT = Main.After(0.4, () => { shotT = null; ScanShots(); });
            });
            w.Created += h; w.Renamed += (o, e) => h(o, e);
            w.EnableRaisingEvents = true;
            shotWatch = w;
        }
        catch (Exception e) { Log.W($"clipboard: cannot watch {Tilde(shotsAt)}: {e.Message}"); }
    }

    // ---------- from the phone: 9 the page is on screen, 8 clear all, else id*10 + 1 paste, 2 copy, 3 delete, 4 show in Explorer ----------
    public void Act(int n)
    {
        switch (n)
        {
            case 9: CheckFiles(); Send(); break;
            case 8:
                foreach (var it in All) DropBlobs(J.I(it["id"]) ?? 0);
                Items.Clear(); Save(); Send(force: true);
                break;
            default:
                int id = n / 10;
                switch (n % 10)
                {
                    case 1: PutBack(id, paste: true); break;
                    case 2: PutBack(id, paste: false); break;
                    case 3:
                        if (All.FirstOrDefault(x => J.I(x["id"]) == id) is JsonObject it) Items.Remove(it);
                        DropBlobs(id); Save(); Send();
                        break;
                    case 4: Show(id); break;
                }
                break;
        }
    }

    /// A file (a screenshot) is selected in Explorer where it is. A picture copied without a file is saved once, as a file
    /// in the screenshots folder, then selected; asking again shows the same file.
    void Show(int id)
    {
        if (All.FirstOrDefault(x => J.I(x["id"]) == id) is not JsonObject it) { Log.W($"clipboard: item {id} not found"); return; }
        if (J.S(it["kind"]) == "files")
        {
            var paths = (J.Arr(it["files"]) ?? []).Select(J.S).OfType<string>().Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
            if (paths.Count == 0) CheckFiles(); else { Fg.Allow(); N.ShowInExplorer(paths); }
            return;
        }
        if (J.S(it["kind"]) != "image") return;
        if (J.S(it["saved"]) is string sp && File.Exists(sp) && !InBin(sp)) { Fg.Allow(); N.ShowInExplorer([sp]); return; }
        var reps = J.Obj(it["reps"]);
        byte[]? png = J.S(reps?["PNG"]) is string pn ? Util.ReadBytes(Blob(pn)) : null;
        if (png == null) { Log.W("clipboard: could not save the picture"); return; }
        var d = string.IsNullOrEmpty(shotsAt) ? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) : shotsAt;
        Util.EnsureDir(d);
        var when = DateTimeOffset.FromUnixTimeMilliseconds((long)(J.D(it["t"]) ?? 0)).ToLocalTime();
        var name = "Clipboard picture " + when.ToString("yyyy-MM-dd 'at' HH.mm.ss", CultureInfo.InvariantCulture);
        var path = Path.Combine(d, name + ".png");
        for (int k = 2; File.Exists(path); k++) path = Path.Combine(d, $"{name} {k}.png");
        try { File.WriteAllBytes(path, png); }
        catch { Log.W($"clipboard: could not save the picture in {Tilde(d)}"); return; }
        seenShots.Add(path); // ours, not a new screenshot
        it["saved"] = path; Save();
        Fg.Allow();
        N.ShowInExplorer([path]);
        Log.W($"clipboard: saved a copied picture as {Tilde(path)}");
    }

    static IntPtr Global(byte[] d)
    {
        var h = N.GlobalAlloc(N.GMEM_MOVEABLE, (UIntPtr)d.Length);
        var p = N.GlobalLock(h);
        Marshal.Copy(d, 0, p, d.Length);
        N.GlobalUnlock(h);
        return h;
    }
    static byte[] Utf16(string s) => Encoding.Unicode.GetBytes(s + "\0");

    void PutBack(int id, bool paste)
    {
        // with the PC locked, Ctrl+V would land in the lock screen's password box
        if (paste && pf.Locked) { Log.W("clipboard: paste refused, the PC is locked"); return; }
        if (All.FirstOrDefault(x => J.I(x["id"]) == id) is not JsonObject it) { Log.W($"clipboard: item {id} not found"); return; }
        var formats = new List<(uint, byte[])>();
        var reps = J.Obj(it["reps"]);
        byte[]? Rep(string k) => J.S(reps?[k]) is string b ? Util.ReadBytes(Blob(b)) : null;
        switch (J.S(it["kind"]))
        {
            case "files":
                var paths = (J.Arr(it["files"]) ?? []).Select(J.S).OfType<string>().Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
                if (paths.Count == 0) { CheckFiles(); return; }
                // DROPFILES: 20-byte header, then the paths in UTF-16, each ending in a 0, and one more 0 at the end
                var list = Encoding.Unicode.GetBytes(string.Join("\0", paths) + "\0\0");
                var df = new byte[20 + list.Length];
                BitConverter.GetBytes(20).CopyTo(df, 0);
                BitConverter.GetBytes(1).CopyTo(df, 16); // wide characters
                list.CopyTo(df, 20);
                formats.Add((N.CF_HDROP, df));
                formats.Add((fmtDropEffect, BitConverter.GetBytes(1))); // paste copies (not moves)
                // a screenshot pastes as a picture into chats and documents, and as the file in Explorer
                if (paths.Count == 1 && Path.GetExtension(paths[0]).Equals(".png", StringComparison.OrdinalIgnoreCase) && Util.ReadBytes(paths[0]) is byte[] sp)
                    formats.Add((fmtPng, sp));
                break;
            case "image":
                if (Rep("PNG") is byte[] png) formats.Add((fmtPng, png));
                if (Rep("DIB") is byte[] dib) formats.Add((N.CF_DIB, dib));
                break;
            default:
                if (Rep("text") is byte[] t) formats.Add((N.CF_UNICODETEXT, Utf16(Encoding.UTF8.GetString(t))));
                else if (J.S(it["text"]) is string tx) formats.Add((N.CF_UNICODETEXT, Utf16(tx)));
                if (Rep("html") is byte[] h) formats.Add((fmtHtml, h));
                if (Rep("rtf") is byte[] r) formats.Add((fmtRtf, r));
                break;
        }
        if (formats.Count == 0) return;
        formats.Add((fmtMarker, Utf16(id.ToString())));
        if (!Open()) { Log.W("clipboard: the clipboard is busy"); return; }
        try
        {
            N.EmptyClipboard();
            foreach (var (f, d) in formats)
            {
                var h = Global(d);
                if (N.SetClipboardData(f, h) == IntPtr.Zero) N.GlobalFree(h);
            }
        }
        finally { N.CloseClipboard(); }
        if (!paste) return;
        // press Ctrl, tap V, release Ctrl, as a person would (off the main loop: it waits a moment first)
        Main.Background(() => { Thread.Sleep(60); N.Keys(N.VK_CONTROL, N.VK_V); });
    }
}

/// The phone covers every page while the PC is locked: mac-lock (its name on the wire) is sent on each lock and unlock,
/// and refreshed every minute with a 3-minute life, so the cover goes away by itself if MyDock stops.
public sealed class LockWatch(Hub hub)
{
    long? since;
    bool known;

    public bool Locked => since != null;

    public void Start()
    {
        N.WTSRegisterSessionNotification(Program.Hwnd, 0 /* this session */);
        Program.Listen((m, w, _) =>
        {
            if (m != N.WM_WTSSESSION_CHANGE) return;
            if ((int)w == N.WTS_SESSION_LOCK) Set(true);
            else if ((int)w == N.WTS_SESSION_UNLOCK) Set(false);
        });
        Set(LockedNow());
        Main.Every(60, () => Set(Locked));
    }

    /// While the PC is locked the input desktop is the lock screen's, which this user's apps cannot open.
    static bool LockedNow()
    {
        var d = N.OpenInputDesktop(0, false, 0x0100 /* DESKTOP_SWITCHDESKTOP */);
        if (d == IntPtr.Zero) return true;
        N.CloseDesktop(d);
        return false;
    }

    void Set(bool on)
    {
        if (!known || on != (since != null)) { since = on ? Util.NowMs() : null; Log.W(on ? "PC locked" : "PC unlocked"); }
        known = true;
        hub.Set("mac-lock", new JsonObject { ["value"] = on ? "locked" : "unlocked", ["locked"] = on, ["since"] = since }, 180);
    }
}
