import AppKit
import Carbon.HIToolbox
import Combine
import SwiftUI

@MainActor
final class ScreenshotOCRToolbar {
    enum CopiedContent {
        case recognizedText
        case screenshot
    }

    var onCopy: ((CopiedContent) -> Void)?

    private let recognize: @Sendable (OCRImage) async throws -> String
    private let pasteboard: () -> NSPasteboard
    private var panel: ScreenshotActionPanel?
    private var outline: NSPanel?
    private var capture: CapturedRegion?
    private var target: NSRunningApplication?
    private var activationObservation: AnyCancellable?
    private var dismissalMonitors: [Any] = []
    private var recognition: Task<Void, Never>?
    private var generation = UUID()
    private var pendingText: String?
    private var phase = ScreenshotToolbarPhase.ready

    init(
        recognize: @escaping @Sendable (OCRImage) async throws -> String = { try await ScreenshotOCR.recognize($0) },
        pasteboard: @escaping () -> NSPasteboard = { .general }
    ) {
        self.recognize = recognize
        self.pasteboard = pasteboard
    }

    var isVisible: Bool { panel?.isVisible == true }

    func show(_ capture: CapturedRegion, returningTo target: NSRunningApplication? = nil) {
        close(returnFocus: false)
        self.capture = capture
        self.target = target
        if !writeScreenshot(capture) {
            phase = .failed("无法复制截图，请点一下复制。", action: "OCR")
        }
        observeTarget()

        let outline = NSPanel(contentRect: capture.rect, styleMask: [.borderless, .nonactivatingPanel],
                              backing: .buffered, defer: false)
        configure(outline)
        outline.ignoresMouseEvents = true
        outline.contentView = ScreenshotOutlineView()
        self.outline = outline
        outline.orderFrontRegardless()

        let panel = ScreenshotActionPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel],
                                          backing: .buffered, defer: false)
        configure(panel)
        panel.title = "截图操作"
        panel.hasShadow = true
        panel.becomesKeyOnlyIfNeeded = true
        let host = ScreenshotActionHostingView(rootView: toolbarView)
        host.sizingOptions = []
        panel.contentView = host
        self.panel = panel
        placeToolbar()
        DockWindowMotion.present(panel) { panel.orderFrontRegardless() }
        monitorDismissalEvents()
    }

    func dismiss() {
        close(returnFocus: true)
    }

    private func close(returnFocus: Bool) {
        generation = UUID()
        let monitors = dismissalMonitors
        dismissalMonitors = []
        monitors.forEach(NSEvent.removeMonitor)
        recognition?.cancel()
        recognition = nil
        pendingText = nil
        phase = .ready
        capture = nil
        let previousTarget = target
        target = nil
        activationObservation = nil

        if let panel { DockWindowMotion.hide(panel) }
        outline?.orderOut(nil)
        panel = nil
        outline = nil

        let ownPID = NSRunningApplication.current.processIdentifier
        if returnFocus, let previousTarget, !previousTarget.isTerminated,
           previousTarget.processIdentifier != ownPID,
           NSWorkspace.shared.frontmostApplication?.processIdentifier == ownPID {
            _ = previousTarget.activate(options: [])
        }
    }

    private func monitorDismissalEvents() {
        let id = generation
        let mouse: NSEvent.EventTypeMask = [.leftMouseDown, .rightMouseDown, .otherMouseDown]
        if let local = NSEvent.addLocalMonitorForEvents(matching: [.keyDown, mouse], handler: { [weak self] event in
            MainActor.assumeIsolated { self?.handleDismissalEvent(event, generation: id) }
            return event
        }) {
            dismissalMonitors.append(local)
        }

        // Keep outside-click observation independent of permission to observe other apps' keys.
        for mask in [NSEvent.EventTypeMask.keyDown, mouse] {
            if let global = NSEvent.addGlobalMonitorForEvents(matching: mask, handler: { [weak self] event in
                MainActor.assumeIsolated { self?.handleDismissalEvent(event, generation: id) }
            }) {
                dismissalMonitors.append(global)
            }
        }
    }

    private func handleDismissalEvent(_ event: NSEvent, generation id: UUID) {
        guard generation == id, let panel, panel.isVisible else { return }
        switch event.type {
        case .keyDown:
            let modifiers = event.modifierFlags.intersection([.command, .option, .control, .shift])
            let character = event.characters(byApplyingModifiers: .command) ?? event.charactersIgnoringModifiers
            let isPaste = modifiers == .command && character?.lowercased() == "v"
            let isEscape = modifiers.isEmpty && event.keyCode == kVK_Escape
            if isPaste || isEscape { close(returnFocus: false) }
        case .leftMouseDown, .rightMouseDown, .otherMouseDown:
            guard phase != .recognizing, event.window !== panel else { return }
            let point = event.window?.convertPoint(toScreen: event.locationInWindow) ?? event.locationInWindow
            if !panel.frame.contains(point) { close(returnFocus: false) }
        default:
            return
        }
    }

    private func observeTarget() {
        guard let target else { return }
        let targetPID = target.processIdentifier
        let ownPID = NSRunningApplication.current.processIdentifier
        let id = generation
        activationObservation = NSWorkspace.shared.notificationCenter
            .publisher(for: NSWorkspace.didActivateApplicationNotification)
            .compactMap { ($0.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication)?.processIdentifier }
            .receive(on: DispatchQueue.main)
            .sink { [weak self] pid in
                guard pid != targetPID, pid != ownPID, let self, self.generation == id else { return }
                self.target = nil
                self.activationObservation = nil
            }
    }

    private func startRecognition() {
        guard let capture, recognition == nil else { return }
        if let pendingText {
            copyResult(pendingText)
            return
        }
        update(.recognizing)
        let id = generation
        recognition = Task { [weak self, recognize, image = capture.image] in
            do {
                let text = try await recognize(image)
                try Task.checkCancellation()
                guard let self, self.generation == id else { return }
                self.recognition = nil
                if text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    self.update(.failed(ScreenshotOCR.Failure.noText.localizedDescription, action: "重试"))
                } else {
                    self.copyResult(text)
                }
            } catch {
                guard !Task.isCancelled, let self, self.generation == id else { return }
                self.recognition = nil
                self.update(.failed(error.localizedDescription, action: "重试"))
            }
        }
    }

    private func copyResult(_ text: String) {
        let item = NSPasteboardItem()
        guard item.setString(text, forType: .string), write(item) else {
            pendingText = text
            update(.failed("识别已完成。无法复制文字，请重试。", action: "重试复制"))
            return
        }
        dismiss()
        onCopy?(.recognizedText)
    }

    private func copyScreenshot() {
        guard let capture, recognition == nil else { return }
        guard writeScreenshot(capture) else {
            let action = pendingText == nil ? "OCR" : "重试复制"
            update(.failed("无法复制截图，请再点一次复制。", action: action))
            return
        }
        dismiss()
        onCopy?(.screenshot)
    }

    private func writeScreenshot(_ capture: CapturedRegion) -> Bool {
        let item = NSPasteboardItem()
        return item.setData(capture.pngData, forType: .png) && write(item)
    }

    private func write(_ item: NSPasteboardItem) -> Bool {
        let board = pasteboard()
        board.clearContents()
        return board.writeObjects([item])
    }

    private var toolbarView: ScreenshotToolbarView {
        ScreenshotToolbarView(
            phase: phase,
            onRecognize: { [weak self] in self?.startRecognition() },
            onCopy: { [weak self] in self?.copyScreenshot() },
            onDismiss: { [weak self] in self?.dismiss() }
        )
    }

    private func update(_ phase: ScreenshotToolbarPhase) {
        self.phase = phase
        (panel?.contentView as? NSHostingView<ScreenshotToolbarView>)?.rootView = toolbarView
        placeToolbar()
    }

    private func configure(_ panel: NSPanel) {
        panel.level = .floating
        panel.isFloatingPanel = true
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.hidesOnDeactivate = false
        panel.isMovable = false
        panel.isExcludedFromWindowsMenu = true
        panel.animationBehavior = .none
        panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient, .ignoresCycle]
    }

    private func placeToolbar() {
        guard let panel, let capture else { return }
        panel.setFrame(Self.placement(around: capture.rect, in: capture.screen.visibleFrame, size: phase.size),
                       display: panel.isVisible)
    }

    static func placement(around rect: NSRect, in visibleFrame: NSRect, size: NSSize) -> NSRect {
        let bounds = visibleFrame.insetBy(dx: 8, dy: 8)
        let gap: CGFloat = 7
        let width = min(size.width, bounds.width)
        let height = min(size.height, bounds.height)
        let x = min(max(rect.midX - width / 2, bounds.minX), bounds.maxX - width)
        let y = min(max(rect.midY - height / 2, bounds.minY), bounds.maxY - height)
        let above = NSRect(x: x, y: rect.maxY + gap, width: width, height: height)
        let below = NSRect(x: x, y: rect.minY - height - gap, width: width, height: height)
        let right = NSRect(x: rect.maxX + gap, y: y, width: width, height: height)
        let left = NSRect(x: rect.minX - width - gap, y: y, width: width, height: height)
        return [above, below, right, left].first(where: bounds.contains)
            ?? NSRect(x: x, y: bounds.maxY - height, width: width, height: height)
    }
}

