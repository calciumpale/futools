import CommonCrypto
import Foundation

struct WeChatInboxAPI: Sendable {
    struct Credentials: Codable, Equatable, Sendable {
        let token: String
        let botID: String
        let userID: String
        let baseURL: URL
    }

    struct QRCode: Sendable {
        let id: String
        let payload: String
    }

    enum QRStatus: Sendable {
        case waiting, scanned, pinRequired, expired, alreadyBound
        case redirect(host: String)
        case authorized(Credentials)
    }

    struct Update: Sendable {
        let cursor: String
        let messages: [Message]
        let nextPollTimeout: TimeInterval?
    }

    struct Message: Sendable {
        let id: String?
        let senderID: String
        let recipientID: String?
        let sentAt: Date?
        let text: String?
        let files: [Attachment]
    }

    struct Attachment: Sendable {
        let filename: String
        let byteCount: Int?
        fileprivate let media: Media?
    }

    enum Failure: LocalizedError, Equatable, Sendable {
        case authorizationExpired, invalidPIN, invalidDestination, malformedResponse
        case rejected, timedOut, unavailable, attachmentUnavailable, attachmentTooLarge

        var errorDescription: String? {
            switch self {
            case .authorizationExpired: return "微信授权已失效，请重新扫码连接。"
            case .invalidPIN: return "请输入手机微信显示的数字验证码。"
            case .invalidDestination: return "微信返回了无法验证的连接地址。"
            case .malformedResponse: return "微信返回了无法读取的结果，请稍后重试。"
            case .rejected: return "微信暂时无法完成此操作，请稍后重试。"
            case .timedOut: return "连接微信超时，请稍后重试。"
            case .unavailable: return "暂时无法连接微信，请检查网络。"
            case .attachmentUnavailable: return "附件已失效或无法解密，请在微信中重新发送。"
            case .attachmentTooLarge: return "微信附件超过 100 MiB，无法收取。"
            }
        }
    }

    typealias Transport = @Sendable (URLRequest, Int) async throws -> (Data, HTTPURLResponse)

    static let maximumFileBytes = 100 * 1024 * 1024
    private static let blockSize = Int(kCCBlockSizeAES128)
    private static let apiURL = URL(string: "https://ilinkai.weixin.qq.com")!
    private static let cdnURL = URL(string: "https://novac2c.cdn.weixin.qq.com/c2c/download")!
    // The numeric header corresponds to the published compatible iLink client. The
    // base_info suffix and bot_agent distinguish futools from the OpenClaw host.
    private static let version = 2 << 16 | 4 << 8 | 10
    private static let maximumJSONBytes = 4 * 1024 * 1024
    private static let maximumCursorBytes = 256 * 1024

    private let transport: Transport

    init() {
        self.init(transport: { request, limit in
            try await Self.receive(request, limit: limit)
        })
    }

    init(transport: @escaping Transport) {
        self.transport = transport
    }

    func createQRCode() async throws -> QRCode {
        let url = try Self.endpoint("get_bot_qrcode", at: Self.apiURL, query: [URLQueryItem(name: "bot_type", value: "3")])
        let response: WireQR = try await json(url, body: QRRequest(), timeout: 15)
        guard Self.validOpaque(response.id, limit: 4_096),
              !response.payload.isEmpty, response.payload.utf8.count <= 4_096,
              !response.payload.unicodeScalars.contains(where: CharacterSet.controlCharacters.contains) else {
            throw Failure.malformedResponse
        }
        // Render this string into a local QR code. It is deliberately never used as a request URL.
        return QRCode(id: response.id, payload: response.payload)
    }

