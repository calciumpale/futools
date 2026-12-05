import AppKit
import SwiftUI

@MainActor
final class SelectedTextPanel {
    private let model: SelectedTextModel
    private var window: PaletteWindow?
    private var mouseMonitors: [Any] = []
    private var activationObserver: Any?

    init(
        translate: @escaping @Sendable (String, SelectionTranslationLanguage) async throws -> String = {
            try await DeepSeekPromptAPI.translateSelection($0, to: $1)
        },
        search: @escaping @Sendable (String) async throws -> SelectionSearchResult = {
            try await DeepSeekPromptAPI.searchSelection($0)
        },
        pasteboard: @escaping () -> NSPasteboard = { .general }
    ) {
        model = SelectedTextModel(translate: translate, search: search, pasteboard: pasteboard)
    }

    var isVisible: Bool { window?.isVisible == true }

    func show(text: String, message: String? = nil) {
        present(text: text, message: message, near: nil)
    }

    func showTranslation(text: String, near point: NSPoint) {
        if present(text: text, message: nil, near: point) { model.start(.translation) }
    }

    func showSearch(text: String, near point: NSPoint) {
        if present(text: text, message: nil, near: point) { model.start(.search) }
    }

    @discardableResult
    private func present(text: String, message: String?, near point: NSPoint?) -> Bool {
        let anchorScreen = point.flatMap { anchor in NSScreen.screens.first { $0.frame.contains(anchor) } }
        guard let screen = anchorScreen ?? screenUnderCursor() else { return false }
        dismiss()
        model.prepare(text: text, message: message)
        let area = screen.visibleFrame.insetBy(dx: 10, dy: 10)
        let width = min(430, area.width)
        let height = min(408, area.height)
        let top = min(112, max(0, (area.height - height) * 0.24))
        let x = min(max((point?.x ?? area.midX) - width / 2, area.minX), area.maxX - width)
        var y = area.maxY - top - height
        if let point {
            let below = point.y - 10 - height
            let above = point.y + 10
            y = below >= area.minY || above + height > area.maxY ? below : above
            y = min(max(y, area.minY), area.maxY - height)
        }
        let frame = NSRect(x: x, y: y, width: width, height: height)
        let window = PaletteWindow(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel],
                                   backing: .buffered, defer: false)
        window.title = "futools 选中文字"
        window.isFloatingPanel = true
        window.level = .floating
        window.isOpaque = false
        window.backgroundColor = .clear
        window.hasShadow = true
        window.hidesOnDeactivate = false
        window.becomesKeyOnlyIfNeeded = false
        window.isMovable = false
        window.animationBehavior = .none
        window.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient]
        window.onCancel = { [weak self] in self?.dismiss() }

        let host = NSHostingView(rootView: SelectedTextView(
            model: model,
            onClose: { [weak self] in self?.dismiss() },
            onAction: { [weak self] mode in self?.run(mode) }
        ))
        host.sizingOptions = []
        window.contentView = host
        window.setFrame(frame, display: false)
        self.window = window
        DockWindowMotion.present(window) { window.makeKeyAndOrderFront(nil) }
        window.focusSearch()
        window.invalidateShadow()
        observeOutsideEvents(window)
        return true
    }

    func dismiss() {
        mouseMonitors.forEach(NSEvent.removeMonitor)
        mouseMonitors.removeAll()
        if let activationObserver {
            NSWorkspace.shared.notificationCenter.removeObserver(activationObserver)
            self.activationObserver = nil
        }
        if let window { DockWindowMotion.hide(window) }
        window = nil
        model.prepare(text: "", message: nil)
    }

    private func run(_ mode: SelectedTextMode) {
        if model.isWorking {
            if model.mode == mode { model.cancel() }
            return
        }
        commitMarkedText()
        model.start(mode)
    }

    private func commitMarkedText() {
        guard let editor = window?.searchField, editor.hasMarkedText() else { return }
        editor.unmarkText()
        if editor.string != model.text { model.text = editor.string }
    }

    private func observeOutsideEvents(_ window: PaletteWindow) {
        let mask: NSEvent.EventTypeMask = [.leftMouseDown, .rightMouseDown, .otherMouseDown]
        if let local = NSEvent.addLocalMonitorForEvents(matching: mask, handler: { [weak self, weak window] event in
            MainActor.assumeIsolated {
                guard let window, self?.window === window, event.window !== window else { return }
                self?.dismissIfOutside(event, window: window)
            }
            return event
        }) {
            mouseMonitors.append(local)
        }
        if let global = NSEvent.addGlobalMonitorForEvents(matching: mask, handler: { [weak self, weak window] event in
            MainActor.assumeIsolated {
                guard let window, self?.window === window else { return }
                self?.dismissIfOutside(event, window: window)
            }
        }) {
            mouseMonitors.append(global)
        }

        let originalPID = NSWorkspace.shared.frontmostApplication?.processIdentifier
        let ownPID = NSRunningApplication.current.processIdentifier
        activationObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didActivateApplicationNotification, object: nil, queue: .main
        ) { [weak self, weak window] notification in
            MainActor.assumeIsolated {
                guard let window, self?.window === window,
                      let app = notification.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication,
                      app.processIdentifier != originalPID, app.processIdentifier != ownPID else { return }
                self?.dismiss()
            }
        }
    }

    private func dismissIfOutside(_ event: NSEvent, window: PaletteWindow) {
        let point = event.window?.convertPoint(toScreen: event.locationInWindow) ?? event.locationInWindow
        if !window.frame.contains(point) { dismiss() }
    }
}

