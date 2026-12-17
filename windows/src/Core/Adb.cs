// MyDock: the cable link to an Android phone (mac/Sources/Adb.swift). adb's own server tells us when a phone comes and
// goes (host:track-devices on 127.0.0.1:5037), so nothing is polled. For each phone that comes: the phone's
// 127.0.0.1:8790 is pointed at MyDock's cable port (adb reverse), the MyDock phone app is installed or updated if needed,
// given the cable's key, and started. adb itself is Google's platform-tools: Android Studio's, or the copy that comes inside MyDock.

using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace MyDock;

public sealed class Adb
{
    readonly Func<string?> findExe;
    readonly SerialQueue q = new("adb"); // adb commands, one at a time
    readonly int apkVersion = int.TryParse(Res.Text("apk/apk-version.txt")?.Trim(), out var v) ? v : 0;
    TcpClient? conn;
    int gen;
    readonly List<byte> buf = [];
    public Dictionary<string, string> Devices { get; private set; } = []; // serial -> state
    readonly HashSet<string> ready = [];                                   // phones set up
    public Action<bool>? OnChange;
    public Func<(string fp, string key)?>? Handover; // what the phone app needs for the cable
    public string Status = "Looking for the phone";
    double retry = 1;
    bool started;

    public Adb(Func<string?> findExe) { this.findExe = findExe; }

    /// MyDock's own copy of adb is only for the cable: it does not look for phones on the network (Windows Firewall would ask about it)
    static (int code, string output)? Run(string x, IEnumerable<string> args, double timeoutSec, string? input = null) =>
        Util.Run(x, args, timeoutSec, input, x.StartsWith(K.DataDir, StringComparison.OrdinalIgnoreCase) ? ("ADB_MDNS", "0") : null);

    public string? Exe => findExe();
    public string? Serial => ready.Order(StringComparer.Ordinal).FirstOrDefault();
    public bool Connected => Serial != null;
    public bool HasApk => apkVersion > 0 && Res.Bytes("apk/MyDock.apk") != null;

    public void Start()
    {
        if (Exe == null) { Status = "The USB tool (adb) is missing"; Log.W("adb: not found"); return; }
        if (started) return;
        started = true;
        Track();
    }

    // ---------- adb server's device list ----------
    void Track()
    {
        int g = ++gen;
        var c = new TcpClient();
        conn = c;
        buf.Clear();
        _ = Run(c, g);
    }

    async Task Run(TcpClient c, int g)
    {
        bool connected = false;
        try
        {
            await c.ConnectAsync("127.0.0.1", 5037).WaitAsync(TimeSpan.FromSeconds(5));
            connected = true;
            var s = c.GetStream();
            const string cmd = "host:track-devices";
            await s.WriteAsync(Encoding.ASCII.GetBytes(cmd.Length.ToString("x4") + cmd));
            Main.Post(() => { if (g == gen) retry = 1; });
            var b = new byte[65536];
            while (true)
            {
                int n = await s.ReadAsync(b);
                if (n <= 0) break;
                var chunk = b[..n];
                await Main.Invoke(() => { if (g == gen) { buf.AddRange(chunk); Parse(); } });
            }
        }
        catch { }
        Main.Post(() => Lost(c, g, startServer: !connected));
    }

