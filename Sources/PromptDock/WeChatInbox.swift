import AppKit
import Combine

@MainActor
final class WeChatInbox: ObservableObject {
    enum State: Equatable {
        case unbound, loading
        case scan(code: String, scanned: Bool)
        case pin(code: String, message: String)
        case connecting, online, retrying
        case needsBinding(String), failed(String)
    }

    enum Receipt {
        case text(String)
        case files([URL])

        var title: String {
            switch self {
            case .text: return "微信文字已收到"
            case .files(let files):
                return files.count == 1 ? "微信文件已收到" : "已收到 \(files.count) 个微信文件"
            }
        }
    }

    struct Transport {
        let createQRCode: () async throws -> WeChatInboxAPI.QRCode
        let pollQRCode: (WeChatInboxAPI.QRCode, String?, String?) async throws -> WeChatInboxAPI.QRStatus
        let notifyStart: (WeChatInboxAPI.Credentials) async throws -> Void
        let updates: (WeChatInboxAPI.Credentials, String, TimeInterval?) async throws -> WeChatInboxAPI.Update
        let download: (WeChatInboxAPI.Attachment) async throws -> Data
    }

    @Published private(set) var state: State = .unbound
    var onNotice: ((String, String) -> Void)?
    var mayCopy: () -> Bool = { true }

    private struct Progress: Codable {
        let botID: String
        let userID: String
        var cursor = ""
        var seenIDs: [String] = []

        mutating func markSeen(_ id: String) {
            seenIDs.append(id)
            if seenIDs.count > 256 { seenIDs.removeFirst(seenIDs.count - 256) }
        }
    }

    private struct Pairing {
        let code: WeChatInboxAPI.QRCode
        let expires: ContinuousClock.Instant
        var redirectHost: String?
        var scanned = false
    }

    private let transport: Transport
    private let loadCredentials: () throws -> WeChatInboxAPI.Credentials?
    private let saveCredentials: (WeChatInboxAPI.Credentials) throws -> Void
    private let removeCredentials: () throws -> Void
    private let defaults: UserDefaults
    private let folder: URL
    private let pasteboard: () -> NSPasteboard
    private let clock = ContinuousClock()
    private var operation: Task<Void, Never>?
    private var pairing: Pairing?
    private var stateBeforePairing: State = .unbound
    private static let progressKey = "wechatInboxProgress"

    convenience init() {
        let api = WeChatInboxAPI()
        let keychain = KeychainCredential(
            service: "local.promptdock.mac.wechat-inbox",
            label: "futools · 微信收件"
        )
        self.init(
            transport: Transport(createQRCode: api.createQRCode, pollQRCode: api.pollQRCode,
                                 notifyStart: api.notifyStart, updates: api.updates, download: api.download),
            loadCredentials: {
                guard let encoded = try keychain.load() else { return nil }
                guard let data = Data(base64Encoded: encoded),
                      let credentials = try? JSONDecoder().decode(WeChatInboxAPI.Credentials.self, from: data) else {
                    throw InboxError.unreadableCredentials
                }
                return credentials
            },
            saveCredentials: { credentials in
                try keychain.save(JSONEncoder().encode(credentials).base64EncodedString())
            },
            removeCredentials: keychain.remove, defaults: .standard,
            folder: URL.applicationSupportDirectory
                .appendingPathComponent("Prompt Dock", isDirectory: true)
                .appendingPathComponent("WeChat Inbox", isDirectory: true),
            pasteboard: { .general }
        )
    }

    init(transport: Transport,
         loadCredentials: @escaping () throws -> WeChatInboxAPI.Credentials?,
         saveCredentials: @escaping (WeChatInboxAPI.Credentials) throws -> Void,
         removeCredentials: @escaping () throws -> Void, defaults: UserDefaults,
         folder: URL, pasteboard: @escaping () -> NSPasteboard) {
        self.transport = transport
        self.loadCredentials = loadCredentials
        self.saveCredentials = saveCredentials
        self.removeCredentials = removeCredentials
        self.defaults = defaults
        self.folder = folder
        self.pasteboard = pasteboard
    }

    func resume() {
        guard operation == nil else { return }
        do {
            guard let credentials = try loadCredentials() else { return }
            state = .connecting
            run { inbox in try await inbox.receive(using: credentials) }
        } catch {
            state = .failed("无法读取微信绑定。请解锁登录钥匙串后重试。")
        }
    }

    func startBinding() {
        switch state {
        case .unbound, .failed, .needsBinding: break
        default: return
        }
        stateBeforePairing = state
        state = .loading
        run { inbox in
            let code = try await inbox.transport.createQRCode()
            try Task.checkCancellation()
            inbox.pairing = Pairing(code: code, expires: inbox.clock.now.advanced(by: .seconds(180)))
            inbox.state = .scan(code: code.payload, scanned: false)
            try await inbox.pollBinding(pin: nil)
        }
    }

