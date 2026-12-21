// MyDock for Windows: the Customise window (mac/Sources/CustomiseWindow.swift). A WebView2 showing the page MyDock serves
// at http://127.0.0.1:8790/customise, which reads and saves the settings through window.mydockHost.call(op, data): a
// script put into this window only, talking to MyDock through WebView2's messages. No web page can change the settings
// over HTTP. The web view is let go when the window closes (it is a separate set of processes, so nothing is kept).

using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;

namespace MyDock.Win;

public sealed class Customise
{
    readonly App app;
    readonly Action closed;
    IntPtr hwnd;
    CoreWebView2Controller? ctl;
    static WndProc? proc;
    static Customise? current;
    static bool registered;
    static readonly string dataDir = K.P("WebView2");
    const int W = 1180, H = 760, MinW = 900, MinH = 600;

    const string bridge = """
        (() => {
          if (window.mydockHost) return;
          const w = window.chrome && chrome.webview;
          if (!w) return;
          let n = 0;
          const p = new Map();
          w.addEventListener('message', (e) => {
            const m = e.data;
            if (!m || !p.has(m.id)) return;
            const [ok, no] = p.get(m.id);
            p.delete(m.id);
            m.ok ? ok(m.value) : no(new Error(m.error));
          });
          Object.defineProperty(window, 'mydockHost', { value: Object.freeze({
            call: (op, data) => new Promise((ok, no) => { const id = ++n; p.set(id, [ok, no]); w.postMessage({ id, op, data }); }),
          }) });
        })();
        """;

    public Customise(App app, Action closed) { this.app = app; this.closed = closed; }

    /// Wi‑Fi changed (a phone paired, the lock started…): the window shows it now
    public void WirelessChanged() => _ = ctl?.CoreWebView2?.ExecuteScriptAsync("window.wirelessChanged && window.wirelessChanged()");
    public void ObsChanged() => _ = ctl?.CoreWebView2?.ExecuteScriptAsync("window.obsChanged && window.obsChanged()");

    public void Show()
    {
        if (hwnd != IntPtr.Zero)
        {
            if (N.IsIconic(hwnd)) N.ShowWindow(hwnd, N.SW_RESTORE);
            Fg.Focus(hwnd);
            return;
        }
        Create();
    }

