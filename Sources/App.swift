import SwiftUI
import Combine
import Charts
import ServiceManagement

@main
struct AgentUsageApp: App {
    @StateObject private var store = UsageStore()
    @StateObject private var updater = Updater()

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
            let scanner = LogScanner(); _ = scanner.scan(since: Period.month.start())
            let lim: [(Agent, [LimitGroup]?)] = [(.claude, Limits.claude(Limits.claudeLive())),
                       (.codex, Limits.codex(scanner.codexLogs)),
                       (.gemini, Limits.antigravity())]
            print("[남은 한도]")
            for (a, groups) in lim {
                guard let groups else { print("  \(a.rawValue): 정보 없음"); continue }
                for g in groups {
                    if let notice = g.notice { print("  \(a.rawValue)\(g.label.map { " / \($0)" } ?? ""): \(notice)") }
                    for w in g.windows {
                        print("  \(a.rawValue)\(g.label.map { " / \($0)" } ?? "") \(w.name): \(w.percent)% 남음, 초기화 \(w.resetsAt.map(Fmt.until) ?? "-")")
                    }
                }
            }
            exit(0)
        }
    }

    var body: some Scene {
        MenuBarExtra {
            UsagePanel(store: store, updater: updater)
        } label: {
            Text("\(Image(systemName: "sparkles")) \(Fmt.tokens(store.total(for: .today)))")
        }
        .menuBarExtraStyle(.window)
    }
}

final class UsageStore: ObservableObject {
    @Published private(set) var records: [UsageRecord] = []
    @Published private(set) var installed = Set<Agent>()
    @Published private(set) var limits: [Agent: [LimitGroup]] = [:]
    @Published private(set) var lastUpdated: Date?
    @Published private(set) var isLoading = false

    let notifier = ResetNotifier()
    private var notifierLink: AnyCancellable?

    private let scanner = LogScanner()
    private let queue = DispatchQueue(label: "agent-usage.scan", qos: .utility)
    private var timer: Timer?

    /// 마지막으로 조회한 Claude 한도 (메인 스레드에서만 쓴다). 앱을 다시 켠 직후 조회 전이나 조회 실패 때 옛 상태줄 값으로 돌아가지 않게 저장해 둔다
    private var claudeLive = UserDefaults.standard.data(forKey: "claudeLive").flatMap { try? JSONDecoder().decode(Limits.ClaudeLive.self, from: $0) } {
        didSet { UserDefaults.standard.set(try? JSONEncoder().encode(claudeLive), forKey: "claudeLive") }
    }
    private var isReadingClaude = false
    private let claudeQueue = DispatchQueue(label: "agent-usage.claude", qos: .utility)
    private var claudeWatcher: DispatchSourceFileSystemObject?
    private var pendingClaudeReload: DispatchWorkItem?

    init() {
        notifierLink = $limits.dropFirst().sink { [notifier] in notifier.update($0) }
        refresh()
        timer = Timer.scheduledTimer(withTimeInterval: 300, repeats: true) { [weak self] _ in self?.refresh() }
        watchClaudeLimits()
    }

