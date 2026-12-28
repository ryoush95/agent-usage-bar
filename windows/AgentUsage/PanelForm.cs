using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using AgentUsage.Core;

namespace AgentUsage.UI;

/// <summary>
/// 트레이 아이콘을 누르면 뜨는 패널. macOS 메뉴바 패널과 같은 구성을 직접 그린다.
/// 좌표는 96 DPI 기준 논리 단위로 계산하고 그릴 때 화면 배율(K)을 곱한다.
/// </summary>
sealed class PanelForm : Form
{
    const float W = 360, Pad = 14, CardR = 10;
    const TextFormatFlags TF = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                               TextFormatFlags.PreserveGraphicsTranslateTransform;   // 스크롤 이동을 글자에도 적용

    readonly UsageStore store;
    readonly Updater updater;
    readonly Action registerClaude;
    readonly Action exitApp;
    Period period = Period.Today;
    Theme T = Theme.Current();

    readonly List<(RectangleF R, Action Act)> hits = new();
    readonly Dictionary<(float, bool, string), Font> fonts = new();
    float contentHeight = 600;
    Point anchor;           // 패널을 연 위치 (트레이 아이콘 근처)
    int scroll, maxScroll;  // 화면보다 긴 패널의 스크롤 위치 (픽셀)
    readonly System.Windows.Forms.Timer clock = new() { Interval = 30_000 };   // 열려 있는 동안 남은 시간 표시를 맞춘다
    bool dim;               // 로그가 없는 에이전트 카드는 흐리게

    // 차트 마우스 오버
    RectangleF chartPlot;
    int chartSlots;
    int? hoverSlot;
    Dictionary<DateTime, long[]> chartData = new();

    public DateTime LastHidden { get; private set; }

    public PanelForm(UsageStore store, Updater updater, Action registerClaude, Action exitApp)
    {
        this.exitApp = exitApp;
        this.store = store;
        this.updater = updater;
        this.registerClaude = registerClaude;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        KeyPreview = true;
        Text = "AgentUsage";
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        store.Changed += OnDataChanged;
        updater.Changed += OnDataChanged;
        clock.Tick += (_, _) => OnDataChanged();
    }

