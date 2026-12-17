// MyDock over Wi‑Fi: a second, encrypted listener on the computer's own network, found with DNS‑SD (_mydock._tcp).
// The same rules as mac/Sources/Wireless.swift:
// - Off until switched on in Customise, and only with a pairing password set there.
// - Everything is TLS with MyDock's own certificate; phones pin its SHA-256 (shown in Customise as the code).
// - A phone pairs once with the password (or a QR ticket) and gets its own key; only a hash of the key is kept.
// - Three wrong tries lock pairing for 30 minutes, for everyone, and the lock survives a restart.
// - The password is never stored: only a salted PBKDF2-SHA256 hash, in wireless.json.
// The certificate stays in MyDock's own folder (tls/); it is never put in a system certificate store.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace MyDock;

/// Announces the Wi‑Fi listener on the network (Windows: DnsServiceRegister). Tests use none.
public interface IAdvertiser
{
    void Start(string name, int port, IDictionary<string, string> txt);
    void Stop();
}

public sealed class Wireless
{
    public const int MaxTries = 3;
    public const double LockSeconds = 30 * 60;
    public const string Service = "_mydock._tcp";
    public const double TicketSeconds = 120;

    readonly string file = K.P("wireless.json");
    readonly string tlsDir = K.P("tls");
    public HttpServer? Server;
    public IAdvertiser? Advertiser;
    public string Os = "windows";          // in the DNS-SD TXT record, so phones can label each computer
    public Action? OnChange;
    public Func<string> HostName = () => Environment.MachineName;

    TcpListener? listener;
    X509Certificate2? cert;
    public string Fingerprint { get; private set; } = "";
    public string HostId { get; private set; } = "";
    public bool Listening { get; private set; }
    public string? Problem { get; private set; }
    bool wanted, requested;
    int generation;

    // kept in wireless.json
    JsonObject? pw;
    public List<JsonObject> Devices { get; private set; } = [];
    int fails;
    double lastFail;
    public double LockedUntil { get; private set; }

    public Wireless()
    {
        var d = J.Obj(J.ReadFile(file)) ?? new JsonObject();
        pw = J.Obj(d["password"])?.DeepClone() as JsonObject;
        Devices = (J.Arr(d["devices"]) ?? []).OfType<JsonObject>().Select(x => (JsonObject)x.DeepClone()).ToList();
        fails = J.I(d["fails"]) ?? 0;
        lastFail = J.D(d["lastFail"]) ?? 0;
        LockedUntil = J.D(d["lockedUntil"]) ?? 0;
        HostId = J.S(d["macId"]) ?? "";
        if (HostId.Length == 0) { HostId = Util.RandomToken(9); Persist(); }
    }

    void Persist()
    {
        var d = new JsonObject { ["macId"] = HostId, ["fails"] = fails, ["lastFail"] = lastFail, ["lockedUntil"] = LockedUntil };
        var arr = new JsonArray();
        foreach (var x in Devices) arr.Add(x.DeepClone());
        d["devices"] = arr;
        if (pw != null) d["password"] = pw.DeepClone();
        Util.WriteAtomic(file, J.Bytes(d, pretty: true));
    }

    public bool HasPassword => pw != null;
    public string Name => HostName();
    /// what people compare on the phone and the computer: the start of the certificate's fingerprint
    public string Code => Fingerprint.Length >= 8 ? Convert.ToUInt32(Fingerprint[..8], 16).ToString("D10", System.Globalization.CultureInfo.InvariantCulture).Insert(5, " ") : "";
    public bool Locked => LockedUntil > Util.NowSec();

    // ---------- on and off ----------
    /// Runs the listener when Wi‑Fi is switched on and a password is set; stops it (and drops Wi‑Fi phones) otherwise.
    public void Set(bool on)
    {
        requested = on;
        wanted = on && HasPassword;
        if (wanted) Start(); else Stop();
    }

