import Foundation
import AppKit

/// 사용자가 "업데이트 확인"을 누르면 GitHub 최신 릴리스를 확인하고,
/// 새 버전이 있으면 버튼으로 DMG를 받아 앱을 교체하고 다시 실행한다. (자동 확인·설치는 하지 않음)
final class Updater: ObservableObject {
    enum State: Equatable {
        case idle
        case checking
        case upToDate
        case available(version: String)
        case installing
        case failed(String)
    }

    static let repo = "ryoush95/agent-usage-bar"
    static let assetName = "AgentUsage.dmg"

    @Published private(set) var state: State = .idle

    let currentVersion = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "0"
    private var downloadURL: URL?

    /// 테스트용: AGENTUSAGE_UPDATE_URL 로 릴리스 JSON 주소를 바꿀 수 있다
    private var releaseURL: URL {
        if let s = ProcessInfo.processInfo.environment["AGENTUSAGE_UPDATE_URL"], let u = URL(string: s) { return u }
        return URL(string: "https://api.github.com/repos/\(Self.repo)/releases/latest")!
    }

    func check() {
        if state == .checking || state == .installing { return }
        state = .checking
        var req = URLRequest(url: releaseURL)
        req.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        req.timeoutInterval = 20
        URLSession.shared.dataTask(with: req) { [weak self] data, _, _ in
            guard let self else { return }
            guard let data,
                  let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
                  let tag = json["tag_name"] as? String,
                  let assets = json["assets"] as? [[String: Any]],
                  let urlString = assets.first(where: { ($0["name"] as? String) == Self.assetName })?["browser_download_url"] as? String,
                  let url = URL(string: urlString) else {
                DispatchQueue.main.async { self.state = .failed("업데이트 확인 실패") }
                return
            }
            let latest = tag.hasPrefix("v") ? String(tag.dropFirst()) : tag
            let newer = latest.compare(self.currentVersion, options: .numeric) == .orderedDescending
            DispatchQueue.main.async {
                self.downloadURL = newer ? url : nil
                self.state = newer ? .available(version: latest) : .upToDate
            }
        }.resume()
    }

    func install() {
        guard let url = downloadURL else { return }
        state = .installing
        URLSession.shared.downloadTask(with: url) { [weak self] tmp, _, error in
            guard let self else { return }
            do {
                guard let tmp else { throw error ?? URLError(.badServerResponse) }
                let staged = try Self.stage(dmg: tmp)
                DispatchQueue.main.async { Self.replaceAndRelaunch(with: staged) }
            } catch {
                DispatchQueue.main.async { self.state = .failed("업데이트 실패: \(error.localizedDescription)") }
            }
        }.resume()
    }

    /// DMG를 마운트해 새 앱을 임시 폴더로 복사해 둔다
    private static func stage(dmg: URL) throws -> URL {
        let fm = FileManager.default
        let work = fm.temporaryDirectory.appendingPathComponent("AgentUsage-update-\(UUID().uuidString)")
        let mount = work.appendingPathComponent("mnt")
        try fm.createDirectory(at: mount, withIntermediateDirectories: true)
        let dmgCopy = work.appendingPathComponent(assetName)
        try fm.moveItem(at: dmg, to: dmgCopy)

        try run("/usr/bin/hdiutil", ["attach", "-nobrowse", "-readonly", "-noverify", "-mountpoint", mount.path, dmgCopy.path])
        defer { _ = try? run("/usr/bin/hdiutil", ["detach", mount.path, "-force"]) }

        let source = mount.appendingPathComponent("AgentUsage.app")
        guard fm.fileExists(atPath: source.path) else { throw CocoaError(.fileNoSuchFile) }
        let staged = work.appendingPathComponent("AgentUsage.app")
        try run("/usr/bin/ditto", [source.path, staged.path])
        return staged
    }

    /// 앱이 종료되길 기다렸다가 교체하고 다시 여는 셸을 띄운 뒤 종료한다
    private static func replaceAndRelaunch(with staged: URL) {
        let target = Bundle.main.bundleURL.path
        let pid = ProcessInfo.processInfo.processIdentifier
        let script = """
        while kill -0 \(pid) 2>/dev/null; do sleep 0.2; done
        rm -rf "\(target)" && ditto "\(staged.path)" "\(target)"
        xattr -dr com.apple.quarantine "\(target)" 2>/dev/null
        rm -rf "\(staged.deletingLastPathComponent().path)"
        open "\(target)"
        """
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/bin/sh")
        p.arguments = ["-c", "nohup /bin/sh -c '\(script.replacingOccurrences(of: "'", with: "'\\''"))' >/dev/null 2>&1 &"]
        try? p.run()
        p.waitUntilExit()
        NSApp.terminate(nil)
    }

    @discardableResult
    private static func run(_ tool: String, _ args: [String]) throws -> Int32 {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: tool)
        p.arguments = args
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        try p.run()
        p.waitUntilExit()
        guard p.terminationStatus == 0 else {
            throw NSError(domain: "Updater", code: Int(p.terminationStatus),
                          userInfo: [NSLocalizedDescriptionKey: "\((tool as NSString).lastPathComponent) 실패 (\(p.terminationStatus))"])
        }
        return p.terminationStatus
    }
}
