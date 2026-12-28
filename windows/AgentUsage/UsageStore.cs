using AgentUsage.Core;

namespace AgentUsage.UI;

/// <summary>로그를 5분마다 다시 읽고, 상태줄이 Claude 한도 파일을 바꾸면 바로 다시 읽는다</summary>
sealed class UsageStore : IDisposable
{
    public List<UsageRecord> Records { get; private set; } = new();
    public HashSet<Agent> Installed { get; private set; } = new();
    public Dictionary<Agent, List<LimitGroup>> Limits { get; private set; } = new();
    public DateTime? LastUpdated { get; private set; }
    public bool IsLoading { get; private set; }
    public event Action? Changed;

    readonly LogScanner scanner = new();
    readonly SynchronizationContext ui;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 300_000 };
    readonly System.Windows.Forms.Timer debounce = new() { Interval = 300 };
    FileSystemWatcher? watcher;

    public UsageStore(SynchronizationContext ui)
    {
        this.ui = ui;
        timer.Tick += (_, _) => Refresh();
        timer.Start();
        debounce.Tick += (_, _) =>
        {
            debounce.Stop();
            var lim = new Dictionary<Agent, List<LimitGroup>>(Limits);
            if (Core.Limits.Claude() is { } c) lim[Agent.Claude] = c; else lim.Remove(Agent.Claude);
            Limits = lim;
            Changed?.Invoke();
        };
        WatchClaudeLimits();
        Refresh();
    }

    void WatchClaudeLimits()
    {
        try
        {
            Directory.CreateDirectory(Core.Limits.ClaudeDir);
            watcher = new FileSystemWatcher(Core.Limits.ClaudeDir, "rate-limits.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            // 같은 순간 여러 번 오는 이벤트를 한 번으로 묶는다
            void Poke(object? s, FileSystemEventArgs e) => ui.Post(_ => { debounce.Stop(); debounce.Start(); }, null);
            watcher.Changed += Poke;
            watcher.Created += Poke;
            watcher.Renamed += (s, e) => Poke(s, e);
            watcher.EnableRaisingEvents = true;
        }
        catch { watcher = null; }
    }

    public void Refresh()
    {
        if (IsLoading) return;
        IsLoading = true;
        Changed?.Invoke();
        var since = Period.Month.Start();
        Task.Run(() =>
        {
            List<UsageRecord>? recs = null;
            HashSet<Agent>? found = null;
            var lim = new Dictionary<Agent, List<LimitGroup>>();
            try
            {
                recs = scanner.Scan(since);
                found = scanner.FoundAgents;
                // 둘 다 외부 명령을 기다리므로 함께 실행한다
                var codex = Task.Run(() => Core.Limits.Codex(scanner.CodexLogs));
                if (Core.Limits.Antigravity() is { } g) lim[Agent.Gemini] = g;
                if (codex.Result is { } x) lim[Agent.Codex] = x;
            }
            catch { }
            ui.Post(_ =>
            {
                if (recs != null)
                {
                    Records = recs;
                    Installed = found ?? new();
                    // agy 응답을 기다리는 사이 상태줄이 새 값을 저장했을 수 있어 적용하는 순간에 읽는다
                    if (Core.Limits.Claude() is { } c) lim[Agent.Claude] = c;
                    Limits = lim;
                    LastUpdated = DateTime.Now;
                }
                IsLoading = false;
                Changed?.Invoke();
            }, null);
        });
    }

    IEnumerable<UsageRecord> InPeriod(Period p)
    {
        var start = p.Start();
        return Records.Where(r => r.Date >= start);
    }

    public long Total(Period p) => InPeriod(p).Sum(r => r.Total);

    public List<AgentSummary> Summaries(Period p)
    {
        var map = AgentInfo.All.ToDictionary(a => a, a => new AgentSummary(a));
        foreach (var r in InPeriod(p)) map[r.Agent].Add(r);
        return AgentInfo.All.Select(a => map[a]).ToList();
    }

    /// <summary>막대 구간 시작 시각 → 에이전트 순서(Claude Code, Codex, Gemini)대로의 토큰 수</summary>
    public Dictionary<DateTime, long[]> Chart(Period p)
    {
        var sums = new Dictionary<DateTime, long[]>();
        foreach (var r in InPeriod(p))
        {
            var b = p.BucketStart(r.Date);
            if (!sums.TryGetValue(b, out var arr)) sums[b] = arr = new long[AgentInfo.All.Length];
            arr[(int)r.Agent] += r.Total;
        }
        return sums;
    }

    public void Dispose()
    {
        timer.Dispose();
        debounce.Dispose();
        watcher?.Dispose();
    }
}
