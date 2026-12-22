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

        using var mutex = new Mutex(true, @"Local\AgentUsage.SingleInstance", out var first);
        if (!first) return 0;   // 이미 실행 중

        ApplicationConfiguration.Initialize();
        var ui = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(ui);
        Application.Run(new TrayApp(ui));
        return 0;
    }
}
