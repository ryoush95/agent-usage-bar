using Microsoft.Win32;

namespace AgentUsage.UI;

/// <summary>로그인 시 실행 (현재 사용자 Run 레지스트리)</summary>
static class Startup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "AgentUsage";

    static string ExePath => Environment.ProcessPath ?? Application.ExecutablePath;

    public static bool IsOn
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                return k?.GetValue(Name) is string v && v.Contains(ExePath, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }

    public static bool Set(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) k.SetValue(Name, $"\"{ExePath}\"");
            else k.DeleteValue(Name, false);
            return true;
        }
        catch { return false; }
    }
}
