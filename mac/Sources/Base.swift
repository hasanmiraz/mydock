// MyDock: shared constants, paths, logging and small helpers.

import AppKit
import Foundation

enum K {
    static let port: UInt16 = 8790
    static let phonePackage = "com.mydock.panel"
    static let phoneActivity = "com.mydock.panel/.MainActivity"
    static let phoneKeyReceiver = "com.mydock.panel/.CableKey"
    static let version = (Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String) ?? "dev"
}

let home = FileManager.default.homeDirectoryForCurrentUser.path
let supportDir = home + "/Library/Application Support/MyDock"
let resDir = Bundle.main.resourcePath ?? "."
let fm = FileManager.default

func nowMs() -> Int64 { Int64(Date().timeIntervalSince1970 * 1000) }

func ensureDir(_ p: String) {
    try? fm.createDirectory(atPath: p, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
}

// ---------- log: one file, cut in half when it passes 1 MB ----------
private let logQ = DispatchQueue(label: "mydock.log")
private let logFile = supportDir + "/mydock.log"
private let isoFmt: ISO8601DateFormatter = { let f = ISO8601DateFormatter(); return f }()
func log(_ s: String) {
    let line = isoFmt.string(from: Date()) + " " + s + "\n"
    logQ.async {
        if let a = try? fm.attributesOfItem(atPath: logFile), let n = a[.size] as? Int, n > 1_000_000,
           let d = fm.contents(atPath: logFile) {
            fm.createFile(atPath: logFile, contents: d.suffix(400_000), attributes: [.posixPermissions: 0o600])
        }
        if let h = FileHandle(forWritingAtPath: logFile) {
            h.seekToEndOfFile(); h.write(line.data(using: .utf8)!); try? h.close()
        } else {
            fm.createFile(atPath: logFile, contents: line.data(using: .utf8), attributes: [.posixPermissions: 0o600])
        }
    }
}

// ---------- JSON ----------
/// keys sorted, so the same value always gives the same bytes (changes are found by comparing them)
func jsonData(_ o: Any) -> Data { (try? JSONSerialization.data(withJSONObject: o, options: [.fragmentsAllowed, .sortedKeys])) ?? Data("null".utf8) }
func jsonString(_ o: Any) -> String { String(decoding: jsonData(o), as: UTF8.self) }
func readJSON(_ path: String) -> Any? {
    guard let d = fm.contents(atPath: path) else { return nil }
    return try? JSONSerialization.jsonObject(with: d)
}
func writeFileAtomic(_ path: String, _ d: Data, mode: Int = 0o600) {
    let tmp = path + ".tmp"
    fm.createFile(atPath: tmp, contents: d, attributes: [.posixPermissions: mode])
    _ = rename(tmp, path)
}

// ---------- processes ----------
/// Runs a program (input: what it reads, for what must not show in the list of running programs) and returns its output (nil if it could not start or ran past the timeout).
@discardableResult
func run(_ exe: String, _ args: [String], timeout: Double = 15, input: String? = nil) -> (code: Int32, out: String)? {
    let p = Process()
    p.executableURL = URL(fileURLWithPath: exe)
    p.arguments = args
    let pipe = Pipe()
    p.standardOutput = pipe
    p.standardError = pipe
    let feed = input.map { _ in Pipe() }
    // written before it starts (a pipe holds far more than this), so a program that ends early cannot hurt
    if let f = feed { f.fileHandleForWriting.write(Data(input!.utf8)); try? f.fileHandleForWriting.close() }
    p.standardInput = feed ?? FileHandle.nullDevice
    do { try p.run() } catch { log("run \(exe): \(error.localizedDescription)"); return nil }
    var data = Data()
    let rd = DispatchQueue(label: "mydock.run.read")
    let done = DispatchSemaphore(value: 0)
    rd.async { data = pipe.fileHandleForReading.readDataToEndOfFile(); done.signal() }
    if done.wait(timeout: .now() + timeout) == .timedOut {
        p.terminate()
        _ = done.wait(timeout: .now() + 2)
        log("run \(exe) \(args.first ?? ""): timed out")
        return nil
    }
    p.waitUntilExit()
    return (p.terminationStatus, String(decoding: data, as: UTF8.self))
}

/// Starts a program and forgets it (its own session, no output kept).
func spawn(_ exe: String, _ args: [String], env: [String: String]? = nil) {
    let p = Process()
    p.executableURL = URL(fileURLWithPath: exe)
    p.arguments = args
    p.standardOutput = FileHandle.nullDevice
    p.standardError = FileHandle.nullDevice
    p.standardInput = FileHandle.nullDevice
    if let e = env { p.environment = ProcessInfo.processInfo.environment.merging(e) { $1 } }
    do { try p.run() } catch { log("spawn \(exe): \(error.localizedDescription)") }
}

// ---------- images ----------
/// An NSImage drawn into a square PNG of px pixels.
func pngOf(_ img: NSImage, px: Int) -> Data? {
    guard let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: px, pixelsHigh: px, bitsPerSample: 8, samplesPerPixel: 4,
                                     hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0) else { return nil }
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
    img.draw(in: NSRect(x: 0, y: 0, width: px, height: px), from: .zero, operation: .sourceOver, fraction: 1)
    NSGraphicsContext.restoreGraphicsState()
    return rep.representation(using: .png, properties: [:])
}

/// A short, file-name-safe hash (FNV-1a, 64 bit).
func shortHash(_ s: String) -> String {
    var h: UInt64 = 0xcbf29ce484222325
    for b in s.utf8 { h ^= UInt64(b); h = h &* 0x100000001b3 }
    return String(h, radix: 36)
}

extension Array { subscript(safe i: Int) -> Element? { indices.contains(i) ? self[i] : nil } }

func macLocked() -> Bool {
    guard let d = CGSessionCopyCurrentDictionary() as? [String: Any] else { return false }
    if let b = d["CGSSessionScreenIsLocked"] as? Bool { return b }
    return (d["CGSSessionScreenIsLocked"] as? Int ?? 0) != 0
}
