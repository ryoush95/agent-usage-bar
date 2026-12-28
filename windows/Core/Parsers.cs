using System.Globalization;
using System.Text.Json;

namespace AgentUsage.Core;

/// <summary>각 에이전트의 로컬 세션 로그를 UsageRecord로 변환</summary>
public static partial class Parsers
{
    public static DateTime? Date(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String) return null;
        return ParseDate(e.GetString());
    }

    public static DateTime? ParseDate(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var d) ? d.LocalDateTime : null;
    }

    public static JsonElement Get(this JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) ? v : default;

    public static string? Str(this JsonElement e, string key)
    {
        var v = e.Get(key);
        return v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    public static long Long(this JsonElement e, string key)
    {
        var v = e.Get(key);
        if (v.ValueKind != JsonValueKind.Number) return 0;
        return v.TryGetInt64(out var n) ? n : (long)v.GetDouble();
    }

    public static double? Num(this JsonElement e, string key)
    {
        var v = e.Get(key);
        return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    }

    static IEnumerable<JsonElement> JsonLines(string path, string mustContain)
    {
        // 읽지 못하면 예외를 그대로 올려 스캐너가 빈 기록으로 캐시하지 않게 한다
        foreach (var raw in ReadShared(path).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || !line.Contains(mustContain, StringComparison.Ordinal)) continue;
            JsonElement obj;
            try { using var doc = JsonDocument.Parse(line); obj = doc.RootElement.Clone(); }
            catch { continue; }
            yield return obj;
        }
    }

    /// <summary>에이전트가 쓰고 있는 파일도 읽을 수 있게 공유 모드로 연다</summary>
    public static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd();
    }

    // Claude Code — ~/.claude/projects/<프로젝트>/<세션>.jsonl
    public static List<UsageRecord> Claude(string path)
    {
        var outList = new List<UsageRecord>();
        var fileSession = Path.GetFileNameWithoutExtension(path);
        foreach (var obj in JsonLines(path, "\"usage\""))
        {
            if (obj.Str("type") != "assistant") continue;
            var msg = obj.Get("message");
            var u = msg.Get("usage");
            if (u.ValueKind != JsonValueKind.Object) continue;
            if (Date(obj.Get("timestamp")) is not { } date) continue;
            var model = msg.Str("model") ?? "unknown";
            if (model == "<synthetic>") continue;
            var id = msg.Str("id");
            outList.Add(new UsageRecord(
                Agent.Claude, date, model,
                obj.Str("sessionId") ?? fileSession,
                u.Long("input_tokens"),
                u.Long("output_tokens"),
                u.Long("cache_read_input_tokens"),
                u.Long("cache_creation_input_tokens"),
                u.Get("output_tokens_details").Long("thinking_tokens"),
                id == null ? null : $"c:{id}:{obj.Str("requestId") ?? ""}"));
        }
        return outList;
    }

    // Codex CLI — ~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl
    // token_count 이벤트의 누적값(total_token_usage) 차이로 호출별 사용량을 계산
    static readonly string[] CodexFields = { "input_tokens", "cached_input_tokens", "output_tokens", "reasoning_output_tokens" };

    public static List<UsageRecord> Codex(string path)
    {
        var outList = new List<UsageRecord>();
        var model = "unknown";
        var session = Path.GetFileNameWithoutExtension(path);
        long[]? prev = null;

        foreach (var obj in JsonLines(path, "\"type\""))
        {
            var payload = obj.Get("payload");
            switch (obj.Str("type"))
            {
                case "session_meta":
                    session = payload.Str("id") ?? session;
                    model = payload.Str("model") ?? model;
                    break;
                case "turn_context":
                    model = payload.Str("model") ?? model;
                    break;
                case "event_msg" when payload.Str("type") == "token_count":
                    var info = payload.Get("info");
                    if (info.ValueKind != JsonValueKind.Object) break;
                    if (Date(obj.Get("timestamp")) is not { } date) break;
                    long[] delta;
                    var total = info.Get("total_token_usage");
                    var last = info.Get("last_token_usage");
                    if (total.ValueKind == JsonValueKind.Object)
                    {
                        var cur = CodexFields.Select(f => total.Long(f)).ToArray();
                        delta = prev == null ? cur : cur.Select((v, i) => v - prev[i]).ToArray();
                        prev = cur;
                    }
                    else if (last.ValueKind == JsonValueKind.Object)
                        delta = CodexFields.Select(f => last.Long(f)).ToArray();
                    else break;
                    var cached = Math.Max(0, delta[1]);
                    var input = Math.Max(0, delta[0] - cached);
                    var output = Math.Max(0, delta[2]);
                    if (input + cached + output <= 0) break;
                    outList.Add(new UsageRecord(Agent.Codex, date, model, session,
                        input, output, cached, 0, Math.Max(0, delta[3]), null));
                    break;
            }
        }
        return outList;
    }

    // 예전 Gemini CLI — ~/.gemini/tmp/<프로젝트해시>/chats/session-*.json
    public static List<UsageRecord> Gemini(string path)
    {
        var outList = new List<UsageRecord>();
        JsonElement obj;
        var text = ReadShared(path);
        try { using var doc = JsonDocument.Parse(text); obj = doc.RootElement.Clone(); }
        catch { return outList; }
        var messages = obj.Get("messages");
        if (messages.ValueKind != JsonValueKind.Array) return outList;
        var session = obj.Str("sessionId") ?? Path.GetFileNameWithoutExtension(path);
        foreach (var m in messages.EnumerateArray())
        {
            if (m.Str("type") != "gemini") continue;
            var t = m.Get("tokens");
            if (t.ValueKind != JsonValueKind.Object || Date(m.Get("timestamp")) is not { } date) continue;
            var cached = t.Long("cached");
            var thoughts = t.Long("thoughts");
            var id = m.Str("id");
            outList.Add(new UsageRecord(Agent.Gemini, date, m.Str("model") ?? "unknown", session,
                Math.Max(0, t.Long("input") - cached) + t.Long("tool"),
                t.Long("output") + thoughts,
                cached, 0, thoughts,
                id == null ? null : $"g:{session}:{id}"));
        }
        return outList;
    }
}
