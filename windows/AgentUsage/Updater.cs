using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using AgentUsage.Core;

namespace AgentUsage.UI;

/// <summary>
/// "업데이트 확인"을 누르면 GitHub 최신 릴리스를 확인한다.
/// 새 버전이 있으면 "업데이트" 버튼으로 zip을 받아 앱을 교체하고 다시 실행한다. (자동 확인·설치는 하지 않음)
/// </summary>
sealed class Updater(Action exitApp)
{
    public enum Kind { Idle, Checking, UpToDate, Available, Installing, Failed }

    const string Repo = "ryoush95/agent-usage-bar";
    static readonly string AssetName = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
        ? "AgentUsage-windows-arm64.zip" : "AgentUsage-windows-x64.zip";

    public Kind State { get; private set; } = Kind.Idle;
    public string? LatestVersion { get; private set; }
    /// <summary>받는 중 진행률 (0~100)</summary>
    public int Progress { get; private set; }
    public string Error { get; private set; } = "";
    public event Action? Changed;
    string? downloadUrl, digest;

    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    /// <summary>테스트용: AGENTUSAGE_UPDATE_URL 로 릴리스 JSON 주소를 바꿀 수 있다</summary>
    static string ReleaseUrl => Environment.GetEnvironmentVariable("AGENTUSAGE_UPDATE_URL") is { Length: > 0 } u
        ? u : $"https://api.github.com/repos/{Repo}/releases/latest";

    void Set(Kind k) { State = k; Changed?.Invoke(); }
    void Fail(string message) { Error = message; Set(Kind.Failed); }

    static HttpClient NewClient(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AgentUsage", CurrentVersion));
        return http;
    }

    public async void Check()
    {
        if (State is Kind.Checking or Kind.Installing) return;
        Set(Kind.Checking);
        try
        {
            using var http = NewClient(TimeSpan.FromSeconds(20));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            var json = await http.GetStringAsync(ReleaseUrl);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.Str("tag_name") ?? throw new InvalidDataException();
            var latest = tag.TrimStart('v');
            string? url = null, sha = null;
            var assets = root.Get("assets");
            if (assets.ValueKind == JsonValueKind.Array)
                foreach (var a in assets.EnumerateArray())
                    if (a.Str("name") == AssetName) { url = a.Str("browser_download_url"); sha = a.Str("digest"); }
            var newer = Version.TryParse(latest, out var lv) && Version.TryParse(CurrentVersion, out var cv) && lv > cv;
            // 새 태그에 Windows 파일이 없으면 Windows 입장에서는 아직 새 버전이 아니다
            if (newer && url != null)
            {
                LatestVersion = latest;
                downloadUrl = url;
                digest = sha;
                Set(Kind.Available);
            }
            else Set(Kind.UpToDate);
        }
        catch { Fail("업데이트 확인 실패"); }
    }

    /// <summary>새 버전을 받아 확인한 뒤, 받은 exe에 교체를 맡기고 이 앱은 종료한다</summary>
    public async void Install()
    {
        if (State != Kind.Available || downloadUrl is not { } url) return;
        Progress = 0;
        Set(Kind.Installing);
        try
        {
            var appDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            UpdateInstaller.EnsureWritable(appDir);
            if (digest is not { Length: > 0 } sha) throw new UpdateException("파일 확인값이 없음");
            var progress = new Progress<int>(p => { Progress = p; if (State == Kind.Installing) Changed?.Invoke(); });
            using var http = NewClient(Timeout.InfiniteTimeSpan);
            var staged = await Task.Run(() => UpdateInstaller.DownloadAsync(http, url, sha, progress));

            var psi = new ProcessStartInfo(Path.Combine(staged, UpdateInstaller.AppExe))
            {
                UseShellExecute = false,
                WorkingDirectory = appDir,
            };
            foreach (var a in new[] { "--install", appDir, Environment.ProcessId.ToString() }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            exitApp();
        }
        catch (UpdateException e) { Fail(e.Message); }
        catch { Fail("업데이트 실패"); }
    }

    /// <summary>
    /// 임시 폴더의 새 exe가 --install 로 실행됐을 때: 이전 앱이 끝나길 기다렸다가 교체하고 다시 실행한다.
    /// 교체에 실패하면 이전 버전으로 되돌리고 그 버전을 다시 실행한다.
    /// </summary>
    public static int RunInstaller(string appDir, int oldPid)
    {
        try
        {
            try
            {
                using var old = Process.GetProcessById(oldPid);
                if (!old.WaitForExit(30_000)) throw new TimeoutException("실행 중인 AgentUsage가 종료되지 않았습니다.");
            }
            catch (ArgumentException) { }   // 이미 종료됨
            UpdateInstaller.Replace(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), appDir);
        }
        catch (Exception e)
        {
            MessageBox.Show($"업데이트하지 못해 이전 버전을 그대로 사용합니다.\n{e.Message}",
                "AgentUsage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(appDir, UpdateInstaller.AppExe))
            {
                UseShellExecute = false,
                WorkingDirectory = appDir,
            });
            return 0;
        }
        catch (Exception e)
        {
            MessageBox.Show($"AgentUsage를 다시 실행하지 못했습니다. 직접 실행해 주세요.\n{e.Message}",
                "AgentUsage", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
