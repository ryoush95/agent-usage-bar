using System.Diagnostics;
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

/// <summary>같은 한도를 공유하는 묶음 (Antigravity는 모델 그룹별로 한도가 따로 있다)</summary>
public sealed record LimitGroup(string? Label, List<LimitWindow> Windows);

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

    public static string? FindAgy()
    {
        var home = LogScanner.Home;
        var names = OperatingSystem.IsWindows() ? new[] { "agy.exe", "agy.cmd", "agy.bat" } : new[] { "agy" };
        var dirs = new List<string>
        {
            Path.Combine(home, ".local", "bin"),
            Path.Combine(home, ".gemini", "bin"),
        };
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            dirs.Add(Path.Combine(local, "Programs", "agy"));
            dirs.Add(Path.Combine(local, "Programs", "Antigravity", "bin"));
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        }
        else
        {
            dirs.Add("/opt/homebrew/bin");
            dirs.Add("/usr/local/bin");
        }
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        foreach (var d in dirs)
            foreach (var n in names)
            {
                var p = Path.Combine(d, n);
                if (File.Exists(p)) return p;
            }
        return null;
    }

    public static List<LimitGroup>? Antigravity()
    {
        if (FindAgy() is not { } bin || Run(bin, new[] { "usage", "--json" }, 30) is not { } outText) return null;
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
                        if (b.Num("remaining_fraction") is not { } frac) continue;
                        windows.Add(new LimitWindow(WindowName(b.Str("window") ?? b.Str("name") ?? "?"), frac,
                            Parsers.Date(b.Get("reset_time"))));
                    }
                if (windows.Count == 0) continue;
                var sorted = windows.OrderBy(w => w.Name == "5시간" ? 0 : 1).ToList();
                var name = (g.Str("name") ?? "").Replace(" Models", "").Replace(" models", "").Replace(" and ", "·");
                result.Add(new LimitGroup(name == "Gemini" ? "Gemini 모델" : $"Antigravity의 {name} 모델", sorted));
            }
            return result;
        }
        catch { return null; }
    }

    // Codex — 세션 로그 token_count 이벤트의 rate_limits

    sealed record CodexReading(DateTime Logged, List<LimitWindow> Windows);
    /// <summary>바뀌지 않은 파일은 다시 읽지 않는다 (갱신 작업에서만 쓴다)</summary>
    static readonly Dictionary<string, (DateTime MTime, long Size, CodexReading? Reading)> codexCache = new();

    /// <summary>
    /// 값이 있는 가장 최근 기록을 찾는다. 한도를 다 쓰면 Codex가 값이 빈 기록(primary: null)을 남기고,
    /// 막 시작한 세션에는 기록이 없어서 마지막 파일의 마지막 기록만 보면 한도가 사라진다.
    /// </summary>
    public static List<LimitGroup>? Codex(List<CodexLog> logs)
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
        return best == null ? null : new() { new LimitGroup(null, best.Windows) };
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
                var windows = new List<LimitWindow>();
                foreach (var key in new[] { "primary", "secondary" })
                {
                    var w = rl.Get(key);
                    if (w.Num("used_percent") is not { } used) continue;
                    DateTime? reset = null;
                    if (w.Num("resets_at") is { } at) reset = DateTimeOffset.FromUnixTimeMilliseconds((long)(at * 1000)).LocalDateTime;
                    else if (w.Num("resets_in_seconds") is { } secs) reset = logged.AddSeconds(secs);
                    var remaining = Math.Max(0, 1 - used / 100);
                    windows.Add(new LimitWindow(WindowName(key, (int?)w.Num("window_minutes")), remaining, reset));
                }
                if (windows.Count > 0) return new CodexReading(logged, windows);
            }
            catch { continue; }
        }
        return null;
    }

    // Claude Code — 상태줄 명령이 남긴 rate_limits 파일

    public static string ClaudeDir => Path.Combine(LogScanner.Home, ".claude", "agent-usage");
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

    static string? Run(string tool, string[] args, int timeoutSec)
    {
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,   // Windows에서 콘솔 창이 번쩍이지 않게
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        if (OperatingSystem.IsWindows() && (tool.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || tool.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(tool);
        }
        else psi.FileName = tool;
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return null;
            var outTask = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutSec * 1000))
            {
                try { p.Kill(true); } catch { }
                return null;
            }
            return p.ExitCode == 0 ? outTask.Result : null;
        }
        catch { return null; }
    }
}
