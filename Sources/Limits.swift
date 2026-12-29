import Foundation

/// 한도 구간 하나 (예: 5시간 한도 92% 남음)
struct LimitWindow: Identifiable, Equatable, Codable {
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
    /// 지금 쓸 수 없는 이유. 남은 비율을 모르면 windows가 비어 있다
    var blocked: String? = nil
    var id: String { label ?? "-" }

    /// 화면에 보일 사용 불가 안내. 가장 적게 남았던 한도가 초기화되면 풀린 것으로 보고 숨긴다 (다음 조회 때 서버 값으로 다시 맞춘다)
    var notice: String? {
        let least = windows.map(\.lastRemaining).min()
        let reset = windows.filter { $0.lastRemaining == least }.compactMap(\.resetsAt).max()
        return reset.map { $0 <= Date() } ?? false ? nil : blocked
    }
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

    // MARK: 공통

    /// 설치된 실행 파일 후보. Finder에서 켠 앱의 PATH에는 시스템 폴더만 있어 기본 설치 위치도 찾는다
    static func executables(_ name: String) -> [String] {
        let fm = FileManager.default
        let home = fm.homeDirectoryForCurrentUser.path
        var dirs = (ProcessInfo.processInfo.environment["PATH"] ?? "").split(separator: ":").map(String.init)
        dirs += ["\(home)/.local/bin", "/opt/homebrew/bin", "/usr/local/bin"]
        let nvm = "\(home)/.nvm/versions/node"
        dirs += ((try? fm.contentsOfDirectory(atPath: nvm)) ?? [])
            .sorted { $0.compare($1, options: .numeric) == .orderedDescending }.map { "\(nvm)/\($0)/bin" }
        var seen = Set<String>()   // 링크를 푼 실제 경로
        return dirs.filter { $0.hasPrefix("/") }.map { "\($0)/\(name)" }.filter {
            fm.isExecutableFile(atPath: $0) && seen.insert(URL(fileURLWithPath: $0).resolvingSymlinksInPath().path).inserted
        }
    }

    static func process(_ tool: String, _ args: [String], environment: [String: String] = [:]) -> Process {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: tool)
        p.arguments = args
        p.currentDirectoryURL = FileManager.default.temporaryDirectory   // 프로젝트 설정을 읽지 않게
        var env = ProcessInfo.processInfo.environment.merging(environment) { $1 }
        // npm으로 설치한 명령은 node 스크립트라 같은 폴더나 Homebrew의 node를 찾을 수 있어야 한다
        env["PATH"] = [URL(fileURLWithPath: tool).deletingLastPathComponent().path, env["PATH"] ?? "/usr/bin:/bin:/usr/sbin:/sbin",
                       "/opt/homebrew/bin", "/usr/local/bin"].joined(separator: ":")
        p.environment = env
        p.standardError = FileHandle.nullDevice
        return p
    }

    static func waitForExit(_ p: Process, _ seconds: TimeInterval) -> Bool {
        let end = Date().addingTimeInterval(seconds)
        while p.isRunning && Date() < end { usleep(20_000) }
        return !p.isRunning
    }

    /// npm 실행기는 실제 명령을 자식으로 띄우므로 프로세스 그룹 전체를 끝낸다 (Process는 자식을 새 그룹으로 실행한다)
    static func stop(_ p: Process) {
        kill(-p.processIdentifier, SIGTERM)
        _ = waitForExit(p, 1)
        kill(-p.processIdentifier, SIGKILL)
    }

    static func run(_ tool: String, _ args: [String], timeout: TimeInterval, environment: [String: String] = [:]) -> Data? {
        let p = process(tool, args, environment: environment)
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardInput = FileHandle.nullDevice
        do { try p.run() } catch { return nil }
        var out = Data()
        let done = DispatchSemaphore(value: 0)
        DispatchQueue(label: "limits.read").async { out = pipe.fileHandleForReading.readDataToEndOfFile(); done.signal() }
        // 출력이 끝나는 것과 프로세스가 끝나는 것 모두 제한 시간 안에서만 기다린다
        let deadline = Date().addingTimeInterval(timeout)
        guard done.wait(timeout: .now() + timeout) == .success, waitForExit(p, max(1, deadline.timeIntervalSinceNow)) else {
            stop(p)
            return nil
        }
        return p.terminationStatus == 0 ? out : nil
    }
}
