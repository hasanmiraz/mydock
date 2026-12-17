// MyDock: the phone's only link to the computer. A small HTTP/1.1 server with one Server-Sent Events stream per phone
// instead of polling. Three ways in, each with its own key: the cable (Cable.cs, TLS), Wi‑Fi (Wireless.cs, TLS), and
// 127.0.0.1:8790 for the Customise window. Mirrors mac/Sources/Server.swift: the same parsing limits, cookies, host check and answers.
//
// Threads: sockets are read and written off the main loop; each parsed request is handled on the main loop, in order.

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace MyDock;

public sealed class Request
{
    public string Method = "", Path = "/";
    public Dictionary<string, string> Query = new(), Headers = new();
    public byte[] Body = [];
    public string? Q(string k) => Query.TryGetValue(k, out var v) ? v : null;
    public int? Qi(string k) => int.TryParse(Q(k), System.Globalization.NumberStyles.AllowLeadingSign, null, out var n) ? n : null;
    public string? H(string k) => Headers.TryGetValue(k, out var v) ? v : null;
}

public enum Way { Window, Cable, Wifi }

public sealed class Conn
{
    readonly Stream s;
    readonly HttpServer server;
    public readonly Way Way;
    public bool Lan => Way == Way.Wifi;
    public string? Device;             // the paired phone it proved to be (Wi‑Fi only)
    public bool Streaming;
    public bool Closed;
    readonly Channel<byte[]> outq = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    long queued;
    readonly Timer idle;
    readonly IDisposable? sock;

    internal Conn(Stream s, IDisposable? sock, HttpServer server, Way way)
    {
        this.s = s; this.sock = sock; this.server = server; Way = way;
        idle = new Timer(_ => Main.Post(() => { if (!Streaming) Close(); }));
    }

    internal void Start()
    {
        ArmIdle();
        _ = WriteLoop();
        _ = ReadLoop();
    }

    void ArmIdle() { if (!Streaming && !Closed) idle.Change(TimeSpan.FromSeconds(75), Timeout.InfiniteTimeSpan); }

    // ---------- reading ----------
    async Task ReadLoop()
    {
        var buf = new byte[65536];
        var acc = new MemoryStream();
        try
        {
            while (!Closed)
            {
                int n = await s.ReadAsync(buf);
                if (n <= 0) break;
                if (Streaming) continue; // a stream only listens for the phone going away
                acc.Write(buf, 0, n);
                while (!Closed && !Streaming)
                {
                    var r = Parse(acc, out bool bad);
                    if (bad) { await Main.Invoke(Close); return; }
                    if (r == null) break;
                    ArmIdle();
                    await Main.Invoke(() => server.Handle(r, this));
                }
            }
        }
        catch (Exception e) when (e is not IOException and not ObjectDisposedException) { Log.W("server: read: " + e); }
        catch { }
        await Main.Invoke(Close);
    }

    static readonly byte[] crlf2 = "\r\n\r\n"u8.ToArray();

