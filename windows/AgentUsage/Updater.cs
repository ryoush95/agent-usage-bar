using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using AgentUsage.Core;

namespace AgentUsage.UI;

/// <summary>
/// "업데이트 확인"을 누르면 GitHub 최신 릴리스를 확인한다.
/// 새 버전이 있으면 "다운로드"로 Windows용 zip을 브라우저에서 받는다. (자동 확인·설치는 하지 않음)
/// </summary>
sealed class Updater
{
    public enum Kind { Idle, Checking, UpToDate, Available, Failed }

    const string Repo = "ryoush95/agent-usage-bar";
    public const string AssetName = "AgentUsage-windows-x64.zip";

    public Kind State { get; private set; } = Kind.Idle;
    public string? LatestVersion { get; private set; }
    public event Action? Changed;
    string? downloadUrl;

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

    public async void Check()
    {
        if (State == Kind.Checking) return;
        Set(Kind.Checking);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AgentUsage", CurrentVersion));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            var json = await http.GetStringAsync(ReleaseUrl);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.Str("tag_name") ?? throw new InvalidDataException();
            var latest = tag.TrimStart('v');
            string? url = null;
            var assets = root.Get("assets");
            if (assets.ValueKind == JsonValueKind.Array)
                foreach (var a in assets.EnumerateArray())
                    if (a.Str("name") == AssetName) url = a.Str("browser_download_url");
            var newer = Version.TryParse(latest, out var lv) && Version.TryParse(CurrentVersion, out var cv) && lv > cv;
            // 새 태그에 Windows 파일이 없으면 Windows 입장에서는 아직 새 버전이 아니다
            if (newer && url != null)
            {
                LatestVersion = latest;
                downloadUrl = url;
                Set(Kind.Available);
            }
            else Set(Kind.UpToDate);
        }
        catch { Set(Kind.Failed); }
    }

    public void Download()
    {
        if (downloadUrl == null) return;
        try { Process.Start(new ProcessStartInfo(downloadUrl) { UseShellExecute = true }); } catch { }
    }
}
