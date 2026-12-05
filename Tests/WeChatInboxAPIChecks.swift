import Foundation

@main
enum WeChatInboxAPIChecks {
    private static let botToken = "synthetic-bot-token"
    private static let account = WeChatInboxAPI.Credentials(
        token: botToken, botID: "synthetic-bot", userID: "synthetic-user", baseURL: URL(string: "https://ilinkai.weixin.qq.com")!
    )
    // OpenSSL AES-128-ECB/PKCS#7 fixture, using bytes 00 through 0f as the key.
    private static let encrypted = Data(base64Encoded: "+ikGCIQ+DsZa+Q3zEgCBAuefWTEgArgvgUPAXyiQDxw=")!
    private static let original = Data("synthetic attachment".utf8)

    static func main() async {
        do {
            try await bindsWithLocalQRPayloadAndPinnedPIN()
            try await receivesAndFiltersPrivateUpdates()
            try await decryptsAttachmentAcrossTrustedRedirect()
            try await rejectsHostAndOversizeResponses()
            try await reportsExpiryAndCancellation()
            print("Passed 5 WeChat inbox protocol check groups.")
        } catch {
            FileHandle.standardError.write(Data("WeChat inbox check failed: \(error)\n".utf8))
            exit(1)
        }
    }

    private static func bindsWithLocalQRPayloadAndPinnedPIN() async throws {
        let trace = Trace()
        let api = WeChatInboxAPI { request, _ in
            let url = try requireURL(request)
            let queries = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems
            try expect(request.value(forHTTPHeaderField: "Authorization") == nil, "QR requests must not have a bearer token.")
            try expect(request.value(forHTTPHeaderField: "iLink-App-Id") == "bot" &&
                       request.value(forHTTPHeaderField: "iLink-App-ClientVersion") == "132106", "Wrong public iLink metadata.")
            let step = await trace.record(url)
            switch step {
            case 1:
                try expect(url.host == account.baseURL.host && url.path.hasSuffix("/get_bot_qrcode") &&
                           request.httpMethod == "POST" && queries == [.init(name: "bot_type", value: "3")],
                           "Initial iLink call must request the self-bind QR code.")
                let json = try body(request)
                try expect(json["local_token_list"] as? [String] == [] && json["base_info"] == nil,
                           "QR initialization unexpectedly forwarded credentials or metadata.")
                return reply(#"{"qrcode":"a+b","qrcode_img_content":"https://qr.example.invalid/显示"}"#, at: url)
            case 2:
                try expect(url.host == account.baseURL.host && url.path.hasSuffix("/get_qrcode_status") &&
                           request.httpMethod == "GET" && request.value(forHTTPHeaderField: "AuthorizationType") == nil &&
                           queries == [.init(name: "qrcode", value: "a+b")] && url.absoluteString.contains("a%2Bb"),
                           "The app must poll the QR identifier, not the displayed URL.")
                return reply(#"{"status":"scaned_but_redirect","redirect_host":"ilinkai-east.weixin.qq.com"}"#, at: url)
            case 3:
                try expect(url.host == "ilinkai-east.weixin.qq.com", "Trusted server redirect was not used.")
                return reply(#"{"status":"confirmed_but_need_verifycode"}"#, at: url)
            case 4:
                try expect(url.host == "ilinkai-east.weixin.qq.com" &&
                           queries?.contains(.init(name: "verify_code", value: "0123")) == true,
                           "PIN was not sent to verified iLink poll.")
                return reply(
                    #"{"status":"confirmed","bot_token":"synthetic-bot-token","ilink_bot_id":"synthetic-bot","ilink_user_id":"synthetic-user","baseurl":"https://ilinkai.weixin.qq.com"}"#,
                    at: url
                )
            default:
                throw CheckFailure("Unexpected request during QR authorization.")
            }
        }
        let qr = try await api.createQRCode()
        try expect(qr.id == "a+b" && qr.payload == "https://qr.example.invalid/显示", "Did not preserve opaque display payload.")
        guard case .redirect(let host) = try await api.pollQRCode(qr) else { throw CheckFailure("No regional redirect.") }
        guard case .pinRequired = try await api.pollQRCode(qr, redirectHost: host) else { throw CheckFailure("No PIN challenge.") }
        guard case .authorized(let received) = try await api.pollQRCode(qr, redirectHost: host, pin: "0123") else {
            throw CheckFailure("Did not return authorized credentials.")
        }
        try expect(received == account, "Wrong credentials.")
        try await expectFailure(.invalidDestination) { try await api.pollQRCode(qr, redirectHost: "ilinkai.weixin.qq.com.evil.invalid") }
        try await expectFailure(.invalidPIN) { try await api.pollQRCode(qr, pin: "abc") }
    }

    private static func receivesAndFiltersPrivateUpdates() async throws {
        let api = WeChatInboxAPI { request, _ in
            let url = try requireURL(request)
            try expect(url.host == account.baseURL.host &&
                       request.value(forHTTPHeaderField: "Authorization") == "Bearer \(botToken)", "Wrong authenticated origin.")
            let json = try body(request)
            let info = json["base_info"] as? [String: String]
            try expect(info?["bot_agent"] == "futools" && info?["channel_version"] == "2.4.10/futools",
                       "Cannot identify futools as the compatible host.")
            if url.path.hasSuffix("/msg/notifystart") { return reply(#"{"ret":0}"#, at: url) }
            try expect(url.path.hasSuffix("/getupdates") && json["get_updates_buf"] as? String == "cursor0", "Wrong cursor or endpoint.")
            return reply("""
                {"ret":0,"get_updates_buf":"cursor1","longpolling_timeout_ms":27000,"msgs":[
                  {"message_id":18446744073709551615,"from_user_id":"synthetic-user","to_user_id":"synthetic-bot","message_type":1,"message_state":2,"create_time_ms":1700000000000,"item_list":[{"type":1,"text_item":{"text":"exact body"}},{"type":1,"is_completed":false,"text_item":{"text":"unfinished item"}}]},
                  {"seq":42,"session_id":"fixture","from_user_id":"synthetic-user","to_user_id":"","item_list":[{"type":1,"text_item":{"text":"legacy completed"}}]},
                  {"from_user_id":"synthetic-user","to_user_id":"synthetic-bot","message_type":1,"message_state":1,"item_list":[{"type":1,"text_item":{"text":"unfinished message"}}]},
                  {"from_user_id":"synthetic-user","message_type":2,"item_list":[{"type":1,"text_item":{"text":"bot output"}}]},
                  {"from_user_id":"someone-else","to_user_id":"synthetic-bot","item_list":[{"type":1,"text_item":{"text":"unrelated sender"}}]},
                  {"from_user_id":"synthetic-user","to_user_id":"different-bot","item_list":[{"type":1,"text_item":{"text":"unrelated recipient"}}]},
                  {"from_user_id":"synthetic-user","group_id":"some-group","item_list":[{"type":1,"text_item":{"text":"unrelated group"}}]},
                  {"from_user_id":"synthetic-user","delete_time_ms":33,"item_list":[{"type":1,"text_item":{"text":"deleted"}}]}
                ]}
                """, at: url)
        }
        try await api.notifyStart(account)
        let result = try await api.updates(account, cursor: "cursor0")
        try expect(result.cursor == "cursor1" && result.nextPollTimeout == 27, "Cursor or suggested polling interval lost.")
        try expect(result.messages.map(\.id) == ["message:18446744073709551615", "seq:fixture:42"],
                   "Lossless ID, stable sequence, or inbound filtering failed.")
        try expect(result.messages.map(\.text) == ["exact body", "legacy completed"] &&
                   result.messages.first?.sentAt == Date(timeIntervalSince1970: 1_700_000_000), "Message payload changed.")
    }

    private static func decryptsAttachmentAcrossTrustedRedirect() async throws {
        let trace = Trace()
        let api = WeChatInboxAPI { request, limit in
            let url = try requireURL(request)
            _ = await trace.record(url)
            if url.host == account.baseURL.host {
                return fileUpdate(at: url, filename: "..\\folder\\报告.txt", media: """
                    {"aes_key":"MDAwMTAyMDMwNDA1MDYwNzA4MDkwYTBiMGMwZDBlMGY=","encrypt_query_param":"cipher+ref/="}
                    """)
            }
            try expect(request.httpMethod == "GET" && request.value(forHTTPHeaderField: "Authorization") == nil &&
                       limit == WeChatInboxAPI.maximumFileBytes + 16, "Attachment request risks forwarding credentials or exceeds cap.")
            if url.host == "novac2c.cdn.weixin.qq.com" {
                try expect(url.absoluteString.contains("cipher%2Bref/") && url.path == "/c2c/download",
                           "The CDN fallback query changed the encrypted reference.")
                return reply("", at: url, status: 307, headers: ["Location": "https://relay.cdn.weixin.qq.com/download"])
            }
            try expect(url.host == "relay.cdn.weixin.qq.com", "Unexpected media destination.")
            return binary(encrypted, at: url)
        }
        let attachments = try await api.updates(account, cursor: "").messages.first?.files ?? []
        guard let attachment = attachments.first else { throw CheckFailure("Missing file attachment.") }
        try expect(attachment.filename == "报告.txt" && attachment.byteCount == original.count,
                   "Did not preserve a safe filename and declared size.")
        let data = try await api.download(attachment)
        try expect(data == original, "AES output did not match the fixture.")
        let hosts = await trace.urls.map(\.host)
        try expect(hosts == [account.baseURL.host, "novac2c.cdn.weixin.qq.com", "relay.cdn.weixin.qq.com"],
                   "Expected a single update and two validated CDN requests.")
    }

    private static func rejectsHostAndOversizeResponses() async throws {
        let evil = URL(string: "https://evil.invalid/")!
        let unsafe = WeChatInboxAPI { _, _ in throw CheckFailure("Transport ran on a rejected destination.") }
        let forged = WeChatInboxAPI.Credentials(token: botToken, botID: account.botID, userID: account.userID, baseURL: evil)
        try await expectFailure(.invalidDestination) { try await unsafe.updates(forged, cursor: "") }

        let badRedirect = WeChatInboxAPI { request, _ in
            let url = try requireURL(request)
            return reply("", at: url, status: 302, headers: ["Location": evil.absoluteString])
        }
        try await expectFailure(.invalidDestination) { try await badRedirect.notifyStart(account) }

        for (full, failure) in [
            ("https://novac2c.cdn.weixin.qq.com.evil.invalid/a", WeChatInboxAPI.Failure.invalidDestination),
            ("http://novac2c.cdn.weixin.qq.com/a", .invalidDestination),
            ("https://novac2c.cdn.weixin.qq.com:444/a", .invalidDestination),
            ("https://novac2c.cdn.weixin.qq.com/download", .attachmentTooLarge)
        ] {
            let cdn = WeChatInboxAPI { request, limit in
                let url = try requireURL(request)
                if url.host == account.baseURL.host {
                    return fileUpdate(at: url, filename: "sample.txt", media:
                                      #"{"aes_key":"AAECAwQFBgcICQoLDA0ODw==","full_url":"\#(full)"}"#)
                }
                try expect(url.host == "novac2c.cdn.weixin.qq.com", "Request escaped CDN allowlist.")
                return binary(Data(), at: url, headers: ["Content-Length": String(limit + 1)])
            }
            let result = try await cdn.updates(account, cursor: "")
            guard let attachment = result.messages.first?.files.first else { throw CheckFailure("Missing synthetic attachment.") }
            try await expectFailure(failure) { try await cdn.download(attachment) }
        }

        let escapingCDN = WeChatInboxAPI { request, _ in
            let url = try requireURL(request)
            if url.host == account.baseURL.host {
                return fileUpdate(at: url, filename: "sample.txt", media:
                                  #"{"aes_key":"AAECAwQFBgcICQoLDA0ODw==","full_url":"https://novac2c.cdn.weixin.qq.com/download"}"#)
            }
            try expect(url.host == "novac2c.cdn.weixin.qq.com", "Off-domain Location was followed.")
            return reply("", at: url, status: 301, headers: ["Location": evil.absoluteString])
        }
        let result = try await escapingCDN.updates(account, cursor: "")
        guard let attachment = result.messages.first?.files.first else { throw CheckFailure("Missing redirect fixture.") }
        try await expectFailure(.invalidDestination) { try await escapingCDN.download(attachment) }
    }

    private static func reportsExpiryAndCancellation() async throws {
        let stale = WeChatInboxAPI { request, _ in
            reply(#"{"errcode":-14,"errmsg":"hidden fixture text"}"#, at: try requireURL(request))
        }
        try await expectFailure(.authorizationExpired) { try await stale.updates(account, cursor: "") }

        let timeout = WeChatInboxAPI { _, _ in throw URLError(.timedOut) }
        let waiting = try await timeout.updates(account, cursor: "same")
        try expect(waiting.cursor == "same" && waiting.messages.isEmpty, "Timed out poll lost its cursor.")

        let cancelled = WeChatInboxAPI { _, _ in throw URLError(.cancelled) }
        do {
            _ = try await cancelled.updates(account, cursor: "")
            throw CheckFailure("Request ignored cancellation.")
        } catch is CancellationError {
            // Cancellation is handed back to the service without an error notice.
        }
    }

    private static func fileUpdate(at url: URL, filename: String, media: String) -> (Data, HTTPURLResponse) {
        let name = String(decoding: try! JSONEncoder().encode(filename), as: UTF8.self)
        return reply("""
            {"ret":0,"msgs":[{"message_id":"9","from_user_id":"synthetic-user","item_list":[{"type":4,"file_item":{"file_name":\(name),"len":"20","media":\(media)}}]}]}
            """, at: url)
    }

    private static func requireURL(_ request: URLRequest) throws -> URL {
        guard let url = request.url else { throw CheckFailure("A request had no destination.") }
        return url
    }

    private static func body(_ request: URLRequest) throws -> [String: Any] {
        guard let data = request.httpBody, let body = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw CheckFailure("A request had no JSON body.")
        }
        return body
    }

    private static func expectFailure<T>(
        _ expected: WeChatInboxAPI.Failure, _ perform: () async throws -> T
    ) async throws {
        do {
            _ = try await perform()
            throw CheckFailure("A forbidden request succeeded.")
        } catch let actual as WeChatInboxAPI.Failure {
            try expect(actual == expected, "Wrong failure: \(actual). Expected \(expected).")
            try expect(!actual.localizedDescription.contains(botToken) && !actual.localizedDescription.contains("hidden fixture text"),
                       "Localized error revealed private details.")
        }
    }

    private static func reply(_ body: String, at url: URL, status: Int = 200, headers: [String: String] = [:]) -> (Data, HTTPURLResponse) {
        binary(Data(body.utf8), at: url, status: status, headers: headers)
    }

    private static func binary(_ body: Data, at url: URL, status: Int = 200, headers: [String: String] = [:]) -> (Data, HTTPURLResponse) {
        (body, HTTPURLResponse(url: url, statusCode: status, httpVersion: "HTTP/2", headerFields: headers)!)
    }

    private static func expect(_ condition: @autoclosure () -> Bool, _ message: String) throws {
        if !condition() { throw CheckFailure(message) }
    }

    private struct CheckFailure: Error, CustomStringConvertible {
        let description: String
        init(_ description: String) { self.description = description }
    }

    private actor Trace {
        private(set) var urls: [URL] = []

        func record(_ url: URL) -> Int {
            urls.append(url)
            return urls.count
        }
    }
}
