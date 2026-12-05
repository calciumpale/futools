import Foundation

struct WeChatCustomerRelay: Sendable {
    struct Configuration: Codable, Sendable {
        let address: URL
        let token: String

        init(address: String, token: String) throws {
            guard let components = URLComponents(string: address.trimmingCharacters(in: .whitespacesAndNewlines)),
                  components.scheme?.lowercased() == "https", let host = components.host, !host.isEmpty,
                  components.user == nil, components.password == nil, components.query == nil, components.fragment == nil,
                  let url = components.url else { throw Failure.invalidAddress }
            let value = token.trimmingCharacters(in: .whitespacesAndNewlines)
            guard (32...256).contains(value.utf8.count), value.utf8.allSatisfy({ (33...126).contains($0) }) else {
                throw Failure.invalidToken
            }
            self.address = url
            self.token = value
        }
    }

    struct Status: Decodable, Sendable {
        let paired: Bool
        let contactURL: URL
        let pairingCode: String?

        enum CodingKeys: String, CodingKey {
            case paired
            case contactURL = "contact_url"
            case pairingCode = "pairing_code"
        }
    }

    enum Receipt: Decodable, Sendable {
        case text(id: String, value: String)
        case file(id: String, filename: String, byteCount: Int)

        var id: String {
            switch self {
            case .text(let id, _), .file(let id, _, _): return id
            }
        }

        init(from decoder: Decoder) throws {
            let fields = try decoder.container(keyedBy: CodingKeys.self)
            let id = try fields.decode(String.self, forKey: .id)
            guard Self.validID(id) else { throw Failure.badResponse }
            switch try fields.decode(String.self, forKey: .type) {
            case "text":
                let value = try fields.decode(String.self, forKey: .text)
                guard !value.isEmpty, value.utf8.count <= 65_536 else { throw Failure.badResponse }
                self = .text(id: id, value: value)
            case "file":
                let name = try fields.decode(String.self, forKey: .filename)
                let count = try fields.decode(Int.self, forKey: .byteCount)
                guard !name.isEmpty, name.utf8.count <= 1_024,
                      (0...WeChatCustomerRelay.maximumFileBytes).contains(count) else { throw Failure.badResponse }
                self = .file(id: id, filename: name, byteCount: count)
            default: throw Failure.badResponse
            }
        }

        static func validID(_ value: String) -> Bool {
            (1...128).contains(value.utf8.count) && value.utf8.allSatisfy {
                (48...57).contains($0) || (65...90).contains($0) || (97...122).contains($0) || $0 == 45 || $0 == 95
            }
        }

        private enum CodingKeys: String, CodingKey {
            case id, type, text, filename
            case byteCount = "byte_count"
        }
    }

    enum Failure: LocalizedError, Equatable {
        case invalidAddress, invalidToken, unauthorized, unavailable, badResponse, fileExpired

        var errorDescription: String? {
            switch self {
            case .invalidAddress: return "请输入接收服务的 HTTPS 地址。"
            case .invalidToken: return "请填写接收服务提供的设备密钥。"
            case .unauthorized: return "接收服务拒绝了设备密钥，请核对后重新配置。"
            case .unavailable: return "暂时无法连接接收服务，请检查地址和网络。"
            case .badResponse: return "接收服务返回了无法读取的内容，请检查服务配置。"
            case .fileExpired: return "微信文件已过期，请在手机微信重新发送。"
            }
        }
    }

    typealias Transport = @Sendable (URLRequest, Int) async throws -> (Data, HTTPURLResponse)
    static let maximumFileBytes = 20 * 1024 * 1024
    private let send: Transport

    init(send: @escaping Transport = { request, limit in try await WeChatCustomerRelay.send(request, limit: limit) }) {
        self.send = send
    }

    func status(_ config: Configuration) async throws -> Status {
        let data = try await request(config, path: ["v1", "status"], limit: 16_384)
        let status = try JSONDecoder().decode(Status.self, from: data)
        guard Self.isOfficialContact(status.contactURL),
              status.paired || status.pairingCode.map(Self.isPairingCode) == true else { throw Failure.badResponse }
        return status
    }

