using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentUsage.Core;

/// <summary>
/// `/usage`로 조회한 Claude 한도. FileBefore는 조회를 시작할 때 상태줄 파일에 있던 값으로,
/// 그 뒤에 바뀐 값만 조회 결과보다 새로울 수 있다
/// </summary>
public sealed record ClaudeLive(List<LimitWindow> Windows, List<LimitWindow> FileBefore);

// Claude Code — `claude -p "/usage"`로 현재 한도를 조회하고, 다음 조회까지는 상태줄 명령이 남긴 값으로 바로 반영한다
public static partial class Limits
{
    /// <summary>후보 전체를 합친 제한 시간</summary>
    const int ClaudeTimeoutMs = 15_000;
    /// <summary>후보 하나의 제한 시간. 앞 후보가 멈춰도 뒤 후보를 시도할 시간을 남긴다</summary>
    const int ClaudeCandidateTimeoutMs = 8_000;
    /// <summary>마지막으로 성공한 claude 경로 (조회는 한 번에 하나만 돈다)</summary>
    static string? lastClaude;
    /// <summary>차단 기록을 파일에 저장하지 못해도 앱이 켜져 있는 동안은 지킨다</summary>
    static readonly HashSet<string> blockedClaude = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Claude Code 설정 폴더. CLAUDE_CONFIG_DIR(쉼표로 여러 개 가능)의 첫 절대 경로를 쓰고, 없으면 ~/.claude.
    /// 상태줄 명령과 트레이 앱이 같은 곳을 보도록 설정 등록과 한도 파일 모두 이 값을 쓴다
    /// </summary>
    public static string ClaudeHome => ClaudeConfigDir ?? Path.Combine(LogScanner.Home, ".claude");
    static string? ClaudeConfigDir =>
        (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(Path.IsPathFullyQualified);
    public static string ClaudeDir => Path.Combine(ClaudeHome, "agent-usage");
    /// <summary>상태줄 명령이 남긴 rate_limits</summary>
    public static string ClaudeFile => Path.Combine(ClaudeDir, "rate-limits.json");
    /// <summary>마지막 조회 결과. 앱을 다시 켠 직후나 조회에 실패했을 때 옛 상태줄 값으로 돌아가지 않게 한다</summary>
    static string ClaudeLiveFile => Path.Combine(ClaudeDir, "usage-live.json");
    /// <summary>`/usage`를 모델에게 보내는 버전의 claude 목록. 한도를 쓰지 않도록 다시 부르지 않는다</summary>
    static string ClaudeBlockedFile => Path.Combine(ClaudeDir, "usage-blocked.json");

    /// <summary>조회 결과와 상태줄 파일 중 더 새로운 값을 구간별로 고른다</summary>
    public static List<LimitGroup>? Claude(ClaudeLive? live)
    {
        var windows = ClaudeFromFile();
        if (live != null)
        {
            var changed = windows.Where(f => !live.FileBefore.Contains(f) && f.ResetsAt > DateTime.Now).ToList();
            var known = live.Windows.Select(w =>
            {
                if (changed.FirstOrDefault(f => f.Name == w.Name) is not { } f) return w;
                if (w.ResetsAt is not { } old || f.ResetsAt is not { } now) return f;
                // 같은 구간에서는 남은 비율이 늘지 않으므로 더 적게 남은 값이, 구간이 다르면 나중 구간이 새 값이다
                var sameWindow = Math.Abs((now - old).TotalSeconds) <= 60;
                return (sameWindow ? f.LastRemaining < w.LastRemaining : now > old) ? f : w;
            }).ToList();
            // 조회할 때는 없던 구간이 그 뒤에 시작됐을 수 있다. 조회 전부터 파일에 있던 구간이면 서버가 이미 없다고 한 것이다
            var started = changed.Where(f => known.All(k => k.Name != f.Name) && !live.FileBefore.Any(b =>
                b.Name == f.Name && f.ResetsAt <= (b.ResetsAt ?? DateTime.MinValue).AddSeconds(60)));
            windows = known.Concat(started).OrderBy(w => w.Name == "5시간" ? 0 : 1).ToList();
        }
        return windows.Count == 0 ? null : new() { new LimitGroup(null, windows) };
    }

    /// <summary>공식 CLI의 `/usage`를 화면 없이 실행하고 결과를 저장한다. 모델을 호출하지 않으므로 한도를 쓰지 않는다</summary>
    public static ClaudeLive? QueryClaude()
    {
        try
        {
            var before = ClaudeFromFile();
            var deadline = Environment.TickCount64 + ClaudeTimeoutMs;
            var windows = TryCandidates(ref lastClaude, FindClaudeCandidates(), deadline, bin =>
            {
                var id = ClaudeIdentity(bin);
                if (id == null || IsClaudeBlocked(id)) return null;
                var result = ReadClaudeUsage(bin, Math.Min(deadline, Environment.TickCount64 + ClaudeCandidateTimeoutMs), out var unsupported);
                if (unsupported) BlockClaude(id);
                return result;
            });
            if (windows == null) return null;
            var live = new ClaudeLive(windows, before);
            WriteJson(ClaudeLiveFile, new JsonObject { ["windows"] = ToJson(live.Windows), ["fileBefore"] = ToJson(live.FileBefore) });
            return live;
        }
        catch { return null; }
    }

    /// <summary>저장해 둔 마지막 조회 결과</summary>
    public static ClaudeLive? LoadClaudeLive()
    {
        try
        {
            using var doc = JsonDocument.Parse(Parsers.ReadShared(ClaudeLiveFile));
            return FromJson(doc.RootElement.Get("windows")) is { } w && FromJson(doc.RootElement.Get("fileBefore")) is { } b
                ? new ClaudeLive(w, b) : null;
        }
        catch { return null; }
    }

    static List<LimitWindow> ClaudeFromFile()
    {
        var windows = new List<LimitWindow>();
        try
        {
            using var doc = JsonDocument.Parse(Parsers.ReadShared(ClaudeFile));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return windows;
            foreach (var prop in doc.RootElement.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (prop.Value.Num("used_percentage") is not { } used) continue;
                windows.Add(new LimitWindow(WindowName(prop.Name), Math.Max(0, 1 - used / 100), FromEpochOrIso(prop.Value.Get("resets_at"))));
            }
            return windows;
        }
        catch { return new(); }
    }

    static IEnumerable<string> FindClaudeCandidates()
    {
        var home = LogScanner.Home;
        var dirs = PathDirs().ToList();
        if (OperatingSystem.IsWindows())
        {
            dirs.Add(Path.Combine(home, ".local", "bin"));
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
            // npm으로 설치하면 폴더에는 claude.cmd만 있고 실제 exe는 패키지 안에 있다. cmd를 거치지 않게 exe를 먼저 찾는다
            dirs.AddRange(dirs.Select(d => Path.Combine(d.Trim('"'), "node_modules", "@anthropic-ai", "claude-code", "bin")).ToList());
        }
        else dirs.AddRange(new[] { Path.Combine(home, ".local", "bin"), "/opt/homebrew/bin", "/usr/local/bin" });
        return FindCandidates("claude", dirs);
    }

    /// <summary>
    /// 실제 경로와 크기·수정 시각. 업데이트하면 달라져 다시 시도한다.
    /// npm의 claude.cmd는 업데이트해도 내용이 같을 수 있어 옆에 있는 패키지 정보도 함께 본다
    /// </summary>
    static string? ClaudeIdentity(string bin)
    {
        try
        {
            static string Stamp(FileInfo f) => $"|{f.Length}|{f.LastWriteTimeUtc.Ticks}";
            var path = RealPath(bin);
            var id = path + Stamp(new FileInfo(path));
            if (!IsBatch(path)) return id;
            var package = new FileInfo(Path.Combine(Path.GetDirectoryName(path)!, "node_modules", "@anthropic-ai", "claude-code", "package.json"));
            return package.Exists ? id + Stamp(package) : id;
        }
        catch { return null; }
    }

    static List<string> LoadBlockedClaude()
    {
        try
        {
            using var doc = JsonDocument.Parse(Parsers.ReadShared(ClaudeBlockedFile));
            return doc.RootElement.EnumerateArray().Select(e => e.GetString()).OfType<string>().ToList();
        }
        catch { return new(); }
    }

    static bool IsClaudeBlocked(string id) =>
        blockedClaude.Contains(id) || LoadBlockedClaude().Contains(id, StringComparer.OrdinalIgnoreCase);

    static void BlockClaude(string id)
    {
        blockedClaude.Add(id);
        var path = id[..(id.IndexOf('|') + 1)];   // 같은 파일의 예전 버전 기록은 지운다
        var list = new JsonArray();
        foreach (var x in LoadBlockedClaude().Where(x => !x.StartsWith(path, StringComparison.OrdinalIgnoreCase)).Append(id))
            list.Add((JsonNode)JsonValue.Create(x)!);
        WriteJson(ClaudeBlockedFile, list);
    }

    /// <summary>
    /// 출력(한 줄에 JSON 하나)을 읽으며 usage_report를 찾는다.
    /// unsupported: 이 버전은 `/usage`를 명령으로 처리하지 않아 모델에게 보낸다. 알아채는 즉시 끝낸다
    /// </summary>
    static List<LimitWindow>? ReadClaudeUsage(string bin, long deadline, out bool unsupported)
    {
        unsupported = false;
        // 대화 기록을 남기지 않고, 사용자의 훅·MCP 서버·도구 없이 실행한다
        var psi = StartInfo(bin, new[] { "-p", "/usage", "--output-format", "stream-json", "--verbose", "--no-session-persistence",
            "--setting-sources", "", "--strict-mcp-config", "--tools", "" });
        psi.RedirectStandardInput = true;
        psi.WorkingDirectory = Path.GetTempPath();   // 앱이 실행된 폴더의 프로젝트 설정을 읽지 않게
        psi.Environment["DISABLE_AUTOUPDATER"] = "1";
        psi.Environment["DISABLE_TELEMETRY"] = "1";
        // 앱과 같은 설정 폴더(계정)를 쓰게 한다
        if (ClaudeConfigDir is { } dir) psi.Environment["CLAUDE_CONFIG_DIR"] = dir;
        else psi.Environment.Remove("CLAUDE_CONFIG_DIR");
        // 앱이 Claude Code 안에서 실행됐더라도 그 세션에 딸린 실행으로 다뤄지지 않게 한다
        foreach (var key in new[] { "CLAUDECODE", "CLAUDE_PID", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_SESSION_ID",
                     "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_CODE_MESSAGING_SOCKET", "CLAUDE_CODE_MESSAGING_TOKEN" })
            psi.Environment.Remove(key);

        int Left() => (int)Math.Max(0, deadline - Environment.TickCount64);
        List<LimitWindow>? windows = null;
        var finished = false;
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return null;
            try
            {
                p.StandardInput.Close();
                _ = p.StandardError.ReadToEndAsync();
                while (!finished && !unsupported)
                {
                    var read = p.StandardOutput.ReadLineAsync();
                    if (!read.Wait(Left()) || read.Result is not { } line) break;
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(line); } catch (JsonException) { continue; }
                    using (doc)
                    {
                        var msg = doc.RootElement;
                        var report = msg.Get("usage_report");
                        if (report.ValueKind == JsonValueKind.Object) windows = ParseClaudeUsage(report) ?? windows;
                        switch (msg.Str("type"))
                        {
                            case "system" when msg.Str("subtype") == "init":
                                var commands = msg.Get("slash_commands");
                                unsupported = commands.ValueKind == JsonValueKind.Array && commands.GetArrayLength() > 0 &&
                                    !commands.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.String && c.GetString()!.TrimStart('/') == "usage");
                                break;
                            case "assistant":
                                unsupported = msg.Get("message").Str("model") is { } model && model != "<synthetic>";
                                break;
                            case "result":
                                unsupported = msg.Num("num_turns") > 0;
                                finished = true;
                                break;
                        }
                    }
                }
            }
            finally
            {
                // 결과까지 받았으면 스스로 끝날 시간을 주고, 아니면 하위 프로세스까지 바로 종료한다
                try { if (!finished || !p.WaitForExit(Math.Min(1000, Left()))) p.Kill(true); } catch { }
            }
        }
        catch { }
        return windows;
    }

    /// <summary>
    /// 형식: https://code.claude.com/docs/en/agent-sdk/typescript#sdkusagereport (실험적이라 바뀔 수 있음).
    /// 한도를 읽지 못했으면 null, 한도가 없는 계정이면 빈 목록
    /// </summary>
    static List<LimitWindow>? ParseClaudeUsage(JsonElement report)
    {
        var limits = report.Get("rate_limits").Get("limits");
        if (limits.ValueKind != JsonValueKind.Array) return null;
        var windows = new List<LimitWindow>();
        foreach (var l in limits.EnumerateArray())
        {
            if (l.Str("kind") is not { } kind || l.Num("percent") is not { } used || !double.IsFinite(used)) continue;
            var name = l.Str("group") switch { "session" => "5시간", "weekly" => "주간", _ => kind };
            // 특정 모델만의 한도는 상태줄 값과 같은 "주간 (Opus)" 형태로 쓴다
            if (l.Get("scope") is { ValueKind: JsonValueKind.Object } scope) name += $" ({ScopeLabel(scope) ?? kind})";
            if (windows.Any(w => w.Name == name)) continue;
            windows.Add(new LimitWindow(name, Math.Clamp(1 - used / 100, 0, 1), FromEpochOrIso(l.Get("resets_at"))));
        }
        return windows;
    }

    static string? ScopeLabel(JsonElement scope)
    {
        foreach (var key in new[] { "display_name", "label", "name" })
            if (scope.Str(key) is { } s) return s;
        return scope.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .Where(p => p.Value.ValueKind == JsonValueKind.Object).Select(p => ScopeLabel(p.Value)).FirstOrDefault(s => s != null);
    }

    static JsonArray ToJson(List<LimitWindow> windows)
    {
        var list = new JsonArray();
        foreach (var w in windows)
            list.Add((JsonNode)new JsonObject
            {
                ["name"] = w.Name,
                ["remaining"] = w.LastRemaining,
                ["resetsAt"] = w.ResetsAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            });
        return list;
    }

    static List<LimitWindow>? FromJson(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array) return null;
        var windows = new List<LimitWindow>();
        foreach (var w in list.EnumerateArray())
        {
            if (w.Str("name") is not { } name || w.Num("remaining") is not { } r || !(r is >= 0 and <= 1)) return null;
            windows.Add(new LimitWindow(name, r, Parsers.Date(w.Get("resetsAt"))));
        }
        return windows;
    }

    /// <summary>임시 파일에 쓴 뒤 이름을 바꿔, 읽는 쪽이 반쯤 쓴 파일을 보지 않게 한다</summary>
    static void WriteJson(string file, JsonNode json)
    {
        var tmp = $"{file}.{Environment.ProcessId}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(tmp, json.ToJsonString(), new UTF8Encoding(false));
            File.Move(tmp, file, true);
        }
        catch { try { File.Delete(tmp); } catch { } }
    }
}
