using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Futools;

internal sealed class WeChatCustomerRelayClient
{
    internal sealed record Configuration(Uri Address, string Token);
    internal sealed record Status(bool Paired, Uri Contact, string? Code);
    internal sealed record Receipt(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("filename")] string? FileName,
        [property: JsonPropertyName("byte_count")] int? ByteCount);
    private sealed record WireStatus(
        [property: JsonPropertyName("paired")] bool? Paired,
        [property: JsonPropertyName("contact_url")] Uri? Contact,
        [property: JsonPropertyName("pairing_code")] string? Code);
    private sealed record Feed([property: JsonPropertyName("items")] List<Receipt>? Items);

    internal enum FailureKind { Configuration, Authorization, InvalidResponse, Unavailable, ExpiredFile }
    internal sealed class Failure(FailureKind kind, string message) : Exception(message)
    {
        internal FailureKind Kind { get; } = kind;
    }

    private const int MaxFileBytes = 20 * 1024 * 1024;
    private const int MaxFeedBytes = 2 * 1024 * 1024;
    private static readonly HttpClient Network = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient http;

    internal WeChatCustomerRelayClient(HttpClient? http = null) => this.http = http ?? Network;

    internal static Configuration Configure(string address, string token)
    {
        string candidate = address.Trim();
        if (candidate.Length > 4096 || !candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            candidate.Contains('\\') || candidate.Any(char.IsControl) || !Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new Failure(FailureKind.Configuration, "请输入接收服务的 HTTPS 地址。");
        string key = token.Trim();
        if (key.Length is < 43 or > 128 || !key.All(IsURLSafeCharacter))
            throw new Failure(FailureKind.Configuration, "请填入中继管理员提供的设备密钥。");
        return new Configuration(new Uri(uri.AbsoluteUri.TrimEnd('/') + "/"), key);
    }

    internal async Task<Status> StatusAsync(Configuration config, CancellationToken token)
    {
        var result = Decode<WireStatus>(await RequestAsync(config, "v1/status", HttpMethod.Get, 16 * 1024, token));
        if (result.Paired is not bool paired || result.Contact is null || !IsOfficialContact(result.Contact) ||
            (!paired && (result.Code is not { Length: >= 8 and <= 64 } code || !code.All(c => c is >= '!' and <= '~'))))
            throw InvalidResponse();
        return new Status(paired, result.Contact, paired ? null : result.Code);
    }

    internal async Task<IReadOnlyList<Receipt>> ReceiptsAsync(Configuration config, CancellationToken token)
    {
        var result = Decode<Feed>(await RequestAsync(config, "v1/receipts", HttpMethod.Get, MaxFeedBytes, token));
        if (result.Items is not { Count: <= 200 } items || items.Any(item => item is null || !ValidId(item.Id) ||
            (item.Type switch {
                "text" => string.IsNullOrWhiteSpace(item.Text) || Encoding.UTF8.GetByteCount(item.Text) > 65_536,
                "file" => string.IsNullOrWhiteSpace(item.FileName) || Encoding.UTF8.GetByteCount(item.FileName) > 1024 ||
                    item.ByteCount is not (>= 0 and <= MaxFileBytes),
                _ => true
            }))) throw InvalidResponse();
        return items;
    }

    internal async Task<byte[]> FileAsync(Configuration config, Receipt receipt, CancellationToken token)
    {
        if (receipt.Type != "file" || !ValidId(receipt.Id) || receipt.ByteCount is not int length || length is < 0 or > MaxFileBytes)
            throw InvalidResponse();
        byte[] data = await RequestAsync(config, $"v1/receipts/{receipt.Id}/file", HttpMethod.Get, length, token, file: true);
        if (data.Length != length) throw InvalidResponse();
        return data;
    }

    internal async Task AckAsync(Configuration config, string id, CancellationToken token)
    {
        if (!ValidId(id)) throw InvalidResponse();
        await RequestAsync(config, $"v1/receipts/{id}/ack", HttpMethod.Post, 1024, token);
    }

    internal static bool IsOfficialContact(Uri link)
    {
        if (!link.IsAbsoluteUri || link.AbsoluteUri.Length > 4096 || link.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(link.Host, "work.weixin.qq.com", StringComparison.OrdinalIgnoreCase) ||
            link.Port != 443 || link.UserInfo.Length != 0 || link.Fragment.Length != 0) return false;
        string[] segments = link.AbsolutePath.TrimEnd('/').Split('/');
        return !link.AbsolutePath.EndsWith("//", StringComparison.Ordinal) &&
            segments.Length == 3 && segments[0].Length == 0 && segments[1] is "kf" or "kfid" &&
            segments[2].Length > 0 && segments[2].All(IsURLSafeCharacter);
    }

    private async Task<byte[]> RequestAsync(Configuration config, string path, HttpMethod method, int limit, CancellationToken token, bool file = false)
    {
        Configuration validated = Configure(config.Address.AbsoluteUri, config.Token);
        var expected = new Uri(validated.Address, path);
        using var request = new HttpRequestMessage(method, expected);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", validated.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(file ? "application/octet-stream" : "application/json"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(file ? 45 : 12));
        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.RequestMessage?.RequestUri is Uri actual && actual != expected) throw InvalidResponse();
            int status = (int)response.StatusCode;
            if (status is 401 or 403)
                throw new Failure(FailureKind.Authorization, "接收服务拒绝了设备密钥，请核对后重新配置。");
            if (status == 404 && file)
                throw new Failure(FailureKind.ExpiredFile, "微信文件已过期，请在手机微信重新发送。");
            if (status is >= 500 or 429) throw Unavailable();
            if (status != (method == HttpMethod.Post ? 204 : 200) || response.Content.Headers.ContentRange is not null)
                throw InvalidResponse();
            if (file && response.Content.Headers.ContentType?.MediaType is string mediaType &&
                !string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
                throw InvalidResponse();
            return await WeChatInboxClient.ReadBoundedAsync(response.Content, limit,
                () => new WeChatInboxClient.InboxError("中继响应超过大小限制。"), deadline.Token);
        }
        catch (WeChatInboxClient.InboxError) { throw InvalidResponse(); }
        catch (HttpRequestException) { throw Unavailable(); }
        catch (IOException) { throw Unavailable(); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw Unavailable(); }
    }

    private static T Decode<T>(byte[] data) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(data) ?? throw InvalidResponse(); }
        catch (JsonException) { throw InvalidResponse(); }
    }

    private static bool ValidId(string? s) => s is { Length: >= 1 and <= 128 } && s.All(IsURLSafeCharacter);
    private static bool IsURLSafeCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';
    private static Failure InvalidResponse() => new(FailureKind.InvalidResponse, "接收服务返回了无法读取的内容，请检查服务配置。");
    private static Failure Unavailable() => new(FailureKind.Unavailable, "暂时无法连接接收服务，请检查地址和网络。");
}
