import AppKit
import CoreImage
import CoreImage.CIFilterBuiltins
import SwiftUI

private typealias InboxViewState<Value> = SwiftUI.State<Value>

@MainActor
final class WeChatInboxPanel: NSObject, NSWindowDelegate {
    private let inbox: WeChatInbox
    private let openCustomerInbox: () -> Void
    private var window: NSWindow?

    init(inbox: WeChatInbox, openCustomerInbox: @escaping () -> Void) {
        self.inbox = inbox
        self.openCustomerInbox = openCustomerInbox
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
        inbox.cancelBinding()
        window = nil
    }

    private func makeWindow() -> NSWindow {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 440, height: 490),
                              styleMask: [.titled, .closable, .miniaturizable, .resizable],
                              backing: .buffered, defer: false)
        window.title = "微信收件"
        window.isReleasedWhenClosed = false
        window.contentMinSize = NSSize(width: 360, height: 410)
        window.delegate = self
        let content = NSHostingView(rootView: WeChatInboxView(inbox: inbox) { [weak self] in
            guard let self else { return }
            self.window?.close()
            self.openCustomerInbox()
        })
        content.sizingOptions = []
        window.contentView = content
        window.center()
        return window
    }
}

@MainActor
private struct WeChatInboxView: View {
    @ObservedObject var inbox: WeChatInbox
    let openCustomerInbox: () -> Void
    @Environment(\.colorScheme) private var scheme
    @FocusState private var pinFocused: Bool
    @InboxViewState private var pin = ""
    @InboxViewState private var confirmingDisconnect = false

