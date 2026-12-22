using AgentUsage.Core;

namespace AgentUsage.UI;

/// <summary>작업 표시줄 알림 영역(트레이) 아이콘. 왼쪽 클릭은 패널, 오른쪽 클릭은 메뉴</summary>
sealed class TrayApp : ApplicationContext
{
    readonly NotifyIcon icon;
    readonly UsageStore store;
    readonly Updater updater;
    readonly PanelForm panel;
    readonly ToolStripMenuItem startupItem;

    public TrayApp(SynchronizationContext ui)
    {
        store = new UsageStore(ui);
        updater = new Updater(ExitThread);
        panel = new PanelForm(store, updater, RegisterClaude, ExitThread);

        startupItem = new ToolStripMenuItem("로그인 시 실행", null, (_, _) => Startup.Set(!Startup.IsOn));
        var menu = new ContextMenuStrip();
        menu.Items.Add("열기", null, (_, _) => ShowPanel());
        menu.Items.Add("새로고침", null, (_, _) => store.Refresh());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Claude Code 상태줄 등록…", null, (_, _) => RegisterClaude());
        menu.Items.Add(startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("종료", null, (_, _) => ExitThread());
        menu.Opening += (_, _) => startupItem.Checked = Startup.IsOn;

        icon = new NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "AgentUsage",
            ContextMenuStrip = menu,
            Visible = true,
        };
        icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) TogglePanel(); };
        store.Changed += UpdateTooltip;
    }

    static Icon LoadIcon()
    {
        using var s = typeof(TrayApp).Assembly.GetManifestResourceStream("AppIcon.ico");
        return s != null ? new Icon(s, SystemInformation.SmallIconSize) : SystemIcons.Application;
    }

    void UpdateTooltip()
    {
        var text = $"AgentUsage · 오늘 {Fmt.Tokens(store.Total(Period.Today))} 토큰";
        icon.Text = text.Length > 63 ? text[..63] : text;
    }

    void TogglePanel()
    {
        if (panel.Visible) { panel.Hide(); return; }
        // 패널이 열린 상태에서 아이콘을 누르면 포커스를 잃어 먼저 닫힌다. 그 직후 클릭은 다시 열지 않는다.
        if ((DateTime.Now - panel.LastHidden).TotalMilliseconds < 300) return;
        ShowPanel();
    }

    void ShowPanel() => panel.ShowNear(Cursor.Position);

    void RegisterClaude()
    {
        const string title = "AgentUsage";
        var exe = Path.Combine(AppContext.BaseDirectory, "agent-usage-statusline.exe");
        if (!File.Exists(exe))
        {
            MessageBox.Show("agent-usage-statusline.exe 가 AgentUsage.exe 와 같은 폴더에 있어야 합니다.",
                title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var cmd = ClaudeSetup.CommandFor(exe);
        switch (ClaudeSetup.Current(cmd))
        {
            case ClaudeSetup.State.Ours:
                MessageBox.Show("이미 등록돼 있습니다.\nClaude Code를 한 번 실행하면 남은 한도가 표시됩니다.",
                    title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            case ClaudeSetup.State.Other:
                if (MessageBox.Show("Claude Code에 이미 다른 상태줄이 설정돼 있습니다.\nAgentUsage 상태줄로 바꿀까요? (기존 설정 파일은 백업합니다)",
                        title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                break;
        }
        try
        {
            var backup = ClaudeSetup.Register(cmd);
            MessageBox.Show("등록했습니다.\nClaude Code를 한 번 실행하면 남은 한도가 표시됩니다."
                            + "\n\nAgentUsage 폴더를 옮기면 다시 등록해야 합니다."
                            + (backup != null ? $"\n\n기존 설정 백업:\n{backup}" : ""),
                title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e)
        {
            MessageBox.Show($"등록하지 못했습니다.\n{e.Message}", title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    protected override void ExitThreadCore()
    {
        icon.Visible = false;
        icon.Dispose();
        panel.Dispose();
        store.Dispose();
        base.ExitThreadCore();
    }
}
