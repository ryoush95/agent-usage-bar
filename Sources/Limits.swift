import Foundation

/// 한도 구간 하나 (예: 5시간 한도 92% 남음)
struct LimitWindow: Identifiable {
    let name: String
    /// 마지막으로 읽은 남은 비율 0...1
    let lastRemaining: Double
    let resetsAt: Date?
    /// 남은 비율 0...1. 읽은 뒤에 초기화 시각이 지났다면 한도가 다시 찼다
    var remaining: Double { (resetsAt.map { $0 <= Date() } ?? false) ? 1 : lastRemaining }
    /// agy가 내림한 값을 보여주므로 맞춰서 내림
    var percent: Int { Int((remaining * 100 + 1e-9).rounded(.down)) }
    var id: String { name }
}

/// 같은 한도를 공유하는 묶음 (Antigravity는 모델 그룹별로 한도가 따로 있다)
struct LimitGroup: Identifiable {
    let label: String?
    let windows: [LimitWindow]
    var id: String { label ?? "-" }
}

enum Limits {
    static func windowName(_ raw: String, minutes: Int? = nil) -> String {
        switch raw {
        case "5h", "five_hour": return "5시간"
        case "weekly", "seven_day": return "주간"
        case "primary" where minutes == nil || minutes == 300: return "5시간"
        case "secondary" where minutes == nil || minutes == 10080: return "주간"
        case "seven_day_opus": return "주간 (Opus)"
        case "seven_day_sonnet": return "주간 (Sonnet)"
        default:
            if let m = minutes {
                return m % 1440 == 0 ? "\(m / 1440)일" : (m % 60 == 0 ? "\(m / 60)시간" : "\(m)분")
            }
            return raw
        }
    }

    // MARK: Antigravity — `agy usage --json`

    static func antigravity() -> [LimitGroup]? {
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        let candidates = ["\(home)/.local/bin/agy", "\(home)/.gemini/bin/agy", "/opt/homebrew/bin/agy", "/usr/local/bin/agy"]
        guard let bin = candidates.first(where: { FileManager.default.isExecutableFile(atPath: $0) }),
              let out = run(bin, ["usage", "--json"], timeout: 30),
              let json = (try? JSONSerialization.jsonObject(with: out)) as? [String: Any],
              let data = (json["command"] as? [String: Any])?["data"] as? [String: Any],
              let groups = data["groups"] as? [[String: Any]] else { return nil }
        return groups.compactMap { g in
            let windows = (g["buckets"] as? [[String: Any]] ?? []).compactMap { b -> LimitWindow? in
                guard let frac = (b["remaining_fraction"] as? NSNumber)?.doubleValue else { return nil }
                return LimitWindow(name: windowName(b["window"] as? String ?? b["name"] as? String ?? "?"),
                                   lastRemaining: frac, resetsAt: Parsers.date(b["reset_time"]))
            }
            guard !windows.isEmpty else { return nil }
            let sorted = windows.sorted { ($0.name == "5시간" ? 0 : 1) < ($1.name == "5시간" ? 0 : 1) }
            let name = (g["name"] as? String ?? "")
                .replacingOccurrences(of: " Models", with: "")
                .replacingOccurrences(of: " models", with: "")
                .replacingOccurrences(of: " and ", with: "·")
            let label = name == "Gemini" ? "Gemini 모델" : "Antigravity의 \(name) 모델"
            return LimitGroup(label: label, windows: sorted)
        }
    }

    // MARK: Codex — 세션 로그 token_count 이벤트의 rate_limits

    private struct CodexReading { let logged: Date; let windows: [LimitWindow] }
    /// 바뀌지 않은 파일은 다시 읽지 않는다 (갱신 작업에서만 쓴다)
    private static var codexCache: [String: (mtime: Date, size: Int, reading: CodexReading?)] = [:]

