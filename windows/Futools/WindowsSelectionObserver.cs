using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Futools;

// Passive native input notifications. Actions that can block are posted to the UI loop.
internal sealed class WindowsSelectionObserver : IDisposable
{
    private const int LeftDown = 0x0201;
    private const int LeftUp = 0x0202;
    private const int RightDown = 0x0204;
    private const int MiddleDown = 0x0207;
    private const int ExtraDown = 0x020B;

    private readonly HookProcedure mouseProcedure;
    private readonly HookProcedure keyboardProcedure;
    private readonly Action<Point, bool>? mouseDown;
    private readonly Action<Point>? leftUp;
    private readonly Func<Keys, bool>? keyDown;
    private nint mouseHook;
    private nint keyboardHook;

    internal WindowsSelectionObserver(Action<Point, bool>? mouseDown, Action<Point>? leftUp, Func<Keys, bool>? keyDown = null)
    {
        this.mouseDown = mouseDown;
        this.leftUp = leftUp;
        this.keyDown = keyDown;
        mouseProcedure = MouseInput;
        keyboardProcedure = KeyboardInput;
        var module = GetModuleHandleW(null);
        if (mouseDown is not null || leftUp is not null)
        {
            mouseHook = SetWindowsHookExW(14, mouseProcedure, module, 0);
        }
        if (keyDown is not null)
        {
            keyboardHook = SetWindowsHookExW(13, keyboardProcedure, module, 0);
        }
    }

    internal bool HasMouse => mouseHook != 0;
    internal bool HasKeyboard => keyboardHook != 0;

    internal static uint ForegroundProcess(nint window)
    {
        _ = GetWindowThreadProcessId(window, out var process);
        return process;
    }

    internal static bool IsPasteModifierDown => GetAsyncKeyState(0x11) < 0
        && GetAsyncKeyState(0x10) >= 0 && GetAsyncKeyState(0x12) >= 0
        && GetAsyncKeyState(0x5B) >= 0 && GetAsyncKeyState(0x5C) >= 0;

    internal static nint RootWindowAt(Point point) => GetAncestor(WindowFromPoint(new NativePoint(point.X, point.Y)), 2);

    internal static void Post(Control target, Action action)
    {
        if (target.IsDisposed || !target.IsHandleCreated) return;
        try
        {
            target.BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // The WinForms dispatcher can close between the check and dispatch.
        }
    }

    private nint MouseInput(int code, nint message, nint data)
    {
        if (code == 0)
        {
            var identifier = (int)message;
            if (identifier is LeftDown or RightDown or MiddleDown or ExtraDown)
            {
                mouseDown?.Invoke(new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4)), identifier == LeftDown);
            }
            else if (identifier == LeftUp)
            {
                leftUp?.Invoke(new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4)));
            }
        }
        return CallNextHookEx(0, code, message, data);
    }

    private nint KeyboardInput(int code, nint message, nint data)
    {
        if (code == 0 && ((int)message is 0x0100 or 0x0104))
        {
            var key = (Keys)Marshal.ReadInt32(data);
            if ((key is Keys.Escape or Keys.V) && keyDown?.Invoke(key) == true) return 1;
        }
        return CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        if (mouseHook != 0) UnhookWindowsHookEx(mouseHook);
        if (keyboardHook != 0) UnhookWindowsHookEx(keyboardHook);
        mouseHook = keyboardHook = 0;
    }

    private delegate nint HookProcedure(int code, nint message, nint data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int id, HookProcedure callback, nint module, uint thread);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? name);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flag);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativePoint(int x, int y)
    {
        public readonly int X = x;
        public readonly int Y = y;
    }
}

internal class WindowsSelectionPopup : Form
{
    internal WindowsSelectionPopup(Size size)
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ClientSize = size;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return parameters;
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0021) // WM_MOUSEACTIVATE
        {
            message.Result = 3; // MA_NOACTIVATE, deliver the click to the button.
            return;
        }
        base.WndProc(ref message);
    }

    internal void PlaceNear(Point anchor)
    {
        var area = Screen.FromPoint(anchor).WorkingArea;
        var x = Math.Clamp(anchor.X + 8, area.Left, Math.Max(area.Left, area.Right - Width));
        var preferredY = anchor.Y + 12;
        if (preferredY + Height > area.Bottom) preferredY = anchor.Y - Height - 10;
        Location = new Point(x, Math.Clamp(preferredY, area.Top, Math.Max(area.Top, area.Bottom - Height)));
    }
}
