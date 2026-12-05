using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Futools;

internal sealed class SettingsForm : Form
{
    private readonly SettingsStore store;
    private readonly Func<HotkeyAction, Hotkey, string?> saveHotkey;
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    private readonly ListBox prompts = new() { Dock = DockStyle.Fill, IntegralHeight = false, AccessibleName = "提示词列表" };
    private readonly TextBox title = new() { Dock = DockStyle.Fill, AccessibleName = "提示词名称" };
    private readonly TextBox category = new() { Dock = DockStyle.Fill, AccessibleName = "分类" };
    private readonly TextBox body = new()
    {
        Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical,
        AccessibleName = "提示词正文",
    };
    private readonly TextBox apiKey = new()
    {
        Dock = DockStyle.Top, UseSystemPasswordChar = true, AccessibleName = "DeepSeek API Key",
    };
    private readonly Label promptStatus = UiTheme.Label("", muted: true);
    private readonly Label settingStatus = UiTheme.Label("", muted: true);
    private readonly Label keyStatus = UiTheme.Label("", muted: true);
    private readonly Button moveUp = UiTheme.Button("上移");
    private readonly Button moveDown = UiTheme.Button("下移");
    private readonly Button remove = UiTheme.Button("删除");
    private readonly Button forgetKey = UiTheme.Button("移除密钥");
    private readonly Dictionary<HotkeyAction, (Label Display, Button Record)> shortcuts = new();
    private HotkeyAction? recording;
    private Guid? editingID;
    private bool refreshing;
    internal event Action? PromptsChanged;

    internal SettingsForm(SettingsStore store, Func<HotkeyAction, Hotkey, string?> saveHotkey)
    {
        this.store = store;
        this.saveHotkey = saveHotkey;
        UiTheme.Configure(this, "futools · 设置", new Size(740, 520), new Size(590, 400));
        Padding = new Padding(12);
        tabs.TabPages.Add(new TabPage("提示词") { UseVisualStyleBackColor = true });
        tabs.TabPages.Add(new TabPage("设置") { UseVisualStyleBackColor = true });
        tabs.TabPages[0].Controls.Add(BuildLibrary());
        tabs.TabPages[1].Controls.Add(BuildSettings());
        tabs.SelectedIndexChanged += (_, _) => StopRecording();
        Controls.Add(tabs);
        prompts.SelectedIndexChanged += (_, _) =>
        {
            if (!refreshing) { ReadSelection(); }
        };
        FormClosing += (_, eventArgs) =>
        {
            if (eventArgs.CloseReason != CloseReason.UserClosing) { return; }
            eventArgs.Cancel = true;
            apiKey.Clear();
            StopRecording();
            Hide();
        };
        RefreshLibrary();
        UpdateShortcuts();
        UpdateKeyStatus();
    }

    internal void Open(bool managePrompts)
    {
        StopRecording();
        tabs.SelectedIndex = managePrompts ? 0 : 1;
        if (!Visible)
        {
            UiTheme.CenterIn(this, Screen.FromPoint(Cursor.Position).WorkingArea);
            Show();
        }
        if (WindowState == FormWindowState.Minimized) { WindowState = FormWindowState.Normal; }
        Activate();
    }

    internal bool ReceiveRegisteredHotkey(Hotkey chord)
    {
        if (recording is not { } action) { return false; }
        CompleteRecording(action, chord);
        return true;
    }

