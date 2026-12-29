using System.Text;

namespace AgentUsage.Core;

/// <summary>확인용: 기간별 집계와 남은 한도를 텍스트로 (macOS 버전 --dump 와 같은 형식)</summary>
public static class Dump
{
    public static string Text()
    {
        var sb = new StringBuilder();
        var claude = Task.Run(Limits.QueryClaude);
        var scanner = new LogScanner();
        var recs = scanner.Scan(Period.Month.Start());
        foreach (var p in PeriodInfo.All)
        {
            var start = p.Start();
            sb.AppendLine($"[{p.Label()}]");
            foreach (var a in AgentInfo.All)
            {
                var s = new AgentSummary(a);
                foreach (var r in recs) if (r.Agent == a && r.Date >= start) s.Add(r);
                sb.AppendLine($"  {a.Name()}: total={s.Total} in={s.Input} out={s.Output} cr={s.CacheRead} cw={s.CacheWrite} req={s.Requests} sessions={s.Sessions.Count}");
            }
        }
        var lim = new (Agent, List<LimitGroup>?)[]
        {
            (Agent.Claude, Limits.Claude(claude.Result ?? Limits.LoadClaudeLive())),
            (Agent.Codex, Limits.Codex(scanner.CodexLogs)),
            (Agent.Gemini, Limits.Antigravity()),
        };
        sb.AppendLine("[남은 한도]");
        foreach (var (a, groups) in lim)
        {
            if (groups == null) { sb.AppendLine($"  {a.Name()}: 정보 없음"); continue; }
            foreach (var g in groups)
            {
                if (g.Notice is { } notice) sb.AppendLine($"  {a.Name()}{(g.Label != null ? " / " + g.Label : "")}: {notice}");
                foreach (var w in g.Windows)
                    sb.AppendLine($"  {a.Name()}{(g.Label != null ? " / " + g.Label : "")} {w.Name}: {w.Percent}% 남음, 초기화 {(w.ResetsAt is { } r ? Fmt.Until(r) : "-")}");
            }
        }
        return sb.ToString();
    }
}
