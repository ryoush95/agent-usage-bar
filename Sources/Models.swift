import SwiftUI

enum Agent: String, CaseIterable, Identifiable {
    case claude = "Claude Code"
    case codex = "Codex CLI"
    case gemini = "Gemini"

    var id: String { rawValue }

    var color: Color {
        switch self {
        case .claude: return Color(red: 0.85, green: 0.47, blue: 0.34)
        case .codex: return Color(red: 0.20, green: 0.62, blue: 0.52)
        case .gemini: return Color(red: 0.30, green: 0.50, blue: 0.95)
        }
    }

    /// 로그가 쌓이는 위치 (안내용)
    var logHint: String {
        switch self {
        case .claude: return "~/.claude/projects"
        case .codex: return "~/.codex/sessions"
        case .gemini: return "~/.gemini/antigravity-cli, ~/.gemini/tmp"
        }
    }
}

/// 모델 호출 1회 분량의 토큰 사용 기록 (에이전트별 형식을 하나로 정규화)
struct UsageRecord {
    let agent: Agent
    let date: Date
    let model: String
    let session: String
    /// 캐시되지 않은 입력 토큰
    let input: Int
    /// 출력 토큰 (추론 토큰 포함)
    let output: Int
    let cacheRead: Int
    let cacheWrite: Int
    /// 출력 중 추론(thinking) 토큰 — 참고용, 합계에 별도로 더하지 않음
    let reasoning: Int
    /// 중복 제거 키 (같은 응답이 여러 줄/파일에 기록되는 경우)
    let dedupKey: String?

    var total: Int { input + output + cacheRead + cacheWrite }
}

enum Period: String, CaseIterable, Identifiable {
    case today = "오늘"
    case week = "7일"
    case month = "30일"

    var id: String { rawValue }

    func start(now: Date = Date(), calendar: Calendar = .current) -> Date {
        let today = calendar.startOfDay(for: now)
        switch self {
        case .today: return today
        case .week: return calendar.date(byAdding: .day, value: -6, to: today)!
        case .month: return calendar.date(byAdding: .day, value: -29, to: today)!
        }
    }

    /// 차트 막대 단위
    var bucket: Calendar.Component { self == .today ? .hour : .day }
}

struct AgentSummary: Identifiable {
    let agent: Agent
    var input = 0, output = 0, cacheRead = 0, cacheWrite = 0, reasoning = 0
    var requests = 0
    var sessions = Set<String>()
    var models: [String: Int] = [:]

    var id: String { agent.id }
    var total: Int { input + output + cacheRead + cacheWrite }
    var topModels: [(String, Int)] {
        models.sorted { $0.value > $1.value }.prefix(3).map { ($0.key, $0.value) }
    }

    mutating func add(_ r: UsageRecord) {
        input += r.input; output += r.output
        cacheRead += r.cacheRead; cacheWrite += r.cacheWrite
        reasoning += r.reasoning
        requests += 1
        sessions.insert(r.session)
        models[r.model, default: 0] += r.total
    }
}

struct ChartPoint: Identifiable {
    let bucket: Date
    let agent: Agent
    let tokens: Int
    var id: String { "\(bucket.timeIntervalSince1970)-\(agent.rawValue)" }
}

enum Fmt {
    static func tokens(_ n: Int) -> String {
        let d = Double(n)
        switch n {
        case 1_000_000_000...: return String(format: "%.2fB", d / 1e9)
        case 1_000_000...: return String(format: "%.1fM", d / 1e6)
        case 1_000...: return String(format: "%.1fK", d / 1e3)
        default: return "\(n)"
        }
    }

    /// 초기화까지 남은 시간 (예: "4시간 18분", "6일 3시간")
    static func until(_ date: Date) -> String {
        if date <= Date() { return "초기화됨" }
        let mins = Int(date.timeIntervalSinceNow / 60)
        if mins <= 0 { return "곧 초기화" }
        let d = mins / 1440, h = (mins % 1440) / 60, m = mins % 60
        if d > 0 { return h > 0 ? "\(d)일 \(h)시간" : "\(d)일" }
        if h > 0 { return "\(h)시간 \(m)분" }
        return "\(m)분"
    }

    static func dateTime(_ date: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "ko_KR")
        f.dateFormat = "M월 d일 (E) HH:mm"
        return f.string(from: date)
    }

    static func shortDateTime(_ date: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "ko_KR")
        f.dateFormat = "M/d HH:mm"
        return f.string(from: date)
    }

    static func time(_ date: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "ko_KR")
        f.dateFormat = "HH:mm:ss"
        return f.string(from: date)
    }
}
