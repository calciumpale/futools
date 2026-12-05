using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace Futools;

internal sealed class ChatCopilotForm : Form
{
    private enum Work { Replies, Ocr }
    private static readonly string[] Tones = ["自然", "活泼", "沉稳", "简洁", "礼貌", "搞怪", "反讽", "有趣", "正式"];
    private const int ContextLimit = 3_500;
    private readonly DeepSeekClient api;
    private readonly Func<WindowsDockTarget, CancellationToken, Task<byte[]?>> capture;
    private readonly Action<string, string> notice;
    private readonly System.Windows.Forms.Timer follow = new() { Interval = 230 };
    private readonly TextBox context = new()
    {
        Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical,
        AccessibleName = "对话内容", MaxLength = 20_000,
    };
    private readonly TextBox draft = new()
    {
        Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical,
        AccessibleName = "我想说的话", MaxLength = 3_000,
    };
    private readonly ComboBox tone = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 75, AccessibleName = "回复语气" };
    private readonly ComboBox count = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 63, AccessibleName = "回复条数" };
    private readonly Button chooseRegion = UiTheme.Button("框选消息");
    private readonly Button pasteContext = UiTheme.Button("粘贴内容");
    private readonly Button ocr = UiTheme.Button("OCR 识别");
    private readonly Button discardImage = UiTheme.Button("移除截图");
    private readonly Button suggest = UiTheme.Button("建议回复", primary: true);
    private readonly Button pressToSpeak = UiTheme.Button("按住说话");
    private readonly Label header = UiTheme.Label("聊天 Copilot");
    private readonly Label imageStatus = UiTheme.Label("", muted: true);
    private readonly Label status = UiTheme.Label("", muted: true);
    private readonly FlowLayoutPanel candidates = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
        AccessibleName = "候选回复",
    };
    private readonly ChatCopilotAgent agent;
    private readonly WindowsVoice voice;
    private WindowsDockTarget? target;
    private CancellationTokenSource? captureRequest;
    private CancellationTokenSource? request;
    private CancellationTokenSource? deliveryRequest;
    private byte[]? pendingImage;
    private Work? activeWork;
    private bool resetting;
    private bool passiveShow;

    internal ChatCopilotForm(DeepSeekClient api, Func<WindowsDockTarget, CancellationToken, Task<byte[]?>> capture, Action<string, string> notice)
    {
        this.api = api;
        this.capture = capture;
        this.notice = notice;
        UiTheme.Configure(this, "futools · 聊天 Copilot", new Size(358, 670), Size.Empty);
        Padding = new Padding(7);
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        ShowInTaskbar = false;
        TopMost = true;
        var materialStore = new ChatCopilotLibraryStore();
        agent = new ChatCopilotAgent(api, materialStore, ConversationText, InsertText);
        var tabs = new TabControl { Dock = DockStyle.Fill, AccessibleName = "聊天 Copilot 页面" };
        tabs.TabPages.Add(new TabPage("建议回复"));
        tabs.TabPages.Add(new TabPage("资料库"));
        tabs.TabPages.Add(new TabPage("Agent"));
        tabs.TabPages[0].Controls.Add(BuildReplies());
        tabs.TabPages[1].Controls.Add(new ChatCopilotLibrary(materialStore, InsertText, InsertFile));
        tabs.TabPages[2].Controls.Add(agent);
        tabs.SelectedIndexChanged += (_, _) => { if (tabs.SelectedIndex != 0) voice?.Cancel(); };

        var shell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        shell.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        shell.Controls.Add(header, 0, 0);
        shell.Controls.Add(tabs, 0, 1);
        Controls.Add(shell);
        voice = new WindowsVoice(pressToSpeak, InsertTranscript, VoiceChanged);
        follow.Tick += (_, _) => FollowTarget();
        FormClosing += (_, args) =>
        {
            if (args.CloseReason != CloseReason.UserClosing) return;
            args.Cancel = true;
            Dismiss();
        };
        candidates.SizeChanged += (_, _) => ResizeCandidates();
        UpdateReplyActions();
    }

    internal bool IsOpen => target is not null;
    internal bool IsCapturing => captureRequest is not null;
    internal bool IsDelivering => deliveryRequest is not null;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<bool>? SuppressOverlay { get; set; }
    protected override bool ShowWithoutActivation => passiveShow;

    internal void Open(WindowsDockTarget destination)
    {
        if (!destination.IsLive || destination.ChatAppName.Length == 0) return;
        if (target?.Handle != destination.Handle || target?.ProcessId != destination.ProcessId) Dismiss();
        target = destination;
        header.Text = $"{destination.ChatAppName} · 聊天 Copilot";
        if (!Attach()) { Dismiss(); return; }
        if (!Visible) Show();
        Activate();
        follow.Start();
    }

    internal void Dismiss()
    {
        resetting = true;
        follow.Stop();
        CancelCapture();
        CancelWork();
        deliveryRequest?.Cancel();
        voice.Cancel();
        agent.Reset();
        target = null;
        context.Clear();
        draft.Clear();
        pendingImage = null;
        ClearCandidates();
        imageStatus.Text = "";
        status.Text = "生成时会将原文和草稿发送给 DeepSeek。";
        resetting = false;
        UpdateReplyActions();
        Hide();
    }

    private Control BuildReplies()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 10, Padding = new Padding(8) };
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 34));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 27));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 39));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        tone.Items.AddRange(Tones);
        tone.SelectedIndex = 0;
        count.Items.AddRange(["1 条", "2 条", "3 条"]);
        count.SelectedIndex = 0;
        pressToSpeak.AccessibleName = "按住说话，松开结束";
        imageStatus.MaximumSize = status.MaximumSize = new Size(280, 0);
        status.Text = "生成时会将原文和草稿发送给 DeepSeek。";
        panel.Controls.Add(ButtonRow(chooseRegion, pasteContext), 0, 0);
        panel.Controls.Add(UiTheme.Label("对话内容"), 0, 1);
        panel.Controls.Add(context, 0, 2);
        panel.Controls.Add(ButtonRow(imageStatus, ocr, discardImage), 0, 3);
        panel.Controls.Add(UiTheme.Label("我想说的话"), 0, 4);
        panel.Controls.Add(draft, 0, 5);
        panel.Controls.Add(ButtonRow(tone, count, pressToSpeak), 0, 6);
        panel.Controls.Add(ButtonRow(suggest), 0, 7);
        panel.Controls.Add(candidates, 0, 8);
        panel.Controls.Add(status, 0, 9);

        chooseRegion.Click += async (_, _) => await SelectRegionAsync();
        pasteContext.Click += (_, _) => ReadClipboard();
        ocr.Click += async (_, _) => await RunAsync(Work.Ocr);
        discardImage.Click += (_, _) =>
        {
            if (activeWork == Work.Ocr) CancelWork();
            pendingImage = null;
            status.Text = "已移除截图。";
            UpdateReplyActions();
        };
        suggest.Click += async (_, _) => await RunAsync(Work.Replies);
        context.TextChanged += (_, _) => ReplyInputChanged();
        draft.TextChanged += (_, _) => ReplyInputChanged();
        draft.KeyDown += async (_, args) =>
        {
            if (args.KeyData != (Keys.Control | Keys.Enter)) return;
            args.SuppressKeyPress = true;
            await RunAsync(Work.Replies);
        };
        return panel;
    }

    internal static FlowLayoutPanel ButtonRow(params Control[] items)
    {
        var result = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, WrapContents = true,
            Margin = new Padding(0, 3, 0, 3),
        };
        result.Controls.AddRange(items);
        return result;
    }

    private async Task SelectRegionAsync()
    {
        if (target is not { } original || !original.IsLive || IsCapturing || activeWork is not null) return;
        var pending = new CancellationTokenSource();
        captureRequest = pending;
        voice.Cancel();
        follow.Stop();
        Hide();
        try
        {
            var selected = await capture(original, pending.Token);
            if (!ReferenceEquals(captureRequest, pending) || pending.IsCancellationRequested || IsDisposed) return;
            if (selected is { Length: > 0 }) AttachImage(selected);
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!IsDisposed && ReferenceEquals(captureRequest, pending)) status.Text = "无法读取截图，请重新框选。";
        }
        finally
        {
            if (!IsDisposed && ReferenceEquals(captureRequest, pending))
            {
                captureRequest = null;
                if (original.IsLive && (original.IsForeground || OwnForeground()) && Attach())
                {
                    Show();
                    follow.Start();
                }
                else Dismiss();
            }
            pending.Dispose();
        }
    }

    private void ReadClipboard()
    {
        try
        {
            if (Clipboard.ContainsText() && Clipboard.GetText() is { Length: > 0 } text)
            {
                context.Text = LatestContext(text);
                status.Text = "已载入剪贴板文字。";
                return;
            }
            using var image = Clipboard.GetImage();
            if (image is null) { status.Text = "剪贴板没有文字或图片。"; return; }
            if ((long)image.Width * image.Height > 20_000_000) { status.Text = "图片过大，请先缩小选区。"; return; }
            using var memory = new MemoryStream();
            image.Save(memory, ImageFormat.Png);
            AttachImage(memory.ToArray());
        }
        catch (Exception) { status.Text = "无法读取剪贴板，请重试。"; }
    }

    private void AttachImage(byte[] data)
    {
        pendingImage = data;
        status.Text = "截图保留在本机，点「OCR 识别」后才会上传。";
        UpdateReplyActions();
    }

    private async Task RunAsync(Work work)
    {
        if (activeWork == work)
        {
            CancelWork();
            status.Text = "已取消。";
            UpdateReplyActions();
            return;
        }
        if (target is not { } destination || activeWork is not null || IsCapturing || IsDelivering) return;
        var chat = ConversationText();
        var intention = draft.Text.Trim();
        var image = pendingImage;
        if (work == Work.Ocr && image is null || work == Work.Replies && chat.Length == 0 && intention.Length == 0) return;
        var current = new CancellationTokenSource();
        request = current;
        activeWork = work;
        if (work == Work.Replies) ClearCandidates();
        status.Text = work == Work.Ocr ? "正在用 DeepSeek 识别截图…" : "正在生成建议…";
        UpdateReplyActions();
        try
        {
            if (work == Work.Ocr)
            {
                var text = await api.RecognizeAsync(image!, current.Token);
                if (!Current(current)) return;
                pendingImage = null;
                context.Text = LatestContext(text);
                status.Text = "已识别。可以先检查或修改文字。";
            }
            else
            {
                var replies = await api.ReplyAsync(destination.ChatAppName, chat, intention, tone.Text, count.SelectedIndex + 1, current.Token);
                if (!Current(current)) return;
                foreach (var reply in replies.Where(value => !string.IsNullOrWhiteSpace(value)))
                {
                    var candidate = UiTheme.Button(reply);
                    candidate.AutoSize = false;
                    candidate.UseMnemonic = false;
                    candidate.TextAlign = ContentAlignment.MiddleLeft;
                    candidate.AccessibleName = $"填入回复：{reply}";
                    candidate.Margin = new Padding(0, 0, 0, 5);
                    candidate.Click += (_, _) => InsertText(reply);
                    candidates.Controls.Add(candidate);
                }
                ResizeCandidates();
                status.Text = candidates.Controls.Count == 0 ? "未生成回复，请重试。" : "点击一条回复，填入原聊天框。";
            }
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (Current(current)) status.Text = error is InvalidOperationException ? error.Message : "请求失败，请检查网络后重试。";
        }
        finally
        {
            if (ReferenceEquals(request, current))
            {
                request = null;
                activeWork = null;
                if (!IsDisposed) UpdateReplyActions();
            }
            current.Dispose();
        }
    }

    private bool Current(CancellationTokenSource current) => !IsDisposed && ReferenceEquals(request, current) && !current.IsCancellationRequested;

    private void ClearCandidates()
    {
        while (candidates.Controls.Count > 0) candidates.Controls[0].Dispose();
    }

    private void ResizeCandidates()
    {
        int width = Math.Max(54, candidates.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2);
        foreach (Control child in candidates.Controls)
        {
            var metrics = TextRenderer.MeasureText(child.Text, child.Font, new Size(Math.Max(20, width - 20), 320), TextFormatFlags.WordBreak);
            child.Size = new Size(width, Math.Max(36, metrics.Height + 16));
        }
    }

    private void ReplyInputChanged()
    {
        if (resetting) return;
        if (activeWork == Work.Replies)
        {
            CancelWork();
            status.Text = "内容已修改，可重新生成。";
        }
        ClearCandidates();
        UpdateReplyActions();
    }

    private void UpdateReplyActions()
    {
        bool hasImage = pendingImage is not null;
        bool busy = activeWork is not null || IsCapturing || IsDelivering;
        imageStatus.Visible = ocr.Visible = discardImage.Visible = hasImage;
        imageStatus.Text = hasImage ? "截图待识别" : "";
        chooseRegion.Enabled = pasteContext.Enabled = !busy;
        ocr.Enabled = !busy || activeWork == Work.Ocr;
        ocr.Text = activeWork == Work.Ocr ? "取消识别" : "OCR 识别";
        discardImage.Enabled = !busy || activeWork == Work.Ocr;
        tone.Enabled = count.Enabled = !busy;
        suggest.Enabled = activeWork == Work.Replies || !busy && (!string.IsNullOrWhiteSpace(context.Text) || !string.IsNullOrWhiteSpace(draft.Text));
        suggest.Text = activeWork == Work.Replies ? "取消生成" : "建议回复";
        pressToSpeak.Enabled = !busy;
    }

    private void InsertTranscript(string text)
    {
        if (!Visible || IsDisposed || text.Length == 0) return;
        draft.SelectedText = text;
        draft.Focus();
    }

    private void VoiceChanged(WindowsVoice.Phase phase, string? message)
    {
        if (IsDisposed) return;
        pressToSpeak.Text = phase switch
        {
            WindowsVoice.Phase.Recording => "松开结束",
            WindowsVoice.Phase.Finishing => "正在转写…",
            _ => "按住说话",
        };
        if (!string.IsNullOrWhiteSpace(message)) status.Text = message;
    }

    private void InsertText(string text) => _ = DeliverAsync(text, file: false);
    private void InsertFile(string path) => _ = DeliverAsync(path, file: true);

    private async Task DeliverAsync(string value, bool file)
    {
        if (target is not { } destination || IsDelivering || IsCapturing || string.IsNullOrWhiteSpace(value)) return;
        using var delivery = new CancellationTokenSource();
        deliveryRequest = delivery;
        UpdateReplyActions();
        try
        {
            bool pasted = file ? await destination.TryPasteFileAsync(value, delivery.Token) : await destination.TryPasteTextAsync(value, delivery.Token);
            if (!delivery.IsCancellationRequested && !pasted)
                notice("已复制到剪贴板", "回到原聊天框后按 Ctrl+V。信息由你发送。");
        }
        catch (OperationCanceledException) when (delivery.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!delivery.IsCancellationRequested) notice("无法填入", "请确认原聊天窗口仍在，再试一次。");
        }
        finally
        {
            deliveryRequest = null;
            if (!IsDisposed) UpdateReplyActions();
        }
    }

    private string ConversationText() => LatestContext(context.Text.Trim());

    private static string LatestContext(string text)
    {
        if (text.Length <= ContextLimit) return text;
        int start = text.Length - ContextLimit;
        if (char.IsLowSurrogate(text[start])) start++;
        return text[start..];
    }

    private void CancelWork()
    {
        var old = request;
        request = null;
        activeWork = null;
        old?.Cancel();
    }

    private void CancelCapture()
    {
        var old = captureRequest;
        captureRequest = null;
        old?.Cancel();
    }

    private void FollowTarget()
    {
        if (target is not { } window || !window.IsLive || (!window.IsForeground && !OwnForeground()) || !Attach())
        {
            Dismiss();
            return;
        }
        if (SuppressOverlay?.Invoke() == true)
        {
            if (Visible) { voice.Cancel(); Hide(); }
            return;
        }
        if (!Visible)
        {
            passiveShow = true;
            try { Show(); }
            finally { passiveShow = false; }
        }
    }

    private bool Attach()
    {
        if (target is not { } window || !window.TryGetWindowBounds(out var bounds) || IsIconic(window.Handle)) return false;
        var workArea = Screen.FromHandle(window.Handle).WorkingArea;
        int dpi = (int)Math.Max(96, GetDpiForWindow(window.Handle));
        var position = Placement(bounds, workArea, window.ComposerBounds, dpi);
        if (position.Width < 160 || position.Height < 180) return false;
        if (Bounds != position) Bounds = position;
        return true;
    }

    internal static Rectangle Placement(Rectangle window, Rectangle workArea, Rectangle composer, int dpi)
    {
        if (window.IsEmpty || workArea.IsEmpty) return Rectangle.Empty;
        int Scale(int value) => Math.Max(1, value * dpi / 96);
        int gap = Scale(7);
        int width = Math.Min(Scale(380), workArea.Width);
        int height = Math.Min(Math.Max(window.Height, Scale(490)), workArea.Height);
        int top = Math.Clamp(window.Top, workArea.Top, workArea.Bottom - height);
        if (window.Right + gap + width <= workArea.Right) return new Rectangle(window.Right + gap, top, width, height);
        if (window.Left - gap - width >= workArea.Left) return new Rectangle(window.Left - gap - width, top, width, height);

        int rightSpace = workArea.Right - window.Right;
        int leftSpace = window.Left - workArea.Left;
        int x = rightSpace >= leftSpace ? workArea.Right - width : workArea.Left;
        bool avoidsComposer = !composer.IsEmpty && (x + width <= composer.Left || x >= composer.Right);
        if (!avoidsComposer)
        {
            int limit = composer.IsEmpty ? window.Bottom - Scale(130) : composer.Top - gap;
            int allowed = Math.Min(workArea.Bottom, limit) - top;
            if (allowed >= Scale(340)) height = Math.Min(height, allowed);
        }
        return new Rectangle(x, top, width, height);
    }

    private static bool OwnForeground()
    {
        var foreground = WinInterop.GetForegroundWindow();
        return foreground != 0 && GetWindowThreadProcessId(foreground, out var process) != 0 && process == Environment.ProcessId;
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (keyData == Keys.Escape) { Dismiss(); return true; }
        return base.ProcessCmdKey(ref message, keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            follow.Dispose();
            voice.Dispose();
            CancelCapture();
            CancelWork();
            deliveryRequest?.Cancel();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);
}
