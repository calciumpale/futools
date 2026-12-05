using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Futools;

internal enum HotkeyAction { Palette = 1, Screenshot, Selection, Compact, Copilot }

internal sealed class TrayApplication : ApplicationContext
{
    private readonly SettingsStore store;
    private readonly TrayMessageWindow host = new();
    private readonly PaletteForm palette;
    private readonly SettingsForm settings;
    private readonly WeChatInboxForm inbox;
    private readonly CompactForm compact;
    private readonly ChatCopilotForm copilot;
    private readonly WindowsCapture? capture;
    private readonly WindowsSelection? selection;
    private readonly NotifyIcon tray = new();
    private readonly ContextMenuStrip menu = new();
    private readonly Icon? icon;
    private readonly Dictionary<HotkeyAction, ToolStripMenuItem> menuActions = new();
    private int selectionVersion;
    private int dockVersion;
    private bool readingSelection;
    private bool pasting;
    private bool disposed;

    internal TrayApplication(SettingsStore store, bool smokeTest = false)
    {
        this.store = store;
        _ = host.Handle;
        var api = new DeepSeekClient(store);
        palette = new PaletteForm(store, api, PasteAsync, () => OpenSettings(managePrompts: true));
        settings = new SettingsForm(store, ChangeHotkey);
        inbox = new WeChatInboxForm(Notify);
        compact = new CompactForm(api, CaptureChatAsync, Notify);
        copilot = new ChatCopilotForm(api, CaptureChatAsync, Notify);
        compact.SuppressOverlay = () => capture?.IsActive == true;
        copilot.SuppressOverlay = () => capture?.IsActive == true;
        inbox.MayCopy = () => !pasting && !compact.IsDelivering && !copilot.IsDelivering && capture?.ProtectsClipboard != true;
        settings.PromptsChanged += palette.RefreshPrompts;

        icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        tray.Icon = icon ?? SystemIcons.Application;
        tray.Text = "futools · Windows";
        tray.ContextMenuStrip = menu;
        tray.MouseDoubleClick += (_, eventArgs) =>
        {
            if (eventArgs.Button == MouseButtons.Left) { OpenPalette(); }
        };
        AddHotkeyMenu(HotkeyAction.Palette, () => OpenPalette());
        AddHotkeyMenu(HotkeyAction.Screenshot, () => BeginScreenshot());
        AddHotkeyMenu(HotkeyAction.Selection, async () => await OpenSelectionAsync());
        AddHotkeyMenu(HotkeyAction.Compact, async () => await OpenDockAsync(chatCopilot: false));
        AddHotkeyMenu(HotkeyAction.Copilot, async () => await OpenDockAsync(chatCopilot: true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("微信收件…", null, (_, _) => OpenInbox());
        menu.Items.Add("管理提示词…", null, (_, _) => OpenSettings(managePrompts: true));
        menu.Items.Add("设置…", null, (_, _) => OpenSettings(managePrompts: false));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出 futools", null, (_, _) => ExitThread());

        if (smokeTest) { return; }

        capture = new WindowsCapture(host, api.RecognizeAsync);
        selection = new WindowsSelection(host,
            text => OpenQuickSelection(text, SelectionAction.Translate),
            text => OpenQuickSelection(text, SelectionAction.Search));
        selection.Suppress = () => IsOwnWindowVisible || capture.IsActive;
        host.HotkeyPressed += HandleHotkey;
        var failed = new List<string>();
        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            if (!host.TrySet(action, GetHotkey(action))) { failed.Add(ActionTitle(action)); }
        }
        tray.Visible = true;
        host.BeginInvoke((Action)(() =>
        {
            if (disposed) { return; }
            inbox.ResumeInbox();
            if (failed.Count > 0)
            {
                Notify("部分全局快捷键无法启用", $"请在设置中调整：{string.Join("、", failed)}");
            }
        }));
    }

    internal void VerifyStartup()
    {
        if (menuActions.Count != Enum.GetValues<HotkeyAction>().Length || !host.IsHandleCreated || store.Settings.Prompts is null)
        {
            throw new InvalidOperationException("Unable to initialize the tray and prompt store.");
        }
        _ = palette.Handle;
        _ = settings.Handle;
        _ = inbox.Handle;
        _ = compact.Handle;
        _ = copilot.Handle;
    }

    private bool IsOwnWindowVisible => disposed || pasting || readingSelection ||
        palette.Visible || settings.Visible || inbox.Visible || compact.ContainsFocus || copilot.ContainsFocus;

    private void HandleHotkey(HotkeyAction action)
    {
        if (settings.Visible && settings.ContainsFocus && settings.ReceiveRegisteredHotkey(GetHotkey(action))) { return; }
        switch (action)
        {
            case HotkeyAction.Palette: OpenPalette(); break;
            case HotkeyAction.Screenshot: BeginScreenshot(); break;
            case HotkeyAction.Selection: _ = OpenSelectionAsync(); break;
            case HotkeyAction.Compact: _ = OpenDockAsync(chatCopilot: false); break;
            case HotkeyAction.Copilot: _ = OpenDockAsync(chatCopilot: true); break;
        }
    }

    private void OpenPalette()
    {
        if (pasting) { return; }
        var target = TrayMessageWindow.ExternalForeground();
        InvalidateSelectionRead();
        StopOverlays();
        if (palette.Visible && !palette.IsSelection)
        {
            palette.Dismiss();
            return;
        }
        palette.ShowPrompts(target);
    }

    private async Task OpenSelectionAsync()
    {
        if (pasting) { return; }
        var target = TrayMessageWindow.ExternalForeground();
        var wasReading = readingSelection;
        InvalidateSelectionRead();
        StopOverlays();
        if (wasReading || (palette.Visible && palette.IsSelection))
        {
            palette.Dismiss();
            return;
        }
        palette.Dismiss();
        var version = selectionVersion;
        readingSelection = true;
        string? text = null;
        try
        {
            if (target != 0 && selection is not null) { text = await selection.ReadSelectionAsync(); }
        }
        catch (Exception)
        {
            // Accessibility cannot expose selections in some apps. The editor remains available.
        }
        if (disposed || version != selectionVersion) { return; }
        readingSelection = false;
        if (target != TrayMessageWindow.ExternalForeground()) { text = null; }
        palette.ShowSelection(target, text);
    }

    private void OpenQuickSelection(string text, SelectionAction action)
    {
        if (IsOwnWindowVisible || string.IsNullOrWhiteSpace(text)) { return; }
        var target = TrayMessageWindow.ExternalForeground();
        InvalidateSelectionRead();
        StopOverlays();
        palette.ShowSelection(target, text, action);
    }

    private void BeginScreenshot()
    {
        if (pasting) { return; }
        dockVersion++;
        InvalidateSelectionRead();
        selection?.Dismiss();
        palette.Dismiss();
        capture?.Start();
    }

    private async Task OpenDockAsync(bool chatCopilot)
    {
        if (pasting || compact.IsDelivering || copilot.IsDelivering) return;
        var window = TrayMessageWindow.ExternalForeground();
        InvalidateSelectionRead();
        StopOverlays();
        var version = dockVersion;
        if (chatCopilot && copilot.IsOpen) { copilot.Dismiss(); return; }
        if (!chatCopilot && compact.IsOpen) { compact.Dismiss(); return; }
        palette.Dismiss();
        const string noApp = "请先把光标放进目标应用的输入框，再按一次快捷键。";
        var title = chatCopilot ? "侧边 Copilot" : "精简模式";
        try
        {
            var anchor = await WindowsDockTarget.CaptureAsync(window);
            if (disposed || version != dockVersion) return;
            if (anchor is null) { Notify(title, noApp); return; }
            if (chatCopilot)
            {
                if (anchor.ChatAppName.Length == 0)
                {
                    Notify(title, "请在微信、企业微信、飞书、Lark 或钉钉的聊天窗口中呼出侧边栏。");
                    return;
                }
                copilot.Open(anchor);
            }
            else compact.Open(anchor);
        }
        catch (Exception)
        {
            if (!disposed && version == dockVersion) Notify(title, "无法打开面板，请回到目标输入框后重试。");
        }
    }

    private async Task<byte[]?> CaptureChatAsync(WindowsDockTarget anchor, CancellationToken cancellationToken)
    {
        if (capture is null || !anchor.TryActivate())
            throw new InvalidOperationException("请回到原聊天窗口，再试一次框选。");
        await Task.Delay(120, cancellationToken);
        if (!anchor.IsForeground || !anchor.TryGetWindowBounds(out var bounds))
            throw new InvalidOperationException("聊天窗口已切换，请重新框选。");
        selection?.Dismiss();
        return await capture.SelectRegionAsync(bounds,
            () => anchor.IsForeground && anchor.TryGetWindowBounds(out var current) && current == bounds, cancellationToken);
    }

    private void OpenSettings(bool managePrompts)
    {
        InvalidateSelectionRead();
        StopOverlays();
        palette.Dismiss();
        settings.Open(managePrompts);
    }

    private void OpenInbox()
    {
        InvalidateSelectionRead();
        StopOverlays();
        palette.Dismiss();
        if (!inbox.Visible) { inbox.Show(); }
        if (inbox.WindowState == FormWindowState.Minimized) { inbox.WindowState = FormWindowState.Normal; }
        inbox.Activate();
    }

    private void StopOverlays()
    {
        dockVersion++;
        selection?.Dismiss();
        capture?.Stop();
    }

    private void InvalidateSelectionRead()
    {
        selectionVersion++;
        readingSelection = false;
    }

    private async Task PasteAsync(nint target, string text)
    {
        if (pasting || string.IsNullOrWhiteSpace(text)) { return; }
        pasting = true;
        try
        {
            if (!await WinInterop.TryPasteAsync(target, text))
            {
                Notify("已复制提示词", "回到目标输入框，再按 Ctrl+V 粘贴。");
            }
            else
            {
                await Task.Delay(200);
            }
        }
        catch (Exception)
        {
            Notify("无法写入剪贴板", "请关闭正在占用剪贴板的程序，再试一次。");
        }
        finally { pasting = false; }
    }

    private void Notify(string title, string detail)
    {
        if (!disposed && tray.Visible) { tray.ShowBalloonTip(5000, title, detail, ToolTipIcon.Info); }
    }

    private string? ChangeHotkey(HotkeyAction action, Hotkey key)
    {
        var previous = GetHotkey(action);
        if (Enum.GetValues<HotkeyAction>().Any(other => other != action && GetHotkey(other) == key))
        {
            return "该组合键已用于 futools 的其他功能。";
        }
        if (!host.TrySet(action, key)) { return "该组合键无法注册，请选择其他组合键。"; }
        SetHotkey(action, key);
        try { store.Save(); }
        catch (Exception)
        {
            SetHotkey(action, previous);
            host.TrySet(action, previous);
            return "未能保存快捷键，请检查本地设置目录。";
        }
        menuActions[action].ShortcutKeyDisplayString = UiTheme.HotkeyText(key);
        return null;
    }

    private Hotkey GetHotkey(HotkeyAction action) => action switch
    {
        HotkeyAction.Palette => store.Settings.PaletteHotkey,
        HotkeyAction.Screenshot => store.Settings.ScreenshotHotkey,
        HotkeyAction.Compact => store.Settings.CompactHotkey,
        HotkeyAction.Copilot => store.Settings.CopilotHotkey,
        _ => store.Settings.SelectionHotkey,
    };

    private void SetHotkey(HotkeyAction action, Hotkey key)
    {
        switch (action)
        {
            case HotkeyAction.Palette: store.Settings.PaletteHotkey = key; break;
            case HotkeyAction.Screenshot: store.Settings.ScreenshotHotkey = key; break;
            case HotkeyAction.Selection: store.Settings.SelectionHotkey = key; break;
            case HotkeyAction.Compact: store.Settings.CompactHotkey = key; break;
            case HotkeyAction.Copilot: store.Settings.CopilotHotkey = key; break;
        }
    }

    private void AddHotkeyMenu(HotkeyAction action, Action invoke)
    {
        var item = new ToolStripMenuItem(ActionTitle(action), null, (_, _) => invoke())
        {
            ShortcutKeyDisplayString = UiTheme.HotkeyText(GetHotkey(action)),
            ShowShortcutKeys = true,
        };
        menuActions.Add(action, item);
        menu.Items.Add(item);
    }

    internal static string ActionTitle(HotkeyAction action) => action switch
    {
        HotkeyAction.Palette => "命令面板",
        HotkeyAction.Screenshot => "区域截图",
        HotkeyAction.Compact => "精简模式",
        HotkeyAction.Copilot => "侧边 Copilot",
        _ => "划词翻译与搜索",
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            InvalidateSelectionRead();
            dockVersion++;
            tray.Visible = false;
            selection?.Dispose();
            capture?.Dispose();
            inbox.Shutdown();
            compact.Dispose();
            copilot.Dispose();
            settings.Dispose();
            palette.Dispose();
            host.Dispose();
            tray.Dispose();
            menu.Dispose();
            icon?.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class TrayMessageWindow : Form
{
    private const int HotkeyMessage = 0x0312;
    private const uint NoRepeat = 0x4000;
    private readonly Dictionary<HotkeyAction, Hotkey> registered = new();
    internal event Action<HotkeyAction>? HotkeyPressed;

    internal TrayMessageWindow()
    {
        ShowInTaskbar = false;
    }

    internal bool TrySet(HotkeyAction action, Hotkey hotkey)
    {
        var hadPrevious = registered.TryGetValue(action, out var previous);
        if (hadPrevious && previous == hotkey) { return true; }
        if (hadPrevious)
        {
            UnregisterHotKey(Handle, (int)action);
            registered.Remove(action);
        }
        if (RegisterHotKey(Handle, (int)action, hotkey.Modifiers | NoRepeat, (uint)hotkey.Key))
        {
            registered[action] = hotkey;
            return true;
        }
        if (hadPrevious && RegisterHotKey(Handle, (int)action, previous.Modifiers | NoRepeat, (uint)previous.Key))
        {
            registered[action] = previous;
        }
        return false;
    }

    internal static nint ExternalForeground()
    {
        var window = WinInterop.GetForegroundWindow();
        if (window == 0) { return 0; }
        return GetWindowThreadProcessId(window, out var pid) == 0 || pid == Environment.ProcessId ? 0 : window;
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == HotkeyMessage && registered.ContainsKey((HotkeyAction)(int)message.WParam))
        {
            HotkeyPressed?.Invoke((HotkeyAction)(int)message.WParam);
            return;
        }
        base.WndProc(ref message);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && IsHandleCreated)
        {
            foreach (var action in registered.Keys) { UnregisterHotKey(Handle, (int)action); }
            registered.Clear();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint window, int id);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