    /// 상태줄이 rate-limits.json 을 갱신하면 Claude 한도만 즉시 다시 읽는다.
    /// (파일은 통째로 교체 저장되므로 파일이 아니라 폴더를 지켜본다)
    private func watchClaudeLimits() {
        let dir = Limits.claudeFile.deletingLastPathComponent()
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let fd = open(dir.path, O_EVTONLY)
        guard fd >= 0 else { return }
        let src = DispatchSource.makeFileSystemObjectSource(fileDescriptor: fd, eventMask: [.write, .rename, .delete], queue: .main)
        src.setEventHandler { [weak self] in
            guard let self else { return }
            // 같은 순간 여러 번 오는 이벤트를 한 번으로 묶는다
            self.pendingClaudeReload?.cancel()
            let work = DispatchWorkItem { [weak self] in if let self { self.limits[.claude] = Limits.claude(self.claudeLive) } }
            self.pendingClaudeReload = work
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.3, execute: work)
        }
        src.setCancelHandler { close(fd) }
        src.resume()
        claudeWatcher = src
    }

    /// 상태줄이 남긴 값을 바로 보여 주고, `/usage` 조회가 끝나면 다시 반영한다. 로그나 다른 한도는 기다리지 않는다
    private func refreshClaude() {
        limits[.claude] = Limits.claude(claudeLive)
        guard !isReadingClaude else { return }
        isReadingClaude = true
        claudeQueue.async { [weak self] in
            let live = Limits.claudeLive()
            DispatchQueue.main.async {
                guard let self else { return }
                self.isReadingClaude = false
                if let live { self.claudeLive = live }   // 실패하면 마지막 조회 결과를 계속 쓴다
                self.limits[.claude] = Limits.claude(self.claudeLive)
            }
        }
    }

    func refresh() {
        guard !isLoading else { return }
        isLoading = true
        refreshClaude()
        let since = Period.month.start()
        queue.async { [weak self] in
            guard let self else { return }
            let recs = self.scanner.scan(since: since)
            let found = self.scanner.foundAgents
            var lim: [Agent: [LimitGroup]] = [:]
            lim[.codex] = Limits.codex(self.scanner.codexLogs)
            // agy 응답은 오래 걸릴 수 있어, 먼저 읽은 한도는 기다리지 않고 반영한다 (초기화 직전이면 알림을 놓치지 않게)
            let codex = lim[.codex]
            DispatchQueue.main.async {
                var early = self.limits
                early[.claude] = Limits.claude(self.claudeLive)
                early[.codex] = codex
                self.limits = early
            }
            lim[.gemini] = Limits.antigravity()
            DispatchQueue.main.async {
                // agy 응답을 기다리는 사이 새 값이 왔을 수 있어 적용하는 순간에 읽는다
                lim[.claude] = Limits.claude(self.claudeLive)
                self.limits = lim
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
        // 막대 쌓는 순서는 데이터 순서를 따르므로 에이전트 순서(Claude Code → Codex → Gemini, 아래부터)로 고정
        let order = Dictionary(uniqueKeysWithValues: Agent.allCases.enumerated().map { ($1, $0) })
        return sums.flatMap { b, m in m.map { ChartPoint(bucket: b, agent: $0.key, tokens: $0.value) } }
            .sorted { ($0.bucket, order[$0.agent]!) < ($1.bucket, order[$1.agent]!) }
    }
}

// MARK: - 화면

private enum PanelTheme {
    static let brandNavy = Color(red: 0.055, green: 0.082, blue: 0.200)
    static let brandPurple = Color(red: 0.239, green: 0.114, blue: 0.420)

    static func cardFill(_ scheme: ColorScheme) -> Color {
        scheme == .dark ? Color.white.opacity(0.065) : Color.white.opacity(0.76)
    }

    static func cardBorder(_ scheme: ColorScheme) -> Color {
        scheme == .dark ? Color.white.opacity(0.10) : Color.black.opacity(0.075)
    }

    static func innerTileFill(_ scheme: ColorScheme) -> Color {
        scheme == .dark ? Color.white.opacity(0.045) : Color.black.opacity(0.032)
    }

    static func trackFill(_ scheme: ColorScheme) -> Color {
        scheme == .dark ? Color.white.opacity(0.11) : Color.black.opacity(0.085)
    }

    static func hairline(_ scheme: ColorScheme) -> Color {
        scheme == .dark ? Color.white.opacity(0.08) : Color.black.opacity(0.065)
    }
}

struct UsagePanel: View {
    /// 비율 막대 조각 폭: 간격을 뺀 전체 폭 안에 들어가게 나누고, 아주 작은 조각도 minWidth는 보이게 한다
    static func shareWidths(_ values: [Int], total width: CGFloat, spacing: CGFloat, minWidth: CGFloat) -> [CGFloat] {
        guard !values.isEmpty else { return [] }
        let avail = max(0, width - spacing * CGFloat(values.count - 1))
        let sum = CGFloat(values.reduce(0, +))
        let raw = values.map { avail * CGFloat($0) / sum }
        let small = raw.filter { $0 < minWidth }.count
        let bigSum = values.enumerated().filter { raw[$0.offset] >= minWidth }.reduce(CGFloat(0)) { $0 + CGFloat($1.element) }
        let rest = max(0, avail - minWidth * CGFloat(small))
        return values.enumerated().map { i, v in
            raw[i] < minWidth ? minWidth : rest * CGFloat(v) / max(bigSum, 1)
        }
    }

    @ObservedObject var store: UsageStore
    @ObservedObject var updater: Updater
    @Environment(\.colorScheme) private var colorScheme
    @State private var period: Period = .today
    /// 패널을 열 때와 30초마다 바뀌어, 저장된 값으로 남은 시간·잔량 표시만 다시 계산하게 한다 (로그는 읽지 않음)
    @State private var now = Date()
    private static let clock = Timer.publish(every: 30, on: .main, in: .common).autoconnect()
    @State private var launchAtLogin = SMAppService.mainApp.status == .enabled

    private var periodTitle: String {
        switch period {
        case .today: return "오늘 사용량"
        case .week: return "최근 7일 사용량"
        case .month: return "최근 30일 사용량"
        }
    }

    var body: some View {
        let summaries = store.summaries(for: period)
        let grandTotal = store.total(for: period)

        VStack(alignment: .leading, spacing: 8.5) {
            // 상단 바: 앱 뱃지 + 제목 + 기간 선택 + 새로고침
            HStack(spacing: 8) {
                HStack(spacing: 7) {
                    ZStack {
                        RoundedRectangle(cornerRadius: 5.5, style: .continuous)
                            .fill(
                                LinearGradient(
                                    colors: [PanelTheme.brandNavy, PanelTheme.brandPurple],
                                    startPoint: .topLeading,
                                    endPoint: .bottomTrailing
                                )
                            )
                        Image(systemName: "sparkles")
                            .font(.system(size: 10, weight: .semibold))
                            .foregroundStyle(.white)
                    }
                    .frame(width: 21, height: 21)
                    .overlay(
                        RoundedRectangle(cornerRadius: 5.5, style: .continuous)
                            .strokeBorder(Color.white.opacity(colorScheme == .dark ? 0.18 : 0.12), lineWidth: 0.5)
                    )

                    Text("AgentUsage")
                        .font(.system(size: 13.5, weight: .semibold))
                }

                Spacer(minLength: 4)

                PeriodPicker(selection: $period)

                Button { store.refresh() } label: {
                    Image(systemName: "arrow.clockwise")
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(.secondary)
                        .rotationEffect(.degrees(store.isLoading ? 360 : 0))
                        .animation(
                            store.isLoading ? .linear(duration: 0.9).repeatForever(autoreverses: false) : .default,
                            value: store.isLoading
                        )
                        .frame(width: 24, height: 24)
                        .background(
                            Circle().fill(PanelTheme.innerTileFill(colorScheme))
                        )
                }
                .buttonStyle(.plain)
                .help("새로고침")
            }

            // 요약 + 차트 통합 히어로 카드
            VStack(alignment: .leading, spacing: 8) {
                HStack(alignment: .bottom, spacing: 8) {
                    VStack(alignment: .leading, spacing: 1) {
                        Text(periodTitle)
                            .font(.system(size: 11, weight: .medium))
                            .foregroundStyle(.secondary)
                        HStack(alignment: .firstTextBaseline, spacing: 4) {
                            Text(Fmt.tokens(grandTotal))
                                .font(.system(size: 26, weight: .bold, design: .rounded))
                                .monospacedDigit()
                            Text("토큰")
                                .font(.system(size: 11, weight: .medium))
                                .foregroundStyle(.secondary)
                        }
                    }

                    Spacer(minLength: 4)

                    // 에이전트별 간단 범례
                    VStack(alignment: .trailing, spacing: 2.5) {
                        ForEach(summaries) { s in
                            HStack(spacing: 5) {
                                Circle()
                                    .fill(s.agent.color)
                                    .frame(width: 6, height: 6)
                                Text(s.agent == .claude ? "Claude" : s.agent.rawValue)
                                    .font(.system(size: 10.5))
                                    .foregroundStyle(.secondary)
                                Text(Fmt.tokens(s.total))
                                    .font(.system(size: 11, weight: .semibold, design: .rounded))
                                    .monospacedDigit()
                                    .frame(minWidth: 38, alignment: .trailing)
                            }
                        }
                    }
                    .padding(.bottom, 2)
                }

                // 에이전트 비중 막대
                if grandTotal > 0 {
                    GeometryReader { geo in
                        let segs = summaries.filter { $0.total > 0 }
                        let widths = Self.shareWidths(segs.map(\.total), total: geo.size.width, spacing: 2, minWidth: 4)
                        HStack(spacing: 2) {
                            ForEach(Array(segs.enumerated()), id: \.element.id) { i, s in
                                Capsule()
                                    .fill(s.agent.color)
                                    .frame(width: widths[i])
                            }
                        }
                    }
                    .frame(height: 3.5)
                }

                UsageChart(points: store.chart(for: period), period: period)
                    // 시간 막대(오늘)와 일 막대(7일·30일)는 막대끼리 이어지지 않으므로
                    // 단위가 바뀔 때는 모양을 변형하지 않고 새 차트로 교차 전환한다.
                    .id(period.bucket == .hour ? "hour" : "day")
                    .transition(.opacity)
                    .frame(height: 78)
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 9.5)
            .background(
                RoundedRectangle(cornerRadius: 11, style: .continuous)
                    .fill(PanelTheme.cardFill(colorScheme))
            )
            .overlay(
                RoundedRectangle(cornerRadius: 11, style: .continuous)
                    .strokeBorder(PanelTheme.cardBorder(colorScheme), lineWidth: 0.75)
            )

            // 에이전트 카드 목록
            VStack(spacing: 7) {
                ForEach(summaries) { s in
                    AgentRow(
                        summary: s,
                        grandTotal: grandTotal,
                        installed: store.installed.contains(s.agent),
                        limits: store.limits[s.agent] ?? []
                    )
                }
            }

            // 하단 제어 영역
            VStack(spacing: 5) {
                Rectangle()
                    .fill(PanelTheme.hairline(colorScheme))
                    .frame(height: 0.75)

                HStack(spacing: 10) {
                    Toggle("로그인 시 실행", isOn: $launchAtLogin)
                        .toggleStyle(.checkbox)
                        .controlSize(.small)
                        .onChange(of: launchAtLogin) { on in
                            do {
                                if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
                            } catch {
                                launchAtLogin = SMAppService.mainApp.status == .enabled
                            }
                        }
                    ResetAlertToggle(notifier: store.notifier)
                    Spacer(minLength: 0)
                    UpdateBanner(updater: updater)
                }
                .font(.system(size: 11))

                ResetAlertNotice(notifier: store.notifier)

                HStack {
                    Text("v\(updater.currentVersion)" + (store.lastUpdated.map { " · 갱신 \(Fmt.time($0))" } ?? ""))
                        .font(.system(size: 10.5))
                        .monospacedDigit()
                        .foregroundStyle(.secondary.opacity(0.75))
                    Spacer()
                    Button { NSApp.terminate(nil) } label: {
                        Text("종료")
                            .font(.system(size: 11, weight: .medium))
                            .foregroundStyle(.secondary)
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(.top, 1)
        }
        .padding(.horizontal, 13)
        .padding(.top, 11)
        .padding(.bottom, 10)
        .frame(width: 356)
        .environment(\.panelNow, now)
        .onAppear { now = Date() }
        .onReceive(Self.clock) { now = $0 }
    }
}

private struct PeriodPicker: View {
    @Binding var selection: Period
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        HStack(spacing: 2) {
            ForEach(Period.allCases) { p in
                let isSelected = selection == p
                Button {
                    withAnimation(.easeInOut(duration: 0.16)) { selection = p }
                } label: {
                    Text(p.rawValue)
                        .font(.system(size: 11, weight: isSelected ? .semibold : .regular))
                        .foregroundStyle(isSelected ? .primary : .secondary)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3.5)
                        .background(
                            Group {
                                if isSelected {
                                    RoundedRectangle(cornerRadius: 6, style: .continuous)
                                        .fill(colorScheme == .dark ? Color.white.opacity(0.16) : Color.white)
                                        .shadow(color: Color.black.opacity(colorScheme == .dark ? 0.25 : 0.10), radius: 1.5, y: 0.5)
                                }
                            }
                        )
                }
                .buttonStyle(.plain)
            }
        }
        .padding(2)
        .background(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .fill(PanelTheme.innerTileFill(colorScheme))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .strokeBorder(PanelTheme.hairline(colorScheme), lineWidth: 0.5)
        )
    }
}

struct UsageChart: View {
    let points: [ChartPoint]
    let period: Period
    @Environment(\.colorScheme) private var colorScheme
    /// 마우스가 올라가 있는 막대의 구간 시작 시각
    @State private var hovered: Date?

    var body: some View {
        if points.isEmpty {
            RoundedRectangle(cornerRadius: 7, style: .continuous)
                .fill(PanelTheme.innerTileFill(colorScheme))
                .overlay(
                    Text("이 기간에 기록이 없습니다")
                        .font(.system(size: 11))
                        .foregroundStyle(.tertiary)
                )
        } else {
            Chart(points) { p in
                BarMark(
                    x: .value("시간", p.bucket, unit: period.bucket),
                    y: .value("토큰", p.tokens)
                )
                .foregroundStyle(by: .value("에이전트", p.agent.rawValue))
                .cornerRadius(2.5)
            }
            .chartForegroundStyleScale(
                domain: Agent.allCases.map(\.rawValue),
                range: Agent.allCases.map(\.color)
            )
            .chartLegend(.hidden)
            .chartXScale(domain: period.start()...xEnd)
            .chartYAxis {
                AxisMarks(position: .leading, values: .automatic(desiredCount: 3)) { v in
                    AxisGridLine(stroke: StrokeStyle(lineWidth: 0.5, dash: [2, 3]))
                        .foregroundStyle(PanelTheme.hairline(colorScheme))
                    AxisValueLabel {
                        if let n = v.as(Int.self) {
                            Text(Fmt.tokens(n))
                                .font(.system(size: 9.5))
                                .monospacedDigit()
                                .foregroundStyle(.secondary.opacity(0.75))
                        }
                    }
                }
            }
            .chartXAxis {
                AxisMarks(values: .stride(by: period.bucket, count: period == .today ? 6 : (period == .week ? 1 : 7))) { v in
                    AxisValueLabel {
                        if let d = v.as(Date.self) {
                            Text(xAxisLabel(d))
                                .font(.system(size: 9.5))
                                .foregroundStyle(.secondary.opacity(0.75))
                        }
                    }
                }
            }
            .chartOverlay { proxy in
                GeometryReader { geo in
                    let plot = geo[proxy.plotAreaFrame]
                    Rectangle().fill(.clear).contentShape(Rectangle())
                        .onContinuousHover { phase in
                            switch phase {
                            case .active(let loc):
                                guard plot.contains(loc), let d: Date = proxy.value(atX: loc.x - plot.minX) else {
                                    hovered = nil; return
                                }
                                let b = Calendar.current.dateInterval(of: period.bucket, for: d)?.start
                                hovered = points.contains { $0.bucket == b } ? b : nil
                            case .ended:
                                hovered = nil
                            }
                        }
                    if let h = hovered, let x = proxy.position(forX: bucketMid(h)) {
                        tooltip(for: h)
                            .fixedSize()
                            .background(GeometryReader { t in
                                Color.clear.preference(key: TipWidth.self, value: t.size.width)
                            })
                            .position(x: clampX(plot.minX + x, in: geo.size.width), y: plot.minY + 22)
                            .allowsHitTesting(false)
                    }
                }
                .onPreferenceChange(TipWidth.self) { tipWidth = $0 }
            }
        }
    }

    @State private var tipWidth: CGFloat = 120

    private func clampX(_ x: CGFloat, in width: CGFloat) -> CGFloat {
        let half = tipWidth / 2 + 2
        return min(max(x, half), width - half)
    }

    private func bucketMid(_ start: Date) -> Date {
        start.addingTimeInterval(period.bucket == .hour ? 1800 : 43200)
    }

    private func tooltip(for bucket: Date) -> some View {
        let rows = Agent.allCases.compactMap { a -> (Agent, Int)? in
            let n = points.filter { $0.bucket == bucket && $0.agent == a }.reduce(0) { $0 + $1.tokens }
            return n > 0 ? (a, n) : nil
        }
        let f = DateFormatter()
        f.locale = Locale(identifier: "ko_KR")
        f.dateFormat = period.bucket == .hour ? "H시" : "M월 d일 (E)"
        return VStack(alignment: .leading, spacing: 3) {
            HStack {
                Text(f.string(from: bucket)).font(.system(size: 10, weight: .semibold))
                Spacer(minLength: 8)
                Text(Fmt.tokens(rows.reduce(0) { $0 + $1.1 }))
                    .font(.system(size: 10, weight: .semibold, design: .rounded))
                    .monospacedDigit()
            }
            ForEach(rows, id: \.0) { a, n in
                HStack(spacing: 5) {
                    Circle().fill(a.color).frame(width: 6, height: 6)
                    Text(a.rawValue).font(.system(size: 10))
                    Spacer(minLength: 8)
                    Text(Fmt.tokens(n)).font(.system(size: 10)).monospacedDigit()
                }
            }
        }
        .padding(.horizontal, 8).padding(.vertical, 6)
        .background(
            RoundedRectangle(cornerRadius: 7, style: .continuous)
                .fill(colorScheme == .dark ? Color(red: 0.19, green: 0.20, blue: 0.23) : Color.white)
        )
        .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PanelTheme.cardBorder(colorScheme)))
        .shadow(color: Color.black.opacity(0.14), radius: 4, y: 2)
    }

    private func xAxisLabel(_ date: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "ko_KR")
        f.dateFormat = period == .today ? "H시" : "M/d"
        return f.string(from: date)
    }

    private var xEnd: Date {
        let cal = Calendar.current
        return period == .today
            ? cal.date(byAdding: .day, value: 1, to: period.start())!
            : cal.date(byAdding: .day, value: 1, to: cal.startOfDay(for: Date()))!
    }
}

