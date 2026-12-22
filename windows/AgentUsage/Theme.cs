using Microsoft.Win32;

namespace AgentUsage.UI;

/// <summary>Windows 앱 모드(라이트/다크)에 맞춘 패널 색</summary>
sealed record Theme(
    bool Dark,
    Color Bg, Color Card, Color CardBorder, Color Inner, Color Track, Color Hairline,
    Color Text, Color Secondary, Color Tertiary, Color Tip, Color Accent, Color Selected)
{
    public static readonly Color Red = Color.FromArgb(229, 72, 77);
    public static readonly Color Orange = Color.FromArgb(232, 140, 40);
    public static readonly Color Green = Color.FromArgb(52, 168, 83);
    public static readonly Color BrandNavy = Color.FromArgb(14, 21, 51);
    public static readonly Color BrandPurple = Color.FromArgb(61, 29, 107);

    static readonly Theme Light = new(false,
        Bg: Color.FromArgb(243, 243, 243), Card: Color.White, CardBorder: Color.FromArgb(226, 226, 228),
        Inner: Color.FromArgb(244, 244, 246), Track: Color.FromArgb(228, 228, 231), Hairline: Color.FromArgb(234, 234, 236),
        Text: Color.FromArgb(26, 26, 28), Secondary: Color.FromArgb(104, 104, 110), Tertiary: Color.FromArgb(150, 150, 156),
        Tip: Color.White, Accent: Color.FromArgb(0, 95, 204), Selected: Color.White);

    static readonly Theme DarkTheme = new(true,
        Bg: Color.FromArgb(32, 32, 35), Card: Color.FromArgb(43, 43, 47), CardBorder: Color.FromArgb(58, 58, 63),
        Inner: Color.FromArgb(39, 39, 43), Track: Color.FromArgb(64, 64, 70), Hairline: Color.FromArgb(52, 52, 57),
        Text: Color.FromArgb(242, 242, 244), Secondary: Color.FromArgb(170, 170, 176), Tertiary: Color.FromArgb(120, 120, 127),
        Tip: Color.FromArgb(48, 50, 56), Accent: Color.FromArgb(96, 160, 255), Selected: Color.FromArgb(70, 70, 77));

    public static Theme Current()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (k?.GetValue("AppsUseLightTheme") is int v && v == 0) return DarkTheme;
        }
        catch { }
        return Light;
    }

    public static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
}