    func pollQRCode(_ code: QRCode, redirectHost: String? = nil, pin: String? = nil) async throws -> QRStatus {
        guard Self.validOpaque(code.id, limit: 4_096) else { throw Failure.malformedResponse }
        let baseURL = try redirectHost.map(Self.apiOrigin) ?? Self.apiURL
        var query = [URLQueryItem(name: "qrcode", value: code.id)]
        if let pin {
            guard (1...12).contains(pin.utf8.count), pin.utf8.allSatisfy({ (48...57).contains($0) }) else {
                throw Failure.invalidPIN
            }
            query.append(URLQueryItem(name: "verify_code", value: pin))
        }

        let url = try Self.endpoint("get_qrcode_status", at: baseURL, query: query)
        let status: WireStatus
        do {
            status = try await json(url, body: Optional<QRRequest>.none, timeout: 35)
        } catch Failure.timedOut {
            return .waiting
        }

        if status.status.contains("need_verifycode") { return .pinRequired }
        switch status.status {
        case "wait": return .waiting
        case "scaned", "scanned": return .scanned
        case "expired", "verify_code_blocked": return .expired
        case "binded_redirect": return .alreadyBound
        case "scaned_but_redirect":
            guard let host = status.redirectHost else { throw Failure.malformedResponse }
            let origin = try Self.apiOrigin(host)
            guard let host = origin.host else { throw Failure.invalidDestination }
            return .redirect(host: host)
        case "confirmed":
            guard let token = status.token, Self.validOpaque(token, limit: 8_192),
                  let botID = status.botID, Self.validOpaque(botID, limit: 512),
                  let userID = status.userID, Self.validOpaque(userID, limit: 512) else {
                throw Failure.malformedResponse
            }
            let authorizedURL: URL
            if let base = status.baseURL, !base.isEmpty {
                guard let url = URL(string: base), Self.isAPIOrigin(url) else { throw Failure.invalidDestination }
                authorizedURL = url
            } else {
                authorizedURL = baseURL
            }
            return .authorized(Credentials(token: token, botID: botID, userID: userID, baseURL: authorizedURL))
        default:
            throw Failure.malformedResponse
        }
    }

    func notifyStart(_ credentials: Credentials) async throws {
        let url = try Self.endpoint("msg/notifystart", at: credentials.baseURL)
        let response: WireOutcome = try await json(url, body: StartRequest(), token: credentials.token, timeout: 10)
        try response.requireSuccess()
    }

    func updates(_ credentials: Credentials, cursor: String, timeout: TimeInterval? = nil) async throws -> Update {
        guard cursor.utf8.count <= Self.maximumCursorBytes else { throw Failure.malformedResponse }
        let url = try Self.endpoint("getupdates", at: credentials.baseURL)
        let requestTimeout = Self.pollTimeout(timeout) ?? 35
        let result: WireUpdate
        do {
            result = try await json(url, body: UpdatesRequest(cursor: cursor), token: credentials.token,
                                    timeout: requestTimeout + 5)
        } catch Failure.timedOut {
            return Update(cursor: cursor, messages: [], nextPollTimeout: nil)
        }
        try WireOutcome(ret: result.ret, errcode: result.errcode).requireSuccess()
        let nextCursor = result.cursor.flatMap { $0.isEmpty ? nil : $0 } ?? cursor
        guard nextCursor.utf8.count <= Self.maximumCursorBytes else { throw Failure.malformedResponse }
        let messages = (result.messages ?? []).compactMap { $0.message(for: credentials) }
        return Update(cursor: nextCursor, messages: messages,
                      nextPollTimeout: Self.pollTimeout(result.timeoutMilliseconds.map { $0 / 1_000 }))
    }