    void Parse()
    {
        static bool Starts(List<byte> b, string s) => b.Count >= 4 && Encoding.ASCII.GetString(b.GetRange(0, 4).ToArray()) == s;
        if (Starts(buf, "OKAY")) buf.RemoveRange(0, 4);
        if (Starts(buf, "FAIL")) { Log.W("adb: track-devices refused"); buf.Clear(); return; }
        while (buf.Count >= 4 && int.TryParse(Encoding.ASCII.GetString(buf.GetRange(0, 4).ToArray()), System.Globalization.NumberStyles.HexNumber, null, out var n)
               && buf.Count >= 4 + n)
        {
            var body = Encoding.UTF8.GetString(buf.GetRange(4, n).ToArray());
            buf.RemoveRange(0, 4 + n);
            var now = new Dictionary<string, string>();
            foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = line.Split('\t');
                if (p.Length >= 2) now[p[0]] = p[1].Trim();
            }
            Update(now);
        }
    }

    void Lost(TcpClient c, int g, bool startServer)
    {
        try { c.Dispose(); } catch { }
        if (g != gen) return;
        conn = null;
        Update([]);
        // adb's server is not running (or restarted): start it, then listen again; a little longer each time
        var wait = retry;
        retry = Math.Min(30, retry * 2);
        if (startServer && Exe is string x) q.Post(() => Run(x, ["start-server"], 20));
        Main.After(wait, () => { if (conn == null && g == gen) Track(); });
    }

    void Update(Dictionary<string, string> now)
    {
        bool was = Connected;
        foreach (var (s, st) in now) if (st == "device" && (!Devices.TryGetValue(s, out var o) || o != "device")) Setup(s);
        foreach (var s in ready.ToList()) if (!now.TryGetValue(s, out var st) || st != "device") { ready.Remove(s); Log.W($"adb: {s} gone"); }
        Devices = now;
        if (now.Count == 0) Status = "Phone not connected";
        else if (ready.Count == 0 && now.Values.FirstOrDefault(x => x != "device") is string st)
            Status = st == "unauthorized" ? "Allow USB debugging on the phone" : $"Phone: {st}";
        if (was != Connected) OnChange?.Invoke(Connected);
    }

    /// The phone app, written out next to the settings when it is about to be installed.
    string? ApkFile()
    {
        if (!HasApk) return null;
        var f = K.P($"MyDock-{apkVersion}.apk");
        if (!File.Exists(f))
        {
            foreach (var old in Directory.GetFiles(K.DataDir, "MyDock-*.apk")) try { File.Delete(old); } catch { }
            Util.WriteAtomic(f, Res.Bytes("apk/MyDock.apk")!);
        }
        return File.Exists(f) ? f : null;
    }

    // ---------- one phone ----------
    public void Setup(string s, bool forceInstall = false)
    {
        if (Exe is not string x) return;
        Status = "Setting up the phone";
        var link = Handover?.Invoke();
        q.Post(() =>
        {
            var t0 = DateTime.UtcNow;
            if (Run(x, ["-s", s, "reverse", $"tcp:{K.Port}", $"tcp:{K.CablePort}"], 10)?.code != 0)
            {
                Log.W($"adb: reverse failed on {s}");
                Main.Post(() => Status = "Could not reach the phone");
                return;
            }
            int have = InstalledVersion(x, s);
            string note = ""; string? problem = null;
            if (HasApk && (forceInstall || have < apkVersion) && ApkFile() is string apk)
            {
                Main.Post(() => Status = "Installing MyDock on the phone — confirm on the phone if it asks");
                var r = Run(x, ["-s", s, "install", "-r", apk], 180);
                if (r?.code == 0) { have = apkVersion; note = $" (installed version {apkVersion})"; }
                else
                {
                    var o = (r?.output ?? "timed out").Replace("\n", " ");
                    var m = Regex.Match(o, "INSTALL_[A-Z_]+");
                    var code = m.Success ? m.Value : o[Math.Max(0, o.Length - 160)..];
                    note = $" (install failed: {code})";
                    // Xiaomi and some others refuse installs over USB unless the person allows them on the phone
                    problem = code == "INSTALL_FAILED_USER_RESTRICTED"
                        ? "Install refused by the phone: turn on “Install via USB” in Developer options, then Reinstall"
                        : $"The phone app could not be installed ({code})";
                }
            }
            if (have > 0)
            {
                bool given = GiveKey(x, s, link);
                Run(x, ["-s", s, "shell", "am", "start", "-n", K.PhoneActivity], 10);
                // some phones do not wake an app for this: now that it is open, it can be told
                for (int i = 0; i < 3 && !given; i++) { Thread.Sleep(700); given = GiveKey(x, s, link); }
                if (!given)
                {
                    note += " (the phone app did not take the cable's key)";
                    problem ??= "The MyDock app on the phone is too old: Reinstall the phone app";
                }
            }
            Log.W($"adb: {s} ready in {(int)(DateTime.UtcNow - t0).TotalMilliseconds} ms{note}");
            int h = have;
            Main.Post(() =>
            {
                if (!Devices.TryGetValue(s, out var st) || st != "device") return;
                bool was = Connected;
                ready.Add(s);
                Status = problem ?? (h > 0 ? "Phone connected" : "Phone connected — MyDock app not installed");
                if (!was) OnChange?.Invoke(true);
            });
        });
    }

    /// Gives the phone app the cable's key. Through the shell's input, so the key is in no list of running programs, and to
    /// a receiver that only adb may call (it answers 1).
    static bool GiveKey(string x, string s, (string fp, string key)? link)
    {
        if (link is not var (fp, key)) return false;
        // the flags: an app that was never opened is told too, and at once
        var r = Run(x, ["-s", s, "shell"], 10, $"am broadcast -f 268435488 -n {K.PhoneKeyReceiver} --es fp {fp} --es key {key} </dev/null\nexit\n");
        return r?.output.Contains("result=1") == true;
    }

    static int InstalledVersion(string x, string s)
    {
        var r = Run(x, ["-s", s, "shell", "pm", "list", "packages", "--show-versioncode", K.PhonePackage], 10);
        if (r == null) return 0;
        var m = Regex.Match(r.Value.output, "versionCode:(\\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }

    public void Reinstall()
    {
        var s = Serial ?? Devices.FirstOrDefault(d => d.Value == "device").Key;
        if (s != null) Setup(s, forceInstall: true);
    }
    public void OpenOnPhone()
    {
        if (Serial is string s && Exe is string x) q.Post(() => Run(x, ["-s", s, "shell", "am", "start", "-n", K.PhoneActivity], 10));
    }

    static readonly Regex locRe = new("Location\\[\\w+ (-?\\d+\\.\\d+),(-?\\d+\\.\\d+) .*?et=\\+([0-9dhms]+)"), unitRe = new("(\\d+)(ms|d|h|m|s)");

    /// The phone's newest last-known location (blocking: call off the main loop).
    public (double lat, double lon)? Location()
    {
        var s = Main.Invoke(() => Serial).GetAwaiter().GetResult();
        if (s == null || Exe is not string x || Run(x, ["-s", s, "shell", "dumpsys", "location"], 10) is not var (_, o)) return null;
        (double, double, double)? best = null;
        foreach (Match m in locRe.Matches(o))
        {
            if (!double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var la)
                || !double.TryParse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture, out var lo)) continue;
            double ms = 0;
            foreach (Match u in unitRe.Matches(m.Groups[3].Value))
                ms += double.Parse(u.Groups[1].Value) * u.Groups[2].Value switch { "d" => 864e5, "h" => 36e5, "m" => 6e4, "s" => 1e3, _ => 1 };
            if (best == null || ms > best.Value.Item3) best = (la, lo, ms);
        }
        return best is var (a, b, _) ? (a, b) : null;
    }
}
