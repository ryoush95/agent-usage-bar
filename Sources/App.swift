import SwiftUI
import Charts
import ServiceManagement

@main
struct AgentUsageApp: App {
    @StateObject private var store = UsageStore()

    init() {
        // 터미널 확인용: AgentUsage --dump  → 기간별 집계를 출력하고 종료
        if CommandLine.arguments.contains("--dump") {
            let recs = LogScanner().scan(since: Period.month.start())
            for p in Period.allCases {
                let start = p.start()
                print("[\(p.rawValue)]")
                for a in Agent.allCases {
                    var s = AgentSummary(agent: a)
                    recs.filter { $0.agent == a && $0.date >= start }.forEach { s.add($0) }
                    print("  \(a.rawValue): total=\(s.total) in=\(s.input) out=\(s.output) cr=\(s.cacheRead) cw=\(s.cacheWrite) req=\(s.requests) sessions=\(s.sessions.count)")
                }
            }
            exit(0)
        }
    }

    var body: some Scene {
        MenuBarExtra {
            UsagePanel(store: store)
        } label: {
            Text("\(Image(systemName: "sparkles")) \(Fmt.tokens(store.total(for: .today)))")
        }
        .menuBarExtraStyle(.window)
    }
}

final class UsageStore: ObservableObject {
    @Published private(set) var records: [UsageRecord] = []
    @Published private(set) var installed = Set<Agent>()
    @Published private(set) var lastUpdated: Date?
    @Published private(set) var isLoading = false

    private let scanner = LogScanner()
    private let queue = DispatchQueue(label: "agent-usage.scan", qos: .utility)
    private var timer: Timer?

    init() {
        refresh()
        timer = Timer.scheduledTimer(withTimeInterval: 300, repeats: true) { [weak self] _ in self?.refresh() }
    }

    func refresh() {
        guard !isLoading else { return }
        isLoading = true
        let since = Period.month.start()
        queue.async { [weak self] in
            guard let self else { return }
            let recs = self.scanner.scan(since: since)
            let found = self.scanner.foundAgents
            DispatchQueue.main.async {
                self.records = recs
                self.installed = found
                self.lastUpdated = Date()
                self.isLoading = false
            }
        }
    }

    private func inPeriod(_ p: Period) -> [UsageRecord] {
        let start = p.start()
        return records.filter { $0.date >= start }
    }

    func total(for p: Period) -> Int { inPeriod(p).reduce(0) { $0 + $1.total } }

    func summaries(for p: Period) -> [AgentSummary] {
        var map = Dictionary(uniqueKeysWithValues: Agent.allCases.map { ($0, AgentSummary(agent: $0)) })
        for r in inPeriod(p) { map[r.agent]!.add(r) }
        return Agent.allCases.map { map[$0]! }
    }

    func chart(for p: Period) -> [ChartPoint] {
        let cal = Calendar.current
        var sums: [Date: [Agent: Int]] = [:]
        for r in inPeriod(p) {
            let b = cal.dateInterval(of: p.bucket, for: r.date)!.start
            sums[b, default: [:]][r.agent, default: 0] += r.total
        }
        return sums.flatMap { b, m in m.map { ChartPoint(bucket: b, agent: $0.key, tokens: $0.value) } }
    }
}

// MARK: - 화면

struct UsagePanel: View {
    @ObservedObject var store: UsageStore
    @State private var period: Period = .today
    @State private var launchAtLogin = SMAppService.mainApp.status == .enabled

    var body: some View {
        let summaries = store.summaries(for: period)
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("AI 에이전트 사용량").font(.headline)
                Spacer()
                Button { store.refresh() } label: {
                    Image(systemName: "arrow.clockwise")
                        .rotationEffect(.degrees(store.isLoading ? 360 : 0))
                }
                .buttonStyle(.borderless)
                .help("새로고침")
            }

            Picker("", selection: $period) {
                ForEach(Period.allCases) { Text($0.rawValue).tag($0) }
            }
            .pickerStyle(.segmented)
            .labelsHidden()

            VStack(alignment: .leading, spacing: 2) {
                Text("전체 토큰").font(.caption).foregroundStyle(.secondary)
                Text(Fmt.tokens(store.total(for: period)))
                    .font(.system(size: 28, weight: .semibold, design: .rounded))
                    .monospacedDigit()
            }

