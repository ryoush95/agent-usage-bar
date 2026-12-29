using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AgentUsage.Core;

/// <summary>한도 구간 하나 (예: 5시간 한도 92% 남음)</summary>
public sealed record LimitWindow(string Name, double LastRemaining, DateTime? ResetsAt)
{
    /// <summary>남은 비율 0~1. 읽은 뒤에 초기화 시각이 지났다면 한도가 다시 찼다</summary>
    public double Remaining => ResetsAt is { } r && r <= DateTime.Now ? 1 : LastRemaining;

    /// <summary>agy가 내림한 값을 보여주므로 맞춰서 내림</summary>
    public int Percent => (int)Math.Floor(Remaining * 100 + 1e-9);
}

/// <summary>
/// 같은 한도를 공유하는 묶음 (Antigravity는 모델 그룹별로 한도가 따로 있다).
/// Blocked는 지금 쓸 수 없는 이유. 남은 비율을 모르면 Windows가 비어 있다
/// </summary>
public sealed record LimitGroup(string? Label, List<LimitWindow> Windows, string? Blocked = null)
{
    /// <summary>화면에 보일 사용 불가 안내. 가장 적게 남았던 한도가 초기화되면 풀린 것으로 보고 숨긴다 (다음 조회 때 서버 값으로 다시 맞춘다)</summary>
    public string? Notice
    {
        get
        {
            if (Blocked == null || Windows.Count == 0) return Blocked;
            var least = Windows.Min(w => w.LastRemaining);
            return Windows.Where(w => w.LastRemaining == least).Max(w => w.ResetsAt) <= DateTime.Now ? null : Blocked;
        }
    }
}

public static partial class Limits
{
    public static string WindowName(string raw, int? minutes = null)
    {
        switch (raw)
        {
            case "5h" or "five_hour": return "5시간";
            case "weekly" or "seven_day": return "주간";
            case "primary" when minutes is null or 300: return "5시간";
            case "secondary" when minutes is null or 10080: return "주간";
            case "seven_day_opus": return "주간 (Opus)";
            case "seven_day_sonnet": return "주간 (Sonnet)";
        }
        if (minutes is { } m)
            return m % 1440 == 0 ? $"{m / 1440}일" : m % 60 == 0 ? $"{m / 60}시간" : $"{m}분";
        return raw;
    }