private enum SelectedTextMode {
    case translation, search

    var action: String { self == .translation ? "翻译" : "搜索" }
    var output: String { self == .translation ? "译文" : "搜索答案" }
    var disclosure: String {
        self == .translation ? "翻译时，原文会发送给 DeepSeek。" : "搜索时，原文会发送给 DeepSeek 联网检索。"
    }
}

@MainActor
private final class SelectedTextModel: ObservableObject {
    @Published var text = "" {
        didSet {
            guard text != oldValue else { return }
            message = nil
            clearResult()
        }
    }
    @Published var language = SelectionTranslationLanguage.automatic {
        didSet { if language != oldValue, mode == .translation { clearResult() } }
    }
    @Published private(set) var mode = SelectedTextMode.translation
    @Published private(set) var message: String?
    @Published private(set) var result = ""
    @Published private(set) var sources: [CopilotSource] = []
    @Published private(set) var error: String?
    @Published private(set) var isWorking = false
    @Published private(set) var copied = false

    private let translate: @Sendable (String, SelectionTranslationLanguage) async throws -> String
    private let search: @Sendable (String) async throws -> SelectionSearchResult
    private let pasteboard: () -> NSPasteboard
    private var request: Task<Void, Never>?
    private var generation = UUID()

    init(translate: @escaping @Sendable (String, SelectionTranslationLanguage) async throws -> String,
         search: @escaping @Sendable (String) async throws -> SelectionSearchResult,
         pasteboard: @escaping () -> NSPasteboard) {
        self.translate = translate
        self.search = search
        self.pasteboard = pasteboard
    }

    var hasText: Bool { !input.isEmpty }
    private var input: String { text.trimmingCharacters(in: .whitespacesAndNewlines) }

    func prepare(text: String, message: String?) {
        self.text = text
        self.message = message
        mode = .translation
        clearResult()
    }

    func start(_ mode: SelectedTextMode) {
        let source = input
        guard !source.isEmpty, !isWorking else { return }
        clearResult()
        self.mode = mode
        let requestID = generation
        let target = language
        isWorking = true
        request = Task { [weak self, translate, search] in
            do {
                try Task.checkCancellation()
                let answer: String
                let sources: [CopilotSource]
                switch mode {
                case .translation:
                    answer = try await translate(source, target)
                    sources = []
                case .search:
                    let found = try await search(source)
                    answer = found.answer
                    sources = found.sources
                }
                try Task.checkCancellation()
                guard let self, self.generation == requestID else { return }
                self.isWorking = false
                self.request = nil
                self.sources = sources
                if answer.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    self.error = "没有收到\(mode.output)，请重试。"
                } else {
                    self.result = answer
                }
            } catch {
                guard !Task.isCancelled, let self, self.generation == requestID else { return }
                self.isWorking = false
                self.request = nil
                self.error = (error as? LocalizedError)?.errorDescription ?? "\(mode.action)暂时不可用，请重试。"
            }
        }
    }

    func cancel() {
        generation = UUID()
        request?.cancel()
        request = nil
        isWorking = false
    }

    private func clearResult() {
        cancel()
        result = ""
        sources = []
        error = nil
        copied = false
    }

    func copyResult() {
        guard !result.isEmpty else { return }
        let board = pasteboard()
        board.clearContents()
        copied = board.setString(result, forType: .string)
        error = copied ? nil : "无法复制\(mode.output)，请重试。"
    }
}