    func receipts(_ config: Configuration) async throws -> [Receipt] {
        struct Feed: Decodable { let items: [Receipt] }
        let data = try await request(config, path: ["v1", "receipts"], limit: 2 * 1_024 * 1_024)
        let feed = try JSONDecoder().decode(Feed.self, from: data)
        guard feed.items.count <= 200 else { throw Failure.badResponse }
        return feed.items
    }

    func file(_ config: Configuration, id: String, byteCount: Int) async throws -> Data {
        guard Receipt.validID(id), (0...Self.maximumFileBytes).contains(byteCount) else { throw Failure.badResponse }
        let data = try await request(config, path: ["v1", "receipts", id, "file"], limit: byteCount, file: true)
        guard data.count == byteCount else { throw Failure.badResponse }
        return data
    }

    func acknowledge(_ config: Configuration, id: String) async throws {
        guard Receipt.validID(id) else { throw Failure.badResponse }
        _ = try await request(config, path: ["v1", "receipts", id, "ack"], method: "POST", limit: 1_024)
    }

    private func request(_ config: Configuration, path: [String], method: String = "GET",
                         limit: Int, file: Bool = false) async throws -> Data {
        let expected = try Configuration(address: config.address.absoluteString, token: config.token)
        let url = path.reduce(expected.address) { $0.appendingPathComponent($1, isDirectory: false) }
        var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: file ? 45 : 12)
        request.httpMethod = method
        request.setValue("Bearer \(expected.token)", forHTTPHeaderField: "Authorization")
        request.setValue(file ? "application/octet-stream" : "application/json", forHTTPHeaderField: "Accept")
        let (data, response) = try await send(request, limit)
        try Task.checkCancellation()
        guard response.url == url else { throw Failure.badResponse }
        switch response.statusCode {
        case 401, 403: throw Failure.unauthorized
        case 404 where file: throw Failure.fileExpired
        case 200...299:
            guard data.count <= limit else { throw Failure.badResponse }
            return data
        case 500...599, 429: throw Failure.unavailable
        default: throw Failure.badResponse
        }
    }

    static func isOfficialContact(_ url: URL) -> Bool {
        guard url.scheme?.lowercased() == "https", url.user == nil, url.password == nil,
              url.port == nil || url.port == 443, let host = url.host?.lowercased(),
              url.fragment == nil, url.absoluteString.utf8.count <= 4_096 else { return false }
        return host == "work.weixin.qq.com" &&
            url.path.range(of: #"^/kf(?:id)?/[A-Za-z0-9_-]+/?$"#, options: .regularExpression) != nil
    }

    private static func isPairingCode(_ code: String) -> Bool {
        (8...64).contains(code.utf8.count) && code.utf8.allSatisfy { (33...126).contains($0) }
    }

    private final class DisallowRedirects: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
            completionHandler(nil)
        }
    }

    private static let session: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpShouldSetCookies = false
        configuration.httpCookieStorage = nil
        configuration.urlCredentialStorage = nil
        return URLSession(configuration: configuration, delegate: DisallowRedirects(), delegateQueue: nil)
    }()

    private static func send(_ request: URLRequest, limit: Int) async throws -> (Data, HTTPURLResponse) {
        let (bytes, response) = try await session.bytes(for: request)
        defer { bytes.task.cancel() }
        guard let http = response as? HTTPURLResponse else { throw Failure.badResponse }
        guard (200...299).contains(http.statusCode) else { return (Data(), http) }
        guard http.expectedContentLength <= Int64(limit) else { throw Failure.badResponse }
        var data = Data()
        if http.expectedContentLength > 0 { data.reserveCapacity(Int(http.expectedContentLength)) }
        for try await byte in bytes {
            guard data.count < limit else { throw Failure.badResponse }
            data.append(byte)
        }
        return (data, http)
    }
}