    func submitPIN(_ input: String) {
        guard case .pin = state, let pairing else { return }
        let pin = input.trimmingCharacters(in: .whitespacesAndNewlines)
        guard (1...12).contains(pin.utf8.count), pin.utf8.allSatisfy({ 48...57 ~= $0 }) else { return }
        state = .scan(code: pairing.code.payload, scanned: true)
        run { inbox in try await inbox.pollBinding(pin: pin) }
    }

    func cancelBinding() {
        switch state {
        case .loading, .scan, .pin:
            stop()
            state = stateBeforePairing
        default: break
        }
    }

    func disconnect() {
        do {
            try removeCredentials()
            stop()
            defaults.removeObject(forKey: Self.progressKey)
            state = .unbound
        } catch {
            onNotice?("无法解除微信绑定", "请解锁登录钥匙串后重试")
        }
    }

    func stop() {
        operation?.cancel()
        operation = nil
        pairing = nil
    }

    func openReceivedFiles() {
        do {
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            if !NSWorkspace.shared.open(folder) { onNotice?("无法打开微信收件文件夹", "请在 Finder 中重试") }
        } catch {
            onNotice?("无法打开微信收件文件夹", "请检查本机存储空间和权限")
        }
    }

    private func run(_ work: @escaping @MainActor (WeChatInbox) async throws -> Void) {
        operation?.cancel()
        operation = Task { [weak self] in
            guard let self else { return }
            defer { if !Task.isCancelled { self.operation = nil } }
            do {
                try await work(self)
            } catch {
                guard !Task.isCancelled else { return }
                self.pairing = nil
                self.state = .failed((error as? LocalizedError)?.errorDescription ?? "暂时无法连接微信，请重试。")
            }
        }
    }

    private func pollBinding(pin: String?) async throws {
        guard var pairing else { return }
        var nextPIN = pin
        var redirects = 0
        while clock.now < pairing.expires {
            let result = try await transport.pollQRCode(pairing.code, pairing.redirectHost, nextPIN)
            try Task.checkCancellation()
            switch result {
            case .waiting: break
            case .scanned:
                nextPIN = nil
                if !pairing.scanned {
                    pairing.scanned = true
                    state = .scan(code: pairing.code.payload, scanned: true)
                }
            case .pinRequired:
                self.pairing = pairing
                let message = nextPIN == nil ? "输入手机微信显示的验证码。" : "验证码未通过，请核对手机后重试。"
                state = .pin(code: pairing.code.payload, message: message)
                return
            case .redirect(let host):
                redirects += 1
                guard redirects <= 4 else { throw InboxError.invalidBinding }
                pairing.redirectHost = host
            case .expired: throw InboxError.expiredQRCode
            case .alreadyBound: throw InboxError.alreadyBound
            case .authorized(let credentials):
                do { try saveCredentials(credentials) }
                catch { throw InboxError.unreadableCredentials }
                self.pairing = nil
                state = .connecting
                try await receive(using: credentials)
                return
            }
            try await Task.sleep(for: .milliseconds(450))
        }
        throw InboxError.expiredQRCode
    }

    private func receive(using credentials: WeChatInboxAPI.Credentials) async throws {
        var progress = loadProgress(for: credentials)
        var timeout: TimeInterval?
        var retryDelay = 1
        do {
            try await transport.notifyStart(credentials)
        } catch WeChatInboxAPI.Failure.authorizationExpired {
            state = .needsBinding("微信授权已失效，请重新绑定。")
            return
        } catch {
            try Task.checkCancellation()
        }

        while !Task.isCancelled {
            do {
                let response = try await transport.updates(credentials, progress.cursor, timeout)
                try Task.checkCancellation()
                if state != .online { state = .online }
                for message in response.messages {
                    guard message.senderID == credentials.userID,
                          message.recipientID.map({ $0 == credentials.botID }) ?? true else { continue }
                    if let id = message.id, progress.seenIDs.contains(id) { continue }
                    try await accept(message)
                    if let id = message.id {
                        progress.markSeen(id)
                        saveProgress(progress)
                    }
                }
                if !response.cursor.isEmpty && response.cursor != progress.cursor {
                    progress.cursor = response.cursor
                    saveProgress(progress)
                }
                timeout = response.nextPollTimeout ?? timeout
                retryDelay = 1
                if response.messages.isEmpty { try await Task.sleep(for: .milliseconds(350)) }
            } catch WeChatInboxAPI.Failure.authorizationExpired {
                try Task.checkCancellation()
                state = .needsBinding("微信授权已失效，请重新绑定。")
                return
            } catch {
                try Task.checkCancellation()
                if state != .retrying { state = .retrying }
                try await Task.sleep(for: .seconds(retryDelay))
                retryDelay = min(retryDelay * 2, 30)
            }
        }
    }

