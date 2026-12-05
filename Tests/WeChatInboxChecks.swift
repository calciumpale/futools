import AppKit

@main
@MainActor
enum WeChatInboxChecks {
    static func main() async throws {
        let suite = "futools.inbox.checks.\(UUID())"
        let defaults = UserDefaults(suiteName: suite)!
        let folder = URL.temporaryDirectory.appendingPathComponent(suite, isDirectory: true)
        let board = NSPasteboard.withUniqueName()
        defer {
            defaults.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: folder)
            board.releaseGlobally()
        }

        let credentials = WeChatInboxAPI.Credentials(
            token: "test-token", botID: "bound-bot", userID: "bound-user",
            baseURL: URL(string: "https://ilinkai.weixin.qq.com")!
        )
        let text = WeChatInboxAPI.Message(
            id: "message-1", senderID: "bound-user", recipientID: "bound-bot",
            sentAt: nil, text: "第一行\n第二行", files: []
        )
        let fromOtherUser = WeChatInboxAPI.Message(
            id: "message-2", senderID: "other-user", recipientID: "bound-bot",
            sentAt: nil, text: "ignore this", files: []
        )
        let fileBytes = Data("file bytes".utf8)
        let attachmentMessage = try await attachmentFixture(for: credentials)
        let state = ReceiverProbe()
        var allowClipboard = false
        var notices: [String] = []
        let inbox = WeChatInbox(
            transport: .init(
                createQRCode: {
                    state.bindRequests += 1
                    return .init(id: "synthetic", payload: "synthetic payload")
                },
                pollQRCode: { _, _, pin in
                    if pin == nil { return .pinRequired }
                    precondition(pin == "4321")
                    return .authorized(credentials)
                },
                notifyStart: { _ in },
                updates: { _, cursor, _ in
                    if cursor.isEmpty {
                        return .init(cursor: "next", messages: [text, fromOtherUser, text], nextPollTimeout: nil)
                    }
                    if cursor == "next" {
                        state.readSavedCursor = true
                        while !state.releaseAttachment { try await Task.sleep(for: .milliseconds(20)) }
                        return .init(cursor: "end", messages: [attachmentMessage], nextPollTimeout: nil)
                    }
                    try await Task.sleep(for: .seconds(30))
                    throw CancellationError()
                },
                download: { _ in fileBytes }
            ),
            loadCredentials: { state.saved },
            saveCredentials: { state.saved = $0 },
            removeCredentials: { state.saved = nil },
            defaults: defaults, folder: folder, pasteboard: { board }
        )
        inbox.mayCopy = { allowClipboard }
        inbox.onNotice = { title, _ in notices.append(title) }

        inbox.resume()
        precondition(inbox.state == .unbound)
        inbox.startBinding()
        try await waitFor { if case .pin = inbox.state { return true }; return false }
        precondition(state.saved == nil)
        inbox.submitPIN("4321")
        try await waitFor { inbox.state == .online }
        precondition(state.saved == credentials)
        precondition(board.string(forType: .string) == nil)
        allowClipboard = true
        try await waitFor { board.string(forType: .string) == text.text }
        try await waitFor { state.readSavedCursor }
        precondition(notices.count == 1)

        inbox.stop()
        state.readSavedCursor = false
        precondition(board.setString("copied after receipt", forType: .string))
        inbox.resume()
        try await waitFor { state.readSavedCursor }
        precondition(state.bindRequests == 1 && notices.count == 1)
        precondition(board.string(forType: .string) == "copied after receipt")
        state.releaseAttachment = true
        try await waitFor { notices.count == 2 }
        let received = board.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL]
        precondition(received?.first?.lastPathComponent == "report.txt")
        let receivedBytes = try Data(contentsOf: received![0])
        precondition(receivedBytes == fileBytes)
        precondition(notices.last == "微信文件已收到")

        let first = try await WeChatInbox.saveFile(fileBytes, named: "../test.txt", in: folder)
        let second = try await WeChatInbox.saveFile(fileBytes, named: "../test.txt", in: folder)
        precondition(first != second)
        precondition(first.deletingLastPathComponent() == second.deletingLastPathComponent())
        precondition(first.lastPathComponent == "test.txt")
        let firstData = try Data(contentsOf: first)
        precondition(firstData == fileBytes)
        precondition(WeChatInbox.copy(.files([first, second]), to: board))
        let files = board.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL]
        precondition(files == [first, second])

        inbox.disconnect()
        precondition(inbox.state == .unbound && state.saved == nil)
        print("Passed WeChat inbox pairing, credential reuse, private sender filtering, duplicate protection, clipboard and local attachment checks.")
    }

    private static func attachmentFixture(for credentials: WeChatInboxAPI.Credentials) async throws -> WeChatInboxAPI.Message {
        let response = Data(#"""
        {"ret":0,"msgs":[{"message_id":3,"from_user_id":"bound-user","to_user_id":"bound-bot","message_type":1,
        "message_state":2,"item_list":[{"type":4,"file_item":{"file_name":"report.txt","len":"10"}}]}]}
        """#.utf8)
        let api = WeChatInboxAPI { request, _ in
            (response, HTTPURLResponse(url: request.url!, statusCode: 200, httpVersion: nil, headerFields: nil)!)
        }
        let batch = try await api.updates(credentials, cursor: "next")
        return batch.messages[0]
    }

    private static func waitFor(_ condition: @MainActor () -> Bool) async throws {
        for _ in 0..<100 {
            if condition() { return }
            try await Task.sleep(for: .milliseconds(20))
        }
        throw CheckError.timedOut
    }

    private enum CheckError: Error { case timedOut }
    private final class ReceiverProbe {
        var saved: WeChatInboxAPI.Credentials?
        var bindRequests = 0
        var readSavedCursor = false
        var releaseAttachment = false
    }
}
