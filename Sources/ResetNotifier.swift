import Foundation
import AppKit
import SwiftUI
import UserNotifications

/// 초기화를 기다리는 한도 하나 (적게 남아서 알림 대상이 된 것만)
struct ResetMark: Codable, Equatable {
    let name: String
    /// 초기화 시각 (Unix 초, 올림)
    let at: Int
    /// 알림이 뜨는 시각. 함께 묶인 한도 중 가장 늦은 초기화 시각
    var fireAt: Int
}

struct ResetAlert: Equatable {
    let at: Int
    let title: String
    let body: String
}

/// 어떤 한도를 언제 알릴지 정한다 (알림 센터와 무관한 계산만)
enum ResetPlan {
    /// 이 값(%)보다 적게 남았던 한도만 초기화를 알린다
    static let threshold = 20

    /// 새로 읽은 한도를 반영한다. 이번에 읽지 못한 에이전트의 한도는 전에 정한 대로 둔다.
    static func update(_ marks: [String: ResetMark], with limits: [Agent: [LimitGroup]], now: Date = Date()) -> [String: ResetMark] {
        let t = now.timeIntervalSince1970
        var out = marks.filter { Double($0.value.fireAt) > t }   // 이미 뜬 알림은 뺀다
        for (agent, groups) in limits {
            for g in groups {
                for w in g.windows {
                    let key = [agent.id, g.id, w.id].joined(separator: "|")
                    if let reset = w.resetsAt, reset > now, w.percent < threshold {
                        let at = Int(reset.timeIntervalSince1970.rounded(.up))
                        let old = out[key]
                        out[key] = ResetMark(name: name(agent, g, w), at: at, fireAt: old?.at == at ? old!.fireAt : at)
                    } else if w.percent >= threshold, let m = out[key], Double(m.at) > t + 60 {
                        // 예정보다 일찍 한도가 찼다. (1분 안쪽이면 서버와 시계가 조금 다른 것이므로 그대로 알린다)
                        out[key] = nil
                    }
                }
            }
        }
        // 1분 안에 함께 초기화되는 한도는 알림 하나로 묶는다.
        // 몇 초 안에 뜰 알림은 예약을 바꾸는 사이 먼저 뜰 수 있으므로 그대로 둔다 (같은 한도를 두 번 알리지 않게)
        var groups: [[String]] = []
        for (key, m) in out.filter({ Double($0.value.fireAt) > t + 5 }).sorted(by: { ($0.value.at, $0.key) < ($1.value.at, $1.key) }) {
            if let first = groups.last?.first, m.at - out[first]!.at <= 60 { groups[groups.count - 1].append(key) } else { groups.append([key]) }
        }
        for g in groups {
            let fireAt = out[g.last!]!.at
            // 초기화는 됐지만 묶인 한도를 기다리느라 아직 안 뜬 알림은, 묶음이 풀려도 정해 둔 시각에 띄운다
            if Double(fireAt) > t { for key in g { out[key]!.fireAt = fireAt } }
        }
        return out
    }

    static func alerts(_ marks: [String: ResetMark], now: Date = Date()) -> [ResetAlert] {
        Dictionary(grouping: marks.values, by: \.fireAt).filter { Double($0.key) > now.timeIntervalSince1970 }.sorted { $0.key < $1.key }.map { at, g in
            let names = g.sorted { ($0.at, $0.name) < ($1.at, $1.name) }.map(\.name)
            return names.count == 1
                ? ResetAlert(at: at, title: "\(names[0]) 한도가 초기화됐습니다", body: "")
                : ResetAlert(at: at, title: "한도 \(names.count)개가 초기화됐습니다", body: names.joined(separator: " · "))
        }
    }

    private static func name(_ agent: Agent, _ group: LimitGroup, _ window: LimitWindow) -> String {
        let who: String
        switch agent {
        case .claude: who = "Claude"
        case .codex: who = group.label.map { "Codex \($0)" } ?? "Codex"
        case .gemini: who = (group.label ?? "Gemini").replacingOccurrences(of: " 모델", with: "")
        }
        return "\(who) \(window.name)"
    }
}

/// 적게 남았던 한도가 초기화되는 시각에 맞춰 macOS 알림을 예약한다.
/// 예약은 시스템이 보관하므로 갱신 주기와 상관없이 제때 뜨고, 그사이 앱을 종료해도 뜬다.
final class ResetNotifier: NSObject, ObservableObject, UNUserNotificationCenterDelegate {
    @Published private(set) var isOn = UserDefaults.standard.bool(forKey: "resetAlert")
    /// 켜 두었지만 macOS 설정에서 알림이 막혀 있음
    @Published private(set) var isBlocked = false

    private let center = UNUserNotificationCenter.current()
    private static let idPrefix = "reset-"
    private var limits: [Agent: [LimitGroup]] = [:]
    private var marks: [String: ResetMark] = [:]
    private var isScheduling = false, needsReschedule = false

    override init() {
        super.init()
        center.delegate = self
        // 앱을 다시 켠 직후 한도를 못 읽어도 이미 예약한 알림을 지우지 않도록 저장해 둔 값에서 시작한다
        if isOn, let data = UserDefaults.standard.data(forKey: "resetMarks") {
            marks = (try? JSONDecoder().decode([String: ResetMark].self, from: data)) ?? [:]
        }
        if !isOn { center.removeAllPendingNotificationRequests() }
        checkPermission()
    }

    func setOn(_ on: Bool) {
        isOn = on
        UserDefaults.standard.set(on, forKey: "resetAlert")
        if on {
            requestPermission()
            update(limits)
        } else {
            isBlocked = false
            marks = [:]
            save()
            center.removeAllPendingNotificationRequests()   // 바로 종료해도 남지 않게 조회 없이 지운다
        }
    }

