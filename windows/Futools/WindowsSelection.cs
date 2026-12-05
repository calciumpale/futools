using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Forms;

namespace Futools;

internal sealed class WindowsSelection : IDisposable
{
    private const int SelectionLimit = 12_000;
    private readonly Action<string> translate;
    private readonly Action<string> search;
    private readonly WindowsSelectionObserver observer;
    private readonly System.Windows.Forms.Timer dismissTimer = new() { Interval = 160 };
    private WindowsSelectionPopup? popup;
    private nint popupTarget;
    private Point? press;
    private Point previousClick;
    private nint previousClickTarget;
    private long previousClickTime;
    private int requestVersion;
    private int readerActive;
    private bool disposed;

    internal WindowsSelection(Control dispatcher, Action<string> translate, Action<string> search, Func<bool>? suppress = null)
    {
        this.translate = translate;
        this.search = search;
        Suppress = suppress;
        observer = new WindowsSelectionObserver(
            (point, left) => WindowsSelectionObserver.Post(dispatcher, () => MouseDown(point, left)),
            point => WindowsSelectionObserver.Post(dispatcher, () => _ = MouseUpAsync(point)),
            key =>
            {
                if (key == Keys.Escape && popup is not null) WindowsSelectionObserver.Post(dispatcher, Dismiss);
                return false;
            });
        dismissTimer.Tick += (_, _) =>
        {
            if (WinInterop.GetForegroundWindow() != popupTarget || Suppress?.Invoke() == true) Dismiss();
        };
    }

    internal Func<bool>? Suppress { get; set; }

    internal Task<string?> ReadSelectionAsync() => ReadSelectionAsync(WinInterop.GetForegroundWindow());

    internal void Dismiss()
    {
        requestVersion++;
        press = null;
        dismissTimer.Stop();
        var previous = popup;
        popup = null;
        previous?.Dispose();
    }

    private void MouseDown(Point point, bool left)
    {
        if (disposed || popup?.Bounds.Contains(point) == true) return;
        Dismiss();
        if (left && Suppress?.Invoke() != true) press = point;
    }

    private async Task MouseUpAsync(Point point)
    {
        if (press is not { } start || disposed || Suppress?.Invoke() == true) return;
        press = null;
        var now = Environment.TickCount64;
        var target = WinInterop.GetForegroundWindow();
        var drag = Math.Abs(start.X - point.X) >= SystemInformation.DragSize.Width
            || Math.Abs(start.Y - point.Y) >= SystemInformation.DragSize.Height;
        var doubleClick = target == previousClickTarget && now - previousClickTime <= SystemInformation.DoubleClickTime
            && Math.Abs(previousClick.X - point.X) <= SystemInformation.DoubleClickSize.Width / 2
            && Math.Abs(previousClick.Y - point.Y) <= SystemInformation.DoubleClickSize.Height / 2;
        previousClickTime = drag || doubleClick ? 0 : now;
        previousClickTarget = target;
        previousClick = point;
        if (!drag && !doubleClick) return;

        var version = ++requestVersion;
        // Providers expose the final selection after the target receives MouseUp.
        await Task.Delay(100);
        if (disposed || version != requestVersion || Suppress?.Invoke() == true) return;
        var text = await ReadSelectionAsync(target, point);
        if (text is null || disposed || version != requestVersion || Suppress?.Invoke() == true
            || WinInterop.GetForegroundWindow() != target) return;
        ShowPopup(point, target, text);
    }

    private async Task<string?> ReadSelectionAsync(nint target, Point? pointer = null)
    {
        var process = WindowsSelectionObserver.ForegroundProcess(target);
        if (disposed || target == 0 || process == 0 || process == Environment.ProcessId
            || Interlocked.CompareExchange(ref readerActive, 1, 0) != 0) return null;

        // UI Automation providers can be slow or blocked. Keep a single MTA request in flight.
        var operation = Task.Run(() =>
        {
            try { return ReadText(target, process, pointer); }
            finally { Interlocked.Exchange(ref readerActive, 0); }
        });
        try
        {
            var text = await operation.WaitAsync(TimeSpan.FromMilliseconds(600));
            return WinInterop.GetForegroundWindow() == target ? text : null;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private static string? ReadText(nint target, uint process, Point? pointer)
    {
        try
        {
            if (WinInterop.GetForegroundWindow() != target) return null;
            var focus = AutomationElement.FocusedElement;
            if (focus is null || focus.Current.IsPassword || focus.Current.ProcessId != process) return null;
            var selected = TextFrom(focus, process);
            if (selected is not null || pointer is not { } anchor || WindowsSelectionObserver.RootWindowAt(anchor) != target
                || WinInterop.GetForegroundWindow() != target) return selected;
            return TextFrom(AutomationElement.FromPoint(new System.Windows.Point(anchor.X, anchor.Y)), process);
        }
        catch (Exception error) when (error is COMException or ElementNotAvailableException or InvalidOperationException or UnauthorizedAccessException)
        {
            // A provider can exit, withhold selection, or be at a higher privilege level.
        }
        return null;
    }

    private static string? TextFrom(AutomationElement? element, uint process)
    {
        for (var depth = 0; element is not null && depth < 6; depth++)
        {
            if (element.Current.IsPassword || element.Current.ProcessId != process) return null;
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out var value) && value is TextPattern text)
            {
                var selection = text.GetSelection();
                if (selection is not { Length: >= 1 and <= 8 }) return null;
                var parts = new List<string>();
                var remaining = SelectionLimit;
                foreach (var range in selection)
                {
                    var separator = parts.Count > 0 ? 1 : 0;
                    var part = range.GetText(Math.Max(1, remaining - separator + 1));
                    if (string.IsNullOrWhiteSpace(part)) continue;
                    if (part.Length + separator > remaining) return null;
                    parts.Add(part);
                    remaining -= part.Length + separator;
                }
                return parts.Count == 0 ? null : string.Join('\n', parts);
            }
            element = TreeWalker.ControlViewWalker.GetParent(element);
        }
        return null;
    }

    private void ShowPopup(Point point, nint target, string text)
    {
        Dismiss();
        var panel = new WindowsSelectionPopup(new Size(152, 36)) { BackColor = Color.FromArgb(24, 31, 45) };
        var translateButton = MakeButton("翻译", 4, translate);
        var searchButton = MakeButton("搜索", 77, search);
        panel.Controls.AddRange([translateButton, searchButton]);
        popup = panel;
        popupTarget = target;
        panel.PlaceNear(point);
        panel.Show();
        dismissTimer.Start();

        Button MakeButton(string title, int left, Action<string> action)
        {
            var button = new Button
            {
                Text = title, FlatStyle = FlatStyle.Flat, TabStop = false,
                Location = new Point(left, 4), Size = new Size(71, 28),
                BackColor = Color.FromArgb(36, 45, 62), ForeColor = Color.White,
            };
            button.FlatAppearance.BorderSize = 0;
            button.Click += (_, _) =>
            {
                if (popup != panel || WinInterop.GetForegroundWindow() != target) return;
                Dismiss();
                action(text);
            };
            return button;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        observer.Dispose();
        Dismiss();
        dismissTimer.Dispose();
    }
}
