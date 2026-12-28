// Claude Code 상태줄 명령: stdin으로 받은 세션 정보에서 rate_limits를
// ~/.claude/agent-usage/rate-limits.json 에 저장하고(메뉴바 앱이 읽음) 한 줄 상태를 출력한다.
import Foundation

let input = FileHandle.standardInput.readDataToEndOfFile()
guard let obj = (try? JSONSerialization.jsonObject(with: input)) as? [String: Any] else { exit(0) }

var parts: [String] = []
if let model = (obj["model"] as? [String: Any])?["display_name"] as? String {
    parts.append(model)
}

if let rl = obj["rate_limits"] as? [String: Any], !rl.isEmpty {
    let dir = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".claude/agent-usage")
    try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    let file = dir.appendingPathComponent("rate-limits.json")
    // 여러 창이 동시에 실행돼도 서로 덮어쓰지 않게 읽기부터 저장까지 한 번에 하나만 한다 (최대 2초 대기)
    let lock = open(dir.appendingPathComponent("rate-limits.lock").path, O_CREAT | O_RDWR, 0o600)
    var locked = false
    for _ in 0..<200 where lock >= 0 && !locked {
        locked = flock(lock, LOCK_EX | LOCK_NB) == 0
        if !locked { usleep(10_000) }
    }
    // Claude Code 창마다 마지막으로 받은 값을 들고 있어서, 쉬고 있던 창이 오래된 값을 보낼 수 있다.
    // 같은 구간(초기화 시각 같음)에서는 사용률이 줄지 않으므로 더 큰 값을, 더 나중 구간이면 새 값을 남긴다.
    var merged = ((try? Data(contentsOf: file)).flatMap { try? JSONSerialization.jsonObject(with: $0) } as? [String: Any]) ?? [:]
    func num(_ any: Any?, _ key: String) -> Double? { ((any as? [String: Any])?[key] as? NSNumber)?.doubleValue }
    for (key, new) in rl {
        let old = merged[key]
        guard let newReset = num(new, "resets_at"), let oldReset = num(old, "resets_at") else { merged[key] = new; continue }
        if newReset > oldReset || (newReset == oldReset && (num(new, "used_percentage") ?? 0) >= (num(old, "used_percentage") ?? 0)) {
            merged[key] = new
        }
    }
    if locked, let data = try? JSONSerialization.data(withJSONObject: merged, options: [.sortedKeys]) {
        try? data.write(to: file, options: .atomic)
    }
    if lock >= 0 { close(lock) }   // 잠금도 함께 풀린다
    let left = [("five_hour", "5h"), ("seven_day", "7d")].compactMap { key, label -> String? in
        guard let used = num(merged[key], "used_percentage") else { return nil }
        // 초기화 시각이 지났으면 다시 100%
        if let reset = num(merged[key], "resets_at"), reset < Date().timeIntervalSince1970 { return "\(label) 100%" }
        return "\(label) \(max(0, 100 - Int(used.rounded())))%"
    }
    if !left.isEmpty { parts.append(left.joined(separator: " · ") + " 남음") }
}

print(parts.joined(separator: " | "))
