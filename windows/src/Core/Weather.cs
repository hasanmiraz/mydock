// MyDock: the weather line on the Running apps page (mac/Sources/Weather.swift). Fetched only while that page is on the
// phone's screen, at most every 10 minutes (sooner if the phone moved more than ~1.5 km).
// Location: the phone's newest last-known fix (adb dumpsys location, at most every 30 minutes); without a phone, the last
// one kept, or a rough one from the computer's IP address. Coordinates are rounded to 2 decimals (about 1 km).
// Weather: Open-Meteo. Place name: BigDataCloud's reverse geocoder. Neither needs a key.

using System.Globalization;
using System.Text.Json.Nodes;

namespace MyDock;

public sealed class Weather
{
    readonly Hub hub;
    readonly string file = K.P("weather.json");
    JsonObject st;
    bool busy;
    double lastTry;
    public Func<(double lat, double lon)?>? PhoneLocation;
    static readonly HttpClient http = MakeClient();

    static HttpClient MakeClient()
    {
        var h = new HttpClient(new SocketsHttpHandler { UseCookies = false, PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20) })
        { Timeout = TimeSpan.FromSeconds(15) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("MyDock/1");
        return h;
    }

    public Weather(Hub hub)
    {
        this.hub = hub;
        st = J.Obj(J.ReadFile(file)) ?? new JsonObject();
        if (J.Obj(st["data"]) is JsonObject d && J.D(d["at"]) is double at && Util.NowMs() - (long)at < 3 * 3600 * 1000)
            hub.Set("running-apps-weather", d.DeepClone(), 10800);
    }

    public void MaybeFetch()
    {
        var now = Util.NowSec();
        if (busy || now - lastTry < 60) return;
        lastTry = now;
        busy = true;
        Main.Background(() =>
        {
            JsonObject? r = null;
            try { r = Fetch(); } catch (Exception e) { Log.W("weather: " + e.Message); }
            Main.Post(() => { busy = false; if (r != null) hub.Set("running-apps-weather", r, 10800); });
        });
    }

    static JsonObject? Get(string url)
    {
        try
        {
            using var r = http.GetAsync(url).GetAwaiter().GetResult();
            if ((int)r.StatusCode != 200) return null;
            return J.Obj(J.Parse(r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()));
        }
        catch (Exception e) { Log.W($"weather: {new Uri(url).Host}: {e.Message}"); return null; }
    }

    static double Km(JsonObject a, JsonObject b)
    {
        double la1 = (J.D(a["lat"]) ?? 0) * Math.PI / 180, la2 = (J.D(b["lat"]) ?? 0) * Math.PI / 180;
        double dl = la2 - la1, dn = ((J.D(b["lon"]) ?? 0) - (J.D(a["lon"]) ?? 0)) * Math.PI / 180;
        double h = Math.Sin(dl / 2) * Math.Sin(dl / 2) + Math.Cos(la1) * Math.Cos(la2) * Math.Sin(dn / 2) * Math.Sin(dn / 2);
        return 12742 * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }
    static double R2(double x) => Math.Round(x * 100, MidpointRounding.AwayFromZero) / 100;
    static string F(double x) => x.ToString(CultureInfo.InvariantCulture);
    static int N(JsonNode? v) => (int)Math.Round(J.D(v) ?? 0, MidpointRounding.AwayFromZero);

    /// Runs off the main loop. Returns the data to show, or null when nothing new.
    JsonObject? Fetch()
    {
        var now = Util.NowSec();
        JsonObject? loc = null;
        if (now - (J.D(st["locAt"]) ?? 0) > 1800 && PhoneLocation?.Invoke() is var (plat, plon))
        {
            loc = new JsonObject { ["lat"] = R2(plat), ["lon"] = R2(plon), ["src"] = "phone" };
            st["locAt"] = now;
        }
        loc ??= J.Obj(st["loc"])?.DeepClone() as JsonObject;
        if (loc == null)
        {
            if (Get("https://ipapi.co/json/") is not JsonObject ip || J.D(ip["latitude"]) is not double ila || J.D(ip["longitude"]) is not double ilo) return null;
            loc = new JsonObject { ["lat"] = R2(ila), ["lon"] = R2(ilo), ["src"] = "ip", ["place"] = J.S(ip["city"]) ?? "" };
        }
        var old = J.Obj(st["loc"]);
        bool moved = old == null || Km(old, loc) > 1.5;
        if (!moved && now - (J.D(st["at"]) ?? 0) < 600) { st["loc"] = loc; Save(); return null; }
        double la = J.D(loc["lat"]) ?? 0, lo = J.D(loc["lon"]) ?? 0;
        if (moved || string.IsNullOrEmpty(J.S(st["place"])))
        {
            if (Get($"https://api.bigdatacloud.net/data/reverse-geocode-client?latitude={F(la)}&longitude={F(lo)}&localityLanguage=en") is JsonObject g)
                st["place"] = new[] { J.S(g["city"]), J.S(g["locality"]), J.S(g["principalSubdivision"]), J.S(loc["place"]) }
                    .FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
        }
        if (Get($"https://api.open-meteo.com/v1/forecast?latitude={F(la)}&longitude={F(lo)}&current=temperature_2m,apparent_temperature,weather_code,is_day&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1") is not JsonObject w
            || J.Obj(w["current"]) is not JsonObject c || J.Obj(w["daily"]) is not JsonObject d) return null;
        var data = new JsonObject
        {
            ["t"] = N(c["temperature_2m"]), ["feels"] = N(c["apparent_temperature"]), ["code"] = J.I(c["weather_code"]) ?? 0,
            ["day"] = J.I(c["is_day"]) ?? 1, ["hi"] = N(J.Arr(d["temperature_2m_max"])?.FirstOrDefault()),
            ["lo"] = N(J.Arr(d["temperature_2m_min"])?.FirstOrDefault()), ["place"] = J.S(st["place"]) ?? "",
            ["tz"] = J.S(w["timezone"]) ?? "", ["src"] = J.S(loc["src"]) ?? "", ["at"] = Util.NowMs(),
        };
        st["loc"] = loc; st["at"] = now; st["data"] = data;
        Save();
        return (JsonObject)data.DeepClone();
    }
    void Save() => Util.WriteAtomic(file, J.Bytes(st));
}
