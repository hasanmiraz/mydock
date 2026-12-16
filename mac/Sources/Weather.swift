// MyDock: the weather line on the Running apps page. Fetched only while that page is on the phone's screen, at most
// every 10 minutes (sooner if the phone moved more than ~1.5 km).
// Location: the phone's newest last-known fix (adb dumpsys location, at most every 30 minutes); without a phone, the
// last one kept, or a rough one from the Mac's IP address. Coordinates are rounded to 2 decimals (about 1 km).
// Weather: Open-Meteo. Place name: BigDataCloud's reverse geocoder. Neither needs a key.

import Foundation

final class Weather {
    let hub: Hub
    let file = supportDir + "/weather.json"
    var st: [String: Any]
    var busy = false
    var lastTry = 0.0
    var phoneLocation: (() -> (lat: Double, lon: Double)?)?
    let session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.timeoutIntervalForRequest = 8
        c.timeoutIntervalForResource = 15
        c.httpAdditionalHeaders = ["User-Agent": "MyDock/1"]
        c.urlCache = nil
        return URLSession(configuration: c)
    }()

    init(hub: Hub) {
        self.hub = hub
        st = (readJSON(file) as? [String: Any]) ?? [:]
        if let d = st["data"] as? [String: Any], let at = d["at"] as? Double, nowMs() - Int64(at) < 3 * 3600 * 1000 {
            hub.set("running-apps-weather", d, ttl: 10800)
        }
    }

    func maybeFetch() {
        let now = Date().timeIntervalSince1970
        guard !busy, now - lastTry >= 60 else { return }
        lastTry = now
        busy = true
        DispatchQueue.global(qos: .utility).async { [unowned self] in
            let r = self.fetch()
            DispatchQueue.main.async {
                self.busy = false
                if let d = r { self.hub.set("running-apps-weather", d, ttl: 10800) }
            }
        }
    }

    private func get(_ url: String) -> [String: Any]? {
        guard let u = URL(string: url) else { return nil }
        let sem = DispatchSemaphore(value: 0)
        var out: [String: Any]?
        session.dataTask(with: u) { d, r, e in
            if let d = d, (r as? HTTPURLResponse)?.statusCode == 200 { out = (try? JSONSerialization.jsonObject(with: d)) as? [String: Any] }
            else if let e = e { log("weather: \(u.host ?? ""): \(e.localizedDescription)") }
            sem.signal()
        }.resume()
        _ = sem.wait(timeout: .now() + 16)
        return out
    }

    private func km(_ a: [String: Any], _ b: [String: Any]) -> Double {
        let la1 = (a["lat"] as? Double ?? 0) * .pi / 180, la2 = (b["lat"] as? Double ?? 0) * .pi / 180
        let dl = la2 - la1, dn = ((b["lon"] as? Double ?? 0) - (a["lon"] as? Double ?? 0)) * .pi / 180
        let h = sin(dl / 2) * sin(dl / 2) + cos(la1) * cos(la2) * sin(dn / 2) * sin(dn / 2)
        return 12742 * asin(min(1, sqrt(h)))
    }
    private func r2(_ x: Double) -> Double { (x * 100).rounded() / 100 }

    /// Runs off the main thread. Returns the data to show, or nil when nothing new.
    private func fetch() -> [String: Any]? {
        let now = Date().timeIntervalSince1970
        var loc: [String: Any]? = nil
        if now - ((st["locAt"] as? Double) ?? 0) > 1800, let p = phoneLocation?() {
            loc = ["lat": r2(p.lat), "lon": r2(p.lon), "src": "phone"]
            st["locAt"] = now
        }
        loc = loc ?? (st["loc"] as? [String: Any])
        if loc == nil {
            guard let ip = get("https://ipapi.co/json/"), let la = ip["latitude"] as? Double, let lo = ip["longitude"] as? Double else { return nil }
            loc = ["lat": r2(la), "lon": r2(lo), "src": "ip", "place": ip["city"] as? String ?? ""]
        }
        let l = loc!
        let old = st["loc"] as? [String: Any]
        let moved = old == nil || km(old!, l) > 1.5
        if !moved && now - ((st["at"] as? Double) ?? 0) < 600 { st["loc"] = l; save(); return nil }
        let la = l["lat"] as! Double, lo = l["lon"] as! Double
        if moved || (st["place"] as? String ?? "").isEmpty {
            if let g = get("https://api.bigdatacloud.net/data/reverse-geocode-client?latitude=\(la)&longitude=\(lo)&localityLanguage=en") {
                st["place"] = [g["city"], g["locality"], g["principalSubdivision"], l["place"]].compactMap { $0 as? String }.first { !$0.isEmpty } ?? ""
            }
        }
        guard let w = get("https://api.open-meteo.com/v1/forecast?latitude=\(la)&longitude=\(lo)&current=temperature_2m,apparent_temperature,weather_code,is_day&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1"),
              let c = w["current"] as? [String: Any], let d = w["daily"] as? [String: Any] else { return nil }
        let n = { (v: Any?) -> Int in Int(((v as? Double) ?? Double((v as? Int) ?? 0)).rounded()) }
        let data: [String: Any] = ["t": n(c["temperature_2m"]), "feels": n(c["apparent_temperature"]), "code": (c["weather_code"] as? Int) ?? 0,
                                   "day": (c["is_day"] as? Int) ?? 1, "hi": n((d["temperature_2m_max"] as? [Any])?.first),
                                   "lo": n((d["temperature_2m_min"] as? [Any])?.first), "place": st["place"] as? String ?? "",
                                   "tz": w["timezone"] as? String ?? "", "src": l["src"] as? String ?? "", "at": nowMs()]
        st["loc"] = l; st["at"] = now; st["data"] = data
        save()
        return data
    }
    private func save() { writeFileAtomic(file, jsonData(st)) }
}
