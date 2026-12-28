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

    const string OfficialReleaseUrl = $"https://api.github.com/repos/{Repo}/releases/latest";
#if DEBUG
    /// <summary>테스트용(Debug 빌드만): AGENTUSAGE_UPDATE_URL 로 릴리스 JSON 주소를 바꿀 수 있다</summary>
    static string ReleaseUrl => Environment.GetEnvironmentVariable("AGENTUSAGE_UPDATE_URL") is { Length: > 0 } u
        ? u : OfficialReleaseUrl;
#else
    static string ReleaseUrl => OfficialReleaseUrl;
#endif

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
    /// 교체에 실패하거나 새 버전이 정상 실행되지 않으면 이전 버전으로 되돌리고 그 버전을 실행한다.
    /// </summary>
    public static int RunInstaller(string appDir, int oldPid)
    {
        // 새 버전의 실행을 확인할 때까지 사용자가 따로 켠 앱이 끼어들지 못하게 한다
        using (new Mutex(false, InstallMutex))
            if (Install(appDir, oldPid)) return 0;
        if (UpdateInstaller.HasBackup(appDir)) return 1;   // 일부만 되돌려졌으면 자동으로 실행하지 않는다
        var exe = Path.Combine(appDir, UpdateInstaller.AppExe);
        try { using var p = Process.Start(StartInfo(exe, appDir)); }
        catch (Exception e) { Warn($"AgentUsage를 다시 실행하지 못했습니다. 직접 실행해 주세요.\n{e.Message}"); }
        return 1;
    }

    const string InstallMutex = @"Local\AgentUsage.Installing";

    /// <summary>업데이트 설치가 진행 중인지 (설치 과정이 띄운 --updated 말고는 이때 실행하지 않는다)</summary>
    public static bool IsInstalling
    {
        get
        {
            if (!Mutex.TryOpenExisting(InstallMutex, out var m)) return false;
            m.Dispose();
            return true;
        }
    }

    static bool Install(string appDir, int oldPid)
    {
        var exe = Path.Combine(appDir, UpdateInstaller.AppExe);
        try
        {
            try
            {
                using var old = Process.GetProcessById(oldPid);
                if (!old.WaitForExit(30_000))
                {
                    throw new TimeoutException("실행 중인 AgentUsage가 종료되지 않았습니다.");
                }
            }
            catch (ArgumentException) { }   // 이미 종료됨
            // 그사이 켜진 이전 버전이 있으면 교체하지 않는다
            using (Program.AcquireInstance(10_000) ?? throw new TimeoutException("AgentUsage가 이미 실행 중입니다."))
                UpdateInstaller.Replace(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), appDir);
            try { StartAndConfirm(exe, appDir); }
            catch { UpdateInstaller.Rollback(appDir); throw; }
            UpdateInstaller.DeleteBackup(appDir);
            return true;
        }
        catch (Exception e)
        {
            Warn(File.Exists(exe) && !UpdateInstaller.HasBackup(appDir)
                ? $"업데이트하지 못해 이전 버전을 그대로 사용합니다.\n{e.Message}"
                : $"업데이트하지 못했고 일부 파일은 이전 버전으로 되돌리지 못했습니다.\n{appDir} 폴더에서 .old 파일의 이름을 원래대로 바꾸거나 새로 받아 주세요.\n{e.Message}");
        }
        return false;
    }

    static void Warn(string text) => MessageBox.Show(text, "AgentUsage", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    static ProcessStartInfo StartInfo(string exe, string dir) => new(exe) { UseShellExecute = false, WorkingDirectory = dir };

    /// <summary>새 버전을 실행하고, 트레이까지 떴다는 신호가 올 때까지 기다린다</summary>
    static void StartAndConfirm(string exe, string appDir)
    {
        var name = $@"Local\AgentUsage.Updated.{Guid.NewGuid():N}";
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        var psi = StartInfo(exe, appDir);
        psi.ArgumentList.Add("--updated");
        psi.ArgumentList.Add(name);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("새 버전을 실행하지 못했습니다.");
        for (var i = 0; i < 120; i++)   // 최대 60초
        {
            if (started.WaitOne(500)) return;
            if (p.HasExited && !started.WaitOne(0)) throw new InvalidOperationException("새 버전이 바로 종료됐습니다.");
        }
        try { p.Kill(); p.WaitForExit(5000); } catch { }
        throw new TimeoutException("새 버전이 응답하지 않습니다.");
    }

    /// <summary>--updated 로 실행된 새 버전이 정상 실행을 알린다</summary>
    public static void ConfirmStarted(string name)
    {
        try { if (EventWaitHandle.TryOpenExisting(name, out var h)) using (h) h.Set(); } catch { }
    }
}