struct UpdateBanner: View {
    @ObservedObject var updater: Updater

    var body: some View {
        HStack(spacing: 5) {
            switch updater.state {
            case .idle:
                actionButton("업데이트 확인") { updater.check() }
            case .checking:
                ProgressView().controlSize(.mini)
                Text("확인 중…").foregroundStyle(.secondary)
            case .upToDate:
                Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
                Text("최신 버전").foregroundStyle(.secondary)
                actionButton("다시 확인") { updater.check() }
            case .available(let v):
                Image(systemName: "arrow.down.circle.fill").foregroundStyle(.blue)
                Text("v\(v) 출시")
                actionButton("업데이트") { updater.install() }
            case .installing:
                ProgressView().controlSize(.mini)
                Text("설치 중…").foregroundStyle(.secondary)
            case .failed(let msg):
                Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange)
                Text(msg).lineLimit(1).foregroundStyle(.secondary)
                actionButton("재시도") { updater.check() }
            }
        }
        .font(.system(size: 11))
    }

    private func actionButton(_ title: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title)
                .font(.system(size: 11, weight: .medium))
                .foregroundStyle(Color.accentColor)
        }
        .buttonStyle(.plain)
    }
}

private struct PanelNowKey: EnvironmentKey { static let defaultValue = Date() }
extension EnvironmentValues {
    var panelNow: Date {
        get { self[PanelNowKey.self] }
        set { self[PanelNowKey.self] = newValue }
    }
}

