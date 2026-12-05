using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Futools;

internal enum HotkeyAction { Palette = 1, Screenshot, Selection }

internal sealed class TrayApplication : ApplicationContext
{
    private readonly SettingsStore store;
    private readonly TrayMessageWindow host = new();
    private readonly PaletteForm palette;
    private readonly SettingsForm settings;
    private readonly WeChatInboxForm inbox;
    private readonly WindowsCapture? capture;
    private readonly WindowsSelection? selection;
    private readonly NotifyIcon tray = new();
    private readonly ContextMenuStrip menu = new();
    private readonly Icon? icon;
    private readonly Dictionary<HotkeyAction, ToolStripMenuItem> menuActions = new();
    private int selectionVersion;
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
        inbox.MayCopy = () => !pasting && capture?.ProtectsClipboard != true;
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
        if (menuActions.Count != 3 || !host.IsHandleCreated || store.Settings.Prompts is null)
        {
            throw new InvalidOperationException("Unable to initialize the tray and prompt store.");
        }
        _ = palette.Handle;
        _ = settings.Handle;
        _ = inbox.Handle;
    }

    private bool IsOwnWindowVisible => disposed || pasting || readingSelection || palette.Visible || settings.Visible || inbox.Visible;

    private void HandleHotkey(HotkeyAction action)
    {
        if (settings.Visible && settings.ContainsFocus && settings.ReceiveRegisteredHotkey(GetHotkey(action))) { return; }
        switch (action)
        {
            case HotkeyAction.Palette: OpenPalette(); break;
            case HotkeyAction.Screenshot: BeginScreenshot(); break;
            case HotkeyAction.Selection: _ = OpenSelectionAsync(); break;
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
        InvalidateSelectionRead();
        selection?.Dismiss();
        palette.Dismiss();
        capture?.Start();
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
        _ => store.Settings.SelectionHotkey,
    };

    private void SetHotkey(HotkeyAction action, Hotkey key)
    {
        switch (action)
        {
            case HotkeyAction.Palette: store.Settings.PaletteHotkey = key; break;
            case HotkeyAction.Screenshot: store.Settings.ScreenshotHotkey = key; break;
            case HotkeyAction.Selection: store.Settings.SelectionHotkey = key; break;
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
        _ => "划词翻译与搜索",
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            InvalidateSelectionRead();
            tray.Visible = false;
            selection?.Dispose();
            capture?.Dispose();
            inbox.Shutdown();
            inbox.Dispose();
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