    static DateTime? FromEpochOrIso(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Number) return DateTimeOffset.FromUnixTimeMilliseconds((long)(e.GetDouble() * 1000)).LocalDateTime;
        return Parsers.Date(e);
    }

    // Antigravity — `agy usage --json`

    /// <summary>후보 전체를 합친 제한 시간</summary>
    const int AgyTimeoutMs = 30_000;
    /// <summary>후보 하나의 제한 시간. 앞 후보가 멈춰도 뒤 후보를 시도할 시간을 남긴다</summary>
    const int AgyCandidateTimeoutMs = 10_000;
    /// <summary>마지막으로 성공한 agy 경로 (UsageStore.Refresh는 한 번에 하나만 돈다)</summary>
    static string? lastAgy;
    static List<LimitGroup>? lastAgyGroups;

    static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    static bool IsBatch(string path) => OperatingSystem.IsWindows() &&
        (path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

    /// <summary>경로 중간의 폴더 링크(정션 포함)까지 모두 푼 실제 경로. 풀 수 없으면 원래 경로</summary>
    static string RealPath(string path)
    {
        try { return Resolve(path, 0); } catch { return path; }

        static string Resolve(string path, int depth)
        {
            if (depth > 32) throw new IOException("링크가 너무 깊음");
            var cur = Path.GetPathRoot(path) ?? "";
            foreach (var part in path[cur.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                cur = Path.Combine(cur, part);
                FileSystemInfo info = Directory.Exists(cur) ? new DirectoryInfo(cur) : new FileInfo(cur);
                if (info.ResolveLinkTarget(false) is { } target) cur = Resolve(Path.GetFullPath(target.FullName), depth + 1);
            }
            return cur;
        }
    }

    static IEnumerable<string> PathDirs() => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static IEnumerable<string> FindAgyCandidates()
    {
        var home = LogScanner.Home;
        // PATH에 등록된 실행 파일을 먼저 시도하고, 없으면 기본 설치 위치를 찾는다
        var dirs = PathDirs().ToList();
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            dirs.Add(Path.Combine(local, "agy", "bin"));
            dirs.Add(Path.Combine(local, "Programs", "agy"));
            dirs.Add(Path.Combine(local, "Programs", "Antigravity", "bin"));
            dirs.Add(Path.Combine(home, ".local", "bin"));
            dirs.Add(Path.Combine(home, ".gemini", "bin"));
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        }
        else
        {
            dirs.Add(Path.Combine(home, ".local", "bin"));
            dirs.Add("/opt/homebrew/bin");
            dirs.Add("/usr/local/bin");
            dirs.Add(Path.Combine(home, ".gemini", "bin"));
        }
        return FindCandidates("agy", dirs);
    }

    /// <summary>실행 파일 후보를 하나씩 찾아 돌려준다 (앞 후보가 성공하면 뒤쪽 경로는 확인하지 않는다)</summary>
    static IEnumerable<string> FindCandidates(string name, List<string> dirs)
    {
        // Windows는 모든 폴더에서 .exe를 먼저 찾고, 없거나 실패하면 .cmd/.bat를 찾는다
        var passes = OperatingSystem.IsWindows()
            ? new[] { new[] { name + ".exe" }, new[] { name + ".cmd", name + ".bat" } }
            : new[] { new[] { name } };
        var seen = new HashSet<string>(PathComparer);   // 심볼릭 링크를 푼 실제 경로
        foreach (var names in passes)
            foreach (var rawDir in dirs)
            {
                var d = rawDir.Trim().Trim('"');
                // 상대 경로(. 포함)는 현재 폴더의 파일을 실행할 수 있어 정규화하기 전에 뺀다
                if (!Path.IsPathFullyQualified(d)) continue;
                foreach (var n in names)
                {
                    string p;
                    try { p = Path.GetFullPath(Path.Combine(d, n)); }
                    catch { continue; }
                    // cmd.exe가 다르게 해석할 수 있는 문자가 든 경로의 배치 파일은 실행하지 않는다
                    if (IsBatch(p) && p.IndexOfAny(CmdSpecial) >= 0) continue;
                    if (File.Exists(p) && seen.Add(RealPath(p))) yield return p;
                }
            }
    }

    static readonly char[] CmdSpecial = { '&', '|', '<', '>', '^', '%', '!', '"', '\r', '\n' };

    public static string? FindAgy() => FindAgyCandidates().FirstOrDefault();

    /// <summary>조회에 실패하면 마지막으로 성공한 한도를 돌려준다 (초기화 시각이 지난 값은 LimitWindow가 100%로 계산)</summary>
    public static List<LimitGroup>? Antigravity()
    {
        var deadline = Environment.TickCount64 + AgyTimeoutMs;
        // 구버전 agy가 남아 있을 수 있으므로 `usage --json`이 성공할 때까지 후보를 하나씩 찾아 시도한다
        var groups = TryCandidates(ref lastAgy, FindAgyCandidates(), deadline, bin => ParseAntigravity(
            Run(bin, new[] { "usage", "--json" }, Math.Min(deadline, Environment.TickCount64 + AgyCandidateTimeoutMs))));
        if (groups != null) lastAgyGroups = groups;
        return lastAgyGroups;
    }

    /// <summary>마지막으로 성공한 경로를 먼저 시도하고, 실패하면 나머지 후보를 차례로 시도한다</summary>
    static T? TryCandidates<T>(ref string? last, IEnumerable<string> candidates, long deadline, Func<string, T?> attempt) where T : class
    {
        string? failed = null;
        if (last is { } cached)
        {
            if (attempt(cached) is { } result) return result;
            last = null;
            failed = RealPath(cached);
        }
        foreach (var bin in candidates)
        {
            if (Environment.TickCount64 >= deadline) break;
            if (failed != null && PathComparer.Equals(RealPath(bin), failed)) continue;
            if (attempt(bin) is { } result)
            {
                last = bin;
                return result;
            }
        }
        return null;
    }

    static List<LimitGroup>? ParseAntigravity(string? outText)
    {
        if (outText == null) return null;
        try
        {
            using var doc = JsonDocument.Parse(outText);
            var groups = doc.RootElement.Get("command").Get("data").Get("groups");
            if (groups.ValueKind != JsonValueKind.Array) return null;
            var result = new List<LimitGroup>();
            foreach (var g in groups.EnumerateArray())
            {
                var windows = new List<LimitWindow>();
                var buckets = g.Get("buckets");
                if (buckets.ValueKind == JsonValueKind.Array)
                    foreach (var b in buckets.EnumerateArray())
                    {
                        // 0~1 범위의 유한한 숫자만 받는다
                        if (b.Num("remaining_fraction") is not { } frac || !double.IsFinite(frac) || frac is < 0 or > 1) continue;
                        windows.Add(new LimitWindow(WindowName(b.Str("window") ?? b.Str("name") ?? "?"), frac,
                            Parsers.Date(b.Get("reset_time"))));
                    }
                if (windows.Count == 0) continue;
                var sorted = windows.OrderBy(w => w.Name == "5시간" ? 0 : 1).ToList();
                var name = (g.Str("name") ?? "").Replace(" Models", "").Replace(" models", "").Replace(" and ", "·");
                result.Add(new LimitGroup(name == "Gemini" ? "Gemini 모델" : $"Antigravity의 {name} 모델", sorted));
            }
            return result.Count > 0 ? result : null;
        }
        catch { return null; }
    }

    // Codex — `codex app-server`에 실시간으로 묻고, 안 되면 세션 로그 token_count 이벤트의 rate_limits를 읽는다

    const int CodexTimeoutMs = 10_000;
    /// <summary>후보 하나의 제한 시간. 앞 후보가 멈춰도 뒤 후보를 시도할 시간을 남긴다</summary>
    const int CodexCandidateTimeoutMs = 5_000;

    // 아래 값들은 갱신 작업에서만 쓴다
    static string? lastCodex;
    /// <summary>실시간 조회로 마지막에 확인한 기본 한도와, 모델별로 따로 있는 추가 한도</summary>
    static CodexState liveState = new();
    static Dictionary<string, CodexExtra> liveExtras = new();

    /// <summary>
    /// 다른 기기에서 쓴 양이나 크레딧 소진은 이 PC의 로그로 알 수 없어 실시간 조회를 먼저 쓴다.
    /// 조회에 실패하면 마지막 응답과 로그 기록 중 더 최근 것을 돌려준다
    /// </summary>
    public static List<LimitGroup>? Codex(List<CodexLog> logs)
    {
        var live = CodexLive();
        if (live != null)
        {
            liveState = liveState.Merge(live.Main);
            if (live.Extras is { } extras)
                // 이름이 빠진 응답이 오면 알던 이름을 유지한다
                liveExtras = extras.ToDictionary(e => e.Key, e => liveExtras.TryGetValue(e.Key, out var old)
                    ? new CodexExtra(e.Value.Label ?? old.Label, old.State.Merge(e.Value.State)) : e.Value);
        }
        var state = liveState;
        // 한도를 다 쓰면 비율 없이 사용 불가만 올 수 있다. 초기화 시각을 알 수 있게 마지막으로 읽은 비율을 찾는다
        if (live?.Main.Usage == null) state = state.Merge(CodexFromLogs(logs));
        var groups = liveExtras.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Value.State.Group(e.Value.Label ?? e.Key, live?.At))
            .Prepend(state.Group(null, live?.At)).OfType<LimitGroup>().ToList();
        return groups.Count > 0 ? groups : null;
    }

    /// <summary>특정 모델만의 한도</summary>
    sealed record CodexExtra(string? Label, CodexState State);

    /// <summary>
    /// 한도 하나에 대해 아는 것. 비율(Usage)과 사용 가능 여부(Status)는 따로 기록되기도 해서 확인한 시각을 각각 둔다.
    /// Status의 Reason이 없으면 쓸 수 있다
    /// </summary>
    sealed record CodexState((DateTime At, List<LimitWindow> Windows)? Usage = null, (DateTime At, string? Reason)? Status = null)
    {
        /// <summary>각각 더 최근 것을 남긴다</summary>
        public CodexState Merge(CodexState other) => new(
            other.Usage is { } u && (Usage == null || u.At > Usage.Value.At) ? u : Usage,
            other.Status is { } s && (Status == null || s.At > Status.Value.At) ? s : Status);

        /// <summary>checkedAt: 방금 서버에서 확인한 시각. 그보다 오래된 사용 불가에는 언제 기록인지 붙인다</summary>
        public LimitGroup? Group(string? label, DateTime? checkedAt)
        {
            var windows = Usage?.Windows ?? new();
            string? blocked = null;
            if (Status is { Reason: { } reason } status)
            {
                blocked = status.At == checkedAt ? reason : $"{reason} ({status.At:M'/'d HH':'mm} 기록)";
                // 막히기 전에 초기화 시각이 지난 비율은 지금 상태와 관계없는 옛 값이다
                windows = windows.Where(w => w.ResetsAt == null || w.ResetsAt > status.At).ToList();
            }
            return windows.Count == 0 && blocked == null ? null : new LimitGroup(label, windows, blocked);
        }
    }

    /// <summary>실시간 응답. Extras가 null이면 추가 한도 목록이 없는 응답</summary>
    sealed record CodexAnswer(DateTime At, CodexState Main, Dictionary<string, CodexExtra>? Extras);

    static CodexAnswer? CodexLive()
    {
        var deadline = Environment.TickCount64 + CodexTimeoutMs;
        return TryCandidates(ref lastCodex, FindCodexCandidates(), deadline, bin => ParseCodexLive(
            ReadCodexRateLimits(bin, Math.Min(deadline, Environment.TickCount64 + CodexCandidateTimeoutMs))));
    }

    static IEnumerable<string> FindCodexCandidates()
    {
        var home = LogScanner.Home;
        var dirs = PathDirs().ToList();
        if (OperatingSystem.IsWindows())
        {
            var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
            dirs.Add(Path.Combine(home, ".local", "bin"));
            dirs.Add(npm);
            // npm으로 설치하면 폴더에는 codex.cmd만 있고 실제 exe는 패키지 안에 있다. cmd·node를 거치지 않게 exe를 먼저 찾는다
            var packages = new[] { ("codex-win32-x64", "x86_64-pc-windows-msvc"), ("codex-win32-arm64", "aarch64-pc-windows-msvc") };
            if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64) Array.Reverse(packages);
            foreach (var d in dirs.Select(d => d.Trim('"')).Distinct(PathComparer).ToList())
                foreach (var (package, target) in packages)
                {
                    var modules = Path.Combine(d, "node_modules", "@openai");
                    dirs.Add(Path.Combine(modules, "codex", "node_modules", "@openai", package, "vendor", target, "bin"));
                    dirs.Add(Path.Combine(modules, package, "vendor", target, "bin"));
                }
        }
        else dirs.AddRange(new[] { Path.Combine(home, ".local", "bin"), "/opt/homebrew/bin", "/usr/local/bin" });
        return FindCandidates("codex", dirs);
    }

    /// <summary>
    /// app-server와 JSON-RPC(한 줄에 하나)로 주고받는다: initialize → initialized → account/rateLimits/read.
    /// 모델을 호출하지 않으므로 한도를 쓰지 않는다. 응답의 result를 돌려준다
    /// </summary>
    static JsonElement? ReadCodexRateLimits(string bin, long deadline)
    {
        var psi = StartInfo(bin, new[] { "app-server" });
        psi.RedirectStandardInput = true;
        psi.StandardInputEncoding = new System.Text.UTF8Encoding(false);
        psi.WorkingDirectory = Path.GetTempPath();   // 앱이 실행된 폴더의 프로젝트 설정을 읽지 않게
        int Left() => (int)Math.Max(0, deadline - Environment.TickCount64);
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return null;
            try
            {
                _ = p.StandardError.ReadToEndAsync();

                void Send(string json) { p.StandardInput.Write(json + "\n"); p.StandardInput.Flush(); }
                JsonElement? Receive(int id)
                {
                    while (true)
                    {
                        var read = p.StandardOutput.ReadLineAsync();
                        if (!read.Wait(Left()) || read.Result is not { } line) return null;
                        if (line.Length == 0) continue;
                        // 사이에 섞여 오는 알림이나 JSON이 아닌 출력은 건너뛴다
                        JsonDocument doc;
                        try { doc = JsonDocument.Parse(line); } catch (JsonException) { continue; }
                        using (doc)
                        {
                            if (doc.RootElement.Num("id") != id || doc.RootElement.Str("method") != null) continue;
                            var result = doc.RootElement.Get("result");
                            return result.ValueKind == JsonValueKind.Object ? result.Clone() : null;
                        }
                    }
                }

                Send("""{"id":1,"method":"initialize","params":{"clientInfo":{"name":"agentusage","title":"AgentUsage","version":"1.0"}}}""");
                if (Receive(1) == null) return null;
                Send("""{"method":"initialized"}""");
                Send("""{"id":2,"method":"account/rateLimits/read","params":{"excludeResetCreditDetails":true}}""");
                return Receive(2);
            }
            finally
            {
                // 입력을 닫으면 스스로 끝난다. 끝나지 않으면 하위 프로세스까지 종료한다
                try { p.StandardInput.Close(); } catch { }
                try { if (!p.WaitForExit(Math.Min(1000, Left()))) p.Kill(true); } catch { }
            }
        }
        catch { return null; }
    }

    static CodexAnswer? ParseCodexLive(JsonElement? response)
    {
        if (response is not { } res) return null;
        var now = DateTime.Now;
        var buckets = new Dictionary<string, JsonElement>();
        var byId = res.Get("rateLimitsByLimitId");
        if (byId.ValueKind == JsonValueKind.Object)
            foreach (var b in byId.EnumerateObject()) if (b.Value.ValueKind == JsonValueKind.Object) buckets[b.Name] = b.Value;
        if (buckets.Count == 0 && res.Get("rateLimits") is { ValueKind: JsonValueKind.Object } single)
            buckets[single.Str("limitId") ?? "codex"] = single;

        string? Reached(string id) => buckets.TryGetValue(id, out var b) ? b.Str("rateLimitReachedType") : null;
        (DateTime, List<LimitWindow>)? Usage(string id)
        {
            if (!buckets.TryGetValue(id, out var b)) return null;
            var w = CodexWindows(b, "usedPercent", "windowDurationMins", "resetsAt", now);
            return w.Count > 0 ? (now, w) : null;
        }

        var usage = Usage("codex");
        // 크레딧 소진처럼 워크스페이스 전체에 걸리는 이유는 기본 한도가 아닌 다른 항목(premium)에 적혀 오기도 한다
        var reason = Reached("codex") ?? buckets.Keys.Order(StringComparer.Ordinal).Select(Reached).FirstOrDefault(IsWorkspaceWide);
        // 사용 가능 여부는 서버가 알려 준 값을 따르고, 없을 때만 한도 종류로 판단한다
        (DateTime, string?)? status = res.Get("ordinaryUsageAllowed").ValueKind switch
        {
            JsonValueKind.True => (now, null),
            JsonValueKind.False => (now, CodexNotice(reason)),
            _ => usage != null || reason != null ? (now, reason == null ? null : CodexNotice(reason)) : null,
        };

        var extras = new Dictionary<string, CodexExtra>();
        foreach (var (id, data) in buckets)
            if (id != "codex")
                extras[id] = new CodexExtra(data.Str("limitName"), new CodexState(Usage(id),
                    (now, Reached(id) is { } r && !IsWorkspaceWide(r) ? CodexNotice(r) : null)));
        if (status == null && extras.Values.All(e => e.State.Usage == null && e.State.Status?.Reason == null)) return null;
        return new CodexAnswer(now, new CodexState(usage, status), byId.ValueKind == JsonValueKind.Object ? extras : null);
    }

    static bool IsWorkspaceWide(string? reachedType) => reachedType?.StartsWith("workspace_", StringComparison.Ordinal) == true;

    static string CodexNotice(string? reachedType) => "사용 불가 · " + reachedType switch
    {
        "workspace_owner_credits_depleted" or "workspace_member_credits_depleted" => "워크스페이스 크레딧 소진",
        "workspace_owner_usage_limit_reached" or "workspace_member_usage_limit_reached" => "워크스페이스 사용 한도 도달",
        _ => "사용 한도 도달",
    };

    static List<LimitWindow> CodexWindows(JsonElement limits, string usedKey, string minutesKey, string resetKey, DateTime logged)
    {
        var windows = new List<LimitWindow>();
        foreach (var key in new[] { "primary", "secondary" })
        {
            var w = limits.Get(key);
            if (w.Num(usedKey) is not { } used || !double.IsFinite(used)) continue;
            DateTime? reset = null;
            if (w.Num(resetKey) is { } at) reset = DateTimeOffset.FromUnixTimeMilliseconds((long)(at * 1000)).LocalDateTime;
            else if (w.Num("resets_in_seconds") is { } secs) reset = logged.AddSeconds(secs);
            windows.Add(new LimitWindow(WindowName(key, (int?)w.Num(minutesKey)), Math.Clamp(1 - used / 100, 0, 1), reset));
        }
        return windows;
    }

    /// <summary>바뀌지 않은 파일은 다시 읽지 않는다 (갱신 작업에서만 쓴다)</summary>
    static readonly Dictionary<string, (DateTime MTime, long Size, CodexState State)> codexCache = new();

    /// <summary>
    /// 한도를 다 쓰면 Codex가 비율 없이(primary: null) rate_limit_reached_type만 남기고, 막 시작한 세션에는 기록이 없다.
    /// 그래서 마지막 기록만 보지 않고, 비율이 있는 가장 최근 기록을 이전 세션까지 찾는다.
    /// </summary>
    static CodexState CodexFromLogs(List<CodexLog> logs)
    {
        var paths = logs.Select(l => l.Path).ToHashSet();
        foreach (var k in codexCache.Keys.Where(k => !paths.Contains(k)).ToList()) codexCache.Remove(k);
        var best = new CodexState();
        foreach (var log in logs)
        {
            // 최근에 바뀐 순서라, 이 뒤의 파일에는 더 새로운 기록이 없다
            if (best.Usage is { } u && log.MTime <= u.At) break;
            if (ReadCodex(log) is { } s) best = best.Merge(s);
        }
        return best;
    }

    static CodexState? ReadCodex(CodexLog log)
    {
        var hit = codexCache.TryGetValue(log.Path, out var c);
        if (hit && c.MTime == log.MTime && c.Size == log.Size) return c.State;
        string text;
        try { text = Parsers.ReadShared(log.Path); } catch { return hit ? c.State : null; }
        var state = LastCodexState(text, log.MTime);
        codexCache[log.Path] = (log.MTime, log.Size, state);
        return state;
    }

    static CodexState LastCodexState(string text, DateTime mtime)
    {
        var state = new CodexState();
        var lines = text.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (!line.Contains("\"rate_limits\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var obj = doc.RootElement;
                var rl = obj.Get("payload").Get("rate_limits");
                if (rl.ValueKind != JsonValueKind.Object) continue;
                var logged = Parsers.Date(obj.Get("timestamp")) ?? mtime;
                var reached = rl.Str("rate_limit_reached_type");
                // codex가 아닌 항목은 특정 모델만의 한도다. 크레딧 소진처럼 워크스페이스 전체에 걸린 이유만 기본 한도에 적용한다
                if (rl.Str("limit_id") is { } id && id != "codex")
                {
                    if (IsWorkspaceWide(reached) && state.Status == null) state = state with { Status = (logged, CodexNotice(reached)) };
                    continue;
                }
                var windows = CodexWindows(rl, "used_percent", "window_minutes", "resets_at", logged);
                if (windows.Count == 0 && reached == null) continue;
                if (state.Status == null) state = state with { Status = (logged, reached == null ? null : CodexNotice(reached)) };
                if (windows.Count > 0) return state with { Usage = (logged, windows) };
            }
            catch { continue; }
        }
        return state;
    }

    // 공통

    static ProcessStartInfo StartInfo(string tool, string[] args)
    {
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,   // Windows에서 콘솔 창이 번쩍이지 않게
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        if (IsBatch(tool))
        {
            // /s: 바깥 따옴표만 벗기므로 공백·괄호가 든 경로도 그대로 실행된다. /d: AutoRun 무시, /v:off: ! 확장 끔
            // 환경 변수나 PATH로 다른 cmd.exe가 실행되지 않게 시스템 폴더의 절대 경로를 쓴다
            psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            psi.Arguments = $"/d /v:off /s /c \"\"{tool}\" {string.Join(' ', args.Select(a => a.Length == 0 ? "\"\"" : a))}\"";
        }
        else
        {
            psi.FileName = tool;
            foreach (var a in args) psi.ArgumentList.Add(a);
        }
        return psi;
    }

    static string? Run(string tool, string[] args, long deadline)
    {
        try
        {
            using var p = Process.Start(StartInfo(tool, args));
            if (p == null) return null;
            var outTask = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            int Left() => (int)Math.Max(0, deadline - Environment.TickCount64);
            // 프로세스가 종료되는 것과 출력이 끝나는 것 모두 제한 시간 안에서만 기다린다
            if (!p.WaitForExit(Left()) || !outTask.Wait(Left()))
            {
                try { p.Kill(true); } catch { }
                return null;
            }
            return p.ExitCode == 0 ? outTask.Result : null;
        }
        catch { return null; }
    }
}
