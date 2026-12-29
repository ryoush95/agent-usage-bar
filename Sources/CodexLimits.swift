import Foundation

// Codex — `codex app-server`에 실시간으로 묻고, 안 되면 세션 로그 token_count 이벤트의 rate_limits를 읽는다
extension Limits {
    /// 후보 전체를 합친 제한 시간 (멈춘 codex를 끝내는 최대 2초는 별도)
    private static let codexTimeout: TimeInterval = 10
    /// 후보 하나의 제한 시간. 앞 후보가 멈춰도 뒤 후보를 시도할 시간을 남긴다
    private static let codexCandidateTimeout: TimeInterval = 5

    // 아래 값들은 갱신 작업에서만 쓴다
    private static var lastCodexBin: String?
    /// 실시간 조회로 마지막에 확인한 기본 한도와, 모델별로 따로 있는 추가 한도
    private static var liveState = CodexState()
    private static var liveExtras: [String: CodexExtra] = [:]
    /// 바뀌지 않은 로그는 다시 읽지 않는다
    private static var codexCache: [String: (mtime: Date, size: Int, state: CodexState)] = [:]

    /// 다른 기기에서 쓴 양이나 크레딧 소진은 이 Mac의 로그로 알 수 없어 실시간 조회를 먼저 쓴다.
    /// 조회에 실패하면 마지막 응답과 로그 기록 중 더 최근 것을 돌려준다
    static func codex(_ logs: [CodexLog]) -> [LimitGroup]? {
        let live = codexLive()
        if let live {
            liveState.merge(live.main)
            if let extras = live.extras {
                liveExtras = extras.mapValues { new in
                    let old = liveExtras[new.id]
                    var state = old?.state ?? CodexState()
                    state.merge(new.state)
                    // 이름은 알림을 구분하는 데도 쓰이므로, 빠진 응답이 오면 알던 이름을 유지한다
                    return CodexExtra(id: new.id, label: new.label ?? old?.label, state: state)
                }
            }
        }
        var state = liveState
        // 한도를 다 쓰면 비율 없이 사용 불가만 올 수 있다. 초기화 시각을 알 수 있게 마지막으로 읽은 비율을 찾는다
        if live?.main.limits == nil { state.merge(codexFromLogs(logs)) }
        let groups = ([state.group(label: nil, checkedAt: live?.at)]
            + liveExtras.values.sorted { $0.id < $1.id }.map { $0.state.group(label: $0.label ?? $0.id, checkedAt: live?.at) }).compactMap { $0 }
        return groups.isEmpty ? nil : groups
    }

    /// 특정 모델만의 한도
    private struct CodexExtra { let id: String, label: String?, state: CodexState }

    /// 한도 하나에 대해 아는 것. 비율과 사용 가능 여부는 따로 기록되기도 해서 확인한 시각을 각각 둔다
    struct CodexState {
        /// 비율을 마지막으로 읽은 기록
        var limits: (at: Date, windows: [LimitWindow])?
        /// 쓸 수 있는지를 마지막으로 확인한 기록. reason이 없으면 쓸 수 있다
        var status: (at: Date, reason: String?)?

        /// 각각 더 최근 것을 남긴다
        mutating func merge(_ other: CodexState) {
            if let l = other.limits, l.at > limits?.at ?? .distantPast { limits = l }
            if let s = other.status, s.at > status?.at ?? .distantPast { status = s }
        }

        /// checkedAt: 방금 서버에서 확인한 시각. 그보다 오래된 사용 불가에는 언제 기록인지 붙인다
        func group(label: String?, checkedAt: Date?) -> LimitGroup? {
            var windows = limits?.windows ?? [], blocked: String?
            if let status, let reason = status.reason {
                blocked = status.at == checkedAt ? reason : "\(reason) (\(Fmt.shortDateTime(status.at)) 기록)"
                // 막히기 전에 초기화 시각이 지난 비율은 지금 상태와 관계없는 옛 값이다
                windows.removeAll { ($0.resetsAt ?? .distantFuture) <= status.at }
            }
            guard !windows.isEmpty || blocked != nil else { return nil }
            return LimitGroup(label: label, windows: windows, blocked: blocked)
        }
    }

    // MARK: 실시간 조회

    /// extras가 nil이면 추가 한도 목록이 없는 응답
    private typealias CodexLive = (at: Date, main: CodexState, extras: [String: CodexExtra]?)

