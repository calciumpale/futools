import AppKit
import Combine

@MainActor
final class WeChatCustomerInbox: ObservableObject {
    enum State: Equatable {
        case unconfigured, connecting
        case pairing(link: URL, code: String)
        case online(link: URL)
        case retrying(String), failed(String)
    }

    struct Transport {
        let status: (WeChatCustomerRelay.Configuration) async throws -> WeChatCustomerRelay.Status
        let receipts: (WeChatCustomerRelay.Configuration) async throws -> [WeChatCustomerRelay.Receipt]
        let file: (WeChatCustomerRelay.Configuration, String, Int) async throws -> Data
        let acknowledge: (WeChatCustomerRelay.Configuration, String) async throws -> Void
    }

    @Published private(set) var state: State = .unconfigured
    var onNotice: ((String, String) -> Void)?
    var mayCopy: () -> Bool = { true }

    private struct History: Codable {
        let address: URL
        var ids: [String]
    }

    private let transport: Transport
    private let load: () throws -> WeChatCustomerRelay.Configuration?
    private let save: (WeChatCustomerRelay.Configuration) throws -> Void
    private let remove: () throws -> Void
    private let defaults: UserDefaults
    private let folder: URL
    private let pasteboard: () -> NSPasteboard
    private var operation: Task<Void, Never>?
    private static let historyKey = "wechatCustomerInboxHistory"

    convenience init() {
        let api = WeChatCustomerRelay()
        let keychain = KeychainCredential(service: "local.promptdock.mac.wechat-customer-inbox",
                                           label: "futools · 微信客服收件")
        self.init(
            transport: Transport(status: api.status, receipts: api.receipts, file: api.file, acknowledge: api.acknowledge),
            load: {
                guard let value = try keychain.load() else { return nil }
                guard let data = Data(base64Encoded: value) else { throw InboxError.storage }
                return try JSONDecoder().decode(WeChatCustomerRelay.Configuration.self, from: data)
            },
            save: { try keychain.save(JSONEncoder().encode($0).base64EncodedString()) },
            remove: keychain.remove, defaults: .standard,
            folder: URL.applicationSupportDirectory
                .appendingPathComponent("Prompt Dock", isDirectory: true)
                .appendingPathComponent("WeChat Customer Inbox", isDirectory: true),
            pasteboard: { .general }
        )
    }

    init(transport: Transport, load: @escaping () throws -> WeChatCustomerRelay.Configuration?,
         save: @escaping (WeChatCustomerRelay.Configuration) throws -> Void, remove: @escaping () throws -> Void,
         defaults: UserDefaults, folder: URL, pasteboard: @escaping () -> NSPasteboard) {
        self.transport = transport
        self.load = load
        self.save = save
        self.remove = remove
        self.defaults = defaults
        self.folder = folder
        self.pasteboard = pasteboard
    }

    func resume() {
        guard operation == nil else { return }
        reconnect()
    }

    func connect(address: String, token: String) {
        do {
            let config = try WeChatCustomerRelay.Configuration(address: address, token: token)
            begin(config, saveOnSuccess: true)
        } catch {
            stop()
            state = .failed(message(for: error))
        }
    }

    func reconnect() {
        stop()
        do {
            guard let config = try load() else {
                state = .unconfigured
                return
            }
            begin(config, saveOnSuccess: false)
        } catch {
            state = .failed("无法读取设备连接，请解锁 Mac 登录钥匙串。")
        }
    }

    func disconnect() {
        do {
            try remove()
            stop()
            state = .unconfigured
        } catch {
            onNotice?("无法断开微信客服收件", "请解锁登录钥匙串后重试")
        }
    }

    func stop() {
        operation?.cancel()
        operation = nil
    }

    func openReceivedFiles() {
        do {
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            if !NSWorkspace.shared.open(folder) { onNotice?("无法打开收件文件夹", "请在 Finder 中重试") }
        } catch {
            onNotice?("无法打开收件文件夹", "请检查本机存储空间和权限")
        }
    }

    private func begin(_ config: WeChatCustomerRelay.Configuration, saveOnSuccess: Bool) {
        stop()
        state = .connecting
        operation = Task { [weak self] in
            guard let self else { return }
            defer { if !Task.isCancelled { self.operation = nil } }
            await self.receive(config, saveOnSuccess: saveOnSuccess)
        }
    }