    void Create()
    {
        var hinst = N.GetModuleHandle(null);
        if (!registered)
        {
            proc = Proc;
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc), hInstance = hinst,
                lpszClassName = "MyDockCustomise", hCursor = N.LoadCursor(IntPtr.Zero, N.IDC_ARROW),
                hbrBackground = N.CreateSolidBrush(N.Background), hIcon = BigIcon(),
            };
            N.RegisterClassEx(ref wc);
            registered = true;
        }
        current = this;
        // the size in this screen's pixels, centred on the screen with the mouse
        N.GetCursorPos(out var pt);
        var mon = N.MonitorFromPoint(pt, N.MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        N.GetMonitorInfo(mon, ref mi);
        uint dpi = N.GetDpiForSystem();
        if (N.GetDpiForMonitor(mon, 0, out var dx, out _) == 0) dpi = dx;
        int w = Scale(W, dpi), h = Scale(H, dpi);
        var wa = mi.rcWork;
        w = Math.Min(w, wa.Right - wa.Left); h = Math.Min(h, wa.Bottom - wa.Top);
        int x = wa.Left + (wa.Right - wa.Left - w) / 2, y = wa.Top + (wa.Bottom - wa.Top - h) / 2;
        hwnd = N.CreateWindowEx(0, "MyDockCustomise", "Customise MyDock", N.WS_OVERLAPPEDWINDOW, x, y, w, h, IntPtr.Zero, IntPtr.Zero, hinst, IntPtr.Zero);
        N.DarkTitle(hwnd);
        N.ShowWindow(hwnd, N.SW_SHOWNORMAL);
        Fg.Focus(hwnd);
        _ = Load();
    }

    static IntPtr BigIcon()
    {
        var path = Environment.ProcessPath ?? "";
        N.ExtractIconEx(path, 0, out var big, out _, 1);
        return big;
    }

    static int Scale(int v, uint dpi) => (int)Math.Round(v * dpi / 96.0);

    async Task Load()
    {
        var me = hwnd;
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            if (hwnd != me) return; // closed while starting
            var c = await env.CreateCoreWebView2ControllerAsync(me);
            if (hwnd != me) { c.Close(); return; }
            ctl = c;
            c.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0x14, 0x13, 0x11);
            Resize();
            var wv = c.CoreWebView2;
            var s = wv.Settings;
            s.AreDevToolsEnabled = false;
            s.AreDefaultContextMenusEnabled = false;
            s.IsStatusBarEnabled = false;
            s.IsZoomControlEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsGeneralAutofillEnabled = false;
            s.IsPasswordAutosaveEnabled = false;
            await wv.AddScriptToExecuteOnDocumentCreatedAsync(bridge);
            wv.NavigationStarting += (_, e) => { if (!Ours(e.Uri)) { e.Cancel = true; Outside(e.Uri); } };
            wv.FrameNavigationStarting += (_, e) => { if (!Ours(e.Uri)) e.Cancel = true; };
            wv.NewWindowRequested += (_, e) => { e.Handled = true; Outside(e.Uri); };
            wv.WebMessageReceived += OnMessage;
            // the window's own key goes along, and the page gets it as its cookie: no other program can open the page
            wv.NavigateWithWebResourceRequest(env.CreateWebResourceRequest($"http://127.0.0.1:{K.Port}/customise", "GET", null, $"X-MyDock-Device: {app.Server.WindowKey}\r\n"));
            c.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Log.W("customise: the WebView2 runtime is missing");
            if (N.MessageBox(hwnd, "Customise needs Microsoft Edge WebView2, which comes with Windows 11 but is missing here.\n\nOpen Microsoft's download page?",
                    "MyDock", 0x34 /* Yes/No, warning */) == 6)
                N.Open("https://developer.microsoft.com/microsoft-edge/webview2/");
            N.DestroyWindow(hwnd);
        }
        catch (Exception e)
        {
            Log.W("customise: " + e);
            N.DestroyWindow(hwnd);
        }
    }

    static bool Ours(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == "http" && u.Host == "127.0.0.1" && u.Port == K.Port
        || uri == "about:blank";

    /// links on the page open in the default browser (web pages only)
    static void Outside(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http")) N.Open(u.AbsoluteUri);
    }

    async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var wv = ctl?.CoreWebView2;
        if (wv == null) return;
        JsonObject? m = null;
        try { m = J.Obj(J.Parse(e.WebMessageAsJson)); } catch { }
        var id = m?["id"]?.DeepClone();
        if (m == null || id == null) return;
        var reply = new JsonObject { ["id"] = id };
        // only MyDock's own Customise page, in the window's main frame (sub-frames cannot post to this handler)
        if (!Uri.TryCreate(e.Source, UriKind.Absolute, out var src) || !Ours(e.Source) || src.AbsolutePath != "/customise" || J.S(m["op"]) is not string op)
        {
            reply["ok"] = false; reply["error"] = "not allowed";
        }
        else
        {
            try { reply["value"] = await app.Call(op, m["data"]?.DeepClone()); reply["ok"] = true; }
            catch (BridgeError be) { reply["ok"] = false; reply["error"] = be.Message; }
            catch (Exception ex) { Log.W($"customise: {op}: {ex}"); reply["ok"] = false; reply["error"] = "failed"; }
        }
        try { ctl?.CoreWebView2?.PostWebMessageAsJson(J.Str(reply)); } catch { } // the window may have closed meanwhile
    }

    void Resize()
    {
        if (ctl is not CoreWebView2Controller c || !N.GetClientRect(hwnd, out var r)) return;
        c.Bounds = new System.Drawing.Rectangle(0, 0, r.Right - r.Left, r.Bottom - r.Top);
    }

    /// the folder picker for Shortcuts keys: a file or a folder, from this window
    public string ChooseFile()
    {
        var d = N.Com<IFileOpenDialog>(new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7"));
        if (d == null) return "";
        try
        {
            d.GetOptions(out var o);
            d.SetOptions(o | N.FOS_FORCEFILESYSTEM | N.FOS_ALLNONSTORAGEITEMS | N.FOS_NOVALIDATE);
            d.SetTitle("Choose a file or folder for this key");
            d.SetOkButtonLabel("Choose");
            if (d.Show(hwnd) != 0) return ""; // cancelled
            d.GetResult(out var it);
            if (it == null) return "";
            try
            {
                if (it.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out var p) != 0) return "";
                try { return Util.Tilde(Marshal.PtrToStringUni(p) ?? ""); } finally { N.CoTaskMemFree(p); }
            }
            finally { Marshal.ReleaseComObject(it); }
        }
        finally { Marshal.ReleaseComObject(d); }
    }

    static IntPtr Proc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        var me = current;
        try
        {
            switch (msg)
            {
                case N.WM_SIZE:
                    if (me?.hwnd == h) me.Resize();
                    return 0;
                case N.WM_GETMINMAXINFO:
                {
                    uint dpi = N.GetDpiForWindow(h);
                    if (dpi == 0) dpi = 96;
                    Marshal.WriteInt32(l, 24, Scale(MinW, dpi)); // ptMinTrackSize
                    Marshal.WriteInt32(l, 28, Scale(MinH, dpi));
                    return 0;
                }
                case N.WM_DPICHANGED:
                {
                    var r = Marshal.PtrToStructure<RECT>(l);
                    N.SetWindowPos(h, IntPtr.Zero, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, N.SWP_NOZORDER | N.SWP_NOACTIVATE);
                    return 0;
                }
                case N.WM_ACTIVATE:
                    if (me?.hwnd == h && N.Lo(w) != 0) me.ctl?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
                    break;
                case N.WM_CLOSE:
                    N.DestroyWindow(h);
                    return 0;
                case N.WM_DESTROY:
                    if (me?.hwnd == h)
                    {
                        me.hwnd = IntPtr.Zero;
                        try { me.ctl?.Close(); } catch { }
                        me.ctl = null;
                        current = null;
                        me.app.CustomiseClosed(); // a QR code on screen stops working once the window is gone
                        me.closed();
                    }
                    return 0;
            }
        }
        catch (Exception e) { Log.W("customise: " + e.Message); }
        return N.DefWindowProc(h, msg, w, l);
    }
}
