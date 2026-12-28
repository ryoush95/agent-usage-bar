import Foundation

/// 각 에이전트의 로컬 세션 로그를 UsageRecord로 변환
enum Parsers {
    private static let isoFrac: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f
    }()
    private static let isoPlain = ISO8601DateFormatter()

    static func date(_ any: Any?) -> Date? {
        guard let s = any as? String else { return nil }
        return isoFrac.date(from: s) ?? isoPlain.date(from: s)
    }

    static func int(_ any: Any?) -> Int { (any as? NSNumber)?.intValue ?? 0 }

    private static func forEachJSONLine(_ url: URL, mustContain: String, _ body: ([String: Any]) -> Void) throws {
        // 읽지 못하면 오류를 그대로 올려 스캐너가 빈 기록으로 캐시하지 않게 한다.
        // 쓰는 중이라 끝 글자가 잘려 있어도 나머지 줄은 읽는다.
        let text = String(decoding: try Data(contentsOf: url), as: UTF8.self)
        for line in text.split(separator: "\n", omittingEmptySubsequences: true) {
            guard line.contains(mustContain),
                  let obj = (try? JSONSerialization.jsonObject(with: Data(line.utf8))) as? [String: Any]
            else { continue }
            body(obj)
        }
    }

    // MARK: Claude Code — ~/.claude/projects/<프로젝트>/<세션>.jsonl

    static func claude(_ url: URL) throws -> [UsageRecord] {
        var out: [UsageRecord] = []
        let fileSession = url.deletingPathExtension().lastPathComponent
        try forEachJSONLine(url, mustContain: "\"usage\"") { obj in
            guard (obj["type"] as? String) == "assistant",
                  let msg = obj["message"] as? [String: Any],
                  let u = msg["usage"] as? [String: Any],
                  let date = date(obj["timestamp"]) else { return }
            let model = msg["model"] as? String ?? "unknown"
            if model == "<synthetic>" { return }
            let thinking = int((u["output_tokens_details"] as? [String: Any])?["thinking_tokens"])
            let key = (msg["id"] as? String).map { "c:\($0):\(obj["requestId"] as? String ?? "")" }
            out.append(UsageRecord(
                agent: .claude, date: date, model: model,
                session: obj["sessionId"] as? String ?? fileSession,
                input: int(u["input_tokens"]),
                output: int(u["output_tokens"]),
                cacheRead: int(u["cache_read_input_tokens"]),
                cacheWrite: int(u["cache_creation_input_tokens"]),
                reasoning: thinking,
                dedupKey: key))
        }
        return out
    }

    // MARK: Codex CLI — ~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl
    // token_count 이벤트의 누적값(total_token_usage) 차이로 호출별 사용량을 계산

    static func codex(_ url: URL) throws -> [UsageRecord] {
        var out: [UsageRecord] = []
        var model = "unknown"
        var session = url.deletingPathExtension().lastPathComponent
        var prev: [String: Int]?
        let fields = ["input_tokens", "cached_input_tokens", "output_tokens", "reasoning_output_tokens"]

        try forEachJSONLine(url, mustContain: "\"type\"") { obj in
            let payload = obj["payload"] as? [String: Any] ?? [:]
            switch obj["type"] as? String {
            case "session_meta":
                if let id = payload["id"] as? String { session = id }
                if let m = payload["model"] as? String { model = m }
            case "turn_context":
                if let m = payload["model"] as? String { model = m }
            case "event_msg" where (payload["type"] as? String) == "token_count":
                guard let info = payload["info"] as? [String: Any],
                      let date = date(obj["timestamp"]) else { return }
                var delta: [String: Int]
                if let total = info["total_token_usage"] as? [String: Any] {
                    let cur = Dictionary(uniqueKeysWithValues: fields.map { ($0, int(total[$0])) })
                    delta = cur
                    if let p = prev { for f in fields { delta[f] = cur[f]! - p[f]! } }
                    prev = cur
                } else if let last = info["last_token_usage"] as? [String: Any] {
                    delta = Dictionary(uniqueKeysWithValues: fields.map { ($0, int(last[$0])) })
                } else { return }
                let cached = max(0, delta["cached_input_tokens"]!)
                let input = max(0, delta["input_tokens"]! - cached)
                let output = max(0, delta["output_tokens"]!)
                guard input + cached + output > 0 else { return }
                out.append(UsageRecord(
                    agent: .codex, date: date, model: model, session: session,
                    input: input, output: output, cacheRead: cached, cacheWrite: 0,
                    reasoning: max(0, delta["reasoning_output_tokens"]!),
                    dedupKey: nil))
            default: break
            }
        }
        return out
    }

    // MARK: Gemini CLI — ~/.gemini/tmp/<프로젝트해시>/chats/session-*.json

    static func gemini(_ url: URL) throws -> [UsageRecord] {
        let data = try Data(contentsOf: url)
        guard let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let messages = obj["messages"] as? [[String: Any]] else { return [] }
        let session = obj["sessionId"] as? String ?? url.deletingPathExtension().lastPathComponent
        var out: [UsageRecord] = []
        for m in messages where (m["type"] as? String) == "gemini" {
            guard let t = m["tokens"] as? [String: Any], let date = date(m["timestamp"]) else { continue }
            let cached = int(t["cached"])
            let thoughts = int(t["thoughts"])
            out.append(UsageRecord(
                agent: .gemini, date: date, model: m["model"] as? String ?? "unknown",
                session: session,
                input: max(0, int(t["input"]) - cached) + int(t["tool"]),
                output: int(t["output"]) + thoughts,
                cacheRead: cached, cacheWrite: 0,
                reasoning: thoughts,
                dedupKey: (m["id"] as? String).map { "g:\(session):\($0)" }))
        }
        return out
    }
}

