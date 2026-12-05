using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Futools;

internal static class WinInterop
{
    public static async Task<bool> TryPasteAsync(nint target, string text)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Clipboard.SetText(text, TextDataFormat.UnicodeText);
                break;
            }
            catch (ExternalException) when (attempt < 3)
            {
                await Task.Delay(30);
            }
        }
        var clipboard = GetClipboardSequenceNumber();
        if (target == 0 || !IsWindow(target)) return false;

        var foreground = GetForegroundWindow();
        if (foreground != target)
        {
            if (foreground != 0)
            {
                GetWindowThreadProcessId(foreground, out var current);
                if (current != Environment.ProcessId) return false;
            }
            if (!SetForegroundWindow(target)) return false;
        }

        await Task.Delay(70);
        if (GetForegroundWindow() != target || GetClipboardSequenceNumber() != clipboard ||
            IsPressed(Keys.ControlKey) || IsPressed(Keys.ShiftKey) || IsPressed(Keys.Menu))
            return false;

        Input[] keys = [Keyboard(Keys.ControlKey), Keyboard(Keys.V), Keyboard(Keys.V, release: true),
            Keyboard(Keys.ControlKey, release: true)];
        var sent = SendInput((uint)keys.Length, keys, Marshal.SizeOf<Input>());
        if (sent == keys.Length) return true;
        if (sent > 0)
        {
            Input[] releaseKeys = [Keyboard(Keys.V, release: true), Keyboard(Keys.ControlKey, release: true)];
            SendInput((uint)releaseKeys.Length, releaseKeys, Marshal.SizeOf<Input>());
        }
        return false;
    }

    private static bool IsPressed(Keys key) => (GetAsyncKeyState((int)key) & 0x8000) != 0;

    private static Input Keyboard(Keys key, bool release = false) => new()
    {
        Type = 1,
        Data = new InputValue
        {
            Keyboard = new KeyboardInput { Key = (ushort)key, Flags = release ? 2u : 0u }
        }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputValue Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputValue
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Key;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint Data;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [DllImport("user32.dll")]
    public static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
