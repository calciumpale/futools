using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Futools;

internal sealed class WindowsDockTarget
{
    private static readonly SemaphoreSlim UiAutomationGate = new(1);
    private readonly Rectangle initialWindow;
    private readonly Rectangle initialComposer;
    private readonly AutomationElement? composer;

    private WindowsDockTarget(nint handle, uint processId, string processName, Rectangle window, Rectangle input, AutomationElement? editor)
    {
        Handle = handle;
        ProcessId = processId;
        ProcessName = processName;
        initialWindow = window;
        initialComposer = input;
        composer = editor;
    }

    internal nint Handle { get; }
    internal uint ProcessId { get; }
    internal string ProcessName { get; }
    internal string ChatAppName => ProcessName.ToLowerInvariant() switch
    {
        "wechat" or "weixin" => "微信",
        "wxwork" or "wework" => "企业微信",
        "feishu" => "飞书",
        "lark" => "Lark",
        "dingtalk" or "dingtalklauncher" => "钉钉",
        _ => "",
    };
    internal bool IsLive => IsSameWindow(Handle, ProcessId) && IsWindowVisible(Handle) && !IsIconic(Handle);
    internal bool IsForeground => IsLive && WinInterop.GetForegroundWindow() == Handle;
    internal Rectangle WindowBounds => TryGetWindowBounds(out var bounds) ? bounds : Rectangle.Empty;
    internal Rectangle ComposerBounds
    {
        get
        {
            if (initialComposer.IsEmpty || !TryGetWindowBounds(out var current)) return Rectangle.Empty;
            var left = current.Left + Scale(initialComposer.Left - initialWindow.Left, current.Width, initialWindow.Width);
            var top = current.Top + Scale(initialComposer.Top - initialWindow.Top, current.Height, initialWindow.Height);
            var right = current.Left + Scale(initialComposer.Right - initialWindow.Left, current.Width, initialWindow.Width);
            var bottom = current.Top + Scale(initialComposer.Bottom - initialWindow.Top, current.Height, initialWindow.Height);
            return Rectangle.Intersect(current, Rectangle.FromLTRB(left, top, right, bottom));
        }
    }

    internal static async Task<WindowsDockTarget?> CaptureAsync(nint window, CancellationToken cancellationToken = default)
    {
        if (window == 0 || WinInterop.GetForegroundWindow() != window ||
            GetWindowThreadProcessId(window, out var pid) == 0 || pid == Environment.ProcessId ||
            !ReadBounds(window, out var bounds)) return null;
        string processName;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            processName = process.ProcessName;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception) { return null; }

        (Rectangle Bounds, AutomationElement? Editor, bool Password) input = default;
        if (UiAutomationGate.Wait(0))
        {
            var read = Task.Run(() =>
            {
                try { return FindComposer(window, pid, bounds); }
                finally { UiAutomationGate.Release(); }
            });
            try { input = await read.WaitAsync(TimeSpan.FromMilliseconds(450), cancellationToken); }
            catch (TimeoutException) { }
        }
        if (input.Password || !IsSameWindow(window, pid) || WinInterop.GetForegroundWindow() != window) return null;
        return new WindowsDockTarget(window, pid, processName, bounds, input.Bounds, input.Editor);
    }

    internal bool TryGetWindowBounds(out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        return IsLive && ReadBounds(Handle, out bounds);
    }

    internal bool TryActivate() => IsLive && WinInterop.TryRestoreForeground(Handle, ProcessId);

    internal Task<bool> TryPasteTextAsync(string text, CancellationToken cancellationToken = default) =>
        WinInterop.TryPasteAsync(this, text, cancellationToken);

    internal Task<bool> TryPasteFileAsync(string path, CancellationToken cancellationToken = default) =>
        WinInterop.TryPasteFileAsync(this, path, cancellationToken);

    internal async Task RestoreComposerAsync(CancellationToken cancellationToken)
    {
        if (composer is null || !IsForeground || !UiAutomationGate.Wait(0)) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMilliseconds(250));
        var token = limit.Token;
        var focus = Task.Run(() =>
        {
            try
            {
                if (composer.Current.ProcessId == ProcessId && !composer.Current.IsPassword &&
                    composer.Current.IsKeyboardFocusable && IsForeground && !token.IsCancellationRequested)
                    composer.SetFocus();
            }
            catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or COMException) { }
            finally { UiAutomationGate.Release(); }
        });
        try { await focus.WaitAsync(token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
    }

    internal static bool IsSameWindow(nint handle, uint processId) =>
        handle != 0 && GetWindowThreadProcessId(handle, out var actual) != 0 && actual == processId;

    private static (Rectangle, AutomationElement?, bool) FindComposer(nint window, uint pid, Rectangle windowBounds)
    {
        try
        {
            if (WinInterop.GetForegroundWindow() != window) return default;
            var focused = AutomationElement.FocusedElement;
            if (focused is null || focused.Current.ProcessId != pid) return default;
            if (focused.Current.IsPassword) return (Rectangle.Empty, null, true);
            for (var element = focused; element is not null && element.Current.ProcessId == pid; element = TreeWalker.ControlViewWalker.GetParent(element))
            {
                var current = element.Current;
                if (current.IsPassword) return (Rectangle.Empty, null, true);
                var type = current.ControlType;
                var rect = current.BoundingRectangle;
                if (type != ControlType.Edit && type != ControlType.Document) continue;
                if (rect.IsEmpty || !double.IsFinite(rect.X + rect.Y + rect.Width + rect.Height) || rect.Width < 36 || rect.Height < 12 ||
                    rect.Width > windowBounds.Width + 24 || rect.Height > windowBounds.Height * 0.55) continue;
                var bounds = Rectangle.Intersect(windowBounds, Rectangle.FromLTRB(
                    (int)Math.Floor(rect.Left), (int)Math.Floor(rect.Top), (int)Math.Ceiling(rect.Right), (int)Math.Ceiling(rect.Bottom)));
                if (!bounds.IsEmpty) return (bounds, current.IsKeyboardFocusable ? element : focused, false);
            }
        }
        catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or COMException) { }
        return default;
    }

    private static int Scale(int amount, int current, int initial) => (int)Math.Round((double)amount * current / Math.Max(initial, 1));

    private static bool ReadBounds(nint window, out Rectangle bounds)
    {
        if (DwmGetWindowAttribute(window, 9, out var frame, Marshal.SizeOf<NativeRectangle>()) != 0 &&
            !GetWindowRect(window, out frame))
        {
            bounds = Rectangle.Empty;
            return false;
        }
        bounds = Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
        return bounds.Width > 0 && bounds.Height > 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRectangle { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRectangle bounds);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, uint attribute, out NativeRectangle bounds, int size);
}
