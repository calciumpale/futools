using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Futools;

internal sealed class WeChatCustomerInboxPage : UserControl
{
    private sealed record Saved(WeChatCustomerRelayClient.Configuration Connection, bool Enabled);
    private sealed record History(Uri Address, List<string> Ids);
    private const string ConnectionKey = "wechat-customer-inbox";
    private const string HistoryKey = "wechat-customer-inbox-receipts";
    private const string Intro = "使用独立的微信客服会话接收文字和文件。中继由企业微信管理员配置。";
    private readonly string folder = Path.Combine(SettingsStore.DataDirectory, "WeChat Customer Inbox");
    private readonly WeChatCustomerRelayClient client = new();
    private readonly Action<string, string> notice;
    private readonly Func<string?, IEnumerable<string>, CancellationToken, Task> copy;
    private readonly TextBox address = new() { Width = 392, MaxLength = 4096, AccessibleName = "HTTPS 中继地址", PlaceholderText = "https://inbox.example.com" };
    private readonly TextBox key = new() { Width = 392, MaxLength = 128, UseSystemPasswordChar = true, AccessibleName = "设备密钥", PlaceholderText = "管理员提供的设备密钥" };
    private readonly Label state = new() { AutoSize = true, MaximumSize = new Size(400, 0), Visible = false, AccessibleName = "收件状态" };
    private readonly PictureBox qr = new() { Size = new Size(156, 156), SizeMode = PictureBoxSizeMode.Zoom, AccessibleName = "微信客服会话二维码" };
    private readonly TextBox bindingCode = new() { Width = 260, ReadOnly = true, AccessibleName = "一次性绑定码" };
    private readonly FlowLayoutPanel pairingTools = new() { AutoSize = true, WrapContents = false };
    private readonly Button connect = new() { Text = "连接中继", AutoSize = true };
    private readonly Button toggle = new() { AutoSize = true };
    private readonly Button retryConnection = new() { Text = "重试连接", AutoSize = true, Visible = false };
    private readonly Button remove = new() { Text = "断开连接", AutoSize = true };
    private readonly Button showQr = new() { Text = "查看客服二维码", AutoSize = true, Visible = false };
    private readonly Button copyLink = new() { Text = "复制客服链接", AutoSize = true, Visible = false };
    private CancellationTokenSource? operation;
    private Saved? saved;
    private Uri? contact;
    private Uri? renderedQr;
    private (Uri Address, string ReceiptId, string Path)? pendingFile;
    private bool pairing;
    private bool closed;