private enum ScreenshotToolbarPhase: Equatable {
    case ready
    case recognizing
    case failed(String, action: String)

    var actionTitle: String {
        switch self {
        case .ready: return "OCR"
        case .recognizing: return "识别中"
        case .failed(_, let action): return action
        }
    }

    var error: String? {
        if case .failed(let message, _) = self { return message }
        return nil
    }

    var size: NSSize { error == nil ? NSSize(width: 156, height: 42) : NSSize(width: 264, height: 104) }
}

@MainActor
private final class ScreenshotActionPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

@MainActor
private final class ScreenshotActionHostingView: NSHostingView<ScreenshotToolbarView> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

private final class ScreenshotOutlineView: NSView {
    override func draw(_ dirtyRect: NSRect) {
        let thickness = 1 / (window?.backingScaleFactor ?? 1)
        let path = NSBezierPath(rect: bounds.insetBy(dx: thickness / 2, dy: thickness / 2))
        path.lineWidth = thickness
        NSColor.controlAccentColor.setStroke()
        path.stroke()
    }
}

private struct ScreenshotToolbarView: View {
    let phase: ScreenshotToolbarPhase
    let onRecognize: () -> Void
    let onCopy: () -> Void
    let onDismiss: () -> Void

    @Environment(\.colorScheme) private var colorScheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    private var colors: DockColors { DockColors(dark: colorScheme == .dark) }

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 11, style: .continuous)
        let busy = phase == .recognizing
        return VStack(alignment: .leading, spacing: 5) {
            HStack(spacing: 4) {
                Button(action: onRecognize) {
                    HStack(spacing: 5) {
                        DockActivityGlyph(isBusy: busy, idleSymbol: "text.viewfinder")
                        Text(phase.actionTitle).font(.system(size: 12, weight: .semibold))
                    }
                    .lineLimit(1)
                    .foregroundStyle(busy ? colors.secondary : colors.accent)
                    .frame(maxWidth: .infinity)
                    .frame(height: 30)
                    .background(busy ? colors.control : colors.selection, in: RoundedRectangle(cornerRadius: 7))
                    .contentShape(Rectangle())
                }
                .buttonStyle(DockPressStyle())
                .disabled(busy)
                .accessibilityLabel(phase.actionTitle == "OCR" ? "OCR 识字" : phase.actionTitle)
                .help(phase.actionTitle == "重试复制" ? "重新复制识别结果" : "发送截图到 DeepSeek，识别后复制文字")

                iconButton("doc.on.doc", label: "复制截图", action: onCopy)
                    .disabled(busy)
                iconButton("xmark", label: "关闭截图操作", action: onDismiss)
                    .help("关闭（Esc）")
            }

            if let error = phase.error {
                Text(error)
                    .font(.system(size: 11))
                    .foregroundStyle(colors.warning)
                    .lineLimit(3)
                    .padding(.horizontal, 4)
                    .transition(DockMotion.reveal(reduceMotion: reduceMotion))
            }
        }
        .padding(6)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .background(.regularMaterial, in: shape)
        .overlay { shape.strokeBorder(colors.outline).allowsHitTesting(false) }
        .animation(DockMotion.feedback(reduceMotion: reduceMotion), value: phase)
    }

    private func iconButton(_ symbol: String, label: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: symbol)
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(colors.secondary)
                .frame(width: 28, height: 30)
                .contentShape(Rectangle())
        }
        .buttonStyle(DockPressStyle())
        .accessibilityLabel(label)
        .help(label)
    }
}
