using System.Globalization;

namespace AgentUsage.Core;

public enum Agent { Claude, Codex, Gemini }

public static class AgentInfo
{
    public static readonly Agent[] All = { Agent.Claude, Agent.Codex, Agent.Gemini };

    public static string Name(this Agent a) => a switch
    {
        Agent.Claude => "Claude Code",
        Agent.Codex => "Codex CLI",
        _ => "Gemini",
    };

    /// <summary>막대·범례 색 (RGB)</summary>
    public static (int R, int G, int B) Rgb(this Agent a) => a switch
    {
        Agent.Claude => (217, 120, 87),
        Agent.Codex => (51, 158, 133),
        _ => (77, 128, 242),
    };

    /// <summary>로그가 쌓이는 위치 (안내용)</summary>
    public static string LogHint(this Agent a) => a switch
    {
        Agent.Claude => @"%USERPROFILE%\.claude\projects",
        Agent.Codex => @"%USERPROFILE%\.codex\sessions",
        _ => @"%USERPROFILE%\.gemini\antigravity-cli",
    };
}

/// <summary>모델 호출 1회 분량의 토큰 사용 기록 (에이전트별 형식을 하나로 정규화)</summary>
public sealed record UsageRecord(
    Agent Agent,
    DateTime Date,          // 로컬 시각
    string Model,
    string Session,
    long Input,             // 캐시되지 않은 입력
    long Output,            // 출력 (추론 포함)
    long CacheRead,
    long CacheWrite,
    long Reasoning,         // 참고용, 합계에 더하지 않음
    string? DedupKey)
{
    public long Total => Input + Output + CacheRead + CacheWrite;
}

public enum Period { Today, Week, Month }

public static class PeriodInfo
{
    public static readonly Period[] All = { Period.Today, Period.Week, Period.Month };

    public static string Label(this Period p) => p switch
    {
        Period.Today => "오늘",
        Period.Week => "7일",
        _ => "30일",
    };

    public static DateTime Start(this Period p, DateTime? now = null)
    {
        var today = (now ?? DateTime.Now).Date;
        return p switch
        {
            Period.Today => today,
            Period.Week => today.AddDays(-6),
            _ => today.AddDays(-29),
        };
    }

    /// <summary>차트 막대 단위가 시간이면 true, 하루면 false</summary>
    public static bool HourlyBuckets(this Period p) => p == Period.Today;

    public static DateTime BucketStart(this Period p, DateTime d) =>
        p.HourlyBuckets() ? new DateTime(d.Year, d.Month, d.Day, d.Hour, 0, 0) : d.Date;
}

public sealed class AgentSummary
{
    public AgentSummary(Agent agent) { Agent = agent; }
    public Agent Agent { get; }
    public long Input, Output, CacheRead, CacheWrite, Reasoning;
    public int Requests;
    public readonly HashSet<string> Sessions = new();
    public readonly Dictionary<string, long> Models = new();

    public long Total => Input + Output + CacheRead + CacheWrite;

    public IEnumerable<(string Model, long Tokens)> TopModels =>
        Models.OrderByDescending(kv => kv.Value).Take(3).Select(kv => (kv.Key, kv.Value));

    public void Add(UsageRecord r)
    {
        Input += r.Input; Output += r.Output;
        CacheRead += r.CacheRead; CacheWrite += r.CacheWrite;
        Reasoning += r.Reasoning;
        Requests++;
        Sessions.Add(r.Session);
        Models[r.Model] = Models.GetValueOrDefault(r.Model) + r.Total;
    }
}

public static class Fmt
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    public static readonly CultureInfo Ko = new("ko-KR");

    public static string Tokens(long n) => n switch
    {
        >= 1_000_000_000 => (n / 1e9).ToString("0.00", Inv) + "B",
        >= 1_000_000 => (n / 1e6).ToString("0.0", Inv) + "M",
        >= 1_000 => (n / 1e3).ToString("0.0", Inv) + "K",
        _ => n.ToString(Inv),
    };

    /// <summary>초기화까지 남은 시간 (예: "4시간 18분", "6일 3시간")</summary>
    public static string Until(DateTime date)
    {
        if (date <= DateTime.Now) return "초기화됨";
        var mins = (int)((date - DateTime.Now).TotalMinutes);
        if (mins <= 0) return "곧 초기화";
        int d = mins / 1440, h = mins % 1440 / 60, m = mins % 60;
        if (d > 0) return h > 0 ? $"{d}일 {h}시간" : $"{d}일";
        if (h > 0) return $"{h}시간 {m}분";
        return $"{m}분";
    }

    public static string DateTimeText(DateTime d) => d.ToString("M월 d일 (ddd) HH:mm", Ko);
    public static string Time(DateTime d) => d.ToString("HH:mm:ss", Inv);
}
