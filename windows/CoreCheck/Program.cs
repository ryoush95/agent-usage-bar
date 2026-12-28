using AgentUsage.Core;

// dotnet run -- [--dump | --statusline | --register <exe경로>]
if (args.Contains("--statusline")) return StatusLine.Run();
if (args.Length >= 2 && args[0] == "--register")
{
    var cmd = ClaudeSetup.CommandFor(args[1]);
    Console.WriteLine($"before={ClaudeSetup.Current(cmd)}");
    Console.WriteLine($"backup={ClaudeSetup.Register(cmd) ?? "(없음)"}");
    Console.WriteLine($"after={ClaudeSetup.Current(cmd)}");
    return 0;
}
// 업데이트 확인용: --update <zip주소> <sha256:...> <앱폴더> → 받아서 확인하고 앱폴더의 파일을 교체
if (args.Length == 4 && args[0] == "--update")
{
    try
    {
        UpdateInstaller.EnsureWritable(args[3]);
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var staged = await UpdateInstaller.DownloadAsync(http, args[1], args[2], null);
        UpdateInstaller.Replace(staged, args[3]);
        UpdateInstaller.DeleteBackup(args[3]);
        await UpdateInstaller.CleanupAsync(args[3]);
        Console.WriteLine("ok");
        return 0;
    }
    catch (Exception e) { Console.WriteLine($"{e.GetType().Name}: {e.Message}"); return 1; }
}
Console.Write(Dump.Text());
return 0;
