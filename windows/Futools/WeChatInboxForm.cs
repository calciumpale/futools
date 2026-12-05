using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using QRCoder;

namespace Futools;

internal sealed class WeChatInboxForm : Form
{
    private enum State { Unbound, Creating, Scan, Pin, Connecting, Online, Retrying, NeedsBinding, Failed }

    private sealed record Progress(string BotId, string UserId, string Cursor, List<string> Seen);
    private sealed record Pairing(WeChatInboxClient.Qr Qr, long Started, string? Host, int Redirects);
    private const string BindKey = "wechat-inbox-binding";
    private const string ProgressKey = "wechat-inbox-progress";
    private const string ReadyHint = "请向手机微信里的 ClawBot 会话发送文字或文件，收到后按 Ctrl+V。";
    private readonly Action<string, string> notice;
    private readonly WeChatInboxClient client = new();
    private readonly string folder = Path.Combine(SettingsStore.DataDirectory, "WeChat Inbox");
    private readonly Label status = new() { AutoSize = true, MaximumSize = new Size(420, 0) };
    private readonly Label hint = new() { AutoSize = true, MaximumSize = new Size(420, 0), Text = ReadyHint };
    private readonly PictureBox qr = new() { Size = new Size(218, 218), SizeMode = PictureBoxSizeMode.Zoom, AccessibleName = "微信扫码绑定二维码" };
    private readonly TextBox pin = new() { Width = 140, MaxLength = 12, PlaceholderText = "手机上的验证码", AccessibleName = "验证码" };
    private readonly Button verify = new() { Text = "确认验证码", AutoSize = true };
    private readonly Button connect = new() { Text = "开始绑定", AutoSize = true };
    private readonly Button cancel = new() { Text = "取消", AutoSize = true };
    private readonly Button disconnect = new() { Text = "解除本机绑定", AutoSize = true };
    private readonly FlowLayoutPanel pinRow = new() { AutoSize = true, WrapContents = false };
    private readonly WeChatCustomerInboxPage customer;
    private State currentState;
    private CancellationTokenSource? operation;
    private Pairing? pairing;
    private bool hasLocalBinding;
    private bool shuttingDown;
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<bool>? MayCopy { get; set; }