/// 한도에 걸려 지금 쓸 수 없을 때만 보이는 안내
struct LimitNotice: View {
    let group: LimitGroup
    @Environment(\.panelNow) private var now   // 바뀌면 다시 그린다

    var body: some View {
        let _ = now
        if let notice = group.notice {
            HStack(spacing: 4) {
                Image(systemName: "exclamationmark.octagon.fill").font(.system(size: 9.5))
                Text(notice).font(.system(size: 11, weight: .semibold)).lineLimit(1).minimumScaleFactor(0.85)
            }
            .foregroundStyle(.red)
            .help(notice)
        }
    }
}

struct LimitBar: View {
    let window: LimitWindow
    let color: Color
    @Environment(\.panelNow) private var now   // 바뀌면 다시 그린다
    @Environment(\.colorScheme) private var colorScheme

    private var resetLabel: String {
        window.resetsAt.map(Fmt.until) ?? (window.remaining >= 1 ? "사용 안 함" : "")
    }

    var body: some View {
        let _ = now
        VStack(alignment: .leading, spacing: 4) {
            HStack(alignment: .firstTextBaseline, spacing: 4) {
                Text(window.name)
                    .font(.system(size: 10.5, weight: .medium))
                    .foregroundStyle(.secondary)
                if !resetLabel.isEmpty {
                    Text(resetLabel)
                        .font(.system(size: 9.5))
                        .foregroundStyle(.tertiary)
                        .lineLimit(1)
                }
                Spacer(minLength: 2)
                Text("\(window.percent)%")
                    .font(.system(size: 11, weight: .semibold, design: .rounded))
                    .monospacedDigit()
                    .foregroundStyle(pctColor)
            }

            GeometryReader { geo in
                ZStack(alignment: .leading) {
                    Capsule().fill(PanelTheme.trackFill(colorScheme))
                    Capsule()
                        .fill(barColor)
                        .frame(width: max(window.remaining > 0 ? 4 : 0, geo.size.width * min(max(window.remaining, 0), 1)))
                }
            }
            .frame(height: 5)
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 5)
        .background(
            RoundedRectangle(cornerRadius: 7, style: .continuous)
                .fill(PanelTheme.innerTileFill(colorScheme))
        )
        .help(window.resetsAt.map { "초기화: \(Fmt.dateTime($0))" } ?? "")
    }