private struct SelectedTextView: View {
    @ObservedObject var model: SelectedTextModel
    let onClose: () -> Void
    let onAction: (SelectedTextMode) -> Void

    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    private var colors: DockColors { DockColors(dark: scheme == .dark) }

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 16, style: .continuous)
        VStack(spacing: 0) {
            header
            Rectangle().fill(colors.line).frame(height: 1)
            ScrollView {
                VStack(alignment: .leading, spacing: 15) {
                    source
                    Divider().overlay(colors.line)
                    output
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(16)
            }
            Rectangle().fill(colors.line).frame(height: 1)
            footer
        }
        .background(colors.background)
        .clipShape(shape)
        .overlay { shape.strokeBorder(colors.outline).allowsHitTesting(false) }
    }

    private var header: some View {
        HStack(spacing: 8) {
            Image(systemName: "text.magnifyingglass")
                .font(.system(size: 15, weight: .medium))
                .foregroundStyle(colors.accent)
                .accessibilityHidden(true)
            Text("选中文字")
                .font(.system(size: 15, weight: .semibold))
                .foregroundStyle(colors.ink)
                .accessibilityAddTraits(.isHeader)
            Spacer()
            Button(action: onClose) {
                Image(systemName: "xmark")
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(colors.secondary)
                    .frame(width: 28, height: 28)
                    .contentShape(Rectangle())
            }
            .buttonStyle(DockPressStyle())
            .accessibilityLabel("关闭选中文字面板")
            .help("关闭（Esc）")
        }
        .padding(.leading, 17)
        .padding(.trailing, 11)
        .frame(height: 46)
    }

    private var source: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("原文")
                .font(.system(size: 12, weight: .semibold))
                .foregroundStyle(colors.secondary)
                .accessibilityAddTraits(.isHeader)
            PaletteTextEditor(
                text: $model.text, label: "原文", fontSize: 13,
                textColor: colors.ink, accentColor: colors.accent,
                placeholder: "输入或粘贴文字", placeholderColor: colors.secondary,
                fixedViewportHeight: 78, fixedTextVerticalInset: 8, isSearchEditor: true,
                onOptimize: { if !model.isWorking { onAction(model.mode) } }
            )
            .frame(height: 78)
            .padding(.horizontal, 10)
            .background(colors.surface, in: RoundedRectangle(cornerRadius: 9))
            .overlay { RoundedRectangle(cornerRadius: 9).strokeBorder(colors.outline).allowsHitTesting(false) }
            if let message = model.message {
                Text(message)
                    .font(.system(size: 11))
                    .foregroundStyle(colors.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private var output: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                Text(model.mode.output)
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(colors.secondary)
                    .accessibilityAddTraits(.isHeader)
                Spacer()
                if !model.result.isEmpty { copyButton }
                if model.mode == .translation { languageMenu }
            }
            if model.isWorking {
                HStack(spacing: 7) {
                    DockActivityGlyph(isBusy: true)
                    Text("正在\(model.mode.action)…")
                }
                .font(.system(size: 12))
                .foregroundStyle(colors.secondary)
                .accessibilityAddTraits(.updatesFrequently)
            }
            if !model.result.isEmpty {
                Text(verbatim: model.result)
                    .font(.system(size: 13))
                    .foregroundStyle(colors.ink)
                    .lineSpacing(3)
                    .textSelection(.enabled)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(10)
                    .background(colors.surface, in: RoundedRectangle(cornerRadius: 9))
            } else if !model.isWorking {
                Text(model.mode.disclosure)
                    .font(.system(size: 11))
                    .foregroundStyle(colors.secondary)
            }
            if let error = model.error {
                Text(error)
                    .font(.system(size: 12))
                    .foregroundStyle(colors.warning)
                    .fixedSize(horizontal: false, vertical: true)
                    .accessibilityAddTraits(.updatesFrequently)
            }
            if !model.sources.isEmpty { sources }
        }
    }

    private var sources: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text("来源")
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(colors.secondary)
                .accessibilityAddTraits(.isHeader)
            ForEach(Array(model.sources.enumerated()), id: \.element.id) { index, source in
                HStack(spacing: 6) {
                    Text("[\(index + 1)]")
                        .monospacedDigit()
                        .foregroundStyle(colors.secondary)
                        .frame(minWidth: 18, alignment: .leading)
                        .accessibilityLabel("来源 \(index + 1)")
                    Text(verbatim: source.title)
                        .foregroundStyle(colors.body)
                        .lineLimit(1)
                        .help(source.title)
                    if let host = source.url?.host, host != source.title {
                        Text(verbatim: host)
                            .foregroundStyle(colors.secondary)
                            .lineLimit(1)
                            .layoutPriority(1)
                    }
                }
                .font(.system(size: 11))
                .accessibilityElement(children: .combine)
            }
        }
        .padding(.top, 3)
    }

    private var copyButton: some View {
        Button(action: model.copyResult) {
            Label(model.copied ? "已复制" : "复制", systemImage: model.copied ? "checkmark" : "document.on.document")
                .font(.system(size: 11, weight: .medium))
                .foregroundStyle(colors.accent)
                .padding(.horizontal, 7)
                .frame(height: 26)
                .contentShape(Rectangle())
        }
        .buttonStyle(DockPressStyle())
        .accessibilityLabel(model.copied ? "\(model.mode.output)已复制" : "复制\(model.mode.output)")
        .animation(DockMotion.feedback(reduceMotion: reduceMotion), value: model.copied)
    }

    private var languageMenu: some View {
        Menu {
            Picker("译文语言", selection: $model.language) {
                ForEach(SelectionTranslationLanguage.allCases) { language in
                    Text(language.title).tag(language)
                }
            }
            .pickerStyle(.inline)
        } label: {
            Label(model.language.title, systemImage: "globe")
        }
        .menuStyle(.borderlessButton)
        .menuIndicator(.visible)
        .fixedSize()
        .accessibilityLabel("译文语言")
        .accessibilityValue(model.language.title)
    }

    private var footer: some View {
        HStack(spacing: 8) {
            Spacer(minLength: 0)
            action(.search, symbol: "magnifyingglass", help: "用 DeepSeek 联网检索并查看答案")
            action(.translation, symbol: nil, help: "用 DeepSeek 翻译原文")
        }
        .padding(.horizontal, 15)
        .frame(height: 53)
    }

    private func action(_ mode: SelectedTextMode, symbol: String?, help: String) -> some View {
        let shape = RoundedRectangle(cornerRadius: 8)
        let active = model.mode == mode
        let cancelling = active && model.isWorking
        let enabled = model.hasText && (!model.isWorking || active)
        let filled = active && enabled
        let title = cancelling ? "取消\(mode.action)" : mode.action
        let shortcut = active ? "（⌘↩）" : ""
        return Button { onAction(mode) } label: {
            HStack(spacing: 5) {
                Text(title)
                if let symbol, !cancelling {
                    Image(systemName: symbol)
                        .font(.system(size: 9, weight: .semibold))
                        .accessibilityHidden(true)
                }
            }
            .font(.system(size: 12, weight: .medium))
            .foregroundStyle(filled ? Color.white : (enabled ? colors.ink : colors.secondary))
            .padding(.horizontal, 12)
            .frame(minWidth: 68)
            .frame(height: 31)
            .background(filled ? colors.action : colors.surface, in: shape)
            .overlay { shape.strokeBorder(filled ? .clear : colors.outline).allowsHitTesting(false) }
        }
        .buttonStyle(DockPressStyle())
        .disabled(!enabled)
        .help(cancelling ? title : help + shortcut)
    }
}
