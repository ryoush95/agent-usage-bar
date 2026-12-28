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
/// Notice는 지금 쓸 수 없을 때의 안내. 이때 남은 비율을 모르면 Windows가 비어 있다
/// </summary>
public sealed record LimitGroup(string? Label, List<LimitWindow> Windows, string? Notice = null);

public static class Limits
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
    /// <summary>마지막으로 성공한 codex 경로와 응답 (갱신 작업에서만 쓴다)</summary>
    static string? lastCodex;
    static (DateTime At, List<LimitGroup> Groups)? lastCodexLive;

    /// <summary>
    /// 다른 기기에서 쓴 양이나 크레딧 소진은 이 PC의 로그로 알 수 없어 실시간 조회를 먼저 쓴다.
    /// 조회에 실패하면 마지막 응답과 로그 기록 중 더 최근 것을 돌려준다
    /// </summary>
    public static List<LimitGroup>? Codex(List<CodexLog> logs)
    {
        if (CodexLive() is { } live)
        {
            lastCodexLive = (DateTime.Now, live);
            return live;
        }
        var logged = CodexFromLogs(logs);
        if (lastCodexLive is { } last && (logged == null || logged.Logged <= last.At)) return last.Groups;
        return logged == null ? null : new() { logged.Group };
    }

    static List<LimitGroup>? CodexLive()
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

    static List<LimitGroup>? ParseCodexLive(JsonElement? response)
    {
        if (response is not { } res) return null;
        var buckets = new List<(string Id, JsonElement Data)>();
        var byId = res.Get("rateLimitsByLimitId");
        if (byId.ValueKind == JsonValueKind.Object)
            foreach (var b in byId.EnumerateObject()) buckets.Add((b.Name, b.Value));
        if (buckets.Count == 0) buckets.Add(("codex", res.Get("rateLimits")));

        // 사용 가능 여부는 서버가 알려 준 값을 따르고, 없을 때만 한도 종류로 판단한다
        var allowed = res.Get("ordinaryUsageAllowed").ValueKind;
        var result = new List<LimitGroup>();
        foreach (var (id, data) in buckets.OrderBy(b => b.Id == "codex" ? 0 : 1))
        {
            var main = id == "codex" || buckets.Count == 1;
            var windows = CodexWindows(data, "usedPercent", "windowDurationMins", "resetsAt", DateTime.Now);
            var reached = data.Str("rateLimitReachedType");
            var blocked = main && allowed is (JsonValueKind.True or JsonValueKind.False) ? allowed == JsonValueKind.False : reached != null;
            if (windows.Count == 0 && !blocked) continue;
            result.Add(new LimitGroup(main ? null : data.Str("limitName") ?? id, windows, blocked ? CodexNotice(reached) : null));
        }
        return result.Count > 0 ? result : null;
    }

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

    sealed record CodexReading(DateTime Logged, LimitGroup Group);
    /// <summary>바뀌지 않은 파일은 다시 읽지 않는다 (갱신 작업에서만 쓴다)</summary>
    static readonly Dictionary<string, (DateTime MTime, long Size, CodexReading? Reading)> codexCache = new();

    /// <summary>
    /// 가장 최근 기록을 찾는다. 막 시작한 세션에는 기록이 없을 수 있어 이전 세션까지 본다.
    /// 한도를 다 쓰면 Codex가 비율 없이(primary: null) rate_limit_reached_type만 남기는데,
    /// 이때 그 전의 비율을 보여 주면 여유가 있는 것처럼 보이므로 사용 불가로만 표시한다.
    /// </summary>
    static CodexReading? CodexFromLogs(List<CodexLog> logs)
    {
        var paths = logs.Select(l => l.Path).ToHashSet();
        foreach (var k in codexCache.Keys.Where(k => !paths.Contains(k)).ToList()) codexCache.Remove(k);
        CodexReading? best = null;
        foreach (var log in logs)
        {
            // 최근에 바뀐 순서라, 이 뒤의 파일에는 더 새로운 기록이 없다
            if (best != null && log.MTime <= best.Logged) break;
            if (ReadCodex(log) is { } r && (best == null || r.Logged > best.Logged)) best = r;
        }
        return best;
    }

    static CodexReading? ReadCodex(CodexLog log)
    {
        var hit = codexCache.TryGetValue(log.Path, out var c);
        if (hit && c.MTime == log.MTime && c.Size == log.Size) return c.Reading;
        string text;
        try { text = Parsers.ReadShared(log.Path); } catch { return hit ? c.Reading : null; }
        var reading = LastCodexReading(text, log.MTime);
        codexCache[log.Path] = (log.MTime, log.Size, reading);
        return reading;
    }

    static CodexReading? LastCodexReading(string text, DateTime mtime)
    {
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
                var windows = CodexWindows(rl, "used_percent", "window_minutes", "resets_at", logged);
                var notice = rl.Str("rate_limit_reached_type") is { } reached
                    ? $"{CodexNotice(reached)} ({logged:M'/'d HH':'mm} 기록)" : null;
                if (windows.Count > 0 || notice != null) return new CodexReading(logged, new LimitGroup(null, windows, notice));
            }
            catch { continue; }
        }
        return null;
    }

    // Claude Code — 상태줄 명령이 남긴 rate_limits 파일

    /// <summary>
    /// Claude Code 설정 폴더. CLAUDE_CONFIG_DIR(쉼표로 여러 개 가능)의 첫 절대 경로를 쓰고, 없으면 ~/.claude.
    /// 상태줄 명령과 트레이 앱이 같은 곳을 보도록 설정 등록과 한도 파일 모두 이 값을 쓴다
    /// </summary>
    public static string ClaudeHome =>
        (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(Path.IsPathFullyQualified)
        ?? Path.Combine(LogScanner.Home, ".claude");
    public static string ClaudeDir => Path.Combine(ClaudeHome, "agent-usage");
    public static string ClaudeFile => Path.Combine(ClaudeDir, "rate-limits.json");

    public static List<LimitGroup>? Claude()
    {
        try
        {
            using var doc = JsonDocument.Parse(Parsers.ReadShared(ClaudeFile));
            var rl = doc.RootElement;
            if (rl.ValueKind != JsonValueKind.Object) return null;
            var windows = new List<LimitWindow>();
            foreach (var prop in rl.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (prop.Value.Num("used_percentage") is not { } used) continue;
                var reset = FromEpochOrIso(prop.Value.Get("resets_at"));
                var remaining = Math.Max(0, 1 - used / 100);
                windows.Add(new LimitWindow(WindowName(prop.Name), remaining, reset));
            }
            return windows.Count == 0 ? null : new() { new LimitGroup(null, windows) };
        }
        catch { return null; }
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
            psi.Arguments = $"/d /v:off /s /c \"\"{tool}\" {string.Join(' ', args)}\"";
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
