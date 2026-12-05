import AppKit
import CoreImage
import CoreImage.CIFilterBuiltins
import SwiftUI

private typealias CustomerInboxViewState<Value> = SwiftUI.State<Value>

@MainActor
final class WeChatCustomerInboxPanel: NSObject, NSWindowDelegate {
    private let inbox: WeChatCustomerInbox
    private var window: NSWindow?

    init(inbox: WeChatCustomerInbox) {
        self.inbox = inbox
    }

    func show() {
        let window = self.window ?? makeWindow()
        self.window = window
        if #available(macOS 14, *) {
            NSApp.activate()
        } else {
            NSApp.activate(ignoringOtherApps: true)
        }
        window.makeKeyAndOrderFront(nil)
    }

    func windowWillClose(_ notification: Notification) {
        window = nil
    }

    private func makeWindow() -> NSWindow {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 452, height: 530),
                              styleMask: [.titled, .closable, .miniaturizable, .resizable],
                              backing: .buffered, defer: false)
        window.title = "微信客服收件"
        window.isReleasedWhenClosed = false
        window.contentMinSize = NSSize(width: 368, height: 420)
        window.delegate = self
        let host = NSHostingView(rootView: WeChatCustomerInboxView(inbox: inbox))
        host.sizingOptions = []
        window.contentView = host
        window.center()
        return window
    }
}

@MainActor
private struct WeChatCustomerInboxView: View {
    private enum Field: Hashable { case address, token }
    private enum CopyFeedback: Equatable {
        case code(String), link(URL), failed
    }

    @ObservedObject var inbox: WeChatCustomerInbox
    var pasteboard: () -> NSPasteboard = { .general }
    @Environment(\.colorScheme) private var scheme
    @FocusState private var focusedField: Field?
    @CustomerInboxViewState private var address = ""
    @CustomerInboxViewState private var token = ""
    @CustomerInboxViewState private var formError: String?
    @CustomerInboxViewState private var isEditing = false
    @CustomerInboxViewState private var confirmingDisconnect = false
    @CustomerInboxViewState private var copyFeedback: CopyFeedback?