/// Codex 세션 로그 파일 하나
struct CodexLog { let url: URL; let mtime: Date; let size: Int }

/// 로그 폴더를 훑어 기록을 모은다. 파일별로 (수정시각, 크기)를 캐시해 바뀐 파일만 다시 읽는다.
final class LogScanner {
    private struct Cached { let mtime: Date; let size: Int; let records: [UsageRecord] }
    private var cache: [String: Cached] = [:]
    private(set) var foundAgents = Set<Agent>()
    /// Codex 세션 로그, 최근에 바뀐 순서 (한도 정보를 읽는 데 쓴다)
    private(set) var codexLogs: [CodexLog] = []

    private struct Source {
        let agent: Agent
        let roots: [URL]
        let ext: String
        let pathMustContain: String?
        let parse: (URL) throws -> [UsageRecord]
    }

    private var sources: [Source] {
        let fm = FileManager.default
        let home = fm.homeDirectoryForCurrentUser
        let env = ProcessInfo.processInfo.environment

        var claudeRoots = [home.appendingPathComponent(".claude/projects"),
                           home.appendingPathComponent(".config/claude/projects")]
        if let dirs = env["CLAUDE_CONFIG_DIR"] {
            claudeRoots += dirs.split(separator: ",").map {
                URL(fileURLWithPath: String($0).trimmingCharacters(in: .whitespaces)).appendingPathComponent("projects")
            }
        }

        let codexHome = env["CODEX_HOME"].map { URL(fileURLWithPath: $0) } ?? home.appendingPathComponent(".codex")

        return [
            Source(agent: .claude, roots: claudeRoots, ext: "jsonl", pathMustContain: nil, parse: Parsers.claude),
            Source(agent: .codex, roots: [codexHome.appendingPathComponent("sessions")], ext: "jsonl",
                   pathMustContain: nil, parse: Parsers.codex),
            Source(agent: .gemini, roots: [home.appendingPathComponent(".gemini/tmp")], ext: "json",
                   pathMustContain: "/chats/", parse: Parsers.gemini),
            Source(agent: .gemini,
                   roots: [home.appendingPathComponent(".gemini/antigravity-cli/conversations"),
                           home.appendingPathComponent(".gemini/antigravity/conversations")],
                   ext: "db", pathMustContain: nil, parse: Parsers.antigravity),
        ]
    }

    func scan(since: Date) -> [UsageRecord] {
        let fm = FileManager.default
        var all: [UsageRecord] = []
        var seenPaths = Set<String>()
        var found = Set<Agent>()
        var codex: [CodexLog] = []
        let keys: [URLResourceKey] = [.contentModificationDateKey, .fileSizeKey, .isRegularFileKey]

        for src in sources {
            for root in src.roots where fm.fileExists(atPath: root.path) {
                found.insert(src.agent)
                guard let en = fm.enumerator(at: root.resolvingSymlinksInPath(), includingPropertiesForKeys: keys) else { continue }
                for case let url as URL in en {
                    guard url.pathExtension == src.ext else { continue }
                    if let must = src.pathMustContain, !url.path.contains(must) { continue }
                    guard let v = try? url.resourceValues(forKeys: Set(keys)), v.isRegularFile == true,
                          var mtime = v.contentModificationDate else { continue }
                    var size = v.fileSize ?? 0
                    // SQLite WAL 모드: 새 내용이 먼저 -wal 파일에 쌓이므로 함께 본다
                    if src.ext == "db",
                       let w = try? URL(fileURLWithPath: url.path + "-wal")
                           .resourceValues(forKeys: [.contentModificationDateKey, .fileSizeKey]) {
                        mtime = max(mtime, w.contentModificationDate ?? mtime)
                        size += w.fileSize ?? 0
                    }
                    guard mtime >= since else { continue }
                    let path = url.path
                    guard seenPaths.insert(path).inserted else { continue }
                    if src.agent == .codex { codex.append(CodexLog(url: url, mtime: mtime, size: size)) }
                    if let c = cache[path], c.mtime == mtime, c.size == size {
                        all += c.records
                    } else if let recs = try? src.parse(url) {
                        cache[path] = Cached(mtime: mtime, size: size, records: recs)
                        all += recs
                    } else if let c = cache[path] {
                        // 잠깐 읽지 못한 파일: 지난 기록을 그대로 쓰고 다음 갱신 때 다시 읽는다
                        all += c.records
                    }
                }
            }
        }
        cache = cache.filter { seenPaths.contains($0.key) }
        foundAgents = found
        codexLogs = codex.sorted { $0.mtime > $1.mtime }

        // 재개(resume)된 세션 등으로 같은 응답이 중복 기록된 경우 제거
        var seenKeys = Set<String>()
        return all.filter { r in
            guard r.date >= since else { return false }
            guard let k = r.dedupKey else { return true }
            return seenKeys.insert(k).inserted
        }
    }
}
