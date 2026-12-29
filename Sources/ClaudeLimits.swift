import Foundation

// Claude Code — `claude -p "/usage"`로 현재 한도를 조회하고, 다음 조회까지는 상태줄 명령이 남긴 값으로 바로 반영한다
extension Limits {
    /// `/usage`로 조회한 한도. 앱을 다시 켜도 이어 쓰도록 저장한다
    struct ClaudeLive: Codable {
        let windows: [LimitWindow]
        /// 조회를 시작할 때 상태줄 파일에 있던 값. 그 뒤에 바뀐 값만 조회 결과보다 새로울 수 있다
        let fileBefore: [LimitWindow]
    }

    // 아래 값들은 claudeLive()에서만 쓴다 (한 번에 하나만 실행)
    private static var lastClaudeBin: String?
    /// `/usage`를 모델에게 보내 버린 버전. 한도를 쓰지 않도록 다시 부르지 않는다
    private static var claudeWithoutUsage = Set<String>()

    /// 조회 결과와 상태줄 파일 중 더 새로운 값을 구간별로 고른다
    static func claude(_ live: ClaudeLive?) -> [LimitGroup]? {
        let file = claudeFromFile()
        guard let live else { return file.isEmpty ? nil : [LimitGroup(label: nil, windows: file)] }
        let changed = file.filter { !live.fileBefore.contains($0) && $0.resetsAt ?? .distantPast > Date() }
        let known = live.windows.map { w -> LimitWindow in
            guard let f = changed.first(where: { $0.name == w.name }) else { return w }
            guard let old = w.resetsAt, let new = f.resetsAt else { return f }
            // 같은 구간에서는 남은 비율이 늘지 않으므로 더 적게 남은 값이, 구간이 다르면 나중 구간이 새 값이다
            let sameWindow = abs(new.timeIntervalSince(old)) <= 60
            return (sameWindow ? f.lastRemaining < w.lastRemaining : new > old) ? f : w
        }
        // 조회할 때는 없던 구간이 그 뒤에 시작됐을 수 있다. 조회 전부터 파일에 있던 구간이면 서버가 이미 없다고 한 것이다
        let started = changed.filter { f in
            !known.contains { $0.name == f.name }
                && !live.fileBefore.contains { $0.name == f.name && f.resetsAt! <= ($0.resetsAt ?? .distantPast).addingTimeInterval(60) }
        }
        let all = known + started
        let windows = all.filter { $0.name == "5시간" } + all.filter { $0.name != "5시간" }
        return windows.isEmpty ? nil : [LimitGroup(label: nil, windows: windows)]
    }

    /// 공식 CLI의 `/usage`를 화면 없이 실행한다. 모델을 호출하지 않으므로 한도를 쓰지 않는다
    static func claudeLive() -> ClaudeLive? {
        let before = claudeFromFile()
        var bins = executables("claude")
        if let last = lastClaudeBin, bins.contains(last) { bins = [last] + bins.filter { $0 != last } }
        lastClaudeBin = nil
        for bin in bins {
            let version = URL(fileURLWithPath: bin).resolvingSymlinksInPath().path   // 업데이트하면 경로가 바뀐다
            if claudeWithoutUsage.contains(version) { continue }
            // 대화 기록을 남기지 않고, 사용자의 훅·MCP 서버·도구 없이 실행한다
            guard let out = run(bin, ["-p", "/usage", "--output-format", "stream-json", "--verbose", "--no-session-persistence",
                                      "--setting-sources", "", "--strict-mcp-config", "--tools", ""],
                                timeout: 15, environment: ["DISABLE_AUTOUPDATER": "1", "DISABLE_TELEMETRY": "1"]) else { continue }
            let messages = out.split(separator: UInt8(ascii: "\n")).compactMap { (try? JSONSerialization.jsonObject(with: Data($0))) as? [String: Any] }
            if messages.contains(where: { ($0["num_turns"] as? NSNumber)?.intValue ?? 0 > 0 }) { claudeWithoutUsage.insert(version) }
            if let windows = messages.compactMap({ $0["usage_report"] as? [String: Any] }).last.flatMap(claudeWindows) {
                lastClaudeBin = bin
                return ClaudeLive(windows: windows, fileBefore: before)
            }
        }
        return nil
    }

    /// 형식: https://code.claude.com/docs/en/agent-sdk/typescript#sdkusagereport (실험적이라 바뀔 수 있음)
    /// 한도를 읽지 못했으면(null) nil, 한도가 없는 계정이면 빈 배열
    private static func claudeWindows(_ report: [String: Any]) -> [LimitWindow]? {
        guard let limits = (report["rate_limits"] as? [String: Any])?["limits"] as? [[String: Any]] else { return nil }
        var seen = Set<String>()
        return limits.compactMap { l in
            guard let kind = l["kind"] as? String, let used = (l["percent"] as? NSNumber)?.doubleValue, used.isFinite else { return nil }
            var name: String
            switch l["group"] as? String {
            case "session": name = "5시간"
            case "weekly": name = "주간"
            default: name = kind
            }
            // 특정 모델만의 한도는 상태줄 값과 같은 "주간 (Opus)" 형태로 쓴다
            if let scope = l["scope"] as? [String: Any] { name += " (\(scopeLabel(scope) ?? kind))" }
            guard seen.insert(name).inserted else { return nil }
            return LimitWindow(name: name, lastRemaining: min(1, max(0, 1 - used / 100)), resetsAt: Parsers.date(l["resets_at"]))
        }
    }

    private static func scopeLabel(_ scope: [String: Any]) -> String? {
        for key in ["display_name", "label", "name"] { if let s = scope[key] as? String { return s } }
        return scope.keys.sorted().compactMap { (scope[$0] as? [String: Any]).flatMap(scopeLabel) }.first
    }

    // MARK: 상태줄 명령이 남긴 rate_limits 파일

    static let claudeFile = FileManager.default.homeDirectoryForCurrentUser
        .appendingPathComponent(".claude/agent-usage/rate-limits.json")

    private static func claudeFromFile() -> [LimitWindow] {
        guard let data = try? Data(contentsOf: claudeFile),
              let rl = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return [] }
        return rl.keys.sorted().compactMap { key in
            guard let w = rl[key] as? [String: Any],
                  let used = (w["used_percentage"] as? NSNumber)?.doubleValue else { return nil }
            var reset = Parsers.date(w["resets_at"])
            if reset == nil, let at = (w["resets_at"] as? NSNumber)?.doubleValue { reset = Date(timeIntervalSince1970: at) }
            return LimitWindow(name: windowName(key), lastRemaining: max(0, 1 - used / 100), resetsAt: reset)
        }
    }
}