    private func receive(_ config: WeChatCustomerRelay.Configuration, saveOnSuccess: Bool) async {
        var needsSave = saveOnSuccess
        var status: WeChatCustomerRelay.Status?
        var history = loadHistory(at: config.address)
        var retryDelay = 1
        while !Task.isCancelled {
            do {
                if status?.paired != true {
                    let result = try await transport.status(config)
                    try Task.checkCancellation()
                    if needsSave {
                        do { try save(config) } catch { throw InboxError.storage }
                        needsSave = false
                    }
                    status = result
                    let next: State
                    if result.paired {
                        next = .online(link: result.contactURL)
                    } else if let code = result.pairingCode {
                        next = .pairing(link: result.contactURL, code: code)
                    } else {
                        throw WeChatCustomerRelay.Failure.badResponse
                    }
                    if state != next { state = next }
                }

                if status?.paired == true {
                    let receipts = try await transport.receipts(config)
                    try Task.checkCancellation()
                    for receipt in receipts {
                        if !history.ids.contains(receipt.id) {
                            try await deliver(receipt, using: config)
                            if history.ids.count >= 256 { history.ids.removeFirst() }
                            history.ids.append(receipt.id)
                            if let data = try? JSONEncoder().encode(history) { defaults.set(data, forKey: Self.historyKey) }
                        }
                        try Task.checkCancellation()
                        try await transport.acknowledge(config, receipt.id)
                    }
                }
                retryDelay = 1
                try await Task.sleep(for: .seconds(2))
            } catch {
                guard !Task.isCancelled else { return }
                let reason = message(for: error)
                let failure = error as? WeChatCustomerRelay.Failure
                if needsSave || error is InboxError || failure == .unauthorized || failure == .badResponse {
                    state = .failed(reason)
                    return
                }
                status = nil
                let next = State.retrying(reason)
                if state != next { state = next }
                do { try await Task.sleep(for: .seconds(retryDelay)) } catch { return }
                retryDelay = min(retryDelay * 2, 30)
            }
        }
    }

    private func deliver(_ receipt: WeChatCustomerRelay.Receipt, using config: WeChatCustomerRelay.Configuration) async throws {
        let payload: WeChatInbox.Receipt
        switch receipt {
        case .text(_, let value):
            payload = .text(value)
        case .file(let id, let filename, let byteCount):
            do {
                let data = try await transport.file(config, id, byteCount)
                try Task.checkCancellation()
                let file = try await WeChatInbox.saveFile(data, named: filename, in: folder)
                payload = .files([file])
            } catch WeChatCustomerRelay.Failure.fileExpired {
                onNotice?("微信文件已过期", "请在手机微信重新发送")
                return
            }
        }
        while !mayCopy() { try await Task.sleep(for: .milliseconds(100)) }
        try Task.checkCancellation()
        guard WeChatInbox.copy(payload, to: pasteboard()) else { throw InboxError.clipboard }
        onNotice?(payload.title, "按 ⌘V 粘贴")
    }

    private func loadHistory(at address: URL) -> History {
        if let data = defaults.data(forKey: Self.historyKey),
           let history = try? JSONDecoder().decode(History.self, from: data), history.address == address {
            return history
        }
        return History(address: address, ids: [])
    }

    private func message(for error: Error) -> String {
        if let error = error as? WeChatCustomerRelay.Failure { return error.localizedDescription }
        if let error = error as? InboxError { return error.localizedDescription }
        if error is CocoaError { return "暂时无法保存收到的文件，请检查存储空间和权限。" }
        if error is DecodingError { return "接收服务返回了无法读取的内容，请检查服务配置。" }
        return "暂时无法连接接收服务，请检查网络。"
    }

    private enum InboxError: LocalizedError {
        case storage, clipboard

        var errorDescription: String? {
            switch self {
            case .storage: return "无法保存设备连接，请解锁 Mac 登录钥匙串。"
            case .clipboard: return "无法写入 Mac 剪贴板，请重新连接后重试。"
            }
        }
    }
}