    internal WeChatInboxForm(Action<string, string> notice)
    {
        this.notice = notice;
        Text = "微信收件 · futools";
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        ClientSize = new Size(476, 500);
        MinimumSize = SizeFromClientSize(new Size(460, 425));
        var column = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(20) };
        status.Font = new Font(Font.FontFamily, Font.Size + 3, FontStyle.Bold);
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = true, MaximumSize = new Size(420, 0) };
        var files = new Button { Text = "打开收件文件夹", AutoSize = true };
        buttons.Controls.AddRange([connect, cancel, disconnect, files]);
        pinRow.Controls.AddRange([pin, verify]);
        column.Controls.AddRange([status, hint, qr, pinRow, buttons]);
        customer = new WeChatCustomerInboxPage(notice, CopyToClipboardAsync);
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var personalTab = new TabPage("个人 ClawBot");
        var customerTab = new TabPage("微信客服收件（可选）");
        personalTab.Controls.Add(column);
        customerTab.Controls.Add(customer);
        tabs.TabPages.AddRange([personalTab, customerTab]);
        Controls.Add(tabs);
        connect.Click += (_, _) => StartBinding();
        cancel.Click += (_, _) => CancelBinding();
        disconnect.Click += (_, _) => Disconnect();
        files.Click += (_, _) => OpenFolder();
        verify.Click += (_, _) => SubmitPin();
        pin.KeyDown += (_, args) =>
        {
            if (args.KeyCode != Keys.Enter) return;
            args.SuppressKeyPress = true;
            SubmitPin();
        };
        SetState(State.Unbound);
    }

    internal void ResumeInbox()
    {
        customer.ResumeInbox();
        if (operation is not null || shuttingDown) return;
        try
        {
            string? saved = SecretStore.Read(BindKey);
            if (saved is null) return;
            hasLocalBinding = true;
            WeChatInboxClient.Binding? binding = JsonSerializer.Deserialize<WeChatInboxClient.Binding>(saved);
            if (binding is null || !WeChatInboxClient.ValidBinding(binding)) throw new JsonException();
            SetState(State.Connecting);
            Begin(token => ReceiveAsync(binding, token));
        }
        catch
        {
            SetState(State.NeedsBinding, "无法读取本机保存的微信绑定，请解除后重新扫码。");
        }
    }

    internal void Shutdown()
    {
        if (shuttingDown) return;
        shuttingDown = true;
        operation?.Cancel();
        customer.Stop();
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!shuttingDown && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            shuttingDown = true;
            operation?.Cancel();
            qr.Image?.Dispose();
            status.Font.Dispose();
        }
        base.Dispose(disposing);
    }

    private void StartBinding()
    {
        DialogResult answer = MessageBox.Show(this,
            "绑定此微信的 ClawBot 可能解除该账号已有的连接，包括 StaffDeck。要保留原连接，请使用另一个微信号。确定开始绑定？",
            "微信 ClawBot 绑定", MessageBoxButtons.OKCancel, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.OK) return;
        SetState(State.Creating);
        Begin(async token =>
        {
            var code = await client.CreateQrAsync(token);
            token.ThrowIfCancellationRequested();
            pairing = new Pairing(code, Stopwatch.GetTimestamp(), null, 0);
            qr.Image?.Dispose();
            qr.Image = WeChatInboxInteraction.MakeQr(code.Payload);
            SetState(State.Scan);
            await PollQrAsync(null, token);
        });
    }

    private void SubmitPin()
    {
        if (currentState != State.Pin || pairing is null) return;
        string value = pin.Text.Trim();
        if (value.Length is < 1 or > 12 || !value.All(char.IsAsciiDigit))
        {
            SetState(State.Pin, "请输入手机微信显示的数字验证码。");
            return;
        }
        pin.Clear();
        SetState(State.Scan, "正在验证手机上的验证码…");
        Begin(token => PollQrAsync(value, token));
    }

    private void CancelBinding()
    {
        operation?.Cancel();
        pairing = null;
        SetState(hasLocalBinding ? State.NeedsBinding : State.Unbound);
    }

    private void Disconnect()
    {
        try
        {
            SecretStore.Remove(BindKey);
            hasLocalBinding = false;
            operation?.Cancel();
            SecretStore.Remove(ProgressKey);
            pairing = null;
            SetState(State.Unbound);
        }
        catch
        {
            if (!hasLocalBinding) SetState(State.Unbound);
            notice("无法移除微信收件记录", "请检查 Windows 用户文件权限");
        }
    }

    private void Begin(Func<CancellationToken, Task> work)
    {
        operation?.Cancel();
        operation = new CancellationTokenSource();
        _ = RunAsync(operation, work);
    }

    private async Task RunAsync(CancellationTokenSource source, Func<CancellationToken, Task> work)
    {
        try { await work(source.Token); }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error) when (!source.IsCancellationRequested && !shuttingDown)
        {
            pairing = null;
            SetState(error is WeChatInboxClient.InboxError { Expired: true } ? State.NeedsBinding : State.Failed,
                error is WeChatInboxClient.InboxError safe ? safe.Message : "暂时无法完成微信收件，请重试。");
        }
        catch when (source.IsCancellationRequested || shuttingDown) { }
        finally
        {
            if (ReferenceEquals(operation, source)) operation = null;
            source.Dispose();
        }
    }

    private async Task PollQrAsync(string? code, CancellationToken token)
    {
        while (pairing is { } active && Stopwatch.GetElapsedTime(active.Started) < TimeSpan.FromMinutes(3))
        {
            var result = await client.PollQrAsync(active.Qr, active.Host, code, token);
            token.ThrowIfCancellationRequested();
            switch (result.State)
            {
                case "scanned":
                    code = null;
                    SetState(State.Scan, "已扫码，请在手机微信上确认。");
                    break;
                case "pin":
                    SetState(State.Pin, code is null ? "输入手机微信显示的验证码。" : "验证码未通过，请核对后重试。");
                    if (Visible) pin.Focus();
                    return;
                case "redirect" when active.Redirects < 4:
                    pairing = active with { Host = result.RedirectHost, Redirects = active.Redirects + 1 };
                    break;
                case "redirect": throw new WeChatInboxClient.InboxError("微信连接未能完成，请重新获取二维码。");
                case "expired": throw new WeChatInboxClient.InboxError("二维码已过期，请重新获取。");
                case "alreadyBound": throw new WeChatInboxClient.InboxError("微信保留了旧绑定。如要换绑，请先确认已有连接可以解除。");
                case "confirmed" when result.Binding is { } binding:
                    try { SecretStore.Write(BindKey, JsonSerializer.Serialize(binding)); }
                    catch { throw new WeChatInboxClient.InboxError("无法保存微信绑定，请检查 Windows 用户文件权限。"); }
                    hasLocalBinding = true;
                    pairing = null;
                    SetState(State.Connecting);
                    await ReceiveAsync(binding, token);
                    return;
            }
            await Task.Delay(450, token);
        }
        throw new WeChatInboxClient.InboxError("二维码已过期，请重新获取。");
    }

    private async Task ReceiveAsync(WeChatInboxClient.Binding binding, CancellationToken token)
    {
        Progress progress = LoadProgress(binding);
        double? timeout = null;
        int retry = 1;
        try { await client.NotifyStartAsync(binding, token); }
        catch (WeChatInboxClient.InboxError error) when (!error.Expired) { token.ThrowIfCancellationRequested(); }
        while (!token.IsCancellationRequested)
        {
            try
            {
                var update = await client.GetUpdatesAsync(binding, progress.Cursor, timeout, token);
                token.ThrowIfCancellationRequested();
                if (currentState != State.Online) SetState(State.Online);
                foreach (WeChatInboxClient.Message message in update.Messages)
                {
                    string? fingerprint = message.Id is { } id ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))) : null;
                    if (fingerprint is not null && progress.Seen.Contains(fingerprint)) continue;
                    await CopyMessageAsync(message, token);
                    if (fingerprint is null) continue;
                    progress.Seen.Add(fingerprint);
                    if (progress.Seen.Count > 200) progress.Seen.RemoveAt(0);
                    SaveProgress(progress);
                }
                if (update.Cursor != progress.Cursor)
                {
                    progress = progress with { Cursor = update.Cursor };
                    SaveProgress(progress);
                }
                timeout = update.Timeout ?? timeout;
                retry = 1;
                if (update.Messages.Count == 0) await Task.Delay(350, token);
            }
            catch (WeChatInboxClient.InboxError error) when (error.Expired) { throw; }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                if (currentState != State.Retrying) SetState(State.Retrying);
                await Task.Delay(TimeSpan.FromSeconds(retry), token);
                retry = Math.Min(retry * 2, 30);
            }
        }
    }

    private async Task CopyMessageAsync(WeChatInboxClient.Message message, CancellationToken token)
    {
        var paths = new StringCollection();
        bool missed = false;
        foreach (WeChatInboxClient.Attachment attachment in message.Files)
        {
            try
            {
                byte[] data = await DownloadAsync(attachment, token);
                paths.Add(await WeChatReceiptFiles.SaveAsync(folder, attachment.Name, data, token));
            }
            catch (Exception) when (!token.IsCancellationRequested) { missed = true; }
        }
        token.ThrowIfCancellationRequested();
        if (paths.Count == 0 && string.IsNullOrWhiteSpace(message.Text))
        {
            if (missed) notice("微信文件接收失败", "请在手机微信重发");
            return;
        }
        try
        {
            await CopyToClipboardAsync(message.Text, paths.Cast<string>(), token);
            string title = paths.Count > 0 ? (missed ? "部分微信文件已收到" : "微信文件已收到") : "微信文字已收到";
            notice(title, "按 Ctrl+V 粘贴");
        }
        catch (ExternalException)
        {
            notice(paths.Count > 0 ? "文件已保存，剪贴板暂时不可用" : "微信内容写入剪贴板失败",
                paths.Count > 0 ? "可在微信收件文件夹查看" : "请在手机微信重发");
        }
    }

    private async Task CopyToClipboardAsync(string? text, IEnumerable<string> files, CancellationToken token)
    {
        while (MayCopy?.Invoke() == false) await Task.Delay(100, token);
        token.ThrowIfCancellationRequested();
        var payload = new DataObject();
        var paths = new StringCollection();
        paths.AddRange(files.ToArray());
        if (paths.Count > 0) payload.SetFileDropList(paths);
        if (!string.IsNullOrEmpty(text)) payload.SetText(text, TextDataFormat.UnicodeText);
        Clipboard.SetDataObject(payload, true, 8, 80);
    }

    private async Task<byte[]> DownloadAsync(WeChatInboxClient.Attachment attachment, CancellationToken token)
    {
        try { return await Task.Run(() => client.DownloadAsync(attachment, token), token); }
        catch (WeChatInboxClient.InboxError error) when (error.Retryable)
        {
            await Task.Delay(600, token);
            return await Task.Run(() => client.DownloadAsync(attachment, token), token);
        }
    }

    private static Progress LoadProgress(WeChatInboxClient.Binding binding)
    {
        string? saved = SecretStore.Read(ProgressKey);
        if (saved is not null)
        {
            Progress? old = JsonSerializer.Deserialize<Progress>(saved);
            if (old is not null && old.BotId == binding.BotId && old.UserId == binding.UserId && old.Cursor is not null && old.Seen is not null) return old;
        }
        return new Progress(binding.BotId, binding.UserId, "", []);
    }

    private static void SaveProgress(Progress progress) => SecretStore.Write(ProgressKey, JsonSerializer.Serialize(progress));

    private void OpenFolder()
    {
        try
        {
            string directory = Directory.CreateDirectory(folder).FullName;
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch { notice("无法打开微信收件文件夹", "请检查本机存储空间和权限"); }
    }

    private void SetState(State state, string? detail = null)
    {
        currentState = state;
        status.Text = state switch
        {
            State.Creating => "正在获取二维码…",
            State.Scan => "用手机微信扫一扫",
            State.Pin => "在手机上查看验证码",
            State.Connecting => "正在连接微信…",
            State.Online => "已连接微信",
            State.Retrying => "微信连接中断，正在重试…",
            State.NeedsBinding => "需要重新绑定微信",
            State.Failed => "微信收件暂不可用",
            _ => "绑定微信 ClawBot"
        };
        hint.Text = detail ?? ReadyHint;
        bool showQr = state is State.Scan or State.Pin;
        qr.Visible = showQr;
        if (!showQr)
        {
            qr.Image?.Dispose();
            qr.Image = null;
        }
        pinRow.Visible = state == State.Pin;
        connect.Visible = state is State.Unbound or State.NeedsBinding or State.Failed;
        cancel.Visible = state is State.Creating or State.Scan or State.Pin;
        disconnect.Visible = hasLocalBinding;
    }
}