    void Start()
    {
        if (listener != null) return;
        if (cert == null && !LoadIdentity()) { Problem = "The Wi‑Fi certificate could not be made"; OnChange?.Invoke(); return; }
        try
        {
            var l = new TcpListener(IPAddress.IPv6Any, K.LanPort);
            l.Server.DualMode = true;
            if (OperatingSystem.IsWindows()) l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
            l.Start(16);
            listener = l;
            Listening = true; Problem = null;
            int gen = ++generation;
            Log.W($"wireless: listening on port {K.LanPort} ({string.Join(", ", Addresses())})");
            Advertiser?.Start(Name, K.LanPort, new Dictionary<string, string> { ["id"] = HostId, ["fp"] = Fingerprint, ["v"] = "1", ["os"] = Os });
            OnChange?.Invoke();
            _ = AcceptLoop(l, gen);
        }
        catch (Exception e)
        {
            Log.W($"wireless: {e.Message}; trying again in 5 s");
            Listening = false; Problem = "Wi‑Fi listener: " + e.Message;
            listener = null;
            OnChange?.Invoke();
            Main.After(5, () => { if (wanted) Start(); });
        }
    }

    async Task AcceptLoop(TcpListener l, int gen)
    {
        while (true)
        {
            Socket so;
            try { so = await l.AcceptSocketAsync(); }
            catch
            {
                Main.Post(() =>
                {
                    if (gen != generation || listener != l) return; // stopped on purpose
                    Log.W("wireless: the listener failed; trying again in 5 s");
                    listener = null; Listening = false; Problem = "Wi‑Fi listener stopped";
                    Advertiser?.Stop();
                    OnChange?.Invoke();
                    Main.After(5, () => { if (wanted) Start(); });
                });
                return;
            }
            _ = Handshake(so, ssl => { if (Listening) Server?.Accept(ssl, so, Way.Wifi); else so.Dispose(); });
        }
    }

    /// TLS with this computer's own certificate, for both ways in (Wi‑Fi and the cable); then, on the main loop, `then`
    internal async Task Handshake(Socket so, Action<SslStream> then)
    {
        try
        {
            so.NoDelay = true;
            so.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            try
            {
                so.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
                so.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            }
            catch { }
            var ssl = new SslStream(new NetworkStream(so, true), false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = cert,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificateRequired = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, cts.Token);
            Main.Post(() => then(ssl));
        }
        catch { so.Dispose(); }
    }

    void Stop()
    {
        if (listener == null && !Listening) return;
        generation++;
        try { listener?.Stop(); } catch { }
        listener = null;
        Listening = false;
        Advertiser?.Stop();
        Server?.CloseLan(null);
        Log.W("wireless: off");
        OnChange?.Invoke();
    }