    private Control BuildLibrary()
    {
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill, Size = new Size(700, 470), SplitterDistance = 244,
            Panel1MinSize = 180, Panel2MinSize = 290,
        };
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(11), ColumnCount = 1, RowCount = 3 };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.Controls.Add(UiTheme.Label("提示词顺序"), 0, 0);
        left.Controls.Add(prompts, 0, 1);
        var add = UiTheme.Button("新增");
        add.Click += (_, _) => BeginNew();
        moveUp.Click += (_, _) => MovePrompt(-1);
        moveDown.Click += (_, _) => MovePrompt(1);
        left.Controls.Add(Buttons(add, moveUp, moveDown), 0, 2);
        split.Panel1.Controls.Add(left);

        var right = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(11), ColumnCount = 1, RowCount = 8 };
        for (var i = 0; i < 5; i++) { right.RowStyles.Add(new RowStyle(SizeType.AutoSize)); }
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.Controls.Add(UiTheme.Label("名称"), 0, 0);
        right.Controls.Add(title, 0, 1);
        right.Controls.Add(UiTheme.Label("分类"), 0, 2);
        right.Controls.Add(category, 0, 3);
        right.Controls.Add(UiTheme.Label("提示词正文"), 0, 4);
        right.Controls.Add(body, 0, 5);
        var save = UiTheme.Button("保存", primary: true);
        save.Click += (_, _) => SavePrompt();
        remove.Click += (_, _) => DeletePrompt();
        right.Controls.Add(Buttons(save, remove), 0, 6);
        right.Controls.Add(promptStatus, 0, 7);
        split.Panel2.Controls.Add(right);
        return split;
    }

    private Control BuildSettings()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true,
            Padding = new Padding(18), GrowStyle = TableLayoutPanelGrowStyle.AddRows,
        };
        panel.Controls.Add(UiTheme.Label("全局快捷键"));
        var shortcutGrid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, RowCount = Enum.GetValues<HotkeyAction>().Length };
        shortcutGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        shortcutGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
        shortcutGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        shortcutGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            var index = (int)action - 1;
            var actionTitle = TrayApplication.ActionTitle(action);
            var name = UiTheme.Label(actionTitle);
            name.Anchor = AnchorStyles.Left;
            var key = UiTheme.Label("");
            key.Anchor = AnchorStyles.Left;
            var record = UiTheme.Button("录制");
            record.AccessibleName = $"录制{actionTitle}快捷键";
            var reset = UiTheme.Button("恢复默认");
            reset.AccessibleName = $"恢复{actionTitle}默认快捷键";
            record.Click += (_, _) => ToggleRecording(action);
            reset.Click += (_, _) => CompleteRecording(action, DefaultShortcut(action));
            shortcutGrid.Controls.Add(name, 0, index);
            shortcutGrid.Controls.Add(key, 1, index);
            shortcutGrid.Controls.Add(record, 2, index);
            shortcutGrid.Controls.Add(reset, 3, index);
            shortcuts[action] = (key, record);
        }
        panel.Controls.Add(shortcutGrid);
        panel.Controls.Add(settingStatus);

        var heading = UiTheme.Label("DeepSeek API");
        heading.Margin = new Padding(0, 20, 0, 5);
        panel.Controls.Add(heading);
        panel.Controls.Add(keyStatus);
        apiKey.PlaceholderText = "输入或替换 API Key";
        panel.Controls.Add(apiKey);
        var saveKey = UiTheme.Button("保存密钥", primary: true);
        saveKey.Click += (_, _) => SaveApiKey();
        forgetKey.Click += (_, _) => RemoveApiKey();
        panel.Controls.Add(Buttons(saveKey, forgetKey));
        return panel;
    }

    private static FlowLayoutPanel Buttons(params Button[] buttons)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 6, 0, 6) };
        row.Controls.AddRange(buttons);
        return row;
    }

    private void RefreshLibrary(Guid? select = null)
    {
        var requested = select ?? (prompts.SelectedItem as PromptEntry)?.Prompt.Id;
        var entries = store.Settings.Prompts.Select(prompt => new PromptEntry(prompt)).ToArray();
        refreshing = true;
        prompts.BeginUpdate();
        try
        {
            prompts.Items.Clear();
            prompts.Items.AddRange(entries);
            var index = Array.FindIndex(entries, item => item.Prompt.Id == requested);
            if (entries.Length > 0) { prompts.SelectedIndex = Math.Max(0, index); }
        }
        finally
        {
            prompts.EndUpdate();
            refreshing = false;
        }
        ReadSelection();
    }

    private void ReadSelection()
    {
        var item = (prompts.SelectedItem as PromptEntry)?.Prompt;
        editingID = item?.Id;
        title.Text = item?.Title ?? "";
        category.Text = item?.Category ?? "";
        body.Text = item?.Body ?? "";
        promptStatus.Text = "";
        var selected = prompts.SelectedIndex;
        moveUp.Enabled = selected > 0;
        moveDown.Enabled = selected >= 0 && selected < prompts.Items.Count - 1;
        remove.Enabled = selected >= 0;
    }

    private void BeginNew()
    {
        prompts.ClearSelected();
        ReadSelection();
        title.Focus();
    }

    private void SavePrompt()
    {
        var name = title.Text.Trim();
        if (name.Length == 0 || string.IsNullOrWhiteSpace(body.Text))
        {
            promptStatus.Text = "请填写名称和正文。";
            (name.Length == 0 ? title : body).Focus();
            return;
        }
        var id = editingID ?? Guid.NewGuid();
        var revised = store.Settings.Prompts.ToList();
        var index = revised.FindIndex(prompt => prompt.Id == id);
        var prompt = new Prompt(id, name, body.Text, category.Text.Trim());
        if (index < 0) { revised.Add(prompt); }
        else { revised[index] = prompt; }
        Commit(revised, id, "已保存提示词。");
    }

    private void DeletePrompt()
    {
        var item = (prompts.SelectedItem as PromptEntry)?.Prompt;
        if (item is null) { return; }
        if (MessageBox.Show(this, $"要删除「{item.Title}」吗？", "删除提示词", MessageBoxButtons.YesNo,
                            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) { return; }
        var revised = store.Settings.Prompts.Where(prompt => prompt.Id != item.Id).ToList();
        Commit(revised, null, "已删除提示词。");
    }

    private void MovePrompt(int offset)
    {
        var index = prompts.SelectedIndex;
        var revised = store.Settings.Prompts.ToList();
        var target = index + offset;
        if (index < 0 || target < 0 || target >= revised.Count) { return; }
        var selected = revised[index];
        (revised[index], revised[target]) = (revised[target], revised[index]);
        Commit(revised, selected.Id, "已更新提示词顺序。");
    }

    private void Commit(List<Prompt> revised, Guid? selected, string message)
    {
        var prior = store.Settings.Prompts;
        store.Settings.Prompts = revised;
        try { store.Save(); }
        catch (Exception)
        {
            store.Settings.Prompts = prior;
            promptStatus.Text = "无法保存，请检查应用数据目录后重试。";
            return;
        }
        RefreshLibrary(selected);
        promptStatus.Text = message;
        PromptsChanged?.Invoke();
    }

    private void SaveApiKey()
    {
        var value = apiKey.Text;
        if (string.IsNullOrWhiteSpace(value))
        {
            keyStatus.Text = "请输入 API Key。";
            apiKey.Focus();
            return;
        }
        try
        {
            store.SaveApiKey(value);
            apiKey.Clear();
            UpdateKeyStatus();
        }
        catch (ArgumentException error) { keyStatus.Text = error.Message; }
        catch (Exception) { keyStatus.Text = "无法保存密钥，请检查 Windows 用户配置后重试。"; }
    }

    private void RemoveApiKey()
    {
        if (MessageBox.Show(this, "要移除此 Windows 用户保存的 DeepSeek API Key 吗？", "移除密钥", MessageBoxButtons.YesNo,
                            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) { return; }
        try
        {
            store.RemoveApiKey();
            apiKey.Clear();
            UpdateKeyStatus();
        }
        catch (Exception) { keyStatus.Text = "无法移除密钥，请重试。"; }
    }

    private void UpdateKeyStatus()
    {
        forgetKey.Enabled = store.HasApiKey;
        keyStatus.Text = forgetKey.Enabled ? "已保存，受 Windows 登录账户保护。" : "尚未配置。";
    }

    private void ToggleRecording(HotkeyAction action)
    {
        if (recording == action)
        {
            StopRecording();
            return;
        }
        recording = action;
        settingStatus.Text = "按下带 Ctrl 或 Alt 的组合键，按 Esc 取消。";
        UpdateShortcuts();
    }

    private void StopRecording()
    {
        if (recording is null) { return; }
        recording = null;
        settingStatus.Text = "";
        UpdateShortcuts();
    }

    private void CompleteRecording(HotkeyAction action, Hotkey chord)
    {
        var error = saveHotkey(action, chord);
        if (error is null) { recording = null; }
        settingStatus.Text = error ?? "已保存快捷键。";
        UpdateShortcuts();
    }

    private void UpdateShortcuts()
    {
        foreach (var (action, controls) in shortcuts)
        {
            var key = action switch
            {
                HotkeyAction.Palette => store.Settings.PaletteHotkey,
                HotkeyAction.Screenshot => store.Settings.ScreenshotHotkey,
                HotkeyAction.Compact => store.Settings.CompactHotkey,
                HotkeyAction.Copilot => store.Settings.CopilotHotkey,
                _ => store.Settings.SelectionHotkey,
            };
            var listening = recording == action;
            controls.Display.Text = listening ? "等待输入…" : UiTheme.HotkeyText(key);
            controls.Record.Text = listening ? "取消录制" : "录制";
        }
    }

    private static Hotkey DefaultShortcut(HotkeyAction action) => action switch
    {
        HotkeyAction.Palette => new(3, Keys.Space),
        HotkeyAction.Screenshot => new(3, Keys.S),
        HotkeyAction.Compact => new(7, Keys.Space),
        HotkeyAction.Copilot => new(3, Keys.K),
        _ => new(3, Keys.T),
    };

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (recording is not { } action) { return base.ProcessCmdKey(ref message, keyData); }
        if (keyData == Keys.Escape)
        {
            StopRecording();
            return true;
        }
        var key = keyData & Keys.KeyCode;
        if (key is Keys.ControlKey or Keys.Menu or Keys.ShiftKey or Keys.LWin or Keys.RWin) { return true; }
        uint modifiers = 0;
        if ((keyData & Keys.Alt) != 0) { modifiers |= 1; }
        if ((keyData & Keys.Control) != 0) { modifiers |= 2; }
        if ((keyData & Keys.Shift) != 0) { modifiers |= 4; }
        if ((modifiers & 3) == 0 || key is Keys.None or Keys.Escape or Keys.Tab)
        {
            settingStatus.Text = "请使用带 Ctrl 或 Alt 的组合键。";
            return true;
        }
        CompleteRecording(action, new Hotkey(modifiers, key));
        return true;
    }

    private sealed record PromptEntry(Prompt Prompt)
    {
        public override string ToString() => Prompt.Title;
    }
}
