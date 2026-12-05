using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace Futools;

internal sealed class CompactForm : Form
{
    private readonly DeepSeekClient api;
    private readonly Func<WindowsDockTarget, CancellationToken, Task<byte[]?>> captureChat;
    private readonly Action<string, string> notice;
    private readonly TextBox draft = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 6, 8, 0) };
    private readonly Button microphone = UiTheme.Button("🎙");
    private readonly Button context = UiTheme.Button("框选消息");
    private readonly Button apply = UiTheme.Button("优化提示词", primary: true);
    private readonly Label feedback = UiTheme.Label("", muted: true);
    private readonly ToolTip tips = new();
    private readonly System.Windows.Forms.Timer follow = new() { Interval = 130 };
    private readonly WindowsVoice voice;
    private WindowsDockTarget? target;
    private CancellationTokenSource? request;
    private bool activateOnShow;
    private bool capturing;
    private bool dismissing;
    private string? chatText;

    internal CompactForm(DeepSeekClient api, Func<WindowsDockTarget, CancellationToken, Task<byte[]?>> captureChat, Action<string, string> notice)
    {
        this.api = api;
        this.captureChat = captureChat;
        this.notice = notice;
        UiTheme.Configure(this, "futools 精简模式", new Size(540, 57), Size.Empty);
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;

        var column = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(10, 6, 8, 4) };
        column.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        column.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        microphone.MinimumSize = new Size(34, 34);
        microphone.Padding = new Padding(3, 0, 3, 0);
        microphone.AccessibleName = "按住说话";
        tips.SetToolTip(microphone, "按住麦克风或 F8 说话，松手后转成文字");
        tips.SetToolTip(context, "框选聊天消息并使用 DeepSeek OCR 识别");
        context.Click += async (_, _) => await ReadChatAsync();
        apply.Click += async (_, _) => await ApplyAsync();
        draft.TextChanged += (_, _) => UpdateButtons();
        row.Controls.Add(draft, 0, 0);
        row.Controls.Add(context, 1, 0);
        row.Controls.Add(microphone, 2, 0);
        row.Controls.Add(apply, 3, 0);
        feedback.AutoEllipsis = true;
        feedback.Dock = DockStyle.Fill;
        feedback.Visible = false;
        column.Controls.Add(row, 0, 0);
        column.Controls.Add(feedback, 0, 1);
        Controls.Add(column);
        follow.Tick += (_, _) => UpdateDock();
        voice = new WindowsVoice(microphone, text => draft.SelectedText = text, (_, message) =>
        {
            SetFeedback(message);
            UpdateButtons();
        });
    }

    internal bool IsOpen => target is not null;
    internal bool IsDelivering { get; private set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<bool>? SuppressOverlay { get; set; }
    protected override bool ShowWithoutActivation => !activateOnShow;

    internal void Open(WindowsDockTarget anchor)
    {
        Dismiss();
        target = anchor;
        var inChat = anchor.ChatAppName.Length > 0;
        draft.PlaceholderText = inChat ? "想怎么回（可选）" : "输入提示词";
        draft.AccessibleName = inChat ? "回复草稿" : "提示词草稿";
        context.Text = "框选消息";
        context.Visible = inChat;
        apply.Text = inChat ? "建议回复" : "优化提示词";
        if (anchor.ComposerBounds.IsEmpty && !inChat)
            tips.SetToolTip(draft, "当前应用未提供输入框位置，精简模式会贴在窗口边缘。");
        else tips.SetToolTip(draft, "Ctrl+Enter 生成并填回原输入框");
        PositionAt(anchor);
        activateOnShow = true;
        try { Show(); Activate(); draft.Focus(); }
        finally { activateOnShow = false; }
        UpdateButtons();
        follow.Start();
    }

    internal void Dismiss()
    {
        if (dismissing) return;
        dismissing = true;
        try
        {
            target = null;
            follow.Stop();
            request?.Cancel();
            request = null;
            voice.Cancel();
            capturing = false;
            chatText = null;
            draft.Clear();
            SetFeedback(null);
            Hide();
        }
        finally { dismissing = false; }
    }

    private async Task ReadChatAsync()
    {
        if (request is not null || target is not { } anchor || anchor.ChatAppName.Length == 0) return;
        using var operation = new CancellationTokenSource();
        request = operation;
        SetFeedback("框选聊天消息，截图将用于 DeepSeek OCR。");
        capturing = true;
        UpdateButtons();
        try
        {
            var selection = captureChat(anchor, operation.Token);
            Hide();
            var png = await selection;
            if (request != operation) return;
            capturing = false;
            if (png is null) { SetFeedback("已取消框选。"); return; }
            SetFeedback("正在识别会话…");
            UpdateDock();
            var recognized = await api.RecognizeAsync(png, operation.Token);
            if (request != operation) return;
            chatText = recognized;
            context.Text = "重新框选";
            SetFeedback("已识别会话。需要核对说话人时，可在侧边 Copilot 中编辑上下文。");
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (request == operation) SetFeedback(error is InvalidOperationException ? error.Message : "无法识别会话，请重试。");
        }
        finally { FinishOperation(operation); }
    }

    private async Task ApplyAsync()
    {
        if (request is not null || voice.State != WindowsVoice.Phase.Idle || target is not { } anchor) return;
        var original = draft.Text.Trim();
        var conversation = chatText ?? "";
        if (original.Length == 0 && conversation.Length == 0) return;
        using var operation = new CancellationTokenSource();
        request = operation;
        SetFeedback(anchor.ChatAppName.Length == 0 ? "正在优化…" : "正在生成回复…");
        UpdateButtons();
        try
        {
            var value = anchor.ChatAppName.Length == 0
                ? await api.OptimizeAsync(original, operation.Token)
                : (await api.ReplyAsync(anchor.ChatAppName, conversation, original, "自然", 1, operation.Token))[0];
            if (request != operation) return;
            if (!anchor.IsForeground && !ContainsFocus)
            {
                draft.Text = value;
                SetFeedback("已生成。回到原窗口后可复制这段文字。");
                return;
            }
            IsDelivering = true;
            try
            {
                var delivered = await anchor.TryPasteTextAsync(value, operation.Token);
                if (request != operation) return;
                if (delivered)
                {
                    await Task.Delay(180, operation.Token);
                    if (draft.Text.Trim() == original) draft.Clear();
                    chatText = null;
                    context.Text = "框选消息";
                    SetFeedback(null);
                }
                else
                {
                    SetFeedback("已复制，回到输入框按 Ctrl+V。");
                    notice("已复制", "回到原输入框，按 Ctrl+V 粘贴。");
                }
            }
            finally { IsDelivering = false; }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (request == operation) SetFeedback(error is InvalidOperationException ? error.Message : "暂时无法完成，请重试。");
        }
        finally { FinishOperation(operation); }
    }

    private void FinishOperation(CancellationTokenSource operation)
    {
        if (request != operation) return;
        capturing = false;
        request = null;
        UpdateDock();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var ready = request is null;
        microphone.Enabled = ready;
        context.Enabled = ready && voice.State == WindowsVoice.Phase.Idle;
        apply.Enabled = ready && voice.State == WindowsVoice.Phase.Idle &&
            (!string.IsNullOrWhiteSpace(draft.Text) || !string.IsNullOrWhiteSpace(chatText));
    }

    private void UpdateDock()
    {
        if (target is not { } anchor) return;
        if (!WindowsDockTarget.IsSameWindow(anchor.Handle, anchor.ProcessId)) { Dismiss(); return; }
        if (capturing || SuppressOverlay?.Invoke() == true || !anchor.IsLive || (!anchor.IsForeground && !ContainsFocus))
        {
            if (Visible) { voice.Cancel(); Hide(); }
            return;
        }
        PositionAt(anchor);
        if (!Visible) Show();
    }

    private void PositionAt(WindowsDockTarget anchor)
    {
        var window = anchor.WindowBounds;
        if (window.IsEmpty) return;
        var editor = anchor.ComposerBounds;
        var area = Screen.FromRectangle(editor.IsEmpty ? window : editor).WorkingArea;
        var scale = DeviceDpi / 96f;
        var gap = Math.Max(8, (int)Math.Round(14 * scale));
        var desiredWidth = editor.IsEmpty ? (int)Math.Round(550 * scale) : editor.Width + 24;
        var minWidth = Math.Min(area.Width, (int)Math.Round((anchor.ChatAppName.Length > 0 ? 386 : 305) * scale));
        var width = Math.Clamp(desiredWidth, minWidth, Math.Min(area.Width, (int)Math.Round(820 * scale)));
        var height = (int)Math.Round((feedback.Text.Length > 0 ? 86 : 56) * scale) + (Height - ClientSize.Height);
        var bounds = CalculateBounds(window, editor, area, new Size(width, height), gap);
        if (Bounds != bounds) Bounds = bounds;
    }

    internal static Rectangle CalculateBounds(Rectangle window, Rectangle editor, Rectangle area, Size size, int gap)
    {
        var anchor = editor.IsEmpty ? window : editor;
        var width = Math.Min(size.Width, area.Width);
        var height = Math.Min(size.Height, area.Height);
        var left = Math.Clamp(anchor.Left + (anchor.Width - width) / 2, area.Left, area.Right - width);
        if (anchor.Top - gap - height >= area.Top) return new Rectangle(left, anchor.Top - gap - height, width, height);
        if (anchor.Bottom + gap + height <= area.Bottom) return new Rectangle(left, anchor.Bottom + gap, width, height);
        var top = Math.Clamp(anchor.Top, area.Top, area.Bottom - height);
        if (anchor.Right + gap + width <= area.Right) return new Rectangle(anchor.Right + gap, top, width, height);
        if (anchor.Left - gap - width >= area.Left) return new Rectangle(anchor.Left - gap - width, top, width, height);
        top = editor.IsEmpty ? Math.Clamp(window.Top + gap, area.Top, area.Bottom - height) :
            (anchor.Top - area.Top >= area.Bottom - anchor.Bottom ? area.Top : area.Bottom - height);
        return new Rectangle(left, top, width, height);
    }

    private void SetFeedback(string? message)
    {
        feedback.Text = message ?? "";
        feedback.Visible = !string.IsNullOrWhiteSpace(message);
        tips.SetToolTip(feedback, message ?? "");
        if (target is { } anchor) PositionAt(anchor);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F8 && microphone.Enabled)
        {
            voice.Begin();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F8 && voice.State == WindowsVoice.Phase.Recording)
        {
            voice.Finish();
            e.Handled = true;
        }
        base.OnKeyUp(e);
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (keyData == Keys.Escape) { Dismiss(); return true; }
        if (keyData == (Keys.Control | Keys.Enter)) { _ = ApplyAsync(); return true; }
        return base.ProcessCmdKey(ref message, keyData);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        if (voice.State == WindowsVoice.Phase.Recording) voice.Cancel();
        base.OnDeactivate(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Dismiss(); }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Dismiss();
            follow.Dispose();
            voice.Dispose();
            tips.Dispose();
        }
        base.Dispose(disposing);
    }
}