    /// One request from the front of the buffer, or null while it is still on its way.
    static Request? Parse(MemoryStream acc, out bool bad)
    {
        bad = false;
        var data = acc.GetBuffer().AsSpan(0, (int)acc.Length);
        int he = data.IndexOf(crlf2);
        if (he < 0) { if (data.Length > 16384) bad = true; return null; }
        var head = Encoding.UTF8.GetString(data[..he]);
        var lines = head.Split("\r\n");
        var first = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (first.Length < 2) { bad = true; return null; }
        var r = new Request { Method = first[0] };
        foreach (var l in lines.Skip(1))
        {
            int i = l.IndexOf(':');
            if (i < 0) continue;
            r.Headers[l[..i].ToLowerInvariant()] = l[(i + 1)..].Trim(' ', '\t');
        }
        int len = int.TryParse(r.H("content-length") ?? "0", out var x) ? x : 0;
        if (len > 2_000_000 || len < 0) { bad = true; return null; }
        int bodyStart = he + 4;
        if (data.Length - bodyStart < len) return null; // the rest of the body is on its way
        r.Body = data.Slice(bodyStart, len).ToArray();
        var rest = data[(bodyStart + len)..].ToArray();
        acc.SetLength(0);
        acc.Write(rest);
        var target = first[1];
        int qm = target.IndexOf('?');
        var path = qm >= 0 ? target[..qm] : target;
        r.Path = Unescape(path.Length == 0 ? "/" : path) ?? "/";
        if (qm >= 0)
        {
            foreach (var kv in target[(qm + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int e = kv.IndexOf('=');
                var k = e >= 0 ? kv[..e] : kv;
                var v = e >= 0 ? kv[(e + 1)..] : "";
                r.Query[Unescape(k) ?? k] = e >= 0 ? (Unescape(v.Replace('+', ' ')) ?? "") : "";
            }
        }
        return r;
    }

    /// percent-decoding that fails (null) on bad input, as Swift's removingPercentEncoding does
    static string? Unescape(string s)
    {
        if (!s.Contains('%')) return s;
        var bytes = new List<byte>();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '%')
            {
                if (i + 2 >= s.Length || !Uri.IsHexDigit(s[i + 1]) || !Uri.IsHexDigit(s[i + 2])) return null;
                bytes.Add(Convert.ToByte(s.Substring(i + 1, 2), 16));
                i += 2;
            }
            else bytes.AddRange(Encoding.UTF8.GetBytes(s[i].ToString()));
        }
        try { return new UTF8Encoding(false, true).GetString(bytes.ToArray()); } catch { return null; }
    }

    // ---------- writing ----------
    void Enqueue(byte[] d)
    {
        if (Closed) return;
        if (Interlocked.Add(ref queued, d.Length) > 8_000_000) { Log.W("server: a phone stopped reading; dropping it"); Close(); return; }
        outq.Writer.TryWrite(d);
    }
    async Task WriteLoop()
    {
        try
        {
            await foreach (var d in outq.Reader.ReadAllAsync())
            {
                await s.WriteAsync(d);
                if (Interlocked.Add(ref queued, -d.Length) == 0) await s.FlushAsync(); // nothing more waiting
            }
        }
        catch (Exception e) { if (e is not IOException and not ObjectDisposedException) Log.W("server: write: " + e); Main.Post(Close); }
        try { s.Dispose(); } catch { }
        sock?.Dispose();
    }

    // ---------- answers (main loop) ----------
    public void Send(int status, string type, byte[] body, IDictionary<string, string>? headers = null)
    {
        if (Closed) return;
        var h = new StringBuilder();
        h.Append("HTTP/1.1 ").Append(status).Append(' ').Append(status == 200 ? "OK" : status == 304 ? "Not Modified" : "Error").Append("\r\n");
        h.Append("Content-Type: ").Append(type).Append("\r\nContent-Length: ").Append(body.Length).Append("\r\n");
        if (headers == null || !headers.ContainsKey("Cache-Control")) h.Append("Cache-Control: no-store\r\n");
        if (headers != null) foreach (var kv in headers) h.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
        h.Append("Connection: keep-alive\r\n\r\n");
        var hb = Encoding.UTF8.GetBytes(h.ToString());
        var all = new byte[hb.Length + body.Length];
        hb.CopyTo(all, 0); body.CopyTo(all, hb.Length);
        Enqueue(all);
    }
    public void Json(JsonNode? o, int status = 200) => Send(status, "application/json", J.Bytes(o));
    public void Ok() => Send(200, "application/json", "{\"ok\":true}"u8.ToArray());
    public void Fail(int status, string msg) => Send(status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(msg));

    /// Turns this connection into an event stream.
    public void BeginStream()
    {
        Streaming = true;
        idle.Change(Timeout.Infinite, Timeout.Infinite);
        Enqueue("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nX-Accel-Buffering: no\r\nConnection: keep-alive\r\n\r\nretry: 1500\n\n"u8.ToArray());
    }
    public void Event(byte[] payload)
    {
        if (Closed) return;
        var d = new byte[6 + payload.Length + 2];
        "data: "u8.CopyTo(d);
        payload.CopyTo(d, 6);
        d[^2] = (byte)'\n'; d[^1] = (byte)'\n';
        Enqueue(d);
    }
    public void Ping() => Event("{\"t\":\"p\"}"u8.ToArray());

