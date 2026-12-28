using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentUsage.Core;

/// <summary>
/// Claude Code 상태줄 명령: stdin으로 받은 세션 정보에서 rate_limits를
/// ~/.claude/agent-usage/rate-limits.json (CLAUDE_CONFIG_DIR이 있으면 그 폴더)에 저장하고(트레이 앱이 읽음) 한 줄 상태를 출력한다.
/// </summary>
public static class StatusLine
{
    public static int Run()
    {
        string input;
        using (var stdin = Console.OpenStandardInput())
        using (var sr = new StreamReader(stdin, new UTF8Encoding(false)))
            input = sr.ReadToEnd();
        var line = Process(input, Limits.ClaudeDir);
        if (line != null)
        {
            using var stdout = Console.OpenStandardOutput();
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            stdout.Write(bytes, 0, bytes.Length);
        }
        return 0;
    }

    static double? Num(JsonNode? n, string key)
    {
        try { return n is JsonObject o && o[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null; }
        catch { return null; }
    }

    public static string? Process(string input, string dir)
    {
        JsonObject obj;
        try { if (JsonNode.Parse(input) is JsonObject o) obj = o; else return null; }
        catch { return null; }

        var parts = new List<string>();
        if (obj["model"] is JsonObject mo && mo["display_name"] is JsonValue mv && mv.TryGetValue<string>(out var model)) parts.Add(model);

        if (obj["rate_limits"] is JsonObject rl && rl.Count > 0)
        {
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "rate-limits.json");
            // Claude Code 창마다 마지막으로 받은 값을 들고 있어서, 쉬고 있던 창이 오래된 값을 보낼 수 있다.
            // 같은 구간(초기화 시각 같음)에서는 사용률이 줄지 않으므로 더 큰 값을, 더 나중 구간이면 새 값을 남긴다.
            // 여러 창이 동시에 실행돼도 서로 덮어쓰지 않게 읽기부터 저장까지 한 번에 하나만 한다.
            using var mutex = new Mutex(false, @"Local\AgentUsage.RateLimits");
            bool locked;
            try { locked = mutex.WaitOne(2000); } catch (AbandonedMutexException) { locked = true; }
            JsonObject merged;
            try { merged = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? new(); } catch { merged = new(); }
            foreach (var (key, newNode) in rl.ToList())
            {
                var oldNode = merged[key];
                double? newReset = Num(newNode, "resets_at"), oldReset = Num(oldNode, "resets_at");
                if (newReset == null || oldReset == null ||
                    newReset > oldReset ||
                    (newReset == oldReset && (Num(newNode, "used_percentage") ?? 0) >= (Num(oldNode, "used_percentage") ?? 0)))
                    merged[key] = newNode?.DeepClone();
            }
            var sorted = new JsonObject();
            foreach (var kv in merged.OrderBy(kv => kv.Key, StringComparer.Ordinal)) sorted[kv.Key] = kv.Value?.DeepClone();
            if (locked)
            {
                try
                {
                    var tmp = file + ".tmp";
                    File.WriteAllText(tmp, sorted.ToJsonString(), new UTF8Encoding(false));
                    File.Move(tmp, file, true);
                }
                catch { }
                finally { mutex.ReleaseMutex(); }
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            var left = new List<string>();
            foreach (var (key, label) in new[] { ("five_hour", "5h"), ("seven_day", "7d") })
            {
                if (Num(sorted[key], "used_percentage") is not { } used) continue;
                // 초기화 시각이 지났으면 다시 100%
                if (Num(sorted[key], "resets_at") is { } reset && reset < now) { left.Add($"{label} 100%"); continue; }
                left.Add($"{label} {Math.Max(0, 100 - (int)Math.Round(used, MidpointRounding.AwayFromZero))}%");
            }
            if (left.Count > 0) parts.Add(string.Join(" · ", left) + " 남음");
        }
        return string.Join(" | ", parts);
    }
}

/// <summary>Claude Code의 settings.json 에 상태줄 명령을 등록한다 (기존 파일은 백업)</summary>
public static class ClaudeSetup
{
    public static string SettingsFile => Path.Combine(Limits.ClaudeHome, "settings.json");

    /// <summary>Git Bash·cmd 어디서 실행돼도 되도록 슬래시 경로를 따옴표로 감싼다</summary>
    public static string CommandFor(string exePath) => $"\"{exePath.Replace('\\', '/')}\"";

    public enum State { NotSet, Ours, Other }

    static readonly JsonDocumentOptions ReadOpts = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    // 따옴표·한글을 \u 로 바꾸지 않고 그대로 쓴다
    static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static State Current(string command)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(SettingsFile), documentOptions: ReadOpts) is not JsonObject o || o["statusLine"] is not JsonObject sl) return State.NotSet;
            var cmd = sl["command"]?.GetValue<string>();
            return cmd == command ? State.Ours : State.Other;
        }
        catch { return State.NotSet; }
    }

    /// <summary>등록하고 백업 파일 경로를 돌려준다 (원래 파일이 없으면 null)</summary>
    public static string? Register(string command)
    {
        var file = SettingsFile;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        JsonObject root = new();
        string? backup = null;
        if (File.Exists(file))
        {
            var text = File.ReadAllText(file);
            // 읽을 수 없는 설정 파일은 건드리지 않는다
            root = JsonNode.Parse(text, documentOptions: ReadOpts) as JsonObject
                ?? throw new InvalidDataException("settings.json 형식을 읽을 수 없습니다.");
            backup = $"{file}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(file, backup, true);
        }
        root["statusLine"] = new JsonObject { ["type"] = "command", ["command"] = command };
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(WriteOpts) + "\n", new UTF8Encoding(false));
        File.Move(tmp, file, true);
        return backup;
    }
}