    // ---------- the certificate: made once on this computer, kept in MyDock's own folder ----------
    bool LoadIdentity()
    {
        Util.EnsureDir(tlsDir);
        string pfx = Path.Combine(tlsDir, "id.pfx"), passFile = Path.Combine(tlsDir, "pass");
        try
        {
            if (!File.Exists(pfx) || !File.Exists(passFile))
            {
                var pass = Util.RandomToken(24);
                using var rsa = RSA.Create(2048);
                var req = new CertificateRequest("CN=MyDock " + HostId, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
                var now = DateTimeOffset.UtcNow;
                using var c = req.CreateSelfSigned(now.AddDays(-1), now.AddDays(3650));
                Util.WriteAtomic(passFile, pass);
                Util.WriteAtomic(pfx, c.Export(X509ContentType.Pkcs12, pass));
                Log.W("wireless: made this computer's Wi‑Fi certificate");
            }
            var pw0 = File.ReadAllText(passFile).Trim();
            // the private key lives only while MyDock runs (never persisted to a key store, never in a certificate store)
            var flags = OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.DefaultKeySet;
#pragma warning disable SYSLIB0057
            var loaded = new X509Certificate2(File.ReadAllBytes(pfx), pw0, flags);
#pragma warning restore SYSLIB0057
            if (!loaded.HasPrivateKey) { Log.W("wireless: the certificate has no key"); return false; }
            cert = loaded;
            Fingerprint = Util.Sha256Hex(loaded.RawData);
            return true;
        }
        catch (Exception e) { Log.W("wireless: certificate: " + e.Message); return false; }
    }

    /// For Customise (and the cable's /api/hello) before the listener ever ran: the code needs the certificate.
    public void PrepareCode() { if (cert == null) LoadIdentity(); }

    // ---------- the password ----------
    public string? SetPassword(string p)
    {
        int n = new System.Globalization.StringInfo(p).LengthInTextElements;
        if (n < 6) return "Use at least 6 characters.";
        if (n > 128) return "That is too long.";
        var salt = RandomNumberGenerator.GetBytes(16);
        const int iter = 200_000;
        pw = new JsonObject { ["salt"] = Convert.ToBase64String(salt), ["hash"] = Convert.ToBase64String(Pbkdf2(p, salt, iter)), ["iter"] = iter };
        fails = 0; LockedUntil = 0; // set by the person at the computer: the lock is theirs to lift
        Persist();
        Log.W("wireless: pairing password set");
        Set(requested);
        OnChange?.Invoke();
        return null;
    }

    bool Check(string p)
    {
        if (pw == null) return false;
        try
        {
            var s = Convert.FromBase64String(J.S(pw["salt"]) ?? "");
            var h = Convert.FromBase64String(J.S(pw["hash"]) ?? "");
            if (J.I(pw["iter"]) is not int it) return false;
            var got = Pbkdf2(p, s, it);
            return got.Length == h.Length && CryptographicOperations.FixedTimeEquals(got, h); // the same time whatever is wrong
        }
        catch { return false; }
    }

    // ---------- pairing ----------
    public abstract record PairResult
    {
        public sealed record Ok(string Token) : PairResult;
        public sealed record Wrong(int Left) : PairResult;
        public sealed record LockedOut(double Until) : PairResult;
        public sealed record Off : PairResult;
        public sealed record Expired : PairResult;
    }

    /// Pairs a phone that knows the password, or that scanned the QR code on this computer (a one-time ticket).
    public PairResult Pair(string? password, string? ticket, string deviceId, string name)
    {
        double now = Util.NowSec();
        if (!(Listening || wanted) || !HasPassword) return new PairResult.Off();
        if (ticket != null)
        {
            var h = Util.Sha256Hex(ticket);
            // the QR code proves the phone was in front of this computer: it works even while password tries are locked
            if (ticketHash == h && ticketUntil > now) { RetireTicket(); return Add(deviceId, name, now, "QR code"); }
            if (ticketHash == h || oldTickets.Contains(h)) return new PairResult.Expired(); // a late scan, not a guess
        }
        if (LockedUntil > now) return new PairResult.LockedOut(LockedUntil);
        if (LockedUntil > 0 || (fails > 0 && now - lastFail > LockSeconds)) { LockedUntil = 0; fails = 0; } // 30 minutes on: fresh start
        if (ticket != null || password == null || !Check(password))
        {
            fails++; lastFail = now;
            if (fails >= MaxTries)
            {
                LockedUntil = now + LockSeconds;
                Log.W($"wireless: pairing locked for 30 minutes after {fails} wrong tries (last from “{name}”)");
            }
            else Log.W($"wireless: wrong pairing {(ticket == null ? "password" : "code")} from “{name}” ({MaxTries - fails} left)");
            Persist(); OnChange?.Invoke();
            return fails >= MaxTries ? new PairResult.LockedOut(LockedUntil) : new PairResult.Wrong(MaxTries - fails);
        }
        fails = 0; lastFail = 0;
        return Add(deviceId, name, now, "password");
    }

    PairResult Add(string deviceId, string name, double now, string how)
    {
        var token = Util.RandomToken(32);
        Devices.RemoveAll(d => J.S(d["id"]) == deviceId);
        long ms = (long)(now * 1000);
        Devices.Add(new JsonObject { ["id"] = deviceId, ["name"] = Config.Cut(name, 60), ["th"] = Util.Sha256Hex(token), ["added"] = ms, ["seen"] = ms });
        Persist();
        Log.W($"wireless: paired “{name}” with the {how}");
        OnChange?.Invoke();
        return new PairResult.Ok(token);
    }

    // ---------- QR code: a one-time ticket in place of the password ----------
    string? ticketHash;
    double ticketUntil;
    List<string> oldTickets = []; // used or expired: a late scan is told so, rather than counted as a wrong try
    public bool TicketLive => ticketHash != null && ticketUntil > Util.NowSec();

    /// What the QR code holds: where this computer is, its certificate, and a ticket that works once, for 2 minutes.
    public (string link, double until)? QrLink()
    {
        if (!Listening || !HasPassword || Fingerprint.Length == 0) return null;
        var ips = Addresses();
        if (ips.Count == 0) return null;
        RetireTicket();
        var t = Util.RandomToken(18);
        ticketHash = Util.Sha256Hex(t);
        ticketUntil = Util.NowSec() + TicketSeconds;
        static string E(string s) => Uri.EscapeDataString(s);
        var link = $"mydock://join?link=2&id={E(HostId)}&n={E(Name)}&ips={string.Join(",", ips.Take(4))}&p={K.LanPort}&cert={Fingerprint}&t={E(t)}";
        return (link, ticketUntil);
    }

    public void RetireTicket()
    {
        if (ticketHash != null) oldTickets = oldTickets.Append(ticketHash).TakeLast(20).ToList();
        ticketHash = null; ticketUntil = 0;
    }

    /// The paired phone a token belongs to, if any.
    public string? DeviceFor(string token)
    {
        if (token.Length < 20 || token.Length > 100) return null;
        var h = Util.Sha256Hex(token);
        var d = Devices.FirstOrDefault(x => J.S(x["th"]) == h);
        if (d == null) return null;
        long now = Util.NowMs();
        if (now - (J.L(d["seen"]) ?? 0) > 3_600_000) { d["seen"] = now; Persist(); } // at most hourly to disk
        return J.S(d["id"]);
    }

    public void Remove(string id)
    {
        int n = Devices.Count;
        Devices.RemoveAll(d => J.S(d["id"]) == id);
        if (Devices.Count == n) return;
        Persist();
        Server?.CloseLan(id);
        Log.W("wireless: removed a paired phone");
        OnChange?.Invoke();
    }

    public JsonObject Status()
    {
        PrepareCode();
        var online = Server?.LanDevicesOnline() ?? [];
        var devs = new JsonArray();
        foreach (var d in Devices)
            devs.Add((JsonNode?)(new JsonObject { ["id"] = J.S(d["id"]) ?? "", ["name"] = J.S(d["name"]) ?? "", ["added"] = J.L(d["added"]) ?? 0,
                ["seen"] = J.L(d["seen"]) ?? 0, ["online"] = online.Contains(J.S(d["id"]) ?? "") }));
        var addrs = new JsonArray();
        foreach (var a in Addresses()) addrs.Add((JsonNode?)(a));
        return new JsonObject
        {
            ["listening"] = Listening, ["hasPassword"] = HasPassword, ["code"] = Code, ["name"] = Name, ["port"] = K.LanPort,
            ["lockedUntil"] = Locked ? (long)(LockedUntil * 1000) : 0, ["qr"] = TicketLive, ["problem"] = Problem ?? "",
            ["addresses"] = addrs, ["devices"] = devs,
        };
    }

    // ---------- helpers ----------
    public static byte[] Pbkdf2(string p, byte[] salt, int iter) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(p), salt, iter, HashAlgorithmName.SHA256, 32);

    /// This computer's IPv4 addresses on its own networks (no loopback, no link-local), those with a gateway first.
    public static List<string> Addresses()
    {
        var withGw = new List<string>();
        var other = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (!OperatingSystem.IsWindows() && !ni.Name.StartsWith("en")) continue; // macOS (tests): Wi‑Fi and Ethernet only
                var ip = ni.GetIPProperties();
                bool gw = ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                bool virt = ni.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) || ni.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase);
                foreach (var a in ip.UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(a.Address)) continue;
                    var s = a.Address.ToString();
                    if (s.StartsWith("169.254.")) continue;
                    (gw && !virt ? withGw : other).Add(s);
                }
            }
        }
        catch { }
        return withGw.Concat(other).Distinct().ToList();
    }
}
