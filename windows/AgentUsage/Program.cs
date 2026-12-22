using System.Runtime.InteropServices;
using AgentUsage.Core;
using AgentUsage.UI;

namespace AgentUsage;

static class Program
{
    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(int pid);

    [STAThread]
    static int Main(string[] args)
    {
        // 터미널 확인용: AgentUsage.exe --dump → 기간별 집계를 출력하고 종료
        if (args.Contains("--dump"))
        {
            AttachConsole(-1);
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.Write(Dump.Text());
            return 0;
        }

        // 업데이트: 임시 폴더에 받은 새 버전이 원래 폴더의 파일을 교체한다
        if (args.Length == 3 && args[0] == "--install" && int.TryParse(args[2], out var oldPid))
            return Updater.RunInstaller(args[1], oldPid);

        using var mutex = new Mutex(true, @"Local\AgentUsage.SingleInstance", out var first);
        if (!first) return 0;   // 이미 실행 중

        _ = Task.Run(() => UpdateInstaller.CleanupAsync(AppContext.BaseDirectory));
        ApplicationConfiguration.Initialize();
        var ui = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(ui);
        Application.Run(new TrayApp(ui));
        return 0;
    }
}
