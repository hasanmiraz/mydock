// MyDock: shared constants, paths, logging, JSON and small helpers (the same jobs as mac/Sources/Base.swift).

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyDock;

public static class K
{
    public static int Port = 8790;
    public static int LanPort = 8791;
    public static int CablePort = 8792;
    public const string PhonePackage = "com.mydock.panel";
    public const string PhoneActivity = "com.mydock.panel/.MainActivity";
    public const string PhoneKeyReceiver = "com.mydock.panel/.CableKey";
    public static readonly string Version =
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "dev";

    /// %LOCALAPPDATA%\MyDock on Windows (MYDOCK_DATA overrides it, for tests)
    public static readonly string DataDir = Environment.GetEnvironmentVariable("MYDOCK_DATA") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyDock");
    public static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string P(params string[] parts) => Path.Combine([DataDir, .. parts]);
}

public static class Util
{
    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public static double NowSec() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public static void EnsureDir(string p) { try { Directory.CreateDirectory(p); } catch { } }

    public static void WriteAtomic(string path, byte[] d)
    {
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, d);
            File.Move(tmp, path, true);
        }
        catch (Exception e) { Log.W("write " + Path.GetFileName(path) + ": " + e.Message); }
    }
    public static void WriteAtomic(string path, string s) => WriteAtomic(path, Encoding.UTF8.GetBytes(s));

    public static byte[]? ReadBytes(string path) { try { return File.Exists(path) ? File.ReadAllBytes(path) : null; } catch { return null; } }
    public static string? ReadText(string path) { try { return File.Exists(path) ? File.ReadAllText(path) : null; } catch { return null; } }

    /// A short, file-name-safe hash (FNV-1a, 64 bit, base 36): the same as the Mac's shortHash.
    public static string ShortHash(string s)
    {
        ulong h = 0xcbf29ce484222325;
        foreach (var b in Encoding.UTF8.GetBytes(s)) { h ^= b; h *= 0x100000001b3; }
        return Base36(h);
    }
    public static string Base36(ulong v)
    {
        if (v == 0) return "0";
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        var sb = new StringBuilder();
        while (v > 0) { sb.Insert(0, digits[(int)(v % 36)]); v /= 36; }
        return sb.ToString();
    }

    public static string RandomToken(int bytes) => B64Url(RandomNumberGenerator.GetBytes(bytes));
    public static string B64Url(byte[] b) => Convert.ToBase64String(b).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    public static string Sha256Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    public static string Sha256Hex(byte[] d) => Convert.ToHexString(SHA256.HashData(d)).ToLowerInvariant();

    /// "~" for the home folder, the way the Mac shows paths (with this system's separator).
    public static string Tilde(string p) =>
        p.StartsWith(K.Home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? "~" + p[K.Home.Length..] : p;
    public static string ExpandTilde(string p) =>
        p == "~" ? K.Home : p.StartsWith("~/") || p.StartsWith("~\\") ? Path.Combine(K.Home, p[2..]) : Environment.ExpandEnvironmentVariables(p);

    /// Runs a program and returns its exit code and output (null if it could not start or ran past the timeout).
    /// input: what the program reads, for what must not show in the list of running programs
    public static (int code, string output)? Run(string exe, IEnumerable<string> args, double timeoutSec = 15, string? input = null, (string name, string value)? env = null)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false),
                WorkingDirectory = Path.GetDirectoryName(exe) }; // not MyDock's own folder: a program that stays would hold on to it
            if (env is var (name, value)) psi.Environment[name] = value;
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return null;
            if (input != null) p.StandardInput.Write(input);
            p.StandardInput.Close();
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit((int)(timeoutSec * 1000)))
            {
                try { p.Kill(true); } catch { }
                Log.W($"run {Path.GetFileName(exe)} {args.FirstOrDefault()}: timed out");
                return null;
            }
            p.WaitForExit();
            return (p.ExitCode, o.Result + e.Result);
        }
        catch (Exception x) { Log.W($"run {Path.GetFileName(exe)}: {x.Message}"); return null; }
    }
}

// ---------- log: one file, cut to its last 400 KB when it passes 1 MB ----------
public static class Log
{
    static readonly string file = K.P("mydock.log");
    static readonly BlockingCollection<string> q = new();
    static Log()
    {
        var t = new Thread(() =>
        {
            foreach (var line in q.GetConsumingEnumerable())
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Exists && fi.Length > 1_000_000)
                    {
                        var d = File.ReadAllBytes(file);
                        File.WriteAllBytes(file, d[^400_000..]);
                    }
                    File.AppendAllText(file, line);
                }
                catch { }
                if (Echo) Console.Write(line);
            }
        }) { IsBackground = true, Name = "log", Priority = ThreadPriority.BelowNormal };
        t.Start();
    }
    public static bool Echo;
    public static void W(string s) => q.Add(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + " " + s + "\n");
}