    void OnDataChanged() { if (Visible) Relayout(); }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x20000;   // CS_DROPSHADOW
            cp.ExStyle |= 0x80;         // WS_EX_TOOLWINDOW: Alt+Tab에 안 보이게
            return cp;
        }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hwnd);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Windows 11: 둥근 모서리 (Windows 10에서는 무시됨)
        var round = 2;
        try { DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int)); } catch { }
    }

    // MARK: 표시

    public void ShowNear(Point at)
    {
        anchor = at;
        scroll = 0;
        T = Theme.Current();
        BackColor = T.Bg;
        if (!IsHandleCreated) CreateHandle();
        Measure();
        Show();
        Relayout();   // 배율이 다른 모니터로 옮겨졌을 수 있어 크기와 위치를 다시 맞춘다
        clock.Start();
        // 트레이에서 연 창은 포커스를 못 받을 때가 있어, 바깥을 눌렀을 때 닫히도록 확실히 앞으로 가져온다
        SetForegroundWindow(Handle);
        Activate();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        HidePanel();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { HidePanel(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void HidePanel()
    {
        if (!Visible) return;
        hoverSlot = null;
        LastHidden = DateTime.Now;
        clock.Stop();
        Hide();
    }

    /// <summary>Alt+F4 등으로 닫아도 폼을 없애지 않고 숨긴다 (트레이에서 같은 폼을 다시 연다)</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HidePanel();
        }
        base.OnFormClosing(e);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ClearFonts();
        Relayout();
    }

    void Measure()
    {
        using (var g = CreateGraphics()) Render(g, false);
        // 화면보다 길면 화면 높이에 맞추고 나머지는 스크롤로 본다
        var wa = Screen.FromPoint(anchor).WorkingArea;
        var m = (int)(8 * K);
        var full = (int)Math.Ceiling(contentHeight * K);
        var size = new Size((int)Math.Ceiling(W * K), Math.Min(full, Math.Max(1, wa.Height - m * 2)));
        maxScroll = full - size.Height;
        scroll = Math.Clamp(scroll, 0, maxScroll);
        var x = Math.Max(wa.Left + m, Math.Min(anchor.X - size.Width / 2, wa.Right - size.Width - m));
        var y = Math.Max(wa.Top + m, Math.Min(anchor.Y - size.Height - m, wa.Bottom - size.Height - m));
        Bounds = new Rectangle(new Point(x, y), size);
    }

    void Relayout()
    {
        Measure();
        Invalidate();
    }

    // MARK: 그리기 도구

    float K => DeviceDpi / 96f;

    Font Fnt(float px, bool bold = false, string family = "Segoe UI")
    {
        var key = (px, bold, family);
        if (!fonts.TryGetValue(key, out var f))
            fonts[key] = f = new Font(family, px * K, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        return f;
    }

    void ClearFonts()
    {
        foreach (var f in fonts.Values) f.Dispose();
        fonts.Clear();
    }

    RectangleF Px(RectangleF r) => new(r.X * K, r.Y * K, r.Width * K, r.Height * K);

    SizeF MeasureText(Graphics g, string s, float px, bool bold = false, string family = "Segoe UI")
    {
        var sz = TextRenderer.MeasureText(g, s, Fnt(px, bold, family), Size.Empty, TF);
        return new SizeF(sz.Width / K, sz.Height / K);
    }

    Color C(Color c) => dim ? Theme.Mix(c, T.Card, 0.4f) : c;

    /// <summary>글자를 그리고 논리 폭을 돌려준다. right=true면 x가 오른쪽 끝</summary>
    float DrawText(Graphics g, bool draw, string s, float x, float y, float px, Color color,
                   bool bold = false, bool right = false, float maxW = 0, string family = "Segoe UI")
    {
        var sz = MeasureText(g, s, px, bold, family);
        var w = maxW > 0 ? Math.Min(sz.Width, maxW) : sz.Width;
        if (draw)
        {
            var left = right ? x - w : x;
            var flags = TF | (maxW > 0 ? TextFormatFlags.EndEllipsis : 0);
            var r = Px(new RectangleF(left, y, (maxW > 0 ? w : sz.Width) + 1, sz.Height + 1));
            TextRenderer.DrawText(g, s, Fnt(px, bold, family), Rectangle.Round(r), C(color), flags);
        }
        return w;
    }

    static GraphicsPath RoundPath(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        rad = Math.Min(rad, Math.Min(r.Width, r.Height) / 2);
        if (rad <= 0.1f) { p.AddRectangle(r); return p; }
        var d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    void Round(Graphics g, bool draw, RectangleF r, float rad, Color fill, Color? border = null, float borderW = 1)
    {
        if (!draw) return;
        using var path = RoundPath(Px(r), rad * K);
        using (var b = new SolidBrush(C(fill))) g.FillPath(b, path);
        if (border is { } bc)
        {
            using var pen = new Pen(C(bc), borderW * K);
            g.DrawPath(pen, path);
        }
    }

    void Hit(RectangleF r, Action a) => hits.Add((r, a));

    static Color Rgb((int R, int G, int B) c) => Color.FromArgb(c.R, c.G, c.B);

    /// <summary>링크처럼 보이는 글자 버튼</summary>
    float Link(Graphics g, bool draw, string s, float x, float y, float px, Action a, bool right = false, Color? color = null)
    {
        var w = DrawText(g, draw, s, x, y, px, color ?? T.Accent, bold: true, right: right);
        var left = right ? x - w : x;
        Hit(new RectangleF(left - 3, y - 3, w + 6, px + 8), a);
        return w;
    }

    // MARK: 그리기

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(T.Bg);
        g.TranslateTransform(0, -scroll);
        Render(g, true);
        g.ResetTransform();
        if (maxScroll > 0)
        {
            // 스크롤 위치 표시
            var h = (float)Height * Height / (Height + maxScroll);
            var y = (Height - h) * scroll / maxScroll;
            using var path = RoundPath(new RectangleF(Width - 5 * K, y + 2 * K, 3 * K, h - 4 * K), 1.5f * K);
            using var b = new SolidBrush(T.Tertiary);
            g.FillPath(b, path);
        }
    }

    string PeriodTitle => period switch
    {
        Period.Today => "오늘 사용량",
        Period.Week => "최근 7일 사용량",
        _ => "최근 30일 사용량",
    };

    void Render(Graphics g, bool draw)
    {
        hits.Clear();
        dim = false;
        var sums = store.Summaries(period);
        var grand = store.Total(period);
        float y = 12, x0 = Pad, cw = W - Pad * 2;

        // 상단 바: 앱 뱃지 + 제목 + 기간 선택 + 새로고침
        if (draw)
        {
            var badge = Px(new RectangleF(x0, y + 1, 22, 22));
            using var path = RoundPath(badge, 6 * K);
            using var br = new LinearGradientBrush(badge, Theme.BrandNavy, Theme.BrandPurple, 45f);
            g.FillPath(br, path);
        }
        DrawText(g, draw, "✦", x0 + 5.5f, y + 4, 12, Color.White, family: "Segoe UI Symbol");
        DrawText(g, draw, "AgentUsage", x0 + 30, y + 3.5f, 14.5f, T.Text, bold: true);

        float right = x0 + cw;
        // 새로고침
        var refresh = new RectangleF(right - 24, y, 24, 24);
        Round(g, draw, refresh, 12, T.Inner);
        DrawText(g, draw, "\uE72C", refresh.X + 6.5f, refresh.Y + 6.5f, 11, store.IsLoading ? T.Accent : T.Secondary, family: "Segoe MDL2 Assets");
        Hit(refresh, store.Refresh);

        // 기간 선택
        var labels = PeriodInfo.All.Select(p => (p, w: MeasureText(g, p.Label(), 12, true).Width + 16)).ToList();
        var segW = labels.Sum(l => l.w) + 4;
        var seg = new RectangleF(refresh.X - 8 - segW, y, segW, 24);
        Round(g, draw, seg, 8, T.Inner, T.Hairline);
        var sx = seg.X + 2;
        foreach (var (p, w) in labels)
        {
            var r = new RectangleF(sx, seg.Y + 2, w, 20);
            var sel = p == period;
            if (sel) Round(g, draw, r, 6, T.Selected, T.Dark ? null : T.Hairline);
            DrawText(g, draw, p.Label(), r.X + 8, r.Y + 3, 12, sel ? T.Text : T.Secondary, bold: sel);
            var target = p;
            Hit(r, () => { period = target; hoverSlot = null; Relayout(); });
            sx += w;
        }
        y += 34;

        // 요약 + 차트 카드
        y = HeroCard(g, draw, y, sums, grand) + 8;

        // 에이전트 카드
        foreach (var s in sums)
        {
            var h = AgentCard(g, false, y, s, grand);
            AgentCard(g, draw, y, s, grand, h);
            y += h + 7;
        }

        // 하단
        y += 1;
        if (draw) using (var b = new SolidBrush(T.Hairline)) g.FillRectangle(b, Px(new RectangleF(x0, y, cw, 1)));
        y += 9;

        // 로그인 시 실행
        var on = Startup.IsOn;
        var box = new RectangleF(x0, y + 1.5f, 14, 14);
        Round(g, draw, box, 3.5f, on ? T.Accent : T.Card, on ? null : T.Secondary);
        if (draw && on)
        {
            using var pen = new Pen(Color.White, 1.8f * K) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLines(pen, new[]
            {
                new PointF((box.X + 3.2f) * K, (box.Y + 7.2f) * K),
                new PointF((box.X + 6f) * K, (box.Y + 10f) * K),
                new PointF((box.X + 11f) * K, (box.Y + 4.2f) * K),
            });
        }
        var lw = DrawText(g, draw, "로그인 시 실행", box.Right + 6, y + 1, 12, T.Text);
        Hit(new RectangleF(box.X - 2, y - 2, lw + 26, 22), () => { Startup.Set(!Startup.IsOn); Invalidate(); });

        UpdateArea(g, draw, x0 + cw, y + 1);
        y += 23;

        var info = $"v{Updater.CurrentVersion}" + (store.LastUpdated is { } t ? $" · 갱신 {Fmt.Time(t)}" : "");
        DrawText(g, draw, info, x0, y, 11, T.Tertiary);
        Link(g, draw, "종료", x0 + cw, y, 11.5f, exitApp, right: true, color: T.Secondary);
        y += 18;

        contentHeight = y + 10;

        // 차트 말풍선은 맨 위에
        if (draw && hoverSlot is { } slot) Tooltip(g, slot);
    }

    float HeroCard(Graphics g, bool draw, float y, List<AgentSummary> sums, long grand)
    {
        float x0 = Pad, cw = W - Pad * 2, ix = x0 + 12, iw = cw - 24;
        var height = 10 + 52 + (grand > 0 ? 12 : 0) + 96 + 6;
        Round(g, draw, new RectangleF(x0, y, cw, height), CardR, T.Card, T.CardBorder, 0.75f);
        var cy = y + 10;

        DrawText(g, draw, PeriodTitle, ix, cy, 11.5f, T.Secondary);
        var tw = DrawText(g, draw, Fmt.Tokens(grand), ix, cy + 15, 27, T.Text, bold: true);
        DrawText(g, draw, "토큰", ix + tw + 4, cy + 30, 11.5f, T.Secondary);

        // 에이전트별 간단 범례
        for (var i = 0; i < sums.Count; i++)
        {
            var s = sums[i];
            var ly = cy + 2 + i * 16;
            var vw = Math.Max(44, DrawText(g, false, Fmt.Tokens(s.Total), 0, 0, 11.5f, T.Text, bold: true));
            DrawText(g, draw, Fmt.Tokens(s.Total), ix + iw, ly, 11.5f, T.Text, bold: true, right: true);
            var name = s.Agent == Agent.Claude ? "Claude" : s.Agent.Name();
            var nw = DrawText(g, draw, name, ix + iw - vw - 4, ly + 0.5f, 11, T.Secondary, right: true);
            var dotX = ix + iw - vw - 4 - nw - 10;
            if (draw) using (var b = new SolidBrush(Rgb(s.Agent.Rgb()))) g.FillEllipse(b, Px(new RectangleF(dotX, ly + 5, 6, 6)));
        }
        cy += 52;

        // 에이전트 비중 막대
        if (grand > 0)
        {
            var segs = sums.Where(s => s.Total > 0).ToList();
            var widths = ShareWidths(segs.Select(s => s.Total).ToList(), iw, 2, 4);
            var bx = ix;
            for (var i = 0; i < segs.Count; i++)
            {
                Round(g, draw, new RectangleF(bx, cy, widths[i], 4), 2, Rgb(segs[i].Agent.Rgb()));
                bx += widths[i] + 2;
            }
            cy += 12;
        }

        Chart(g, draw, new RectangleF(ix, cy, iw, 96));
        return y + height;
    }

    /// <summary>비율 막대 조각 폭: 간격을 뺀 전체 폭 안에 들어가게 나누고, 아주 작은 조각도 minWidth는 보이게 한다</summary>
    static List<float> ShareWidths(List<long> values, float width, float spacing, float minWidth)
    {
        if (values.Count == 0) return new();
        var avail = Math.Max(0, width - spacing * (values.Count - 1));
        double sum = values.Sum();
        var raw = values.Select(v => (float)(avail * v / sum)).ToList();
        var small = raw.Count(r => r < minWidth);
        double bigSum = values.Where((v, i) => raw[i] >= minWidth).Sum();
        var rest = Math.Max(0, avail - minWidth * small);
        return values.Select((v, i) => raw[i] < minWidth ? minWidth : (float)(rest * v / Math.Max(bigSum, 1))).ToList();
    }

    void Chart(Graphics g, bool draw, RectangleF area)
    {
        chartData = store.Chart(period);
        var hourly = period.HourlyBuckets();
        var start = period.Start();
        chartSlots = period switch { Period.Today => 24, Period.Week => 7, _ => 30 };
        const float axisW = 34, labelH = 16;
        chartPlot = new RectangleF(area.X + axisW, area.Y + 2, area.Width - axisW, area.Height - labelH - 2);

        if (chartData.Count == 0)
        {
            Round(g, draw, area, 7, T.Inner);
            var msg = "이 기간에 기록이 없습니다";
            var mw = DrawText(g, false, msg, 0, 0, 11.5f, T.Tertiary);
            DrawText(g, draw, msg, area.X + (area.Width - mw) / 2, area.Y + area.Height / 2 - 8, 11.5f, T.Tertiary);
            chartSlots = 0;
            return;
        }
        if (!draw) return;

        DateTime SlotStart(int i) => hourly ? start.AddHours(i) : start.AddDays(i);
        var max = chartData.Values.Max(v => v.Sum());
        var step = NiceStep(max / 3.0);
        var top = Math.Max(step, Math.Ceiling(max / step) * step);
        var plot = chartPlot;

        // 가로 눈금선 + 왼쪽 수치
        using (var pen = new Pen(T.Hairline, 1 * K) { DashPattern = new[] { 2f, 3f } })
            for (var v = 0.0; v <= top + 1e-6; v += step)
            {
                var ly = plot.Bottom - (float)(v / top) * plot.Height;
                g.DrawLine(pen, plot.X * K, ly * K, plot.Right * K, ly * K);
                DrawText(g, true, Fmt.Tokens((long)v), plot.X - 5, ly - 7, 10, T.Tertiary, right: true);
            }

        var slotW = plot.Width / chartSlots;
        var barW = Math.Max(2, slotW * (hourly ? 0.66f : 0.6f));

        if (hoverSlot is { } hs)
            Round(g, true, new RectangleF(plot.X + hs * slotW, plot.Y, slotW, plot.Height), 3, T.Inner);

        for (var i = 0; i < chartSlots; i++)
        {
            if (!chartData.TryGetValue(SlotStart(i), out var vals)) continue;
            var bx = plot.X + i * slotW + (slotW - barW) / 2;
            var by = plot.Bottom;
            // 아래부터 Claude Code → Codex → Gemini
            for (var a = 0; a < vals.Length; a++)
            {
                if (vals[a] <= 0) continue;
                var h = (float)(vals[a] / top) * plot.Height;
                by -= h;
                Round(g, true, new RectangleF(bx, by, barW, Math.Max(h, 0.8f)), Math.Min(2.5f, barW / 2), Rgb(AgentInfo.All[a].Rgb()));
            }
        }

        // 아래 날짜·시간
        int every = period switch { Period.Today => 6, Period.Week => 1, _ => 7 };
        for (var i = 0; i < chartSlots; i += every)
        {
            var d = SlotStart(i);
            var label = hourly ? d.ToString("tt h시", Fmt.Ko) : $"{d.Month}/{d.Day}";
            var lw = DrawText(g, false, label, 0, 0, 10, T.Tertiary);
            var cx = hourly ? plot.X + i * slotW : plot.X + (i + 0.5f) * slotW;
            var lx = Math.Clamp(cx - lw / 2, plot.X - 4, plot.Right - lw);
            DrawText(g, true, label, lx, plot.Bottom + 4, 10, T.Tertiary);
        }
    }

    static double NiceStep(double raw)
    {
        if (raw <= 0) return 1;
        var mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        foreach (var m in new[] { 1, 2, 2.5, 5, 10 })
            if (raw <= m * mag) return m * mag;
        return 10 * mag;
    }

    void Tooltip(Graphics g, int slot)
    {
        var hourly = period.HourlyBuckets();
        var start = period.Start();
        var d = hourly ? start.AddHours(slot) : start.AddDays(slot);
        if (!chartData.TryGetValue(d, out var vals)) return;
        var title = hourly ? $"{d.Hour}시" : d.ToString("M월 d일 (ddd)", Fmt.Ko);
        var rows = AgentInfo.All.Where(a => vals[(int)a] > 0).ToList();

        float w = 0;
        w = Math.Max(w, MeasureText(g, title, 11, true).Width + 12 + MeasureText(g, Fmt.Tokens(vals.Sum()), 11, true).Width);
        foreach (var a in rows)
            w = Math.Max(w, 11 + MeasureText(g, a.Name(), 11).Width + 12 + MeasureText(g, Fmt.Tokens(vals[(int)a]), 11).Width);
        w += 18;
        var h = 10 + 16 + rows.Count * 15 + 4;

        var slotW = chartPlot.Width / chartSlots;
        var cx = chartPlot.X + (slot + 0.5f) * slotW;
        var x = Math.Clamp(cx - w / 2, 4, W - w - 4);
        var y = Math.Max(chartPlot.Y + 2, scroll / K + 4);   // 위쪽이 스크롤로 가려져도 화면 안에 보이게
        var r = new RectangleF(x, y, w, h);

        using (var shadow = RoundPath(Px(new RectangleF(x, y + 2, w, h)), 7 * K))
        using (var sb = new SolidBrush(Color.FromArgb(40, 0, 0, 0)))
            g.FillPath(sb, shadow);
        Round(g, true, r, 7, T.Tip, T.CardBorder);

        var ty = y + 7;
        DrawText(g, true, title, x + 9, ty, 11, T.Text, bold: true);
        DrawText(g, true, Fmt.Tokens(vals.Sum()), x + w - 9, ty, 11, T.Text, bold: true, right: true);
        ty += 17;
        foreach (var a in rows)
        {
            using (var b = new SolidBrush(Rgb(a.Rgb()))) g.FillEllipse(b, Px(new RectangleF(x + 9, ty + 4.5f, 6, 6)));
            DrawText(g, true, a.Name(), x + 20, ty, 11, T.Secondary);
            DrawText(g, true, Fmt.Tokens(vals[(int)a]), x + w - 9, ty, 11, T.Text, right: true);
            ty += 15;
        }
    }

    float AgentCard(Graphics g, bool draw, float y, AgentSummary s, long grand, float height = 0)
    {
        float x0 = Pad, cw = W - Pad * 2, ix = x0 + 12, iw = cw - 24;
        var installed = store.Installed.Contains(s.Agent);
        var limits = store.Limits.GetValueOrDefault(s.Agent) ?? new();
        var color = Rgb(s.Agent.Rgb());

        dim = false;
        Round(g, draw, new RectangleF(x0, y, cw, height), CardR, T.Card, T.CardBorder, 0.75f);
        dim = !installed;

        var cy = y + 9;
        // 에이전트명 + 비중 + 총 토큰
        Round(g, draw, new RectangleF(ix, cy + 2.5f, 3.5f, 15), 2, color);
        var nw = DrawText(g, draw, s.Agent.Name(), ix + 10, cy + 0.5f, 14, T.Text, bold: true);
        if (grand > 0 && s.Total > 0)
        {
            var share = $"{Math.Round(s.Total * 100.0 / grand, MidpointRounding.AwayFromZero):0}%";
            var pw = MeasureText(g, share, 10.5f, true).Width + 10;
            var pill = new RectangleF(ix + 10 + nw + 7, cy + 2.5f, pw, 16);
            Round(g, draw, pill, 8, T.Inner);
            DrawText(g, draw, share, pill.X + 5, pill.Y + 1.5f, 10.5f, T.Secondary, bold: true);
        }
        if (installed)
            DrawText(g, draw, Fmt.Tokens(s.Total), ix + iw, cy - 1, 16, T.Text, bold: true, right: true);
        else
            DrawText(g, draw, "로그 없음", ix + iw, cy + 2.5f, 11.5f, T.Tertiary, right: true);
        cy += 22;

        // 남은 한도 (2열 타일)
        if (limits.Count > 0)
        {
            cy += 5;
            foreach (var grp in limits)
            {
                if (grp.Label is { } label)
                {
                    DrawText(g, draw, label, ix, cy, 10.5f, T.Secondary, bold: true);
                    cy += 16;
                }
                if (grp.Notice is { } notice)
                {
                    DrawText(g, draw, notice, ix, cy, 11, Theme.Red, bold: true, maxW: iw);
                    cy += 18;
                }
                var cols = grp.Windows.Count == 1 ? 1 : 2;
                var tw = cols == 1 ? iw : (iw - 6) / 2;
                for (var i = 0; i < grp.Windows.Count; i++)
                {
                    var tx = ix + i % cols * (tw + 6);
                    var ty = cy + i / cols * 42;
                    LimitTile(g, draw, new RectangleF(tx, ty, tw, 36), grp.Windows[i], color);
                }
                cy += (grp.Windows.Count + cols - 1) / cols * 42 - 6 + 6;
            }
        }
        else if (s.Agent == Agent.Claude && installed)
        {
            cy += 4;
            var w = DrawText(g, draw, "남은 한도:", ix, cy, 11, T.Tertiary);
            Link(g, draw, "Claude Code 상태줄 등록", ix + w + 5, cy, 11, registerClaude);
            cy += 18;
        }

        // 세부 수치
        if (s.Total > 0)
        {
            cy += 4;
            if (draw) using (var b = new SolidBrush(C(T.Hairline))) g.FillRectangle(b, Px(new RectangleF(ix, cy, iw, 0.75f)));
            cy += 5;
            var line1 = $"입력 {Fmt.Tokens(s.Input)} · 출력 {Fmt.Tokens(s.Output)} · 캐시읽기 {Fmt.Tokens(s.CacheRead)}"
                        + (s.CacheWrite > 0 ? $" · 쓰기 {Fmt.Tokens(s.CacheWrite)}" : "");
            DrawText(g, draw, line1, ix, cy, 10.5f, T.Secondary, maxW: iw);
            cy += 15;
            var models = string.Join(", ", s.TopModels.Select(m => $"{m.Model} {Fmt.Tokens(m.Tokens)}"));
            var line2 = $"세션 {s.Sessions.Count} · 호출 {s.Requests}" + (models.Length > 0 ? " · " + models : "");
            DrawText(g, draw, line2, ix, cy, 10.5f, T.Tertiary, maxW: iw);
            cy += 15;
        }
        else if (!installed)
        {
            cy += 3;
            DrawText(g, draw, s.Agent.LogHint(), ix, cy, 10.5f, T.Tertiary, maxW: iw);
            cy += 15;
        }
        dim = false;
        return cy + 7 - y;
    }

    void LimitTile(Graphics g, bool draw, RectangleF r, LimitWindow w, Color color)
    {
        Round(g, draw, r, 7, T.Inner);
        var barColor = w.Remaining < 0.1 ? Theme.Red : w.Remaining < 0.3 ? Theme.Orange : color;
        var pctColor = w.Remaining < 0.1 ? Theme.Red : w.Remaining < 0.3 ? Theme.Orange : T.Text;
        var reset = w.ResetsAt is { } at ? Fmt.Until(at) : w.Remaining >= 1 ? "사용 안 함" : "";

        var pw = DrawText(g, draw, $"{w.Percent}%", r.Right - 8, r.Y + 5, 12.5f, pctColor, bold: true, right: true);
        var nw = DrawText(g, draw, w.Name, r.X + 8, r.Y + 6, 11, T.Secondary, bold: true);
        if (reset.Length > 0)
            DrawText(g, draw, reset, r.X + 8 + nw + 5, r.Y + 7, 10, T.Tertiary, maxW: Math.Max(0, r.Width - 16 - nw - 5 - pw - 4));

        var track = new RectangleF(r.X + 8, r.Bottom - 11, r.Width - 16, 5);
        Round(g, draw, track, 2.5f, T.Track);
        var frac = (float)Math.Clamp(w.Remaining, 0, 1);
        if (frac > 0)
            Round(g, draw, new RectangleF(track.X, track.Y, Math.Max(4, track.Width * frac), 5), 2.5f, barColor);
    }

    void UpdateArea(Graphics g, bool draw, float right, float y)
    {
        const float px = 11.5f;
        switch (updater.State)
        {
            case Updater.Kind.Idle:
                Link(g, draw, "업데이트 확인", right, y, px, updater.Check, right: true);
                break;
            case Updater.Kind.Checking:
                DrawText(g, draw, "확인 중…", right, y, px, T.Secondary, right: true);
                break;
            case Updater.Kind.UpToDate:
                var w1 = Link(g, draw, "다시 확인", right, y, px, updater.Check, right: true);
                var w2 = DrawText(g, draw, "최신 버전", right - w1 - 6, y, px, T.Secondary, right: true);
                DrawText(g, draw, "✓", right - w1 - 6 - w2 - 4, y, px, Theme.Green, bold: true, right: true, family: "Segoe UI Symbol");
                break;
            case Updater.Kind.Available:
                var w3 = Link(g, draw, "업데이트", right, y, px, updater.Install, right: true);
                DrawText(g, draw, $"v{updater.LatestVersion} 출시", right - w3 - 6, y, px, T.Text, right: true);
                break;
            case Updater.Kind.Installing:
                DrawText(g, draw, updater.Progress < 100 ? $"받는 중 {updater.Progress}%" : "설치 중…", right, y, px, T.Secondary, right: true);
                break;
            case Updater.Kind.Failed:
                var w4 = Link(g, draw, "재시도", right, y, px, updater.Check, right: true);
                DrawText(g, draw, updater.Error, right - w4 - 6, y, px, Theme.Orange, right: true);
                break;
        }
    }

    // MARK: 마우스

    PointF Logical(Point p) => new(p.X / K, (p.Y + scroll) / K);

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        var to = Math.Clamp(scroll - (int)(e.Delta / 120f * 48 * K), 0, maxScroll);
        if (to == scroll) return;
        scroll = to;
        hoverSlot = null;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = Logical(e.Location);
        Cursor = hits.Any(h => h.R.Contains(p)) ? Cursors.Hand : Cursors.Default;

        int? slot = null;
        if (chartSlots > 0 && chartPlot.Contains(p))
        {
            var i = (int)((p.X - chartPlot.X) / (chartPlot.Width / chartSlots));
            var d = period.HourlyBuckets() ? period.Start().AddHours(i) : period.Start().AddDays(i);
            if (i >= 0 && i < chartSlots && chartData.ContainsKey(d)) slot = i;
        }
        if (slot != hoverSlot) { hoverSlot = slot; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoverSlot != null) { hoverSlot = null; Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        var p = Logical(e.Location);
        // 그리는 도중 목록이 바뀌지 않게 복사해서 찾는다
        foreach (var (r, act) in hits.ToList())
            if (r.Contains(p)) { act(); return; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { clock.Dispose(); ClearFonts(); }
        base.Dispose(disposing);
    }
}