    public void Close()
    {
        if (Closed) return;
        Closed = true;
        idle.Dispose();
        outq.Writer.TryComplete();
        try { sock?.Dispose(); } catch { } // ends the read loop
        server.Gone(this);
    }
}

public sealed class HttpServer
{
    public Action<Request, Conn>? Handler;
    public Action<int>? OnStreams;
    public Wireless? Wireless;
    public Cable? Cable;
    readonly HashSet<Conn> conns = [];
    readonly HashSet<Conn> streams = [];
    public const string CookieName = "mydock";
    public readonly string WindowKey = Util.RandomToken(32); // the Customise window's: new each time MyDock starts, never written down
    TcpListener? listener;
    Tick? pinger;

    public HttpServer()
    {
        try { File.Delete(K.P("token")); } catch { } // 1.0.0 kept one key for the cable and the window here
    }

    public void Start()
    {
        try
        {
            var l = new TcpListener(IPAddress.Loopback, K.Port);
            l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, OperatingSystem.IsWindows());
            l.Start(32);
            listener = l;
            Log.W($"server: listening on 127.0.0.1:{K.Port}");
            _ = AcceptLoop(l);
        }
        catch (Exception e)
        {
            Log.W($"server: {e.Message}; trying again in 3 s");
            Main.After(3, Start);
        }
    }

    async Task AcceptLoop(TcpListener l)
    {
        while (true)
        {
            Socket so;
            try { so = await l.AcceptSocketAsync(); }
            catch (Exception e) { Log.W("server: " + e.Message + "; trying again in 3 s"); Main.Post(() => { listener = null; Main.After(3, Start); }); return; }
            so.NoDelay = true;
            Main.Post(() => Accept(new NetworkStream(so, true), so, Way.Window));
        }
    }

    /// main loop
    public void Accept(Stream s, IDisposable? sock, Way way)
    {
        bool lan = way == Way.Wifi;
        // Wi‑Fi gets at most 48 of the 64 places, so nobody on the network can keep the cable out
        if (conns.Count >= 64 || (lan && conns.Count(x => x.Lan) >= 48)) { s.Dispose(); sock?.Dispose(); return; }
        var c = new Conn(s, sock, this, way);
        conns.Add(c); // kept here until it closes
        c.Start();
    }

    static string? CookieOf(Request r)
    {
        foreach (var part in (r.H("cookie") ?? "").Split(';'))
        {
            var kv = part.Trim().Split('=', 2);
            if (kv.Length == 2 && kv[0] == CookieName) return kv[1];
        }
        return null;
    }
    /// The key a request carries: a header (the first load, from the phone app or the window) or the cookie after that.
    static string? KeyOf(Request r) => r.H("x-mydock-device") ?? CookieOf(r);
    static bool Same(string a, string b) => System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    /// Wi‑Fi: a paired phone's own key. Cable: the key handed over through adb. Window: the one made for it.
    public bool Authorized(Request r, Conn c)
    {
        if (KeyOf(r) is not string t) return false;
        switch (c.Way)
        {
            case Way.Wifi:
                if (Wireless?.DeviceFor(t) is not string id) return false;
                c.Device = id;
                return true;
            case Way.Cable: return Cable != null && Same(t, Cable.Key);
            default: return Same(t, WindowKey);
        }
    }
    /// A request that proved itself with its key gets it back as the cookie, so the page's own requests carry it.
    public string KeyCookie(Request r, Conn c) =>
        $"{CookieName}={KeyOf(r)}; Path=/; SameSite=Strict; HttpOnly" + (c.Way == Way.Window ? "" : "; Secure; Max-Age=315360000");

    internal void Handle(Request r, Conn c)
    {
        if (c.Closed) return;
        if (!c.Lan) // Wi‑Fi requests are proved by the phone's key instead
        {
            var host = (r.H("host") ?? "").ToLowerInvariant();
            if (host != $"127.0.0.1:{K.Port}" && host != $"localhost:{K.Port}") { c.Fail(421, "wrong host"); return; }
        }
        try { Handler?.Invoke(r, c); }
        catch (Exception e) { Log.W($"server: {r.Path}: {e}"); c.Fail(500, "error"); }
    }

    /// Drops Wi‑Fi connections: one phone's (it was removed), or all (Wi‑Fi switched off).
    public void CloseLan(string? device)
    {
        foreach (var c in conns.ToList()) if (c.Lan && (device == null || c.Device == device)) c.Close();
    }
    public HashSet<string> LanDevicesOnline() => streams.Where(s => s.Lan && s.Device != null).Select(s => s.Device!).ToHashSet();
    public int LanStreams => streams.Count(s => s.Lan);
    public int StreamCount => streams.Count;

    public void AddStream(Conn c)
    {
        streams.Add(c);
        c.BeginStream();
        pinger ??= Main.Every(20, () => { foreach (var s in streams) s.Ping(); });
        OnStreams?.Invoke(streams.Count);
    }
    internal void Gone(Conn c)
    {
        conns.Remove(c);
        if (streams.Remove(c))
        {
            if (streams.Count == 0) { pinger?.Dispose(); pinger = null; }
            OnStreams?.Invoke(streams.Count);
        }
    }
    public void Broadcast(byte[] payload) { foreach (var s in streams) s.Event(payload); }
}