internal static class WeChatInboxInteraction
{
    internal static Bitmap MakeQr(string content)
    {
        using var stream = new MemoryStream(PngByteQRCodeHelper.GetQRCode(content, QRCodeGenerator.ECCLevel.M, 6));
        using var loaded = new Bitmap(stream);
        return new Bitmap(loaded);
    }
}

internal static class WeChatReceiptFiles
{
    internal static async Task<string> SaveAsync(string folder, string filename, byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(folder);
        string last = filename.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        char[] invalid = Path.GetInvalidFileNameChars();
        string name = string.Concat(last.Where(c => !char.IsControl(c) && c is not (>= '\u202a' and <= '\u202e') &&
            c is not (>= '\u2066' and <= '\u2069')).Select(c => invalid.Contains(c) ? '_' : c)).Trim(' ', '.');
        if (name.Length is 0 or > 160) name = "微信文件";
        string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                (char.IsAsciiDigit(stem[3]) || "¹²³".Contains(stem[3])))) name = "_" + name;
        string staging = Path.Combine(folder, $".receiving-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                await output.WriteAsync(data.AsMemory(), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            string destination = Path.Combine(folder, name);
            try { File.Move(staging, destination); }
            catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
            {
                destination = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)}-{Guid.NewGuid().ToString("N")[..8]}{Path.GetExtension(name)}");
                File.Move(staging, destination);
            }
            return destination;
        }
        finally
        {
            try { File.Delete(staging); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