    private var colors: DockColors { DockColors(dark: scheme == .dark) }
    private var pinInput: Binding<String> {
        Binding(get: { pin }, set: { value in
            pin = String(value.lazy.filter { $0.isASCII && $0.isNumber }.prefix(12))
        })
    }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 17) {
                VStack(alignment: .leading, spacing: 12) {
                    connection
                }
                .padding(15)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(colors.surface, in: RoundedRectangle(cornerRadius: 12))
                .overlay { RoundedRectangle(cornerRadius: 12).strokeBorder(colors.outline).allowsHitTesting(false) }

                VStack(alignment: .leading, spacing: 5) {
                    Text("如何接收")
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(colors.ink)
                        .accessibilityAddTraits(.isHeader)
                    detail("扫码后，在手机微信的 ClawBot 对话中发送文字或文件。Mac 开机联网且 futools 运行时，收到后按 ⌘V 粘贴。文件可粘贴到 Finder 或支持附件的应用。")
                }
                .padding(.horizontal, 1)

                Divider().overlay(colors.line)
                action("微信客服收件（可选）", perform: openCustomerInbox)
            }
            .frame(maxWidth: 460)
            .padding(17)
            .frame(maxWidth: .infinity)
        }
        .background(colors.background)
        .alert("断开微信接收？", isPresented: $confirmingDisconnect) {
            Button("取消", role: .cancel) {}
            Button("断开连接", role: .destructive) { inbox.disconnect() }
        } message: {
            Text("重新接收时需要再次扫码。已下载的文件会保留在此 Mac。")
        }
    }

    @ViewBuilder
    private var connection: some View {
        switch inbox.state {
        case .unbound:
            status("绑定手机微信", symbol: "qrcode")
            detail("使用手机微信扫一扫，将 ClawBot 连接到这台 Mac。若同一微信号已经连接其他服务，确认换绑会断开原连接。")
            action("开始绑定", prominent: true, perform: inbox.startBinding)
        case .loading:
            status("正在获取二维码…", busy: true)
            action("取消绑定", perform: cancelBinding)
        case let .scan(code, scanned):
            status(scanned ? "已扫码，等待确认" : "用手机微信扫一扫", symbol: "qrcode")
            detail(scanned ? "请在手机微信确认连接。" : "扫描二维码后，在手机微信确认连接。")
            if let image = WeChatInboxQRCode.image(for: code) {
                Image(nsImage: image)
                    .interpolation(.none)
                    .frame(width: 194, height: 194)
                    .background(Color.white, in: RoundedRectangle(cornerRadius: 8))
                    .frame(maxWidth: .infinity)
                    .accessibilityLabel("微信绑定二维码")
                action("取消绑定", perform: cancelBinding)
            } else {
                detail("二维码无法显示，请重新获取。", isError: true)
                HStack(spacing: 8) {
                    action("重新获取", prominent: true) {
                        cancelBinding()
                        inbox.startBinding()
                    }
                    action("取消绑定", perform: cancelBinding)
                }
            }
        case let .pin(_, message):
            status("输入验证码", symbol: "lock")
            detail(message.isEmpty ? "请输入手机微信显示的验证码。" : message)
            SecureField("验证码", text: pinInput)
                .textFieldStyle(.roundedBorder)
                .font(.system(size: 14))
                .focused($pinFocused)
                .accessibilityLabel("验证码")
                .onAppear { pinFocused = true }
                .onDisappear { pin = "" }
                .onSubmit(submitPIN)
            HStack(spacing: 8) {
                action("确认验证码", prominent: true, enabled: !pin.isEmpty, perform: submitPIN)
                action("取消绑定", perform: cancelBinding)
            }
        case .connecting:
            status("正在连接…", busy: true)
        case .online:
            status("已连接", symbol: "checkmark.circle.fill")
            detail("收到的文字或文件会放到 Mac 剪贴板。")
            connectedActions
        case .retrying:
            status("正在尝试重新连接…", busy: true)
            detail("恢复连接后，将继续接收手机微信发来的内容。")
            connectedActions
        case let .needsBinding(reason):
            status("需要重新绑定", symbol: "exclamationmark.circle")
            detail(reason, isError: true)
            action("重新绑定", prominent: true, perform: inbox.startBinding)
        case let .failed(reason):
            status("连接遇到问题", symbol: "exclamationmark.circle")
            detail(reason, isError: true)
            action("重试绑定", prominent: true, perform: inbox.startBinding)
        }
    }

    private var connectedActions: some View {
        HStack(spacing: 8) {
            action("打开收件文件夹") { inbox.openReceivedFiles() }
            action("断开连接") { confirmingDisconnect = true }
        }
    }

    private func submitPIN() {
        let value = pin
        guard !value.isEmpty else { return }
        pin = ""
        inbox.submitPIN(value)
    }

    private func cancelBinding() {
        pin = ""
        inbox.cancelBinding()
    }

    private func status(_ title: String, symbol: String? = nil, busy: Bool = false) -> some View {
        HStack(spacing: 7) {
            DockActivityGlyph(isBusy: busy, idleSymbol: symbol)
                .foregroundStyle(colors.accent)
            Text(title)
                .font(.system(size: 15, weight: .semibold))
                .foregroundStyle(colors.ink)
                .fixedSize(horizontal: false, vertical: true)
                .accessibilityAddTraits(.isHeader)
        }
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
private enum WeChatInboxQRCode {
    private static let context = CIContext()

    static func image(for payload: String) -> NSImage? {
        guard payload.utf8.count <= 2_048,
              let url = URLComponents(string: payload), url.scheme?.lowercased() == "https",
              let host = url.host, !host.isEmpty, url.user == nil, url.password == nil else { return nil }

        let generator = CIFilter.qrCodeGenerator()
        generator.message = Data(payload.utf8)
        generator.correctionLevel = "M"
        guard let code = generator.outputImage, !code.extent.isEmpty else { return nil }

        let extent = code.extent.insetBy(dx: -4, dy: -4)
        let quietZone = CIImage(color: .white).cropped(to: extent)
        let scale = max(1, floor(184 / extent.width))
        let scaled = code.composited(over: quietZone).transformed(by: .init(scaleX: scale, y: scale))
        guard let pixels = context.createCGImage(scaled, from: scaled.extent) else { return nil }
        return NSImage(cgImage: pixels, size: scaled.extent.size)
    }
}