// ---------- JSON: values are JsonNodes; what goes out has its keys sorted (changes are found by comparing bytes) ----------
public static class J
{
    static readonly JsonWriterOptions wo = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = false, SkipValidation = true };
    static readonly JsonWriterOptions wi = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = true, SkipValidation = true };

    public static byte[] Bytes(JsonNode? n, bool pretty = false)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, pretty ? wi : wo)) Write(w, n);
        return ms.ToArray();
    }
    public static string Str(JsonNode? n, bool pretty = false) => Encoding.UTF8.GetString(Bytes(n, pretty));
    public static string Quote(string s) => Str(JsonValue.Create(s));

    static void Write(Utf8JsonWriter w, JsonNode? n)
    {
        switch (n)
        {
            case null: w.WriteNullValue(); break;
            case JsonObject o:
                w.WriteStartObject();
                foreach (var kv in o.OrderBy(kv => kv.Key, StringComparer.Ordinal)) { w.WritePropertyName(kv.Key); Write(w, kv.Value); }
                w.WriteEndObject();
                break;
            case JsonArray a:
                w.WriteStartArray();
                foreach (var x in a) Write(w, x);
                w.WriteEndArray();
                break;
            default: n.WriteTo(w); break;
        }
    }

    // Read whole, at once, as the Mac does: of two equal names in an object the first counts, and anything that is not
    // proper JSON (half an emoji in a text too) gives null here. JsonNode.Parse would throw later, at the first read.
    public static JsonNode? Parse(string? s) { if (s == null) return null; try { return From(JsonDocument.Parse(s).RootElement); } catch { return null; } }
    public static JsonNode? Parse(byte[]? d) { if (d == null || d.Length == 0) return null; try { return From(JsonDocument.Parse(d).RootElement); } catch { return null; } }
    static JsonNode? From(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var o = new JsonObject();
                foreach (var p in e.EnumerateObject()) if (!o.ContainsKey(p.Name)) o[p.Name] = From(p.Value);
                return o;
            case JsonValueKind.Array:
                var a = new JsonArray();
                foreach (var x in e.EnumerateArray()) a.Add(From(x));
                return a;
            case JsonValueKind.String: return JsonValue.Create(e.GetString());
            case JsonValueKind.Null: return null;
            default: return JsonValue.Create(e);
        }
    }
    public static JsonNode? ReadFile(string path) => Parse(Util.ReadBytes(path));

    // typed reads that never throw: like Swift's `as? T`
    public static JsonObject? Obj(JsonNode? n) => n as JsonObject;
    public static JsonArray? Arr(JsonNode? n) => n as JsonArray;
    public static string? S(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
    public static bool? B(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        return v.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when D(n) is double d && (d == 0 || d == 1) => d == 1,
            _ => null,
        };
    }
    public static double? D(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<JsonElement>(out var e) && e.TryGetDouble(out d)) return d;
        return null;
    }
    public static long? L(JsonNode? n) => D(n) is double d && d == Math.Floor(d) && Math.Abs(d) < 9e15 ? (long)d : null;
    public static int? I(JsonNode? n) => L(n) is long l && l >= int.MinValue && l <= int.MaxValue ? (int)l : null;

    public static JsonNode? Clone(JsonNode? n) => n?.DeepClone();
}

// ---------- the main loop: all of MyDock's state lives on one thread, like the Mac's main queue ----------
public static class Main
{
    static Action<Action>? poster;
    static int mainThread;
    /// The platform's loop says how to run work on it (Windows: a message to the tray window; tests: a queue).
    public static void Init(Action<Action> post) { poster = post; mainThread = Environment.CurrentManagedThreadId; }
    public static bool IsMain => Environment.CurrentManagedThreadId == mainThread;
    public static void Post(Action a) => poster!(() => { try { a(); } catch (Exception e) { Log.W("main: " + e); } });
    public static Task Invoke(Action a)
    {
        var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        poster!(() => { try { a(); t.SetResult(); } catch (Exception e) { Log.W("main: " + e); t.SetException(e); } });
        return t.Task;
    }
    public static Task<T> Invoke<T>(Func<T> f)
    {
        var t = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        poster!(() => { try { t.SetResult(f()); } catch (Exception e) { Log.W("main: " + e); t.SetException(e); } });
        return t.Task;
    }

    /// A timer whose callback runs on the main loop. Repeats when every > 0.
    public static Tick After(double seconds, Action a) => new(seconds, 0, a);
    public static Tick Every(double seconds, Action a, double first = -1) => new(first >= 0 ? first : seconds, seconds, a);
    /// Runs work off the main loop (blocking calls: processes, files, the network).
    public static void Background(Action a) => ThreadPool.UnsafeQueueUserWorkItem(_ => { try { a(); } catch (Exception e) { Log.W("bg: " + e); } }, null);
}

public sealed class Tick : IDisposable
{
    readonly Timer t;
    bool gone;
    internal Tick(double first, double every, Action a)
    {
        t = new Timer(_ => Main.Post(() => { if (!gone) a(); }), null,
            TimeSpan.FromSeconds(Math.Max(0, first)), every > 0 ? TimeSpan.FromSeconds(every) : Timeout.InfiniteTimeSpan);
    }
    public void Dispose() { gone = true; t.Dispose(); }
}

/// A serial queue off the main loop (one job at a time, in order), like a DispatchQueue.
public sealed class SerialQueue
{
    readonly BlockingCollection<Action> q = new();
    public SerialQueue(string name)
    {
        new Thread(() => { foreach (var a in q.GetConsumingEnumerable()) { try { a(); } catch (Exception e) { Log.W(name + ": " + e); } } })
        { IsBackground = true, Name = name }.Start();
    }
    public void Post(Action a) => q.Add(a);
}
