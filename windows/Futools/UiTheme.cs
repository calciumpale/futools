using System;
using System.Drawing;
using System.Windows.Forms;

namespace Futools;

internal static class UiTheme
{
    internal static Color Surface => SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(247, 248, 250);
    internal static Color Ink => SystemColors.WindowText;
    internal static Color Muted => SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(81, 88, 99);
    internal static Color Accent => SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(0, 92, 184);
    internal static Color OnAccent => SystemInformation.HighContrast ? SystemColors.HighlightText : Color.White;

    internal static void Configure(Form form, string title, Size size, Size minimumSize)
    {
        form.Text = title;
        form.AccessibleName = title;
        form.Font = new Font("Segoe UI", 10f, FontStyle.Regular, GraphicsUnit.Point);
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.ClientSize = size;
        form.MinimumSize = minimumSize;
        form.BackColor = Surface;
        form.ForeColor = Ink;
        form.StartPosition = FormStartPosition.Manual;
    }

    internal static void CenterIn(Form form, Rectangle area)
    {
        form.Location = new Point(
            Math.Max(area.Left, area.Left + (area.Width - form.Width) / 2),
            Math.Max(area.Top, area.Top + (area.Height - form.Height) / 3));
    }

    internal static Label Label(string text, bool muted = false) => new()
    {
        AutoSize = true,
        Text = text,
        ForeColor = muted ? Muted : Ink,
        Margin = new Padding(0, 0, 8, 5),
    };

    internal static Button Button(string title, bool primary = false)
    {
        var button = new Button
        {
            Text = title,
            AutoSize = true,
            MinimumSize = new Size(65, 34),
            Margin = new Padding(0, 0, 6, 0),
            Padding = new Padding(8, 1, 8, 1),
        };
        if (primary && !SystemInformation.HighContrast)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            button.BackColor = Accent;
            button.ForeColor = OnAccent;
        }
        return button;
    }

    internal static string HotkeyText(Hotkey chord)
    {
        var text = "";
        if ((chord.Modifiers & 2) != 0) { text += "Ctrl+"; }
        if ((chord.Modifiers & 1) != 0) { text += "Alt+"; }
        if ((chord.Modifiers & 4) != 0) { text += "Shift+"; }
        if ((chord.Modifiers & 8) != 0) { text += "Win+"; }
        return text + (chord.Key switch
        {
            Keys.D0 or Keys.D1 or Keys.D2 or Keys.D3 or Keys.D4 or Keys.D5 or Keys.D6 or Keys.D7 or Keys.D8 or Keys.D9
                => chord.Key.ToString()[1..],
            _ => chord.Key.ToString(),
        });
    }
}