    private func accept(_ message: WeChatInboxAPI.Message) async throws {
        var files: [URL] = []
        var missedFile = false
        for attachment in message.files {
            do {
                let data = try await download(attachment)
                try Task.checkCancellation()
                files.append(try await Self.saveFile(data, named: attachment.filename, in: folder))
            } catch {
                try Task.checkCancellation()
                missedFile = true
            }
        }

        let receipt: Receipt?
        if !files.isEmpty {
            receipt = .files(files)
        } else if let text = message.text, !text.isEmpty {
            receipt = .text(text)
        } else {
            receipt = nil
        }
        if let receipt {
            while !mayCopy() { try await Task.sleep(for: .milliseconds(100)) }
            try Task.checkCancellation()
            if Self.copy(receipt, to: pasteboard()) {
                onNotice?(missedFile ? "部分微信文件已收到" : receipt.title, "按 ⌘V 粘贴")
            } else {
                onNotice?("微信内容写入剪贴板失败", "请在手机微信重发")
            }
        } else if missedFile {
            onNotice?("微信文件接收失败", "请在手机微信重发")
        }
    }

    private func download(_ attachment: WeChatInboxAPI.Attachment) async throws -> Data {
        do {
            return try await transport.download(attachment)
        } catch let error as WeChatInboxAPI.Failure where error == .timedOut || error == .unavailable {
            try await Task.sleep(for: .milliseconds(600))
            return try await transport.download(attachment)
        }
    }

    private func loadProgress(for credentials: WeChatInboxAPI.Credentials) -> Progress {
        if let data = defaults.data(forKey: Self.progressKey),
           let progress = try? JSONDecoder().decode(Progress.self, from: data),
           progress.botID == credentials.botID, progress.userID == credentials.userID {
            return progress
        }
        return Progress(botID: credentials.botID, userID: credentials.userID)
    }

    private func saveProgress(_ progress: Progress) {
        if let data = try? JSONEncoder().encode(progress) { defaults.set(data, forKey: Self.progressKey) }
    }

    static func copy(_ receipt: Receipt, to board: NSPasteboard) -> Bool {
        switch receipt {
        case .text(let text):
            board.declareTypes([.string], owner: nil)
            return board.setString(text, forType: .string)
        case .files(let files):
            board.clearContents()
            return board.writeObjects(files.map { $0 as NSURL })
        }
    }

    nonisolated static func saveFile(_ data: Data, named filename: String, in folder: URL) async throws -> URL {
        try Task.checkCancellation()
        let manager = FileManager.default
        try manager.createDirectory(at: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let basename = filename.replacingOccurrences(of: "\\", with: "/").split(separator: "/").last.map(String.init) ?? ""
        let cleaned = basename.components(separatedBy: CharacterSet.controlCharacters.union(CharacterSet(charactersIn: ":")))
            .joined(separator: "_").trimmingCharacters(in: .whitespacesAndNewlines)
        var name = cleaned.drop(while: { $0 == "." })
        while name.utf8.count > 220 { name = name.dropLast() }
        let safeName = name.isEmpty ? "微信文件" : String(name)
        let staging = folder.appendingPathComponent(".download-\(UUID())")
        defer { try? manager.removeItem(at: staging) }
        try data.write(to: staging, options: .withoutOverwriting)
        try Task.checkCancellation()

        var destination = folder.appendingPathComponent(safeName)
        do {
            try manager.moveItem(at: staging, to: destination)
        } catch let error as CocoaError where error.code == .fileWriteFileExists {
            let ext = destination.pathExtension
            let stem = destination.deletingPathExtension().lastPathComponent
            let suffix = UUID().uuidString.prefix(8)
            destination = folder.appendingPathComponent("\(stem)-\(suffix)" + (ext.isEmpty ? "" : ".\(ext)"))
            try manager.moveItem(at: staging, to: destination)
        }
        return destination
    }

    private enum InboxError: LocalizedError {
        case expiredQRCode, invalidBinding, alreadyBound, unreadableCredentials

        var errorDescription: String? {
            switch self {
            case .expiredQRCode: return "二维码已过期，请重新获取。"
            case .invalidBinding: return "微信连接未能完成，请重新获取二维码。"
            case .alreadyBound: return "微信保留了旧绑定，请在手机 ClawBot 中解除旧连接后重试。"
            case .unreadableCredentials: return "无法保存微信绑定，请解锁 Mac 的登录钥匙串后重试。"
            }
        }
    }
}
