using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Futools;

internal enum SelectionAction { Translate, Search }

internal sealed class PaletteForm : Form
{
    private const string PaletteHint = "Enter 填入  ·  Ctrl+Enter 优化  ·  F8 按住说话  ·  Esc 关闭";
    private const string SelectionHint = "点击操作后，文字会发送给 DeepSeek。";
    private enum Operation { Optimize, Recognize, Translate, Search }

    private readonly SettingsStore store;
    private readonly DeepSeekClient api;
    private readonly Func<nint, string, Task> paste;
    private readonly TextBox input = new() { Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical };
    private readonly TextBox preview = new() { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true };
    private readonly ListBox prompts = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly ListBox sources = new() { Dock = DockStyle.Fill, IntegralHeight = false, Visible = false };
    private readonly ComboBox language = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 105 };
    private readonly Label inputLabel = UiTheme.Label("搜索提示词或编辑草稿");
    private readonly Label resultTitle = UiTheme.Label("预览");
    private readonly Label status = UiTheme.Label("", muted: true);
    private readonly Button screenshotText = UiTheme.Button("剪贴板 OCR");
    private readonly Button optimize = UiTheme.Button("优化提示词");
    private readonly Button translate = UiTheme.Button("翻译", primary: true);
    private readonly Button search = UiTheme.Button("搜索");
    private readonly Button copy = UiTheme.Button("复制");
    private readonly Button insert = UiTheme.Button("填入", primary: true);
    private readonly Button manage = UiTheme.Button("管理提示词");
    private readonly Button microphone = UiTheme.Button("按住说话");
    private readonly WindowsVoice voice;
    private readonly FlowLayoutPanel promptActions = new() { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
    private readonly FlowLayoutPanel selectionActions = new() { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
    private readonly SplitContainer split = new()
    {
        Dock = DockStyle.Fill, Size = new Size(780, 340), SplitterDistance = 262,
        Panel1MinSize = 150, Panel2MinSize = 230,
    };
    private readonly RowStyle sourcesRow = new(SizeType.Absolute, 0);
    private CancellationTokenSource? request;
    private Operation? activeOperation;
    private SelectionAction selectionShortcut = SelectionAction.Translate;
    private nint target;
    private bool updatingView;
    private bool generated;
    private bool voiceKeyHeld;
    private int voiceInsertionStart;
    private int voiceInsertionLength;

    internal bool IsSelection { get; private set; }

    internal PaletteForm(SettingsStore store, DeepSeekClient api, Func<nint, string, Task> paste, Action openLibrary)
    {
        this.store = store;
        this.api = api;
        this.paste = paste;
        voice = new WindowsVoice(microphone, InsertTranscript, VoiceStatusChanged);
        UiTheme.Configure(this, "futools · 命令面板", new Size(790, 505), new Size(630, 410));
        TopMost = true;
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        Padding = new Padding(16);
        KeyPreview = true;

        input.AccessibleName = "搜索提示词或编辑草稿";
        preview.AccessibleName = "提示词或生成结果预览";
        preview.BackColor = SystemColors.Window;
        prompts.AccessibleName = "已保存提示词";
        sources.AccessibleName = "编号搜索来源";
        language.AccessibleName = "译文语言";
        microphone.AccessibleName = "按住说话";
        microphone.AccessibleDescription = "按住此按钮或空格说话，松开后转写。也可在命令面板按住 F8。";
        language.Items.AddRange(new object[] { "自动", "简体中文", "英语", "日语", "韩语" });
        language.SelectedIndex = 0;
        input.TextChanged += (_, _) => InputChanged();
        preview.TextChanged += (_, _) => UpdateButtons();
        prompts.SelectedIndexChanged += (_, _) => PromptSelected();
        language.SelectedIndexChanged += (_, _) =>
        {
            if (!IsSelection || selectionShortcut != SelectionAction.Translate) { return; }
            ClearOutput();
            status.Text = SelectionHint;
        };
        prompts.DoubleClick += async (_, _) => await InsertAsync();
        screenshotText.Click += async (_, _) => await RunAsync(Operation.Recognize);
        optimize.Click += async (_, _) => await RunAsync(Operation.Optimize);
        translate.Click += async (_, _) => await RunAsync(Operation.Translate);
        search.Click += async (_, _) => await RunAsync(Operation.Search);
        copy.Click += (_, _) => CopyPreview();
        insert.Click += async (_, _) => await InsertAsync();
        manage.Click += (_, _) => openLibrary();
        KeyDown += (_, eventArgs) =>
        {
            if (IsSelection || eventArgs.KeyData != Keys.F8) return;
            eventArgs.Handled = true;
            if (voiceKeyHeld || voice.State != WindowsVoice.Phase.Idle) return;
            voiceKeyHeld = true;
            voice.Begin();
        };
        KeyUp += (_, eventArgs) =>
        {
            if (!voiceKeyHeld || eventArgs.KeyCode != Keys.F8) return;
            voiceKeyHeld = false;
            eventArgs.Handled = true;
            voice.Finish();
        };
        Deactivate += (_, _) => { if (Visible) { Dismiss(); } };
        FormClosing += (_, eventArgs) =>
        {
            if (eventArgs.CloseReason != CloseReason.UserClosing) { return; }
            eventArgs.Cancel = true;
            Dismiss();
        };

        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(0, 0, 6, 0) };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.Controls.Add(UiTheme.Label("提示词"), 0, 0);
        left.Controls.Add(prompts, 0, 1);
        split.Panel1.Controls.Add(left);

        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.RowStyles.Add(sourcesRow);
        right.Controls.Add(resultTitle, 0, 0);
        right.Controls.Add(preview, 0, 1);
        right.Controls.Add(sources, 0, 2);
        split.Panel2.Controls.Add(right);

        promptActions.Controls.AddRange(new Control[] { manage, screenshotText, microphone, optimize, copy, insert });
        selectionActions.Controls.AddRange(new Control[] { language, search, translate });
        var actions = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 10, 0, 0) };
        actions.Controls.Add(promptActions, 0, 0);
        actions.Controls.Add(selectionActions, 0, 1);

        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 84));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.Controls.Add(inputLabel, 0, 0);
        content.Controls.Add(input, 0, 1);
        content.Controls.Add(split, 0, 2);
        content.Controls.Add(actions, 0, 3);
        content.Controls.Add(status, 0, 4);
        Controls.Add(content);
        ApplyMode(selection: false);
    }

    internal void ShowPrompts(nint originalTarget)
    {
        ApplyMode(selection: false);
        target = originalTarget;
        input.Clear();
        RefreshPrompts();
        status.Text = PaletteHint;
        Present();
    }

    internal void ShowSelection(nint originalTarget, string? original, SelectionAction? immediate = null)
    {
        ApplyMode(selection: true);
        target = originalTarget;
        input.Text = original ?? "";
        selectionShortcut = immediate ?? SelectionAction.Translate;
        status.Text = string.IsNullOrWhiteSpace(original)
            ? "未读取到选中文字。请在上方输入或按 Ctrl+V 粘贴。"
            : SelectionHint;
        Present();
        if (immediate.HasValue && !string.IsNullOrWhiteSpace(original))
        {
            _ = RunAsync(immediate.Value == SelectionAction.Translate ? Operation.Translate : Operation.Search);
        }
    }

    internal void Dismiss()
    {
        voiceKeyHeld = false;
        voice.Cancel();
        CancelRequest();
        target = 0;
        Hide();
    }

    private void Present()
    {
        UiTheme.CenterIn(this, target != 0 ? Screen.FromHandle(target).WorkingArea : Screen.FromPoint(Cursor.Position).WorkingArea);
        if (!Visible) { Show(); }
        if (WindowState == FormWindowState.Minimized) { WindowState = FormWindowState.Normal; }
        Activate();
        input.Focus();
        input.SelectionStart = input.TextLength;
    }

    private void ApplyMode(bool selection)
    {
        voiceKeyHeld = false;
        voice.Cancel();
        IsSelection = selection;
        Text = selection ? "futools · 划词翻译与搜索" : "futools · 命令面板";
        AccessibleName = Text;
        split.Panel1Collapsed = selection;
        promptActions.Visible = !selection;
        selectionActions.Visible = selection;
        (selection ? selectionActions : promptActions).Controls.Add(copy);
        inputLabel.Text = selection ? "原文" : "搜索提示词或编辑草稿";
        input.AccessibleName = inputLabel.Text;
        ClearOutput();
    }

    internal void RefreshPrompts()
    {
        if (IsSelection) { return; }
        var current = (prompts.SelectedItem as PromptEntry)?.Prompt.Id;
        var query = input.Text.Trim();
        var entries = store.Settings.Prompts.Where(prompt => query.Length == 0 ||
            prompt.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            prompt.Category.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            prompt.Body.Contains(query, StringComparison.CurrentCultureIgnoreCase)).Select(prompt => new PromptEntry(prompt)).ToArray();
        updatingView = true;
        prompts.BeginUpdate();
        try
        {
            prompts.Items.Clear();
            prompts.Items.AddRange(entries);
            if (entries.Length > 0)
            {
                var index = Array.FindIndex(entries, item => item.Prompt.Id == current);
                prompts.SelectedIndex = Math.Max(0, index);
            }
        }
        finally
        {
            prompts.EndUpdate();
            updatingView = false;
        }
        if (!generated) { ShowPromptPreview(); }
        UpdateButtons();
    }

    private void InputChanged()
    {
        voice.Cancel();
        ClearOutput();
        status.Text = IsSelection ? SelectionHint : PaletteHint;
        if (!IsSelection) { RefreshPrompts(); }
    }

    private void PromptSelected()
    {
        if (updatingView || IsSelection) { return; }
        ClearOutput();
        ShowPromptPreview();
        status.Text = PaletteHint;
    }

    private void ShowPromptPreview()
    {
        var prompt = (prompts.SelectedItem as PromptEntry)?.Prompt;
        resultTitle.Text = prompt is null ? "预览" : $"预览 · {prompt.Title}";
        preview.Text = prompt?.Body ?? "";
        preview.SelectionStart = 0;
    }

    private void ClearOutput()
    {
        CancelRequest();
        generated = false;
        preview.ReadOnly = true;
        preview.Clear();
        resultTitle.Text = IsSelection ? "结果" : "预览";
        sources.Items.Clear();
        sources.Visible = false;
        sourcesRow.Height = 0;
        UpdateButtons();
    }

    private void CancelRequest()
    {
        var current = request;
        request = null;
        activeOperation = null;
        current?.Cancel();
    }

    private async Task RunAsync(Operation operation)
    {
        if (voice.State != WindowsVoice.Phase.Idle) return;
        if (activeOperation == operation)
        {
            CancelRequest();
            status.Text = "已取消。";
            UpdateButtons();
            return;
        }
        if (activeOperation.HasValue) { return; }
        var text = input.Text.Trim();
        if (operation != Operation.Recognize && text.Length == 0) { return; }
        if (operation is Operation.Translate or Operation.Search)
        {
            selectionShortcut = operation == Operation.Translate ? SelectionAction.Translate : SelectionAction.Search;
        }
        ClearOutput();
        var current = new CancellationTokenSource();
        request = current;
        activeOperation = operation;
        status.Text = operation switch
        {
            Operation.Optimize => "正在优化提示词…",
            Operation.Recognize => "正在识别剪贴板图片…",
            Operation.Translate => "正在翻译…",
            _ => "正在联网检索…",
        };
        UpdateButtons();

        try
        {
            SearchResult? found = null;
            string result;
            switch (operation)
            {
                case Operation.Optimize: result = await api.OptimizeAsync(text, current.Token); break;
                case Operation.Recognize: result = await api.RecognizeAsync(ReadClipboardPng(), current.Token); break;
                case Operation.Translate: result = await api.TranslateAsync(text, language.SelectedItem as string ?? "自动", current.Token); break;
                default:
                    found = await api.SearchAsync(text, current.Token);
                    result = found.Answer;
                    break;
            }
            if (!ReferenceEquals(request, current) || current.IsCancellationRequested || IsDisposed) { return; }
            if (string.IsNullOrWhiteSpace(result)) { throw new InvalidOperationException("没有收到结果，请重试。"); }
            generated = true;
            resultTitle.Text = operation switch
            {
                Operation.Optimize => "优化后的提示词",
                Operation.Recognize => "OCR 结果",
                Operation.Translate => "译文",
                _ => "搜索答案",
            };
            preview.ReadOnly = IsSelection;
            preview.Text = result;
            preview.SelectionStart = 0;
            if (found is not null) { ShowSources(found); }
            status.Text = IsSelection ? "结果可复制。" : "结果可编辑。按 Enter 填入，或点击「复制」。";
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ReferenceEquals(request, current) && !IsDisposed)
            {
                status.Text = error switch
                {
                    InvalidOperationException => error.Message,
                    ExternalException when operation == Operation.Recognize => "暂时无法读取剪贴板，请重试。",
                    _ => "操作失败，请检查 DeepSeek 配置和网络后重试。",
                };
                if (!IsSelection) { ShowPromptPreview(); }
            }
        }
        finally
        {
            if (ReferenceEquals(request, current))
            {
                request = null;
                activeOperation = null;
                if (!IsDisposed) { UpdateButtons(); }
            }
            current.Dispose();
        }
    }

    private void ShowSources(SearchResult result)
    {
        var rows = result.Sources.Select((source, index) =>
        {
            var host = Uri.TryCreate(source.Url, UriKind.Absolute, out var url) ? url.Host : "";
            return $"[{index + 1}] {source.Title}{(host.Length == 0 ? "" : $"  ·  {host}")}";
        }).ToArray();
        sources.Items.AddRange(rows);
        sourcesRow.Height = rows.Length > 0 ? 84 : 0;
        sources.Visible = rows.Length > 0;
    }

    private static byte[] ReadClipboardPng()
    {
        const int maximumBytes = 30 * 1024 * 1024;
        if (Clipboard.TryGetData<byte[]>("PNG", out var bytes) && bytes is { Length: > 0 and <= maximumBytes })
        {
            return bytes;
        }
        if (Clipboard.TryGetData<MemoryStream>("PNG", out var stream) && stream is not null)
        {
            using (stream)
            {
                if (stream.Length is > 0 and <= maximumBytes) { return stream.ToArray(); }
            }
        }
        using var image = Clipboard.GetImage();
        if (image is null) { throw new InvalidOperationException("剪贴板中没有图片。请先截图或复制图片。"); }
        if ((long)image.Width * image.Height > 16_777_216) { throw new InvalidOperationException("图片尺寸过大，请缩小后重试。"); }
        using var output = new MemoryStream();
        image.Save(output, ImageFormat.Png);
        if (output.Length > maximumBytes) { throw new InvalidOperationException("图片体积过大，请缩小后重试。"); }
        return output.ToArray();
    }

    private void UpdateButtons()
    {
        var hasText = !string.IsNullOrWhiteSpace(input.Text);
        var busy = activeOperation.HasValue || voice.State != WindowsVoice.Phase.Idle;
        microphone.Enabled = !IsSelection && !activeOperation.HasValue;
        optimize.Enabled = activeOperation == Operation.Optimize || (!busy && hasText);
        screenshotText.Enabled = !busy || activeOperation == Operation.Recognize;
        translate.Enabled = activeOperation == Operation.Translate || (!busy && hasText);
        search.Enabled = activeOperation == Operation.Search || (!busy && hasText);
        language.Enabled = !busy;
        copy.Enabled = !busy && preview.TextLength > 0;
        insert.Enabled = !busy && !IsSelection && preview.TextLength > 0;
        optimize.Text = activeOperation == Operation.Optimize ? "取消优化" : "优化提示词";
        screenshotText.Text = activeOperation == Operation.Recognize ? "取消识别" : "剪贴板 OCR";
        translate.Text = activeOperation == Operation.Translate ? "取消翻译" : "翻译";
        search.Text = activeOperation == Operation.Search ? "取消搜索" : "搜索";
    }

    private void VoiceStatusChanged(WindowsVoice.Phase phase, string? message)
    {
        if (phase == WindowsVoice.Phase.Recording)
        {
            voiceInsertionStart = input.SelectionStart;
            voiceInsertionLength = input.SelectionLength;
        }
        microphone.Text = phase switch
        {
            WindowsVoice.Phase.Recording => "松开转写",
            WindowsVoice.Phase.Finishing => "转写中…",
            _ => "按住说话",
        };
        if (!IsSelection) status.Text = message ?? PaletteHint;
        UpdateButtons();
    }

    private void InsertTranscript(string text)
    {
        if (!Visible || IsSelection) return;
        var start = Math.Min(voiceInsertionStart, input.TextLength);
        input.Select(start, Math.Min(voiceInsertionLength, input.TextLength - start));
        input.SelectedText = text;
        input.Focus();
    }

    private async Task InsertAsync()
    {
        if (!insert.Enabled || IsSelection || string.IsNullOrWhiteSpace(preview.Text)) { return; }
        var originalTarget = target;
        var text = preview.Text;
        // Establish target focus while this window is still the foreground owner.
        var delivery = paste(originalTarget, text);
        Dismiss();
        await delivery;
    }

    private void CopyPreview()
    {
        if (!copy.Enabled) { return; }
        try
        {
            Clipboard.SetText(preview.Text);
            status.Text = "已复制。";
        }
        catch (Exception)
        {
            status.Text = "暂时无法写入剪贴板，请重试。";
        }
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Dismiss();
            return true;
        }
        if (input.Focused && keyData == (Keys.Control | Keys.Enter))
        {
            _ = RunAsync(IsSelection
                ? (selectionShortcut == SelectionAction.Translate ? Operation.Translate : Operation.Search)
                : Operation.Optimize);
            return true;
        }
        if (!IsSelection && (input.Focused || prompts.Focused))
        {
            if (keyData == Keys.Enter)
            {
                _ = InsertAsync();
                return true;
            }
            if (input.Focused && input.Lines.Length <= 1 && prompts.Items.Count > 0 && keyData is Keys.Up or Keys.Down)
            {
                var increment = keyData == Keys.Up ? -1 : 1;
                prompts.SelectedIndex = Math.Clamp(prompts.SelectedIndex + increment, 0, prompts.Items.Count - 1);
                return true;
            }
        }
        return base.ProcessCmdKey(ref message, keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            voice.Dispose();
            CancelRequest();
        }
        base.Dispose(disposing);
    }

    private sealed record PromptEntry(Prompt Prompt)
    {
        public override string ToString() => Prompt.Category.Length == 0 ? Prompt.Title : $"{Prompt.Title}   ·   {Prompt.Category}";
    }
}