    private var barColor: Color {
        window.remaining < 0.1 ? .red : (window.remaining < 0.3 ? .orange : color)
    }

    private var pctColor: Color {
        window.remaining < 0.1 ? .red : (window.remaining < 0.3 ? .orange : .primary)
    }
}

private struct TipWidth: PreferenceKey {
    static var defaultValue: CGFloat = 120
    static func reduce(value: inout CGFloat, nextValue: () -> CGFloat) { value = nextValue() }
}

struct AgentRow: View {
    let summary: AgentSummary
    let grandTotal: Int
    let installed: Bool
    let limits: [LimitGroup]
    @Environment(\.colorScheme) private var colorScheme

    private var sharePercent: Int? {
        guard grandTotal > 0, summary.total > 0 else { return nil }
        return Int((Double(summary.total) / Double(grandTotal) * 100).rounded())
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 6.5) {
            // 1차 정보: 에이전트명 + 총 토큰 (가장 눈에 띄게)
            HStack(spacing: 7) {
                RoundedRectangle(cornerRadius: 2, style: .continuous)
                    .fill(summary.agent.color)
                    .frame(width: 3.5, height: 15)

                Text(summary.agent.rawValue)
                    .font(.system(size: 13, weight: .semibold))

                if let share = sharePercent {
                    Text("\(share)%")
                        .font(.system(size: 10, weight: .medium, design: .rounded))
                        .monospacedDigit()
                        .foregroundStyle(.secondary)
                        .padding(.horizontal, 5)
                        .padding(.vertical, 1.5)
                        .background(Capsule().fill(PanelTheme.innerTileFill(colorScheme)))
                }

                Spacer()

                if installed {
                    Text(Fmt.tokens(summary.total))
                        .font(.system(size: 15, weight: .bold, design: .rounded))
                        .monospacedDigit()
                } else {
                    Text("로그 없음")
                        .font(.system(size: 11))
                        .foregroundStyle(.tertiary)
                }
            }

            // 1차 정보: 남은 한도 (2열 컴팩트 타일로 높이 절약)
            if !limits.isEmpty {
                VStack(alignment: .leading, spacing: 5) {
                    ForEach(limits) { g in
                        VStack(alignment: .leading, spacing: 3.5) {
                            if let label = g.label {
                                Text(label)
                                    .font(.system(size: 10, weight: .medium))
                                    .foregroundStyle(.secondary)
                            }
                            LimitNotice(group: g)
                            if !g.windows.isEmpty {
                                let columns = g.windows.count == 1
                                    ? [GridItem(.flexible())]
                                    : [GridItem(.flexible(), spacing: 6), GridItem(.flexible(), spacing: 6)]
                                LazyVGrid(columns: columns, spacing: 6) {
                                    ForEach(g.windows) { w in
                                        LimitBar(window: w, color: summary.agent.color)
                                    }
                                }
                            }
                        }
                    }
                }
            } else if summary.agent == .claude && installed {
                HStack(spacing: 5) {
                    Image(systemName: "info.circle")
                        .font(.system(size: 10))
                    Text("남은 한도 정보 없음")
                        .font(.system(size: 10.5))
                }
                .foregroundStyle(.tertiary)
                .help("Claude Code에 로그인되어 있는지 확인하세요. 한도가 없는 계정이면 표시되지 않습니다")
            }

            // 2차 정보: 세부 토큰·세션·모델 수치 (시각적으로 한 단계 낮춤)
            if summary.total > 0 {
                VStack(alignment: .leading, spacing: 2) {
                    Rectangle()
                        .fill(PanelTheme.hairline(colorScheme))
                        .frame(height: 0.5)
                        .padding(.bottom, 1.5)

                    Text(
                        "입력 \(Fmt.tokens(summary.input)) · 출력 \(Fmt.tokens(summary.output)) · 캐시읽기 \(Fmt.tokens(summary.cacheRead))"
                        + (summary.cacheWrite > 0 ? " · 쓰기 \(Fmt.tokens(summary.cacheWrite))" : "")
                    )
                    .font(.system(size: 9.8))
                    .monospacedDigit()
                    .foregroundStyle(.secondary.opacity(0.75))
                    .lineLimit(1)
                    .truncationMode(.tail)

                    Text(
                        "세션 \(summary.sessions.count) · 호출 \(summary.requests)"
                        + (summary.topModels.isEmpty ? "" : " · " + summary.topModels.map { "\($0.0) \(Fmt.tokens($0.1))" }.joined(separator: ", "))
                    )
                    .font(.system(size: 9.8))
                    .monospacedDigit()
                    .foregroundStyle(.tertiary)
                    .lineLimit(1)
                    .truncationMode(.tail)
                }
            } else if !installed {
                Text(summary.agent.logHint)
                    .font(.system(size: 10))
                    .foregroundStyle(.tertiary)
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8.5)
        .background(
            RoundedRectangle(cornerRadius: 11, style: .continuous)
                .fill(PanelTheme.cardFill(colorScheme))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 11, style: .continuous)
                .strokeBorder(PanelTheme.cardBorder(colorScheme), lineWidth: 0.75)
        )
        .opacity(installed ? 1 : 0.65)
    }
}