    private var colors: DockColors { DockColors(dark: scheme == .dark) }
    private var cleanAddress: String { address.trimmingCharacters(in: .whitespacesAndNewlines) }
    private var cleanToken: String { token.trimmingCharacters(in: .whitespacesAndNewlines) }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 15) {
                VStack(alignment: .leading, spacing: 12) {
                    content
                }
                .padding(16)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(colors.surface, in: RoundedRectangle(cornerRadius: 12))
                .overlay { RoundedRectangle(cornerRadius: 12).strokeBorder(colors.outline).allowsHitTesting(false) }

                detail("Mac 开机联网且 futools 运行时，收到的文字或文件可用 ⌘V 粘贴。")
                    .padding(.horizontal, 1)
            }
            .frame(maxWidth: 460)
            .padding(17)
            .frame(maxWidth: .infinity)
        }
        .background(colors.background)
        .alert("断开此 Mac 的微信客服收件？", isPresented: $confirmingDisconnect) {
            Button("取消", role: .cancel) {}
            Button("断开连接", role: .destructive, action: disconnect)
        } message: {
            Text("此操作会移除本机的中继配置。已下载的文件会保留。")
        }
    }

    @ViewBuilder
    private var content: some View {
        if isEditing {
            configuration(canCancel: true)
        } else {
            switch inbox.state {
            case .unconfigured:
                configuration(canCancel: false)
            case .connecting:
                status("正在连接中继…", busy: true)
                disconnectButton
            case let .pairing(link, code):
                pairing(link: link, code: code)
            case let .online(link):
                status("已连接", symbol: "checkmark.circle.fill")
                detail("在手机微信继续使用同一个客服对话来发送文字或文件。")
                DisclosureGroup("查看客服二维码") { qrImage(link) }
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(colors.ink)
                action(copyFeedback == .link(link) ? "已复制客服链接" : "复制客服链接") {
                    copy(link.absoluteString, feedback: .link(link))
                }
                copyError
                HStack(spacing: 8) {
                    openFolderButton
                    disconnectButton
                }
            case let .retrying(message):
                status("正在重新连接…", busy: true)
                detail(message)
                HStack(spacing: 8) {
                    action("立即重连", perform: inbox.reconnect)
                    action("重新配置", perform: beginConfiguration)
                    disconnectButton
                }
                openFolderButton
            case let .failed(message):
                status("无法接收", symbol: "exclamationmark.circle")
                detail(message, isError: true)
                HStack(spacing: 8) {
                    action("重新配置", prominent: true, perform: beginConfiguration)
                    action("重试连接", perform: inbox.reconnect)
                    disconnectButton
                }
            }
        }
    }

    private func configuration(canCancel: Bool) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            status("连接微信客服中继", symbol: "link")
            detail("使用中继管理员提供的 HTTPS 地址和设备令牌。连接验证成功后，配置会保存在这台 Mac 的钥匙串中。")
            VStack(alignment: .leading, spacing: 5) {
                fieldLabel("HTTPS 中继地址")
                TextField("https://relay.example.com", text: $address)
                    .textFieldStyle(.roundedBorder)
                    .focused($focusedField, equals: .address)
                    .accessibilityLabel("HTTPS 中继地址")
                    .onSubmit { focusedField = .token }
                    .onChange(of: address) { _ in formError = nil }
            }
            VStack(alignment: .leading, spacing: 5) {
                fieldLabel("设备令牌")
                SecureField("输入设备令牌", text: $token)
                    .textFieldStyle(.roundedBorder)
                    .focused($focusedField, equals: .token)
                    .accessibilityLabel("设备令牌")
                    .onSubmit(connect)
                    .onDisappear { token = "" }
            }
            if let formError { detail(formError, isError: true) }
            HStack(spacing: 8) {
                action("连接中继", prominent: true, enabled: !cleanAddress.isEmpty && !cleanToken.isEmpty, perform: connect)
                if canCancel {
                    action("取消") {
                        token = ""
                        formError = nil
                        isEditing = false
                    }
                }
            }
        }
    }

    private func pairing(link: URL, code: String) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            status("发送绑定码", symbol: "qrcode")
            detail("用手机微信扫一扫，进入客服对话。把下方绑定码原样发送给客服。")
            qrImage(link)
            Text(verbatim: code)
                .font(.system(size: 13, weight: .medium, design: .monospaced))
                .foregroundStyle(colors.ink)
                .textSelection(.enabled)
                .fixedSize(horizontal: false, vertical: true)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(9)
                .background(colors.background, in: RoundedRectangle(cornerRadius: 7))
                .accessibilityLabel("绑定码")
                .accessibilityValue(code)
            HStack(spacing: 8) {
                action(copyFeedback == .code(code) ? "已复制绑定码" : "复制绑定码", prominent: true) {
                    copy(code, feedback: .code(code))
                }
                disconnectButton
            }
            copyError
        }
    }

    @ViewBuilder
    private func qrImage(_ link: URL) -> some View {
        if let image = CustomerInboxQRCode.image(for: link) {
            Image(nsImage: image)
                .interpolation(.none)
                .frame(width: 176, height: 176)
                .background(Color.white, in: RoundedRectangle(cornerRadius: 8))
                .frame(maxWidth: .infinity)
                .padding(.top, 2)
                .accessibilityLabel("微信客服二维码")
        } else {
            detail("无法生成客服二维码，请联系中继管理员。", isError: true)
        }
    }

    private var openFolderButton: some View {
        action("打开收件文件夹") { inbox.openReceivedFiles() }
    }

    private var disconnectButton: some View {
        action("断开连接") { confirmingDisconnect = true }
    }

    @ViewBuilder
    private var copyError: some View {
        if copyFeedback == .failed { detail("无法复制，请重试。", isError: true) }
    }

    private func beginConfiguration() {
        token = ""
        formError = nil
        isEditing = true
    }

    private func connect() {
        let address = cleanAddress
        let token = cleanToken
        guard !address.isEmpty, !token.isEmpty else { return }
        guard let url = URLComponents(string: address), url.scheme?.lowercased() == "https",
              let host = url.host, !host.isEmpty, url.user == nil, url.password == nil, url.fragment == nil else {
            formError = "请输入有效的 HTTPS 中继地址。"
            focusedField = .address
            return
        }
        self.token = ""
        copyFeedback = nil
        formError = nil
        isEditing = false
        inbox.connect(address: address, token: token)
    }

    private func disconnect() {
        address = ""
        token = ""
        copyFeedback = nil
        inbox.disconnect()
    }

    private func copy(_ value: String, feedback: CopyFeedback) {
        let board = pasteboard()
        board.clearContents()
        copyFeedback = board.setString(value, forType: .string) ? feedback : .failed
    }

    private func status(_ title: String, symbol: String? = nil, busy: Bool = false) -> some View {
        HStack(spacing: 7) {
            DockActivityGlyph(isBusy: busy, idleSymbol: symbol)
                .foregroundStyle(colors.accent)
            Text(title)
                .font(.system(size: 15, weight: .semibold))
                .foregroundStyle(colors.ink)
                .accessibilityAddTraits(.isHeader)
        }
    }

    private func fieldLabel(_ title: String) -> some View {
        Text(title)
            .font(.system(size: 12, weight: .medium))
            .foregroundStyle(colors.ink)
            .accessibilityHidden(true)
    }

    private func detail(_ text: String, isError: Bool = false) -> some View {
        Text(verbatim: text)
            .font(.system(size: 12))
            .foregroundStyle(isError ? colors.warning : colors.secondary)
            .lineSpacing(3)
            .fixedSize(horizontal: false, vertical: true)
    }

    private func action(_ title: String, prominent: Bool = false, enabled: Bool = true,
                        perform: @escaping () -> Void) -> some View {
        let shape = RoundedRectangle(cornerRadius: 7)
        let filled = prominent && enabled
        return Button(action: perform) {
            Text(title)
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(filled ? Color.white : (enabled ? colors.ink : colors.secondary))
                .padding(.horizontal, 10)
                .frame(minHeight: 30)
                .background(filled ? colors.action : colors.control, in: shape)
                .overlay { shape.strokeBorder(filled ? .clear : colors.outline).allowsHitTesting(false) }
        }
        .buttonStyle(DockPressStyle())
        .disabled(!enabled)
    }
}

@MainActor
private enum CustomerInboxQRCode {
    private static let context = CIContext()

    static func image(for link: URL) -> NSImage? {
        let payload = Data(link.absoluteString.utf8)
        guard WeChatCustomerRelay.isOfficialContact(link) else { return nil }
        let generator = CIFilter.qrCodeGenerator()
        generator.message = payload
        generator.correctionLevel = "M"
        guard let code = generator.outputImage, !code.extent.isEmpty else { return nil }
        let extent = code.extent.insetBy(dx: -4, dy: -4)
        let quietZone = CIImage(color: .white).cropped(to: extent)
        let scale = max(1, floor(176 / extent.width))
        let scaled = code.composited(over: quietZone).transformed(by: .init(scaleX: scale, y: scale))
        guard let pixels = context.createCGImage(scaled, from: scaled.extent) else { return nil }
        return NSImage(cgImage: pixels, size: scaled.extent.size)
    }
}
