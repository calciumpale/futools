using System.Text;

namespace Futools;

internal sealed class ChatCopilotAgent : UserControl
{
    private readonly DeepSeekClient api;
    private readonly ChatCopilotLibraryStore library;
    private readonly Func<string> chatContext;
    private readonly Action<string> insert;
    private readonly RichTextBox transcript = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = false, AccessibleName = "Agent 对话", BackColor = SystemColors.Window,
    };
    private readonly TextBox question = new()
    {
        Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical,
        AccessibleName = "向 Agent 提问", MaxLength = 6_000,
    };
    private readonly CheckBox useLibrary = new() { Text = "资料库", AutoSize = true, Checked = true };
    private readonly CheckBox useChat = new() { Text = "当前对话", AutoSize = true };
    private readonly CheckBox searchWeb = new() { Text = "联网", AutoSize = true };
    private readonly Button ask = UiTheme.Button("提问", primary: true);
    private readonly Button insertAnswer = UiTheme.Button("填入回答");
    private readonly Button clear = UiTheme.Button("新对话");
    private readonly Label status = UiTheme.Label("", muted: true);
    private readonly List<ChatTurn> history = [];
    private CancellationTokenSource? request;
    private string answer = "";

    internal ChatCopilotAgent(DeepSeekClient api, ChatCopilotLibraryStore library, Func<string> chatContext, Action<string> insert)
    {
        this.api = api;
        this.library = library;
        this.chatContext = chatContext;
        this.insert = insert;
        Dock = DockStyle.Fill;
        BackColor = UiTheme.Surface;
        Padding = new Padding(9);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 73));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(transcript, 0, 0);
        panel.Controls.Add(UiTheme.Label("向 Agent 提问"), 0, 1);
        panel.Controls.Add(question, 0, 2);
        panel.Controls.Add(ChatCopilotForm.ButtonRow(useLibrary, useChat, searchWeb), 0, 3);
        panel.Controls.Add(ChatCopilotForm.ButtonRow(ask, insertAnswer, clear), 0, 4);
        panel.Controls.Add(status, 0, 5);
        Controls.Add(panel);
        status.MaximumSize = new Size(290, 0);
        ask.Click += async (_, _) => await AskAsync();
        insertAnswer.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(answer)) insert(answer); };
        clear.Click += (_, _) => Reset();
        question.TextChanged += (_, _) => UpdateActions();
        question.KeyDown += async (_, args) =>
        {
            if (args.KeyData != (Keys.Control | Keys.Enter)) return;
            args.SuppressKeyPress = true;
            await AskAsync();
        };
        Reset();
    }

    internal void Reset()
    {
        Cancel();
        history.Clear();
        question.Clear();
        transcript.Clear();
        answer = "";
        status.Text = "提问及勾选的资料会发送给 DeepSeek。";
        UpdateActions();
    }

    private async Task AskAsync()
    {
        if (request is not null) { Cancel(); status.Text = "已取消。"; UpdateActions(); return; }
        var text = question.Text.Trim();
        if (text.Length == 0) return;
        var materials = useLibrary.Checked ? library.Relevant(text) : [];
        var context = useChat.Checked ? chatContext() : "";
        bool online = searchWeb.Checked;
        var turn = new ChatTurn("user", text);
        var messages = history.TakeLast(12).Append(turn).ToArray();
        var current = new CancellationTokenSource();
        request = current;
        status.Text = online ? "正在联网检索…" : "正在生成回答…";
        UpdateActions();
        try
        {
            var evidence = new StringBuilder();
            if (context.Length > 0) evidence.AppendLine("当前会话参考").AppendLine(context.TruncateForCopilot(3_500));
            if (materials.Length > 0)
            {
                evidence.AppendLine("本机资料摘录");
                for (var index = 0; index < materials.Length; index++)
                {
                    var item = materials[index];
                    evidence.AppendLine($"[本地 {index + 1}] {item.Title}（{item.Kind}）");
                    if (item.Text.Length > 0) evidence.AppendLine(item.Text.TruncateForCopilot(600));
                }
            }
            SearchResult? web = null;
            if (online)
            {
                web = await api.SearchAsync(text, current.Token);
                if (!ReferenceEquals(request, current) || IsDisposed) return;
                evidence.AppendLine("联网检索摘要").AppendLine(web.Answer.TruncateForCopilot(4_000));
                for (var index = 0; index < web.Sources.Count; index++)
                    evidence.AppendLine($"[{index + 1}] {web.Sources[index].Title}");
                status.Text = "正在整理检索结果…";
            }
            var result = await api.AskAsync(messages, evidence.ToString(), current.Token);
            if (!ReferenceEquals(request, current) || current.IsCancellationRequested || IsDisposed) return;
            answer = result;
            history.Add(turn);
            history.Add(new ChatTurn("assistant", result));
            if (history.Count > 24) history.RemoveRange(0, history.Count - 24);
            transcript.AppendText($"你\n{text}\n\nAgent\n{result}\n");
            if (materials.Length > 0) transcript.AppendText($"\n本地资料 · {string.Join("、", materials.Select(item => item.Title))}\n");
            if (web is { Sources.Count: > 0 })
            {
                transcript.AppendText("\n网页来源\n");
                for (var index = 0; index < web.Sources.Count; index++)
                {
                    var source = web.Sources[index];
                    var host = Uri.TryCreate(source.Url, UriKind.Absolute, out var url) ? url.Host : "";
                    transcript.AppendText($"[{index + 1}] {source.Title}  {host}\n");
                }
            }
            transcript.AppendText("\n");
            transcript.SelectionStart = transcript.TextLength;
            transcript.ScrollToCaret();
            question.Clear();
            status.Text = "可继续提问，或把这条回答填入聊天框。";
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ReferenceEquals(request, current) && !IsDisposed)
                status.Text = error is InvalidOperationException ? error.Message : "无法生成回答，请检查网络后重试。";
        }
        finally
        {
            if (ReferenceEquals(request, current))
            {
                request = null;
                if (!IsDisposed) UpdateActions();
            }
            current.Dispose();
        }
    }

    private void Cancel()
    {
        var current = request;
        request = null;
        current?.Cancel();
    }

    private void UpdateActions()
    {
        bool waiting = request is not null;
        ask.Enabled = waiting || !string.IsNullOrWhiteSpace(question.Text);
        ask.Text = waiting ? "取消" : "提问";
        question.ReadOnly = waiting;
        useLibrary.Enabled = useChat.Enabled = searchWeb.Enabled = !waiting;
        insertAnswer.Enabled = !waiting && !string.IsNullOrWhiteSpace(answer);
        clear.Enabled = waiting || history.Count > 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Cancel();
        base.Dispose(disposing);
    }
}