    /// 값이 있는 가장 최근 기록을 찾는다. 한도를 다 쓰면 Codex가 값이 빈 기록(primary: null)을 남기고,
    /// 막 시작한 세션에는 기록이 없어서 마지막 파일의 마지막 기록만 보면 한도가 사라진다.
    static func codex(_ logs: [CodexLog]) -> [LimitGroup]? {
        let paths = Set(logs.map(\.url.path))
        codexCache = codexCache.filter { paths.contains($0.key) }
        var best: CodexReading?
        for log in logs {
            // 최근에 바뀐 순서라, 이 뒤의 파일에는 더 새로운 기록이 없다
            if let best, log.mtime <= best.logged { break }
            if let r = codexReading(log), r.logged > (best?.logged ?? .distantPast) { best = r }
        }
        return best.map { [LimitGroup(label: nil, windows: $0.windows)] }
    }

    private static func codexReading(_ log: CodexLog) -> CodexReading? {
        let path = log.url.path
        if let c = codexCache[path], c.mtime == log.mtime, c.size == log.size { return c.reading }
        guard let data = try? Data(contentsOf: log.url) else { return codexCache[path]?.reading }
        let reading = lastCodexReading(String(decoding: data, as: UTF8.self), mtime: log.mtime)
        codexCache[path] = (log.mtime, log.size, reading)
        return reading
    }

    private static func lastCodexReading(_ text: String, mtime: Date) -> CodexReading? {
        for line in text.split(separator: "\n").reversed() where line.contains("\"rate_limits\"") {
            guard let obj = (try? JSONSerialization.jsonObject(with: Data(line.utf8))) as? [String: Any],
                  let rl = (obj["payload"] as? [String: Any])?["rate_limits"] as? [String: Any] else { continue }
            let logged = Parsers.date(obj["timestamp"]) ?? mtime
            let windows = ["primary", "secondary"].compactMap { key -> LimitWindow? in
                guard let w = rl[key] as? [String: Any],
                      let used = (w["used_percent"] as? NSNumber)?.doubleValue else { return nil }
                var reset: Date?
                if let at = (w["resets_at"] as? NSNumber)?.doubleValue { reset = Date(timeIntervalSince1970: at) }
                else if let secs = (w["resets_in_seconds"] as? NSNumber)?.doubleValue { reset = logged.addingTimeInterval(secs) }
                return LimitWindow(name: windowName(key, minutes: (w["window_minutes"] as? NSNumber)?.intValue),
                                   lastRemaining: max(0, 1 - used / 100), resetsAt: reset)
            }
            if !windows.isEmpty { return CodexReading(logged: logged, windows: windows) }
        }
        return nil
    }

    // MARK: Claude Code — 상태줄 스크립트가 남긴 rate_limits 파일

    static let claudeFile = FileManager.default.homeDirectoryForCurrentUser
        .appendingPathComponent(".claude/agent-usage/rate-limits.json")

    static func claude() -> [LimitGroup]? {
        guard let data = try? Data(contentsOf: claudeFile),
              let rl = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return nil }
        let windows = rl.keys.sorted().compactMap { key -> LimitWindow? in
            guard let w = rl[key] as? [String: Any],
                  let used = (w["used_percentage"] as? NSNumber)?.doubleValue else { return nil }
            var reset = Parsers.date(w["resets_at"])
            if reset == nil, let at = (w["resets_at"] as? NSNumber)?.doubleValue { reset = Date(timeIntervalSince1970: at) }
            return LimitWindow(name: windowName(key), lastRemaining: max(0, 1 - used / 100), resetsAt: reset)
        }
        return windows.isEmpty ? nil : [LimitGroup(label: nil, windows: windows)]
    }

    // MARK: 공통

    private static func run(_ tool: String, _ args: [String], timeout: TimeInterval) -> Data? {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: tool)
        p.arguments = args
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = FileHandle.nullDevice
        do { try p.run() } catch { return nil }
        let deadline = Date().addingTimeInterval(timeout)
        var out = Data()
        let reader = DispatchQueue(label: "limits.read")
        let done = DispatchSemaphore(value: 0)
        reader.async { out = pipe.fileHandleForReading.readDataToEndOfFile(); done.signal() }
        if done.wait(timeout: .now() + timeout) == .timedOut || Date() > deadline {
            p.terminate()
            return nil
        }
        p.waitUntilExit()
        return p.terminationStatus == 0 ? out : nil
    }
}
