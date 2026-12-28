namespace AgentUsage.Core;

/// <summary>Codex 세션 로그 파일 하나</summary>
public sealed record CodexLog(string Path, DateTime MTime, long Size);

/// <summary>로그 폴더를 훑어 기록을 모은다. 파일별로 (수정시각, 크기)를 캐시해 바뀐 파일만 다시 읽는다.</summary>
public sealed class LogScanner
{
    sealed record Cached(DateTime MTime, long Size, List<UsageRecord> Records);
    sealed record Source(Agent Agent, string[] Roots, string Ext, string? PathMustContain, Func<string, List<UsageRecord>> Parse);

    readonly Dictionary<string, Cached> cache = new();
    public HashSet<Agent> FoundAgents { get; private set; } = new();
    /// <summary>Codex 세션 로그, 최근에 바뀐 순서 (한도 정보를 읽는 데 쓴다)</summary>
    public List<CodexLog> CodexLogs { get; private set; } = new();

    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    static IEnumerable<Source> Sources()
    {
        var home = Home;
        var claudeRoots = new List<string>
        {
            Path.Combine(home, ".claude", "projects"),
            Path.Combine(home, ".config", "claude", "projects"),
        };
        if (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } dirs)
            claudeRoots.AddRange(dirs.Split(',').Select(d => Path.Combine(d.Trim(), "projects")));

        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } ch ? ch : Path.Combine(home, ".codex");
        var sep = Path.DirectorySeparatorChar;

        yield return new Source(Agent.Claude, claudeRoots.ToArray(), ".jsonl", null, Parsers.Claude);
        yield return new Source(Agent.Codex, new[] { Path.Combine(codexHome, "sessions") }, ".jsonl", null, Parsers.Codex);
        yield return new Source(Agent.Gemini, new[] { Path.Combine(home, ".gemini", "tmp") }, ".json",
            $"{sep}chats{sep}", Parsers.Gemini);
        yield return new Source(Agent.Gemini, new[]
        {
            Path.Combine(home, ".gemini", "antigravity-cli", "conversations"),
            Path.Combine(home, ".gemini", "antigravity", "conversations"),
        }, ".db", null, Parsers.Antigravity);
    }

    static IEnumerable<string> Files(string root, string ext)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        try { return Directory.EnumerateFiles(root, "*" + ext, opts).Where(p => p.EndsWith(ext, StringComparison.Ordinal)).ToList(); }
        catch { return Array.Empty<string>(); }
    }

    public List<UsageRecord> Scan(DateTime since)
    {
        var all = new List<UsageRecord>();
        var seenPaths = new HashSet<string>();
        var found = new HashSet<Agent>();
        var codex = new List<CodexLog>();

        foreach (var src in Sources())
        {
            foreach (var root in src.Roots)
            {
                if (!Directory.Exists(root)) continue;
                found.Add(src.Agent);
                foreach (var path in Files(root, src.Ext))
                {
                    if (src.PathMustContain is { } must && !path.Contains(must, StringComparison.Ordinal)) continue;
                    FileInfo fi;
                    try { fi = new FileInfo(path); if (!fi.Exists) continue; } catch { continue; }
                    var mtime = fi.LastWriteTime;
                    var size = fi.Length;
                    // SQLite WAL 모드: 새 내용이 먼저 -wal 파일에 쌓이므로 함께 본다
                    if (src.Ext == ".db")
                    {
                        var w = new FileInfo(path + "-wal");
                        if (w.Exists)
                        {
                            if (w.LastWriteTime > mtime) mtime = w.LastWriteTime;
                            size += w.Length;
                        }
                    }
                    if (mtime < since) continue;
                    if (!seenPaths.Add(path)) continue;
                    if (src.Agent == Agent.Codex) codex.Add(new CodexLog(path, mtime, size));
                    if (cache.TryGetValue(path, out var c) && c.MTime == mtime && c.Size == size)
                        all.AddRange(c.Records);
                    else
                    {
                        try
                        {
                            var recs = src.Parse(path);
                            cache[path] = new Cached(mtime, size, recs);
                            all.AddRange(recs);
                        }
                        catch
                        {
                            // 잠깐 잠긴 파일: 지난 기록을 그대로 쓰고 다음 갱신 때 다시 읽는다
                            if (c != null) all.AddRange(c.Records);
                        }
                    }
                }
            }
        }
        foreach (var k in cache.Keys.Where(k => !seenPaths.Contains(k)).ToList()) cache.Remove(k);
        FoundAgents = found;
        CodexLogs = codex.OrderByDescending(l => l.MTime).ToList();

        // 재개(resume)된 세션 등으로 같은 응답이 중복 기록된 경우 제거
        var seenKeys = new HashSet<string>();
        return all.Where(r => r.Date >= since && (r.DedupKey == null || seenKeys.Add(r.DedupKey))).ToList();
    }
}