            UsageChart(points: store.chart(for: period), period: period)
                .frame(height: 110)

            VStack(spacing: 8) {
                ForEach(summaries) { s in
                    AgentRow(summary: s, installed: store.installed.contains(s.agent))
                }
            }

            Divider()

            HStack {
                Toggle("로그인 시 실행", isOn: $launchAtLogin)
                    .toggleStyle(.checkbox)
                    .font(.caption)
                    .onChange(of: launchAtLogin) { on in
                        do {
                            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
                        } catch {
                            launchAtLogin = SMAppService.mainApp.status == .enabled
                        }
                    }
                Spacer()
                if let t = store.lastUpdated {
                    Text("갱신 \(Fmt.time(t))").font(.caption2).foregroundStyle(.secondary)
                }
                Button("종료") { NSApp.terminate(nil) }
                    .buttonStyle(.borderless)
                    .font(.caption)
            }
        }
        .padding(14)
        .frame(width: 340)
    }
}

struct UsageChart: View {
    let points: [ChartPoint]
    let period: Period

    var body: some View {
        if points.isEmpty {
            RoundedRectangle(cornerRadius: 6)
                .fill(.quaternary.opacity(0.5))
                .overlay(Text("이 기간에 기록이 없습니다").font(.caption).foregroundStyle(.secondary))
        } else {
            Chart(points) { p in
                BarMark(
                    x: .value("시간", p.bucket, unit: period.bucket),
                    y: .value("토큰", p.tokens)
                )
                .foregroundStyle(by: .value("에이전트", p.agent.rawValue))
            }
            .chartForegroundStyleScale(
                domain: Agent.allCases.map(\.rawValue),
                range: Agent.allCases.map(\.color)
            )
            .chartLegend(.hidden)
            .chartXScale(domain: period.start()...xEnd)
            .chartYAxis {
                AxisMarks(position: .leading) { v in
                    AxisGridLine()
                    AxisValueLabel { if let n = v.as(Int.self) { Text(Fmt.tokens(n)).font(.caption2) } }
                }
            }
            .chartXAxis {
                AxisMarks(values: .stride(by: period.bucket, count: period == .today ? 6 : (period == .week ? 1 : 7))) { _ in
                    AxisValueLabel(format: period == .today ? .dateTime.hour() : .dateTime.month(.defaultDigits).day(),
                                   centered: false)
                        .font(.caption2)
                }
            }
        }
    }

    private var xEnd: Date {
        let cal = Calendar.current
        return period == .today
            ? cal.date(byAdding: .day, value: 1, to: period.start())!
            : cal.date(byAdding: .day, value: 1, to: cal.startOfDay(for: Date()))!
    }
}

struct AgentRow: View {
    let summary: AgentSummary
    let installed: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Circle().fill(summary.agent.color).frame(width: 8, height: 8)
                Text(summary.agent.rawValue).font(.subheadline.weight(.medium))
                Spacer()
                if installed {
                    Text(Fmt.tokens(summary.total)).font(.subheadline.monospacedDigit())
                } else {
                    Text("로그 없음").font(.caption).foregroundStyle(.tertiary)
                }
            }
            if summary.total > 0 {
                Text("입력 \(Fmt.tokens(summary.input)) · 출력 \(Fmt.tokens(summary.output)) · 캐시읽기 \(Fmt.tokens(summary.cacheRead))"
                     + (summary.cacheWrite > 0 ? " · 캐시쓰기 \(Fmt.tokens(summary.cacheWrite))" : ""))
                    .font(.caption2).foregroundStyle(.secondary)
                Text("세션 \(summary.sessions.count) · 호출 \(summary.requests) · "
                     + summary.topModels.map { "\($0.0) \(Fmt.tokens($0.1))" }.joined(separator: ", "))
                    .font(.caption2).foregroundStyle(.secondary)
                    .lineLimit(1).truncationMode(.tail)
            } else if !installed {
                Text(summary.agent.logHint).font(.caption2).foregroundStyle(.tertiary)
            }
        }
        .padding(8)
        .background(RoundedRectangle(cornerRadius: 8).fill(.quaternary.opacity(0.4)))
        .opacity(installed ? 1 : 0.6)
    }
}