    func download(_ attachment: Attachment) async throws -> Data {
        try Task.checkCancellation()
        if let size = attachment.byteCount, size > Self.maximumFileBytes { throw Failure.attachmentTooLarge }
        guard let media = attachment.media, let encodedKey = media.key, let key = Self.aesKey(encodedKey) else {
            throw Failure.attachmentUnavailable
        }
        var url = try Self.mediaURL(media)
        let limit = Self.maximumFileBytes + Self.blockSize

        // Keep the media request unauthenticated. Inspect each redirect before issuing a new request.
        for redirect in 0...3 {
            guard Self.isCDNURL(url) else { throw Failure.invalidDestination }
            var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 45)
            request.httpMethod = "GET"
            let (ciphertext, response) = try await requestData(request, limit: limit, tooLarge: .attachmentTooLarge)
            if [301, 302, 303, 307, 308].contains(response.statusCode) {
                guard redirect < 3, let location = response.value(forHTTPHeaderField: "Location"),
                      location.utf8.count <= 8_192, let next = URL(string: location, relativeTo: url)?.absoluteURL,
                      next != url, Self.isCDNURL(next) else { throw Failure.invalidDestination }
                url = next
                continue
            }
            guard response.statusCode == 200 else { throw Failure.attachmentUnavailable }
            let plaintext = try Self.decrypt(ciphertext, key: key)
            try Task.checkCancellation()
            guard plaintext.count <= Self.maximumFileBytes else { throw Failure.attachmentTooLarge }
            guard attachment.byteCount == nil || attachment.byteCount == plaintext.count else {
                throw Failure.attachmentUnavailable
            }
            return plaintext
        }
        throw Failure.invalidDestination
    }

    private func json<Value: Decodable, Body: Encodable>(
        _ url: URL, body: Body?, token: String? = nil, timeout: TimeInterval
    ) async throws -> Value {
        var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: timeout)
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        request.setValue("bot", forHTTPHeaderField: "iLink-App-Id")
        request.setValue(String(Self.version), forHTTPHeaderField: "iLink-App-ClientVersion")
        if let body {
            request.httpMethod = "POST"
            request.httpBody = try JSONEncoder().encode(body)
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.setValue("ilink_bot_token", forHTTPHeaderField: "AuthorizationType")
            let uin = String(UInt32.random(in: UInt32.min...UInt32.max))
            request.setValue(Data(uin.utf8).base64EncodedString(), forHTTPHeaderField: "X-WECHAT-UIN")
        } else {
            request.httpMethod = "GET"
        }
        if let token {
            guard Self.validOpaque(token, limit: 8_192) else { throw Failure.authorizationExpired }
            request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        }

        let (data, response) = try await requestData(request, limit: Self.maximumJSONBytes, tooLarge: .malformedResponse)
        switch response.statusCode {
        case 200...299: break
        case 300...399: throw Failure.invalidDestination
        case 401, 403: throw token == nil ? Failure.rejected : Failure.authorizationExpired
        case 408, 504: throw Failure.timedOut
        default: throw Failure.rejected
        }
        guard let value = try? JSONDecoder().decode(Value.self, from: data) else { throw Failure.malformedResponse }
        return value
    }

    private func requestData(_ request: URLRequest, limit: Int, tooLarge: Failure) async throws -> (Data, HTTPURLResponse) {
        try Task.checkCancellation()
        let result: (Data, HTTPURLResponse)
        do {
            result = try await transport(request, limit)
        } catch is ResponseLimit {
            try Task.checkCancellation()
            throw tooLarge
        } catch is CancellationError {
            throw CancellationError()
        } catch let error as URLError where error.code == .cancelled {
            throw CancellationError()
        } catch let error as URLError where error.code == .timedOut {
            try Task.checkCancellation()
            throw Failure.timedOut
        } catch {
            try Task.checkCancellation()
            throw Failure.unavailable
        }
        try Task.checkCancellation()
        guard result.1.url == request.url else { throw Failure.invalidDestination }
        guard result.0.count <= limit,
              !(200...299).contains(result.1.statusCode) || result.1.expectedContentLength <= Int64(limit) else {
            throw tooLarge
        }
        return result
    }

    private static func pollTimeout(_ value: TimeInterval?) -> TimeInterval? {
        guard let value, value.isFinite, value > 0 else { return nil }
        return max(1, min(60, value))
    }

    private static func endpoint(_ path: String, at base: URL, query: [URLQueryItem] = []) throws -> URL {
        guard isAPIOrigin(base) else { throw Failure.invalidDestination }
        return try withQuery(query, at: base.appending(path: "ilink/bot/\(path)"))
    }

    private static func withQuery(_ query: [URLQueryItem], at url: URL) throws -> URL {
        guard !query.isEmpty else { return url }
        guard var components = URLComponents(url: url, resolvingAgainstBaseURL: false) else { throw Failure.invalidDestination }
        components.queryItems = query
        components.percentEncodedQuery = components.percentEncodedQuery?.replacingOccurrences(of: "+", with: "%2B")
        guard let result = components.url else { throw Failure.invalidDestination }
        return result
    }

    private static func apiOrigin(_ host: String) throws -> URL {
        guard validHost(host), let url = URL(string: "https://\(host)"), isAPIOrigin(url) else {
            throw Failure.invalidDestination
        }
        return url
    }

    private static func isAPIOrigin(_ url: URL) -> Bool {
        guard let host = secureHost(url), url.query == nil, url.path.isEmpty || url.path == "/" else { return false }
        if host == "ilinkai.weixin.qq.com" { return true }
        return host.hasSuffix(".weixin.qq.com") && (host.hasPrefix("ilinkai-") || host.hasPrefix("ilinkai."))
    }

    private static func isCDNURL(_ url: URL) -> Bool {
        guard let host = secureHost(url) else { return false }
        return host == "cdn.weixin.qq.com" || host.hasSuffix(".cdn.weixin.qq.com")
    }

    private static func secureHost(_ url: URL) -> String? {
        guard url.scheme?.lowercased() == "https", url.user == nil, url.password == nil, url.fragment == nil,
              url.port == nil || url.port == 443,
              let host = url.host?.lowercased(), validHost(host) else { return nil }
        return host
    }

    private static func validHost(_ host: String) -> Bool {
        guard !host.isEmpty, host.utf8.count <= 253 else { return false }
        return host.lowercased().split(separator: ".", omittingEmptySubsequences: false).allSatisfy { label in
            !label.isEmpty && label.utf8.count <= 63 && label.first != "-" && label.last != "-" &&
                label.utf8.allSatisfy { (97...122).contains($0) || (48...57).contains($0) || $0 == 45 }
        }
    }

    private static func validOpaque(_ value: String, limit: Int) -> Bool {
        !value.isEmpty && value.utf8.count <= limit && value.utf8.allSatisfy { (33...126).contains($0) }
    }

    private static func mediaURL(_ media: Media) throws -> URL {
        if let full = media.fullURL, !full.isEmpty {
            guard full.utf8.count <= 8_192, let url = URL(string: full), isCDNURL(url) else {
                throw Failure.invalidDestination
            }
            return url
        }
        guard let query = media.encryptedQuery, validOpaque(query, limit: 8_192) else {
            throw Failure.attachmentUnavailable
        }
        return try withQuery([URLQueryItem(name: "encrypted_query_param", value: query)], at: cdnURL)
    }

    private static func aesKey(_ encoded: String) -> Data? {
        guard encoded.utf8.count <= 64, let decoded = Data(base64Encoded: encoded) else { return nil }
        if decoded.count == kCCKeySizeAES128 { return decoded }
        guard decoded.count == kCCKeySizeAES128 * 2, let hex = String(data: decoded, encoding: .ascii) else { return nil }
        let key = stride(from: 0, to: hex.utf8.count, by: 2).compactMap { offset -> UInt8? in
            let index = hex.index(hex.startIndex, offsetBy: offset)
            return UInt8(hex[index..<hex.index(index, offsetBy: 2)], radix: 16)
        }
        return key.count == kCCKeySizeAES128 ? Data(key) : nil
    }

    private static func decrypt(_ ciphertext: Data, key: Data) throws -> Data {
        guard !ciphertext.isEmpty, ciphertext.count.isMultiple(of: blockSize) else {
            throw Failure.attachmentUnavailable
        }
        var plaintext = Data(count: ciphertext.count)
        var written = 0
        let status = plaintext.withUnsafeMutableBytes { output in
            ciphertext.withUnsafeBytes { input in
                key.withUnsafeBytes { secret in
                    CCCrypt(CCOperation(kCCDecrypt), CCAlgorithm(kCCAlgorithmAES),
                            CCOptions(kCCOptionECBMode | kCCOptionPKCS7Padding),
                            secret.baseAddress, secret.count, nil, input.baseAddress, input.count,
                            output.baseAddress, output.count, &written)
                }
            }
        }
        guard status == kCCSuccess, written <= plaintext.count else { throw Failure.attachmentUnavailable }
        plaintext.removeSubrange(written..<plaintext.count)
        return plaintext
    }

    private struct ResponseLimit: Error {}

    private static let session: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpCookieStorage = nil
        configuration.httpShouldSetCookies = false
        configuration.httpCookieAcceptPolicy = .never
        configuration.urlCredentialStorage = nil
        configuration.urlCache = nil
        configuration.timeoutIntervalForRequest = 45
        configuration.timeoutIntervalForResource = 180
        return URLSession(configuration: configuration, delegate: RefuseRedirects(), delegateQueue: nil)
    }()

    private static func receive(_ request: URLRequest, limit: Int) async throws -> (Data, HTTPURLResponse) {
        let (bytes, response) = try await session.bytes(for: request)
        defer { bytes.task.cancel() }
        guard let response = response as? HTTPURLResponse else { throw URLError(.badServerResponse) }
        guard (200...299).contains(response.statusCode) else { return (Data(), response) }
        guard response.expectedContentLength <= Int64(limit) else { throw ResponseLimit() }
        var data = Data()
        if response.expectedContentLength > 0 { data.reserveCapacity(Int(response.expectedContentLength)) }
        for try await byte in bytes {
            guard data.count < limit else { throw ResponseLimit() }
            data.append(byte)
        }
        return (data, response)
    }

    private final class RefuseRedirects: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
            completionHandler(nil)
        }
    }

    private struct QRRequest: Encodable {
        let local_token_list: [String] = []
    }

    private struct BaseInfo: Encodable {
        let channel_version = "2.4.10/futools"
        let bot_agent = "futools"
    }

    private struct StartRequest: Encodable {
        let base_info = BaseInfo()
    }

    private struct UpdatesRequest: Encodable {
        let cursor: String
        let base_info = BaseInfo()
        enum CodingKeys: String, CodingKey {
            case cursor = "get_updates_buf"
            case base_info
        }
    }

    private struct WireQR: Decodable {
        let id: String
        let payload: String
        enum CodingKeys: String, CodingKey {
            case id = "qrcode"
            case payload = "qrcode_img_content"
        }
    }

    private struct WireStatus: Decodable {
        let status: String
        let token: String?
        let botID: String?
        let userID: String?
        let baseURL: String?
        let redirectHost: String?
        enum CodingKeys: String, CodingKey {
            case status
            case token = "bot_token"
            case botID = "ilink_bot_id"
            case userID = "ilink_user_id"
            case baseURL = "baseurl"
            case redirectHost = "redirect_host"
        }
    }

    private struct WireOutcome: Decodable {
        let ret: Int?
        let errcode: Int?

        func requireSuccess() throws {
            if ret == -14 || errcode == -14 { throw Failure.authorizationExpired }
            guard (ret ?? 0) == 0, (errcode ?? 0) == 0 else { throw Failure.rejected }
        }
    }

    private struct WireUpdate: Decodable {
        let ret: Int?
        let errcode: Int?
        let cursor: String?
        let timeoutMilliseconds: Double?
        let messages: [WireMessage]?
        enum CodingKeys: String, CodingKey {
            case ret, errcode
            case cursor = "get_updates_buf"
            case timeoutMilliseconds = "longpolling_timeout_ms"
            case messages = "msgs"
        }
    }

    private struct WireIdentifier: Decodable {
        let value: String

        init(from decoder: Decoder) throws {
            let container = try decoder.singleValueContainer()
            if let value = try? container.decode(String.self) {
                self.value = value
            } else {
                value = String(try container.decode(UInt64.self))
            }
        }
    }

    private struct WireMessage: Decodable {
        let id: WireIdentifier?
        let sequence: WireIdentifier?
        let clientID: String?
        let sessionID: String?
        let senderID: String?
        let recipientID: String?
        let groupID: String?
        let createdAt: Double?
        let deletedAt: Double?
        let type: Int?
        let state: Int?
        let items: [Item]?

        enum CodingKeys: String, CodingKey {
            case id = "message_id"
            case sequence = "seq"
            case clientID = "client_id"
            case sessionID = "session_id"
            case senderID = "from_user_id"
            case recipientID = "to_user_id"
            case groupID = "group_id"
            case createdAt = "create_time_ms"
            case deletedAt = "delete_time_ms"
            case type = "message_type"
            case state = "message_state"
            case items = "item_list"
        }

        func message(for credentials: Credentials) -> Message? {
            guard let senderID, senderID == credentials.userID, !senderID.isEmpty,
                  recipientID == nil || recipientID == "" || recipientID == credentials.botID,
                  groupID == nil || groupID == "", (deletedAt ?? 0) <= 0,
                  type == nil || type == 1, state == nil || state == 2 else { return nil }

            let available = (items ?? []).filter { $0.completed != false }
            let texts = available.compactMap { item in item.type == 1 ? item.text?.value : nil }
            let text = texts.isEmpty ? nil : texts.joined(separator: "\n")
            let files = available.compactMap { item in item.type == 4 ? item.file?.attachment : nil }
            guard text?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty == false || !files.isEmpty else { return nil }

            let stableID: String?
            if let value = id?.value, value != "0", validOpaque(value, limit: 512) {
                stableID = "message:\(value)"
            } else if let value = sequence?.value, value != "0", validOpaque(value, limit: 512) {
                let scope = sessionID.flatMap { validOpaque($0, limit: 512) ? $0 : nil } ?? ""
                stableID = "seq:\(scope):\(value)"
            } else if let clientID, validOpaque(clientID, limit: 512) {
                stableID = "client:\(clientID)"
            } else {
                stableID = nil
            }
            let sentAt = createdAt.flatMap { $0.isFinite && $0 > 0 ? Date(timeIntervalSince1970: $0 / 1_000) : nil }
            return Message(id: stableID, senderID: senderID,
                           recipientID: recipientID.flatMap { $0.isEmpty ? nil : $0 },
                           sentAt: sentAt, text: text, files: files)
        }
    }

    private struct Item: Decodable {
        struct Text: Decodable {
            let value: String?
            enum CodingKeys: String, CodingKey { case value = "text" }
        }

        let type: Int?
        let completed: Bool?
        let text: Text?
        let file: WireFile?

        enum CodingKeys: String, CodingKey {
            case type
            case completed = "is_completed"
            case text = "text_item"
            case file = "file_item"
        }
    }

    private struct WireFile: Decodable {
        let filename: String?
        let bytes: WireIdentifier?
        let media: Media?

        enum CodingKeys: String, CodingKey {
            case filename = "file_name"
            case bytes = "len"
            case media
        }

        var attachment: Attachment {
            let basename = filename?.split(whereSeparator: { $0 == "/" || $0 == "\\" }).last.map(String.init) ?? ""
            let clean = String(basename.unicodeScalars.filter { !CharacterSet.controlCharacters.contains($0) })
                .trimmingCharacters(in: .whitespacesAndNewlines)
            let safe = clean.isEmpty || clean == "." || clean == ".." || clean.utf8.count > 255 ? "微信附件" : clean
            let size = bytes.flatMap { item in
                guard let value = UInt64(item.value) else { return nil as Int? }
                return value > UInt64(Int.max) ? Int.max : Int(value)
            }
            return Attachment(filename: safe, byteCount: size, media: media)
        }
    }

    fileprivate struct Media: Decodable, Sendable {
        let fullURL: String?
        let encryptedQuery: String?
        let key: String?

        enum CodingKeys: String, CodingKey {
            case fullURL = "full_url"
            case encryptedQuery = "encrypt_query_param"
            case key = "aes_key"
        }
    }
}