    private static func codexLive() -> CodexLive? {
        let deadline = Date().addingTimeInterval(codexTimeout)
        // 마지막으로 성공한 경로를 먼저 시도한다
        var bins = executables("codex")
        if let last = lastCodexBin { bins = [last] + bins.filter { $0 != last } }
        lastCodexBin = nil
        for bin in bins where Date() < deadline {
            let limit = min(deadline, Date().addingTimeInterval(codexCandidateTimeout))
            if let (res, at) = readCodexRateLimits(bin, deadline: limit), let live = parseCodexLive(res, at: at) {
                lastCodexBin = bin
                return live
            }
        }
        return nil
    }

    /// app-server와 JSON-RPC(한 줄에 하나)로 주고받는다: initialize → initialized → account/rateLimits/read.
    /// 모델을 호출하지 않으므로 한도를 쓰지 않는다. 응답의 result와 받은 시각을 돌려준다
    private static func readCodexRateLimits(_ bin: String, deadline: Date) -> (result: [String: Any], at: Date)? {
        let p = process(bin, ["app-server"])
        let input = Pipe(), output = Pipe()
        p.standardInput = input
        p.standardOutput = output
        let writer = input.fileHandleForWriting, reader = output.fileHandleForReading
        // 상대가 먼저 끝난 파이프에 쓰면 SIGPIPE로 앱이 종료되므로 오류로만 받는다
        _ = fcntl(writer.fileDescriptor, F_SETNOSIGPIPE, 1)
        do { try p.run() } catch { return nil }
        var answer: (result: [String: Any], at: Date)?
        defer {
            // 입력을 닫으면 스스로 끝난다. 답이 없었다면 실행기만 끝나고 자식이 멈춰 있을 수도 있어 함께 정리한다
            try? writer.close()
            if !waitForExit(p, 1) || answer == nil { stop(p) }
        }

        var buffer = Data()
        func nextLine() -> Data? {
            while true {
                if let i = buffer.firstIndex(of: UInt8(ascii: "\n")) {
                    let line = Data(buffer[..<i])
                    buffer = Data(buffer[buffer.index(after: i)...])
                    return line
                }
                let left = deadline.timeIntervalSinceNow
                guard left > 0 else { return nil }
                var fd = pollfd(fd: reader.fileDescriptor, events: Int16(POLLIN), revents: 0)
                let ready = poll(&fd, 1, Int32(left * 1000) + 1)
                if ready < 0 && errno == EINTR { continue }
                guard ready > 0 else { return nil }
                var chunk = [UInt8](repeating: 0, count: 65536)
                let n = read(reader.fileDescriptor, &chunk, chunk.count)
                if n < 0 && errno == EINTR { continue }
                guard n > 0 else { return nil }
                buffer.append(contentsOf: chunk[..<n])
            }
        }
        func send(_ json: String) -> Bool { (try? writer.write(contentsOf: Data((json + "\n").utf8))) != nil }
        func receive(_ id: Int) -> [String: Any]? {
            while let line = nextLine() {
                // 사이에 섞여 오는 알림이나 JSON이 아닌 출력은 건너뛴다
                guard let obj = (try? JSONSerialization.jsonObject(with: line)) as? [String: Any],
                      (obj["id"] as? NSNumber)?.intValue == id, obj["method"] == nil else { continue }
                return obj["result"] as? [String: Any]
            }
            return nil
        }

        guard send(#"{"id":1,"method":"initialize","params":{"clientInfo":{"name":"agentusage","title":"AgentUsage","version":"1.0"}}}"#),
              receive(1) != nil,
              send(#"{"method":"initialized"}"#),
              send(#"{"id":2,"method":"account/rateLimits/read","params":{"excludeResetCreditDetails":true}}"#) else { return nil }
        answer = receive(2).map { ($0, Date()) }
        return answer
    }

    private static func parseCodexLive(_ res: [String: Any], at now: Date) -> CodexLive? {
        let byId = (res["rateLimitsByLimitId"] as? [String: Any])?.compactMapValues { $0 as? [String: Any] }
        let buckets = byId.flatMap { $0.isEmpty ? nil : $0 } ?? (res["rateLimits"] as? [String: Any]).map { [$0["limitId"] as? String ?? "codex": $0] } ?? [:]
        func reached(_ id: String) -> String? { buckets[id]?["rateLimitReachedType"] as? String }
        func limits(_ id: String) -> (at: Date, windows: [LimitWindow])? {
            let w = codexWindows(buckets[id] ?? [:], used: "usedPercent", minutes: "windowDurationMins", reset: "resetsAt", logged: now)
            return w.isEmpty ? nil : (now, w)
        }

        var main = CodexState(limits: limits("codex"))
        // 크레딧 소진처럼 워크스페이스 전체에 걸리는 이유는 기본 한도가 아닌 다른 항목(premium)에 적혀 오기도 한다
        let reason = reached("codex") ?? buckets.keys.sorted().compactMap(reached).first(where: isWorkspaceWide)
        // 사용 가능 여부는 서버가 알려 준 값을 따르고, 없을 때만 한도 종류로 판단한다
        if let allowed = res["ordinaryUsageAllowed"] as? Bool { main.status = (now, allowed ? nil : codexNotice(reason)) }
        else if main.limits != nil || reason != nil { main.status = (now, reason.map(codexNotice)) }

        var extras: [String: CodexExtra] = [:]
        for (id, data) in buckets where id != "codex" {
            let state = CodexState(limits: limits(id), status: (now, reached(id).flatMap { isWorkspaceWide($0) ? nil : codexNotice($0) }))
            extras[id] = CodexExtra(id: id, label: data["limitName"] as? String, state: state)
        }
        guard main.status != nil || extras.values.contains(where: { $0.state.limits != nil || $0.state.status?.reason != nil }) else { return nil }
        return (now, main, byId == nil ? nil : extras)
    }

    private static func isWorkspaceWide(_ reachedType: String) -> Bool { reachedType.hasPrefix("workspace_") }

    private static func codexNotice(_ reachedType: String?) -> String {
        switch reachedType {
        case "workspace_owner_credits_depleted", "workspace_member_credits_depleted": return "사용 불가 · 워크스페이스 크레딧 소진"
        case "workspace_owner_usage_limit_reached", "workspace_member_usage_limit_reached": return "사용 불가 · 워크스페이스 사용 한도 도달"
        default: return "사용 불가 · 사용 한도 도달"
        }
    }

    private static func codexWindows(_ limits: [String: Any], used: String, minutes: String, reset: String, logged: Date) -> [LimitWindow] {
        ["primary", "secondary"].compactMap { key in
            guard let w = limits[key] as? [String: Any],
                  let percent = (w[used] as? NSNumber)?.doubleValue, percent.isFinite else { return nil }
            var at: Date?
            if let t = (w[reset] as? NSNumber)?.doubleValue { at = Date(timeIntervalSince1970: t) }
            else if let secs = (w["resets_in_seconds"] as? NSNumber)?.doubleValue { at = logged.addingTimeInterval(secs) }
            return LimitWindow(name: windowName(key, minutes: (w[minutes] as? NSNumber)?.intValue),
                               lastRemaining: min(1, max(0, 1 - percent / 100)), resetsAt: at)
        }
    }

    // MARK: 세션 로그

    /// 한도를 다 쓰면 Codex가 비율 없이(primary: null) rate_limit_reached_type만 남기고, 막 시작한 세션에는 기록이 없다.
    /// 그래서 마지막 기록만 보지 않고, 비율이 있는 가장 최근 기록을 이전 세션까지 찾는다.
    private static func codexFromLogs(_ logs: [CodexLog]) -> CodexState {
        let paths = Set(logs.map(\.url.path))
        codexCache = codexCache.filter { paths.contains($0.key) }
        var best = CodexState()
        for log in logs {
            // 최근에 바뀐 순서라, 이 뒤의 파일에는 더 새로운 기록이 없다
            if let l = best.limits, log.mtime <= l.at { break }
            if let s = codexState(log) { best.merge(s) }
        }
        return best
    }

    private static func codexState(_ log: CodexLog) -> CodexState? {
        let path = log.url.path
        if let c = codexCache[path], c.mtime == log.mtime, c.size == log.size { return c.state }
        guard let data = try? Data(contentsOf: log.url) else { return codexCache[path]?.state }
        var state = CodexState()
        for line in String(decoding: data, as: UTF8.self).split(separator: "\n").reversed() where line.contains("\"rate_limits\"") {
            guard let obj = (try? JSONSerialization.jsonObject(with: Data(line.utf8))) as? [String: Any],
                  let rl = (obj["payload"] as? [String: Any])?["rate_limits"] as? [String: Any] else { continue }
            let logged = Parsers.date(obj["timestamp"]) ?? log.mtime
            let windows = codexWindows(rl, used: "used_percent", minutes: "window_minutes", reset: "resets_at", logged: logged)
            let reached = rl["rate_limit_reached_type"] as? String
            // codex가 아닌 항목은 특정 모델만의 한도다. 크레딧 소진처럼 워크스페이스 전체에 걸린 이유만 기본 한도에 적용한다
            if let id = rl["limit_id"] as? String, id != "codex" {
                if let reached, isWorkspaceWide(reached), state.status == nil { state.status = (logged, codexNotice(reached)) }
                continue
            }
            guard !windows.isEmpty || reached != nil else { continue }
            if state.status == nil { state.status = (logged, reached.map(codexNotice)) }
            if !windows.isEmpty { state.limits = (logged, windows); break }
        }
        codexCache[path] = (log.mtime, log.size, state)
        return state
    }
}
