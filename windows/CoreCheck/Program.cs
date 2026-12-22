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
Console.Write(Dump.Text());
return 0;
