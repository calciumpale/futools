using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Futools;

internal sealed class WeChatInboxClient
{
    internal sealed record Binding(string Token, string BotId, string UserId, Uri BaseUri);
    internal sealed record Qr(string Id, string Payload);
    internal sealed record QrStatus(string State, string? RedirectHost = null, Binding? Binding = null);
    internal sealed record Attachment(string Name, long? Size, string? FullUrl, string? Query, string? Key);
    internal sealed record Message(string? Id, string? Text, IReadOnlyList<Attachment> Files);
    internal sealed record Update(string Cursor, IReadOnlyList<Message> Messages, double? Timeout);

    internal sealed class InboxError(string message, bool expired = false, bool retryable = false, bool timedOut = false) : Exception(message)
    {
        internal bool Expired { get; } = expired;
        internal bool Retryable { get; } = retryable;
        internal bool TimedOut { get; } = timedOut;
    }

    private const int MaxFileBytes = 100 * 1024 * 1024;
    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private const int MaxCursorLength = 256 * 1024;
    private static readonly Uri Api = new("https://ilinkai.weixin.qq.com/");
    private static readonly Uri Cdn = new("https://novac2c.cdn.weixin.qq.com/c2c/download");
    private static readonly HttpClient Network = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly HttpClient http;

    internal WeChatInboxClient(HttpClient? http = null) => this.http = http ?? Network;

    internal static bool ValidBinding(Binding binding) =>
        IsApiOrigin(binding.BaseUri) && ValidOpaque(binding.Token, 8192) &&
        ValidOpaque(binding.UserId, 512) && ValidOpaque(binding.BotId, 512);

    internal async Task<Qr> CreateQrAsync(CancellationToken token)
    {
        using JsonDocument response = await RequestAsync(Api, "get_bot_qrcode?bot_type=3", new { local_token_list = System.Array.Empty<string>() }, null, 15, token);
        string? id = Text(response.RootElement, "qrcode");
        string? payload = Text(response.RootElement, "qrcode_img_content");
        if (!ValidOpaque(id, 4096) || string.IsNullOrEmpty(payload) || payload.Length > 4096 || payload.Any(char.IsControl))
            throw BadReply();
        return new Qr(id!, payload);
    }

    internal async Task<QrStatus> PollQrAsync(Qr qr, string? redirectHost, string? pin, CancellationToken token)
    {
        Uri baseUri = Api;
        if (redirectHost is not null && (!ValidHost(redirectHost) || !Uri.TryCreate($"https://{redirectHost}/", UriKind.Absolute, out baseUri!) || !IsApiOrigin(baseUri)))
            throw InvalidDestination();
        string endpoint = $"get_qrcode_status?qrcode={Uri.EscapeDataString(qr.Id)}";
        if (pin is not null) endpoint += $"&verify_code={Uri.EscapeDataString(pin)}";
        JsonDocument response;
        try { response = await RequestAsync(baseUri, endpoint, null, null, 35, token); }
        catch (InboxError error) when (error.Retryable) { return new QrStatus("wait"); }
        using (response)
        {
            JsonElement raw = response.RootElement;
            string? state = Text(raw, "status");
            if (state?.Contains("need_verifycode", StringComparison.Ordinal) == true) return new QrStatus("pin");
            switch (state)
            {
                case "wait": return new QrStatus("wait");
                case "scaned":
                case "scanned": return new QrStatus("scanned");
                case "expired":
                case "verify_code_blocked": return new QrStatus("expired");
                case "binded_redirect": return new QrStatus("alreadyBound");
                case "scaned_but_redirect":
                    string? redirect = Text(raw, "redirect_host");
                    if (redirect is null || !ValidHost(redirect) || !IsApiOrigin(new Uri($"https://{redirect}/"))) throw InvalidDestination();
                    return new QrStatus("redirect", redirect);
                case "confirmed":
                    string? address = Text(raw, "baseurl");
                    Uri origin = baseUri;
                    if (!string.IsNullOrEmpty(address) && (!Uri.TryCreate(address, UriKind.Absolute, out origin!) || !IsApiOrigin(origin)))
                        throw InvalidDestination();
                    var binding = new Binding(Text(raw, "bot_token") ?? "", Text(raw, "ilink_bot_id") ?? "",
                        Text(raw, "ilink_user_id") ?? "", origin);
                    if (!ValidBinding(binding)) throw BadReply();
                    return new QrStatus("confirmed", Binding: binding);
                default: throw BadReply();
            }
        }
    }

    internal async Task NotifyStartAsync(Binding binding, CancellationToken token)
    {
        using JsonDocument response = await RequestAsync(binding.BaseUri, "msg/notifystart", new { base_info = BaseInfo() }, binding.Token, 20, token);
        RequireSuccess(response.RootElement);
    }

