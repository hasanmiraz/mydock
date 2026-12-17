// MyDock over the cable (mac/Sources/Cable.swift): the phone's own 127.0.0.1:8790 leads here (adb reverse), and any app on
// the phone can knock on that. So the cable is TLS like Wi‑Fi, with the same certificate, and needs a key only MyDock's
// phone app has: it is handed over through adb itself (Adb.Setup), to a part of the phone app that only adb may call.

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace MyDock;

public sealed class Cable
{
    readonly HttpServer server;
    readonly Wireless wireless;
    /// made once and kept, so an open page carries on when MyDock restarts
    public readonly string Key;

    public Cable(HttpServer server, Wireless wireless)
    {
        this.server = server; this.wireless = wireless;
        var f = K.P("cable");
        if (Util.ReadText(f)?.Trim() is string t && Regex.IsMatch(t, "^[0-9a-f]{64}$")) Key = t;
        else
        {
            Key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            Util.EnsureDir(K.DataDir);
            Util.WriteAtomic(f, Key);
        }
    }

    /// What the phone app needs to know this computer and be known by it: the certificate's fingerprint and the key.
    public (string fp, string key)? Handover()
    {
        wireless.PrepareCode();
        return wireless.Fingerprint.Length == 64 ? (wireless.Fingerprint, Key) : null;
    }

    public void Start()
    {
        wireless.PrepareCode();
        if (wireless.Fingerprint.Length == 0) { Log.W("cable: no certificate; trying again in 30 s"); Main.After(30, Start); return; }
        try
        {
            var l = new TcpListener(IPAddress.Loopback, K.CablePort);
            if (OperatingSystem.IsWindows()) l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
            l.Start(32);
            Log.W($"cable: listening on 127.0.0.1:{K.CablePort}");
            _ = AcceptLoop(l);
        }
        catch (Exception e) { Log.W($"cable: {e.Message}; trying again in 3 s"); Main.After(3, Start); }
    }

    async Task AcceptLoop(TcpListener l)
    {
        while (true)
        {
            Socket so;
            try { so = await l.AcceptSocketAsync(); }
            catch (Exception e)
            {
                try { l.Stop(); } catch { }
                Main.Post(() => { Log.W("cable: " + e.Message + "; trying again in 3 s"); Main.After(3, Start); });
                return;
            }
            _ = wireless.Handshake(so, ssl => server.Accept(ssl, so, Way.Cable));
        }
    }
}