    internal WeChatCustomerInboxPage(Action<string, string> notice, Func<string?, IEnumerable<string>, CancellationToken, Task> copy)
    {
        this.notice = notice;
        this.copy = copy;
        Dock = DockStyle.Fill;
        var column = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            AutoScroll = true, Padding = new Padding(16)
        };
        var intro = new Label { Text = Intro, AutoSize = true, MaximumSize = new Size(400, 0) };
        var buttonRow = new FlowLayoutPanel { AutoSize = true, MaximumSize = new Size(400, 0), WrapContents = true };
        var openFolder = new Button { Text = "打开收件文件夹", AutoSize = true };
        var copyCode = new Button { Text = "复制绑定码", AutoSize = true };
        pairingTools.Controls.AddRange([bindingCode, copyCode]);
        buttonRow.Controls.AddRange([connect, toggle, retryConnection, remove, openFolder, showQr, copyLink]);
        column.Controls.AddRange([intro, LabelFor("HTTPS 中继地址"), address, LabelFor("设备密钥"), key,
            buttonRow, state, qr, pairingTools]);
        Controls.Add(column);
        connect.Click += (_, _) => Connect();
        toggle.Click += (_, _) => Toggle();
        retryConnection.Click += (_, _) =>
        {
            if (saved is { Enabled: true } settings && operation is null) Begin(settings.Connection, saveOnSuccess: false);
        };
        remove.Click += (_, _) => Disconnect();
        openFolder.Click += (_, _) => OpenFolder();
        showQr.Click += (_, _) =>
        {
            if (qr.Visible) HideQr();
            else if (contact is not null) RenderQr(contact);
        };
        copyCode.Click += async (_, _) => await CopyValueAsync(bindingCode.Text, "已复制微信客服绑定码", "在手机微信的客服会话里粘贴发送");
        copyLink.Click += async (_, _) => await CopyValueAsync(contact?.AbsoluteUri, "已复制微信客服链接", "在手机微信中打开客服会话");
        key.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || !connect.Enabled) return;
            e.SuppressKeyPress = true;
            Connect();
        };
        SetStatus("填入中继地址和设备密钥即可连接。");
    }

    internal void ResumeInbox()
    {
        if (closed || operation is not null) return;
        try
        {
            string? value = SecretStore.Read(ConnectionKey);
            if (value is null) return;
            Saved? stored = JsonSerializer.Deserialize<Saved>(value);
            if (stored?.Connection?.Address is not { IsAbsoluteUri: true } uri) throw new JsonException();
            saved = new Saved(WeChatCustomerRelayClient.Configure(uri.AbsoluteUri, stored.Connection.Token), stored.Enabled);
            address.Text = saved.Connection.Address.AbsoluteUri;
            if (saved.Enabled) Begin(saved.Connection, saveOnSuccess: false);
            else SetStatus("收件已暂停。恢复连接后继续接收。");
        }
        catch { SetStatus("无法读取已保存的收件配置，请填入中继地址和密钥重新连接。"); }
    }

    internal void Stop()
    {
        closed = true;
        CancelOperation();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Stop();
            qr.Image?.Dispose();
            qr.Image = null;
        }
        base.Dispose(disposing);
    }

    private static Label LabelFor(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(3, 7, 3, 2) };

    private void Connect()
    {
        try
        {
            var config = WeChatCustomerRelayClient.Configure(address.Text, key.Text);
            key.Clear();
            Begin(config, saveOnSuccess: true);
        }
        catch (WeChatCustomerRelayClient.Failure error) { SetStatus(error.Message, keepContact: true); }
    }

    private void Toggle()
    {
        try
        {
            if (operation is not null || saved?.Enabled == true)
            {
                if (saved is not null) Save(saved with { Enabled = false });
                CancelOperation();
                SetStatus(saved is null ? "已取消连接。" : "收件已暂停。恢复连接后继续接收。");
            }
            else if (saved is not null)
            {
                Save(saved with { Enabled = true });
                Begin(saved.Connection, saveOnSuccess: false);
            }
        }
        catch { SetStatus("无法保存收件状态，请检查 Windows 用户文件权限。", keepContact: true); }
    }

    private void Disconnect()
    {
        if (MessageBox.Show(this, "移除这台电脑的中继地址和设备密钥？已保存的文件会保留。",
            "断开微信客服收件", MessageBoxButtons.OKCancel, MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        try
        {
            SecretStore.Remove(ConnectionKey);
            CancelOperation();
            saved = null;
            address.Clear();
            key.Clear();
            SetStatus("已断开微信客服收件。");
        }
        catch { SetStatus("无法移除收件配置，请检查 Windows 用户文件权限。", keepContact: true); }
    }

    private void Begin(WeChatCustomerRelayClient.Configuration config, bool saveOnSuccess)
    {
        CancelOperation();
        operation = new CancellationTokenSource();
        SetStatus("正在连接微信客服中继…");
        _ = PollAsync(config, saveOnSuccess, operation);
    }

    private void CancelOperation()
    {
        var previous = operation;
        operation = null;
        previous?.Cancel();
    }

    private async Task PollAsync(WeChatCustomerRelayClient.Configuration config, bool needsSave, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            var history = LoadHistory(config.Address);
            WeChatCustomerRelayClient.Status? subscription = null;
            long nextStatus = 0;
            int retry = 1;
            while (true)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (subscription?.Paired != true || Environment.TickCount64 >= nextStatus)
                    {
                        var result = await client.StatusAsync(config, token);
                        token.ThrowIfCancellationRequested();
                        if (needsSave)
                        {
                            Save(new Saved(config, true));
                            address.Text = config.Address.AbsoluteUri;
                            needsSave = false;
                        }
                        bool changed = result != subscription;
                        subscription = result;
                        if (changed) SetSubscription(result);
                        nextStatus = Environment.TickCount64 + 30_000;
                    }
                    if (subscription?.Paired == true)
                    {
                        var receipts = await client.ReceiptsAsync(config, token);
                        foreach (var receipt in receipts)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!history.Ids.Contains(receipt.Id, StringComparer.Ordinal))
                            {
                                await DeliverAsync(config, receipt, token);
                                token.ThrowIfCancellationRequested();
                                var updated = history with { Ids = [.. history.Ids.TakeLast(255), receipt.Id] };
                                SaveLocal(HistoryKey, updated);
                                history = updated;
                                pendingFile = null;
                            }
                            await client.AckAsync(config, receipt.Id, token);
                        }
                    }
                    retry = 1;
                    await Task.Delay(2_000, token);
                }
                catch (WeChatCustomerRelayClient.Failure error) when (!needsSave && error.Kind == WeChatCustomerRelayClient.FailureKind.Unavailable)
                {
                    token.ThrowIfCancellationRequested();
                    subscription = null;
                    SetStatus("正在重新连接中继…");
                    await Task.Delay(TimeSpan.FromSeconds(retry), token);
                    retry = Math.Min(retry * 2, 30);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (WeChatCustomerRelayClient.Failure error) when (!token.IsCancellationRequested) { SetStatus(error.Message); }
        catch (ExternalException) when (!token.IsCancellationRequested) { SetStatus("暂时无法写入剪贴板。恢复连接后可重试收件。"); }
        catch (LocalStorageFailure) when (!token.IsCancellationRequested) { SetStatus("无法保存收到的文件或收件配置，请检查存储空间和权限。"); }
        catch (Exception) when (!token.IsCancellationRequested) { SetStatus("暂时无法完成微信客服收件。恢复连接后可重试。"); }
        catch when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(operation, source))
            {
                operation = null;
                RefreshActions();
            }
            source.Dispose();
        }
    }

    private async Task DeliverAsync(WeChatCustomerRelayClient.Configuration config, WeChatCustomerRelayClient.Receipt receipt, CancellationToken token)
    {
        string[] files = [];
        if (receipt.Type == "file" && pendingFile is { } prior && prior.Address == config.Address &&
            prior.ReceiptId == receipt.Id && File.Exists(prior.Path))
        {
            files = [prior.Path];
        }
        else if (receipt.Type == "file")
        {
            byte[] data;
            try { data = await Task.Run(() => client.FileAsync(config, receipt, token), token); }
            catch (WeChatCustomerRelayClient.Failure error) when (error.Kind == WeChatCustomerRelayClient.FailureKind.ExpiredFile)
            {
                token.ThrowIfCancellationRequested();
                notice("微信文件已过期", "请在手机微信重新发送");
                return;
            }
            try
            {
                string path = await WeChatReceiptFiles.SaveAsync(folder, receipt.FileName!, data, token);
                pendingFile = (config.Address, receipt.Id, path);
                files = [path];
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new LocalStorageFailure(); }
        }
        token.ThrowIfCancellationRequested();
        await copy(receipt.Type == "text" ? receipt.Text : null, files, token);
        notice(files.Length == 0 ? "微信客服文字已收到" : "微信客服文件已收到", "按 Ctrl+V 粘贴");
    }

    private static History LoadHistory(Uri address)
    {
        string? serialized;
        try { serialized = SecretStore.Read(HistoryKey); }
        catch { throw new LocalStorageFailure(); }
        if (serialized is not null)
        {
            try
            {
                var history = JsonSerializer.Deserialize<History>(serialized);
                if (history?.Address == address && history.Ids is not null) return history;
            }
            catch (JsonException) { throw new LocalStorageFailure(); }
        }
        return new History(address, []);
    }

    private void Save(Saved value)
    {
        SaveLocal(ConnectionKey, value);
        saved = value;
    }

    private static void SaveLocal<T>(string name, T value)
    {
        try { SecretStore.Write(name, JsonSerializer.Serialize(value)); }
        catch { throw new LocalStorageFailure(); }
    }

    private void SetSubscription(WeChatCustomerRelayClient.Status status)
    {
        Uri? previous = contact;
        contact = status.Contact;
        pairing = !status.Paired;
        if (pairing)
        {
            state.Text = "扫码进入客服会话，把下方绑定码原样发送一次。";
            bindingCode.Text = status.Code!;
            pairingTools.Visible = true;
            RenderQr(status.Contact);
        }
        else
        {
            state.Text = "已连接。在同一客服会话发送文字或文件，收到后按 Ctrl+V。";
            bindingCode.Clear();
            pairingTools.Visible = false;
            if (previous != contact) HideQr();
        }
        RefreshActions();
    }

    private void SetStatus(string text, bool keepContact = false)
    {
        state.Text = text;
        state.Visible = true;
        if (!keepContact)
        {
            contact = null;
            pairing = false;
            HideQr();
            bindingCode.Clear();
            pairingTools.Visible = false;
        }
        RefreshActions();
    }

    private void RefreshActions()
    {
        connect.Enabled = operation is null || saved is not null;
        toggle.Visible = operation is not null || saved is not null;
        toggle.Text = saved?.Enabled == true ? "暂停接收" : operation is null ? "恢复接收" : "取消连接";
        retryConnection.Visible = operation is null && saved?.Enabled == true;
        remove.Visible = saved is not null;
        showQr.Visible = contact is not null && !pairing;
        copyLink.Visible = contact is not null;
        showQr.Text = qr.Visible ? "隐藏客服二维码" : "查看客服二维码";
    }

    private void RenderQr(Uri link)
    {
        if (renderedQr != link || qr.Image is null)
        {
            try
            {
                Bitmap bitmap = WeChatInboxInteraction.MakeQr(link.AbsoluteUri);
                qr.Image?.Dispose();
                qr.Image = bitmap;
                renderedQr = link;
            }
            catch
            {
                SetStatus("暂时无法显示二维码，可复制客服链接后在手机微信中打开。", keepContact: true);
                return;
            }
        }
        qr.Visible = true;
        RefreshActions();
    }

    private void HideQr()
    {
        qr.Visible = false;
        qr.Image?.Dispose();
        qr.Image = null;
        renderedQr = null;
        showQr.Text = "查看客服二维码";
    }

    private async Task CopyValueAsync(string? value, string title, string detail)
    {
        if (string.IsNullOrEmpty(value) || operation is null) return;
        var token = operation.Token;
        try
        {
            await copy(value, [], token);
            notice(title, detail);
        }
        catch (OperationCanceledException) { }
        catch (ExternalException) { SetStatus("剪贴板暂时不可用，请稍后再试。", keepContact: true); }
    }

    private void OpenFolder()
    {
        try { Process.Start(new ProcessStartInfo(Directory.CreateDirectory(folder).FullName) { UseShellExecute = true }); }
        catch { notice("无法打开收件文件夹", "请检查本机存储空间和权限"); }
    }

    private sealed class LocalStorageFailure : Exception;
}