/// What the phone is shown: named values (the push keys the pages read), each sent once and then only when it changes.
public sealed class Hub
{
    sealed class Item { public byte[] Json = []; public long At, Exp; }
    readonly Dictionary<string, Item> items = [];
    readonly HttpServer server;

    public Hub(HttpServer s)
    {
        server = s;
        Main.Every(30, Expire);
    }

    /// ttl in seconds, 0 = keeps
    public void Set(string key, JsonNode? obj, double ttl = 0)
    {
        var d = J.Bytes(obj);
        long now = Util.NowMs(), exp = ttl > 0 ? now + (long)(ttl * 1000) : 0;
        if (items.TryGetValue(key, out var old) && old.Json.AsSpan().SequenceEqual(d)) { old.Exp = exp; return; }
        items[key] = new Item { Json = d, At = now, Exp = exp };
        server.Broadcast(Message(key, d, now));
    }
    public byte[]? Get(string key) => items.TryGetValue(key, out var it) ? it.Json : null;
    public void Remove(string key)
    {
        if (!items.Remove(key)) return;
        server.Broadcast(Encoding.UTF8.GetBytes("{\"t\":\"del\",\"k\":" + J.Quote(key) + "}"));
    }
    /// a one-off message (a notification): not kept
    public void Event(JsonObject obj) => server.Broadcast(J.Bytes(obj));

    static byte[] Message(string key, byte[] d, long at)
    {
        var head = Encoding.UTF8.GetBytes("{\"t\":\"push\",\"k\":" + J.Quote(key) + ",\"at\":" + at + ",\"d\":");
        return [.. head, .. d, (byte)'}'];
    }
    /// everything, for a phone that just connected
    public byte[] Snapshot(byte[] config, string ui)
    {
        var m = new MemoryStream();
        void W(string s) => m.Write(Encoding.UTF8.GetBytes(s));
        W("{\"t\":\"snap\",\"ui\":" + J.Quote(ui) + ",\"config\":");
        m.Write(config);
        W(",\"push\":{");
        bool first = true;
        foreach (var (k, it) in items)
        {
            if (!first) W(",");
            first = false;
            W(J.Quote(k) + ":{\"at\":" + it.At + ",\"data\":");
            m.Write(it.Json);
            W("}");
        }
        W("}}");
        return m.ToArray();
    }
    void Expire()
    {
        long now = Util.NowMs();
        foreach (var (k, it) in items.ToList()) if (it.Exp > 0 && it.Exp < now) Remove(k);
    }
}
