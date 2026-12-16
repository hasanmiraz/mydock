// MyDock for Windows: tells phones on the Wi‑Fi that MyDock is here (DNS-SD, the same "_mydock._tcp" service with the
// same TXT keys as the Mac: id, fp, v), through Windows' own mDNS responder (DnsServiceRegister, Windows 10 and later).
// Only while Wi‑Fi is on in Customise.

using System.Runtime.InteropServices;

namespace MyDock.Win;

public sealed class DnsSd : IAdvertiser
{
    IntPtr instance;
    DNS_SERVICE_REGISTER_REQUEST req;
    static readonly DnsRegisterComplete done = (status, _, inst) =>
    {
        if (status != 0) Log.W($"wifi: Windows did not announce MyDock on the network (error {status})");
        if (inst != IntPtr.Zero) N.DnsServiceFreeInstance(inst);
    };
    const uint pending = 9506; // DNS_REQUEST_PENDING: the answer comes to the callback

    public void Start(string name, int port, IDictionary<string, string> txt)
    {
        Stop();
        // instance labels are at most 63 bytes; dots would split the name
        var label = name.Replace('.', ' ').Trim();
        while (System.Text.Encoding.UTF8.GetByteCount(label) > 63) label = label[..^1];
        if (label.Length == 0) label = "MyDock";
        var host = Environment.MachineName.ToLowerInvariant() + ".local";
        instance = N.DnsServiceConstructInstance(label + "._mydock._tcp.local", host, IntPtr.Zero, IntPtr.Zero, (ushort)port, 0, 0,
            (uint)txt.Count, txt.Keys.ToArray(), txt.Values.ToArray());
        if (instance == IntPtr.Zero) { Log.W("wifi: could not make the network announcement"); return; }
        req = new DNS_SERVICE_REGISTER_REQUEST
        {
            Version = 1, InterfaceIndex = 0, pServiceInstance = instance, pRegisterCompletionCallback = Marshal.GetFunctionPointerForDelegate(done),
        };
        var r = N.DnsServiceRegister(ref req, IntPtr.Zero);
        if (r != pending && r != 0)
        {
            Log.W($"wifi: Windows did not announce MyDock on the network (error {r})");
            N.DnsServiceFreeInstance(instance);
            instance = IntPtr.Zero;
            return;
        }
        Log.W($"wifi: announced as \"{label}\" on port {port}");
    }

    public void Stop()
    {
        if (instance == IntPtr.Zero) return;
        N.DnsServiceDeRegister(ref req, IntPtr.Zero);
        N.DnsServiceFreeInstance(instance);
        instance = IntPtr.Zero;
    }
}