    /// 한도를 새로 읽을 때마다 부른다
    func update(_ limits: [Agent: [LimitGroup]]) {
        self.limits = limits
        guard isOn else { return }
        marks = ResetPlan.update(marks, with: limits)
        save()
        schedule()
        if isBlocked { checkPermission() }
    }

    /// 시스템 설정에서 바뀌었을 수 있어 앱을 켤 때와 패널을 열 때 확인한다
    func checkPermission() {
        guard isOn else { return }
        center.getNotificationSettings { s in
            DispatchQueue.main.async {
                guard self.isOn else { return }
                if s.authorizationStatus == .notDetermined { self.requestPermission(); return }
                self.isBlocked = s.authorizationStatus == .denied
                if !self.isBlocked { self.schedule() }   // 막혀 있는 동안에는 예약이 되지 않으므로 다시 맞춘다
            }
        }
    }

    private func requestPermission() {
        center.requestAuthorization(options: [.alert, .sound]) { granted, _ in
            DispatchQueue.main.async {
                guard self.isOn else { return }
                self.isBlocked = !granted
                if granted { self.schedule() }
            }
        }
    }

    static func openSettings() {
        let id = Bundle.main.bundleIdentifier ?? ""
        if let url = URL(string: "x-apple.systempreferences:com.apple.Notifications-Settings.extension?id=\(id)") { NSWorkspace.shared.open(url) }
    }

    private func save() {
        UserDefaults.standard.set(try? JSONEncoder().encode(marks), forKey: "resetMarks")
    }

    /// 예약된 알림을 지금 계획에 맞춘다. 새 예약이 모두 등록된 뒤에만 필요 없어진 예약을 지운다.
    /// 앞선 작업이 끝나기 전에 또 부르면 겹치지 않게 끝난 뒤 한 번 더 한다.
    private func schedule() {
        if isScheduling { needsReschedule = true; return }
        isScheduling = true
        center.getPendingNotificationRequests { pending in
            DispatchQueue.main.async {
                let group = DispatchGroup()
                var failed = false
                let alerts = self.isOn ? ResetPlan.alerts(self.marks) : []
                for a in alerts {
                    let id = Self.id(a)
                    if pending.contains(where: { $0.identifier == id && $0.content.title == a.title && $0.content.body == a.body }) { continue }
                    let content = UNMutableNotificationContent()
                    content.title = a.title
                    content.body = a.body
                    content.sound = .default
                    // 잠자기 중에도 어긋나지 않게 남은 시간이 아니라 시각으로 예약한다
                    let at = Calendar.current.dateComponents([.year, .month, .day, .hour, .minute, .second, .timeZone],
                                                             from: Date(timeIntervalSince1970: TimeInterval(a.at)))
                    group.enter()
                    self.center.add(UNNotificationRequest(identifier: id, content: content,
                                                          trigger: UNCalendarNotificationTrigger(dateMatching: at, repeats: false))) { error in
                        DispatchQueue.main.async {
                            if error != nil { failed = true }
                            group.leave()
                        }
                    }
                }
                group.notify(queue: .main) {
                    if !self.isOn {
                        // 등록하는 사이 알림을 껐다면 방금 등록한 것까지 지운다
                        self.center.removeAllPendingNotificationRequests()
                    } else if !failed {
                        let wanted = Set(alerts.map(Self.id)), now = Date().timeIntervalSince1970
                        // 지금 막 뜨려는 알림은 건드리지 않는다
                        let stale = pending.map(\.identifier).filter {
                            !wanted.contains($0) && (Double($0.dropFirst(Self.idPrefix.count)) ?? .infinity) > now
                        }
                        if !stale.isEmpty { self.center.removePendingNotificationRequests(withIdentifiers: stale) }
                    }
                    self.isScheduling = false
                    if self.needsReschedule { self.needsReschedule = false; self.schedule() }
                }
            }
        }
    }

    private static func id(_ a: ResetAlert) -> String { idPrefix + String(a.at) }

    /// 패널이 열려 있을 때도 배너를 띄운다
    func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification,
                                withCompletionHandler done: @escaping (UNNotificationPresentationOptions) -> Void) {
        done([.banner, .list, .sound])
    }
}

struct ResetAlertToggle: View {
    @ObservedObject var notifier: ResetNotifier

    var body: some View {
        Toggle("초기화 알림", isOn: Binding(get: { notifier.isOn }, set: { notifier.setOn($0) }))
            .toggleStyle(.checkbox)
            .controlSize(.small)
            .help("\(ResetPlan.threshold)%보다 적게 남았던 한도가 초기화되면 알립니다")
            .onAppear { notifier.checkPermission() }
    }
}

/// 켜 두었는데 macOS가 알림을 막고 있을 때만 보이는 안내
struct ResetAlertNotice: View {
    @ObservedObject var notifier: ResetNotifier

    var body: some View {
        if notifier.isOn && notifier.isBlocked {
            HStack(spacing: 5) {
                Image(systemName: "bell.slash.fill").foregroundStyle(.orange)
                Text("macOS 설정에서 알림이 꺼져 있습니다").foregroundStyle(.secondary)
                Spacer(minLength: 4)
                Button { ResetNotifier.openSettings() } label: {
                    Text("설정 열기").font(.system(size: 11, weight: .medium)).foregroundStyle(Color.accentColor)
                }
                .buttonStyle(.plain)
            }
            .font(.system(size: 11))
        }
    }
}