    internal async Task<Update> GetUpdatesAsync(Binding binding, string cursor, double? timeout, CancellationToken token)
    {
        if (cursor.Length > MaxCursorLength) throw BadReply();
        JsonDocument response;
        try
        {
            response = await RequestAsync(binding.BaseUri, "getupdates",
                new { get_updates_buf = cursor, base_info = BaseInfo() }, binding.Token, (timeout ?? 35) + 5, token);
        }
        catch (InboxError error) when (error.TimedOut) { return new Update(cursor, [], timeout); }
        using var json = response;
        JsonElement raw = response.RootElement;
        RequireSuccess(raw);
        string next = Text(raw, "get_updates_buf") is { Length: > 0 } nextCursor ? nextCursor : cursor;
        if (next.Length > MaxCursorLength) throw BadReply();
        double? milliseconds = Number(raw, "longpolling_timeout_ms");
        double? nextTimeout = milliseconds > 0 ? Math.Clamp(milliseconds.Value / 1000, 1, 60) : null;
        var messages = new List<Message>();
        foreach (JsonElement item in Array(raw, "msgs"))
        {
            if (Text(item, "from_user_id") != binding.UserId || !OptionalText(item, "to_user_id") || !OptionalText(item, "group_id") ||
                (Text(item, "to_user_id") is { Length: > 0 } recipient && recipient != binding.BotId) ||
                !string.IsNullOrEmpty(Text(item, "group_id")) || Number(item, "delete_time_ms") is > 0 ||
                Number(item, "message_type") is not (null or 1) || Number(item, "message_state") is not (null or 2)) continue;
            var texts = new List<string>();
            var attachments = new List<Attachment>();
            foreach (JsonElement data in Array(item, "item_list"))
            {
                if (Field(data, "is_completed").ValueKind == JsonValueKind.False) continue;
                if (Number(data, "type") == 1 && Text(Field(data, "text_item"), "text") is { } text) texts.Add(text);
                JsonElement file = Field(data, "file_item");
                if (Number(data, "type") != 4 || file.ValueKind != JsonValueKind.Object) continue;
                JsonElement media = Field(file, "media");
                long? size = long.TryParse(Identifier(file, "len"), NumberStyles.None, CultureInfo.InvariantCulture, out long count) ? count : null;
                attachments.Add(new Attachment(Text(file, "file_name") ?? "", size,
                    Text(media, "full_url"), Text(media, "encrypt_query_param"), Text(media, "aes_key")));
            }
            string combined = string.Join('\n', texts);
            if (string.IsNullOrWhiteSpace(combined) && attachments.Count == 0) continue;
            string? id = Identifier(item, "message_id");
            string? seq = Identifier(item, "seq");
            string? session = Text(item, "session_id");
            string? client = Text(item, "client_id");
            string? stable = id != "0" && ValidOpaque(id, 512) ? $"msg:{id}" :
                seq != "0" && ValidOpaque(seq, 512) ? $"seq:{(ValidOpaque(session, 512) ? session : "")}:{seq}" :
                ValidOpaque(client, 512) ? $"client:{client}" : null;
            messages.Add(new Message(stable, combined, attachments));
        }
        return new Update(next, messages, nextTimeout);
    }

