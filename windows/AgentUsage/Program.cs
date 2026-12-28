using System.Runtime.InteropServices;
using AgentUsage.Core;
using AgentUsage.UI;

namespace AgentUsage;

static class Program
{
    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(int pid);

    /// <summary>단일 실행 뮤텍스를 얻는다. 다른 인스턴스가 있으면 waitMs 동안 기다려 보고 null</summary>
    internal static Mutex? AcquireInstance(int waitMs)
    {
        for (var until = Environment.TickCount64 + waitMs; ; Thread.Sleep(200))
        {
            var m = new Mutex(true, @"Local\AgentUsage.SingleInstance", out var first);
            if (first) return m;
            m.Dispose();
            if (Environment.TickCount64 >= until) return null;
        }
    }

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

        var updated = args.Length == 2 && args[0] == "--updated" ? args[1] : null;

        // 업데이트 직후에는 설치 과정이 뮤텍스를 놓을 때까지 잠깐 기다린다
        using var instance = AcquireInstance(updated != null ? 10_000 : 0);
        if (instance == null) return updated != null ? 1 : 0;   // 이미 실행 중
        // 뮤텍스를 얻은 뒤에 확인해야 그사이 시작된 설치를 놓치지 않는다. 설치가 끝나면 새 버전이 뜬다
        if (updated == null && Updater.IsInstalling) return 0;

        ApplicationConfiguration.Initialize();
        var ui = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(ui);
        var app = new TrayApp(ui);
        // 메시지 루프가 돌기 시작하면 정상 실행된 것이다. 그때 설치 과정에 알린다 (이전 파일은 설치 과정이 지운다).
        ui.Post(_ =>
        {
            if (updated != null) Updater.ConfirmStarted(updated);
            Task.Run(() => UpdateInstaller.CleanupAsync(AppContext.BaseDirectory));
        }, null);
        Application.Run(app);
        return 0;
    }
}
