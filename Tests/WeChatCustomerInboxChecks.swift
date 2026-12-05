import AppKit

@main
@MainActor
enum WeChatCustomerInboxChecks {
    static func main() async throws {
        let suite = "futools.customer-inbox.checks.\(UUID())"
        let defaults = UserDefaults(suiteName: suite)!
        let folder = URL.temporaryDirectory.appendingPathComponent(suite, isDirectory: true)
        let board = NSPasteboard.withUniqueName()
        defer {
            defaults.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: folder)
            board.releaseGlobally()
        }
        let origin = "https://relay.example.invalid"
        let link = URL(string: "https://work.weixin.qq.com/kf/example")!
        let accessToken = String(repeating: "a", count: 64)
        let file = Data("sample bytes".utf8)
        let probe = Probe()
        var notices: [String] = []
        let inbox = WeChatCustomerInbox(
            transport: .init(
                status: { config in
                    precondition(config.token == accessToken)
                    return .init(paired: probe.paired, contactURL: link, pairingCode: probe.paired ? nil : "12345678")
                },
                receipts: { _ in
                    if probe.acknowledged.isEmpty {
                        return [.text(id: "first", value: "测试\n原文")]
                    }
                    if probe.releaseFile && !probe.acknowledged.contains("second") {
                        return [.file(id: "second", filename: "sample.txt", byteCount: file.count)]
                    }
                    return []
                },
                file: { _, id, byteCount in
                    precondition(id == "second" && byteCount == file.count)
                    return file
                },
                acknowledge: { _, id in
                    if id == "first" && !probe.failedFirstAck {
                        probe.failedFirstAck = true
                        throw WeChatCustomerRelay.Failure.unavailable
                    }
                    probe.acknowledged.insert(id)
                }
            ),
            load: { probe.configuration }, save: { probe.configuration = $0 }, remove: { probe.configuration = nil },
            defaults: defaults, folder: folder, pasteboard: { board }
        )
        inbox.onNotice = { title, _ in notices.append(title) }
        inbox.connect(address: "http://relay.example.invalid", token: accessToken)
        guard case .failed = inbox.state else { throw CheckFailure.unexpectedState }
        precondition(probe.configuration == nil)
        inbox.connect(address: origin, token: accessToken)
        try await waitFor { inbox.state == .pairing(link: link, code: "12345678") }
        precondition(probe.configuration?.token == accessToken)
        precondition(board.string(forType: .string) == nil)

        probe.paired = true
        try await waitFor { probe.failedFirstAck }
        precondition(board.string(forType: .string) == "测试\n原文" && notices.count == 1)
        board.setString("new user clipboard", forType: .string)
        inbox.stop()
        inbox.resume()
        try await waitFor { probe.acknowledged.contains("first") }
        precondition(board.string(forType: .string) == "new user clipboard" && notices.count == 1)

        probe.releaseFile = true
        try await waitFor { probe.acknowledged.contains("second") }
        let files = board.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL]
        guard let saved = files?.first else { throw CheckFailure.unexpectedState }
        let received = try Data(contentsOf: saved)
        precondition(saved.lastPathComponent == "sample.txt" && received == file && notices.count == 2)

        inbox.disconnect()
        precondition(inbox.state == .unconfigured && probe.configuration == nil)
        print("Passed customer inbox HTTPS validation, pairing, reconnection, receipt dedupe, text and original file clipboard checks.")
    }

    private static func waitFor(_ condition: @MainActor () -> Bool) async throws {
        for _ in 0..<250 {
            if condition() { return }
            try await Task.sleep(for: .milliseconds(20))
        }
        throw CheckFailure.timedOut
    }

    private enum CheckFailure: Error { case unexpectedState, timedOut }

    private final class Probe {
        var configuration: WeChatCustomerRelay.Configuration?
        var paired = false
        var failedFirstAck = false
        var acknowledged = Set<String>()
        var releaseFile = false
    }
}