    internal async Task<byte[]> DownloadAsync(Attachment file, CancellationToken token)
    {
        if (file.Size > MaxFileBytes) throw TooLarge();
        byte[]? key = DecodeKey(file.Key);
        if (key is null) throw FileUnavailable();
        Uri url;
        if (!string.IsNullOrEmpty(file.FullUrl))
        {
            if (file.FullUrl.Length > 8192 || !Uri.TryCreate(file.FullUrl, UriKind.Absolute, out url!) || !IsCdn(url)) throw InvalidDestination();
        }
        else if (ValidOpaque(file.Query, 8192)) url = new Uri($"{Cdn}?encrypted_query_param={Uri.EscapeDataString(file.Query!)}");
        else throw FileUnavailable();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            for (int redirect = 0; redirect <= 3; redirect++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (redirect == 3 || response.Headers.Location is not Uri nextLocation ||
                        !Uri.TryCreate(url, nextLocation, out Uri? next) || next == url || !IsCdn(next)) throw InvalidDestination();
                    url = next;
                    continue;
                }
                if ((int)response.StatusCode != 200 || response.Content.Headers.ContentRange is not null) throw FileUnavailable();
                byte[] ciphertext = await ReadBoundedAsync(response.Content, MaxFileBytes + 16, TooLarge, deadline.Token);
                if (ciphertext.Length == 0 || ciphertext.Length % 16 != 0) throw FileUnavailable();
                using Aes aes = Aes.Create();
                aes.Key = key;
                byte[] plaintext = aes.DecryptEcb(ciphertext, PaddingMode.PKCS7);
                token.ThrowIfCancellationRequested();
                if (plaintext.Length > MaxFileBytes) throw TooLarge();
                if (file.Size is not null && plaintext.Length != file.Size) throw FileUnavailable();
                return plaintext;
            }
            throw FileUnavailable();
        }
        catch (CryptographicException) { throw FileUnavailable(); }
        catch (HttpRequestException) { throw new InboxError("暂时无法下载微信文件。", retryable: true); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new InboxError("下载微信文件超时。", retryable: true); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private async Task<JsonDocument> RequestAsync(Uri origin, string endpoint, object? body, string? auth, double timeout, CancellationToken token)
    {
        if (!IsApiOrigin(origin)) throw InvalidDestination();
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, new Uri(origin, "ilink/bot/" + endpoint));
        request.Headers.TryAddWithoutValidation("iLink-App-Id", "bot");
        request.Headers.TryAddWithoutValidation("iLink-App-ClientVersion", ((2 << 16) | (4 << 8) | 10).ToString(CultureInfo.InvariantCulture));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
            request.Headers.TryAddWithoutValidation("AuthorizationType", "ilink_bot_token");
            request.Headers.TryAddWithoutValidation("X-WECHAT-UIN", Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes(
                RandomNumberGenerator.GetInt32(int.MaxValue).ToString(CultureInfo.InvariantCulture))));
        }
        if (auth is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            int status = (int)response.StatusCode;
            if (status is 401 or 403 && auth is not null) throw Expired();
            if (status is >= 300 and <= 399) throw InvalidDestination();
            if (status is 408 or 504) throw new InboxError("连接微信超时。", retryable: true, timedOut: true);
            if (!response.IsSuccessStatusCode) throw new InboxError("微信暂时无法完成此操作，请稍后重试。");
            return JsonDocument.Parse(await ReadBoundedAsync(response.Content, MaxJsonBytes, BadReply, deadline.Token));
        }
        catch (HttpRequestException) { throw new InboxError("暂时无法连接微信，请检查网络。", retryable: true); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new InboxError("连接微信超时。", retryable: true, timedOut: true); }
        catch (JsonException) { throw BadReply(); }
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, Func<InboxError> sizeError, CancellationToken token)
    {
        if (content.Headers.ContentLength > limit) throw sizeError();
        await using Stream input = await content.ReadAsStreamAsync(token);
        int capacity = content.Headers.ContentLength is long length && length > 0 ? (int)length : 0;
        using var output = new MemoryStream(capacity);
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            if (output.Length + read > limit) throw sizeError();
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static bool ValidOpaque(string? value, int limit) => value is { Length: > 0 } && value.Length <= limit && value.All(c => c is >= '!' and <= '~');
    private static bool ValidHost(string host) => host is { Length: > 0 and <= 253 } && host.Split('.').All(
        label => label is { Length: > 0 and <= 63 } && label[0] != '-' && label[^1] != '-' && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    internal static bool Secure(Uri url) => url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.Port == 443 &&
        url.UserInfo.Length == 0 && url.Fragment.Length == 0 && ValidHost(url.Host);
    private static bool IsApiOrigin(Uri url) => Secure(url) && url.AbsolutePath == "/" && url.Query.Length == 0 &&
        (url.Host == "ilinkai.weixin.qq.com" || (url.Host.EndsWith(".weixin.qq.com", StringComparison.Ordinal) &&
        (url.Host.StartsWith("ilinkai-", StringComparison.Ordinal) || url.Host.StartsWith("ilinkai.", StringComparison.Ordinal))));
    private static bool IsCdn(Uri url) => Secure(url) && (url.Host == "cdn.weixin.qq.com" || url.Host.EndsWith(".cdn.weixin.qq.com", StringComparison.Ordinal));
    private static object BaseInfo() => new { channel_version = "2.4.10/futools", bot_agent = "futools" };

    private static byte[]? DecodeKey(string? key)
    {
        if (key is null || key.Length > 64) return null;
        try
        {
            byte[] raw = Convert.FromBase64String(key);
            return raw.Length == 16 ? raw : raw.Length == 32 ? Convert.FromHexString(System.Text.Encoding.ASCII.GetString(raw)) : null;
        }
        catch (FormatException) { return null; }
    }

    private static void RequireSuccess(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw BadReply();
        double? ret = Number(value, "ret");
        double? err = Number(value, "errcode");
        if (ret == -14 || err == -14) throw Expired();
        if ((ret ?? 0) != 0 || (err ?? 0) != 0) throw new InboxError("微信暂时无法完成此操作，请稍后重试。");
    }

    private static JsonElement Field(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field) ? field : default;
    private static bool OptionalText(JsonElement value, string name) => Field(value, name).ValueKind is JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined;
    private static string? Text(JsonElement value, string name) => Field(value, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
    private static double? Number(JsonElement value, string name) => Field(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetDouble(out double number) ? number : null;
    private static IEnumerable<JsonElement> Array(JsonElement value, string name) => Field(value, name) is { ValueKind: JsonValueKind.Array } field ? field.EnumerateArray() : [];
    private static string? Identifier(JsonElement value, string name) => Field(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetUInt64(out ulong number) ? number.ToString(CultureInfo.InvariantCulture) : Text(value, name);
    private static InboxError BadReply() => new("微信返回了无法读取的结果，请稍后重试。");
    private static InboxError InvalidDestination() => new("微信返回了无法验证的连接地址。");
    private static InboxError Expired() => new("微信授权已失效，请重新扫码连接。", expired: true);
    private static InboxError FileUnavailable() => new("附件已失效或无法解密，请在微信中重新发送。");
    private static InboxError TooLarge() => new("微信附件超过 100 MiB，无法收取。");
}
