import AppKit
import Carbon.HIToolbox
import ScreenCaptureKit

struct CapturedRegion {
    let image: OCRImage
    let pngData: Data
    let rect: NSRect
    let screen: NSScreen
}

@MainActor
final class ScreenRegionCapture {
    enum Failure: LocalizedError {
        case permissionRequired
        case displayUnavailable
        case captureFailed

        var errorDescription: String? {
            switch self {
            case .permissionRequired: return "请在「系统设置 → 隐私与安全性」允许 futools 录制屏幕，然后重试。"
            case .displayUnavailable: return "找不到用于截图的显示器，请重新框选。"
            case .captureFailed: return "无法截取选中的区域，请重试。"
            }
        }
    }

    private var overlays: [RegionSelectionPanel] = []
    private var completion: ((Result<CapturedRegion, Error>?) -> Void)?
    private var captureTask: Task<Void, Never>?
    private var displayChangeObserver: NSObjectProtocol?
    private var activationObserver: NSObjectProtocol?
    private var session = UUID()

    var isActive: Bool { completion != nil }

    deinit {
        captureTask?.cancel()
        if let displayChangeObserver { NotificationCenter.default.removeObserver(displayChangeObserver) }
        if let activationObserver { NSWorkspace.shared.notificationCenter.removeObserver(activationObserver) }
    }

    func start(completion: @escaping (Result<CapturedRegion, Error>?) -> Void) {
        guard !isActive else { return }
        guard CGPreflightScreenCaptureAccess() else {
            _ = CGRequestScreenCaptureAccess()
            completion(.failure(Failure.permissionRequired))
            return
        }
        let screens = NSScreen.screens
        guard let mainDisplay = screens.first else {
            completion(.failure(Failure.displayUnavailable))
            return
        }

        let session = UUID()
        self.session = session
        self.completion = completion
        let desktopTop = mainDisplay.frame.maxY
        let originalPID = NSWorkspace.shared.frontmostApplication?.processIdentifier
        displayChangeObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.finish(nil, session: session) }
        }
        activationObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didActivateApplicationNotification, object: nil, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated {
                let front = NSWorkspace.shared.frontmostApplication?.processIdentifier
                if front != originalPID, front != ProcessInfo.processInfo.processIdentifier {
                    self?.finish(nil, session: session)
                }
            }
        }

        overlays = screens.map { screen in
            let panel = RegionSelectionPanel(contentRect: screen.frame, styleMask: [.borderless, .nonactivatingPanel],
                                             backing: .buffered, defer: false, screen: screen)
            panel.title = "框选截图区域"
            panel.isFloatingPanel = true
            panel.level = .screenSaver
            panel.hidesOnDeactivate = false
            panel.isOpaque = false
            panel.backgroundColor = .clear
            panel.hasShadow = false
            panel.isMovable = false
            panel.animationBehavior = .none
            panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient, .ignoresCycle]
            panel.onCancel = { [weak self] in self?.finish(nil, session: session) }

            let view = RegionSelectionView(frame: CGRect(origin: .zero, size: screen.frame.size))
            view.onSelection = { [weak self] rect in
                self?.capture(rect, screen: screen, desktopTop: desktopTop, session: session)
            }
            panel.contentView = view
            panel.initialFirstResponder = view
            panel.setFrame(screen.frame, display: false)
            return panel
        }
        for panel in overlays { panel.orderFrontRegardless() }
        let cursor = NSEvent.mouseLocation
        (overlays.first { $0.frame.contains(cursor) } ?? overlays.first)?.makeKey()
    }

    func cancel() {
        finish(nil, session: session)
    }

    private func capture(_ rect: NSRect, screen: NSScreen, desktopTop: CGFloat, session: UUID) {
        guard self.session == session, isActive, captureTask == nil, screen.frame.contains(rect) else { return }
        let ids = Set(overlays.compactMap { CGWindowID(exactly: $0.windowNumber) })
        closeOverlays()
        captureTask = Task { [weak self] in
            do {
                try await Self.waitForOverlayRemoval(ids)
                let captured = try await Self.captureImage(rect, screen: screen, desktopTop: desktopTop)
                try Task.checkCancellation()
                let preparation = Task.detached(priority: .userInitiated) {
                    try Task.checkCancellation()
                    return try OCRImage.fromCapturedImage(captured)
                }
                let prepared = try await withTaskCancellationHandler {
                    try await preparation.value
                } onCancel: {
                    preparation.cancel()
                }
                try Task.checkCancellation()
                guard let self, self.session == session else { return }
                self.captureTask = nil
                self.finish(.success(CapturedRegion(image: prepared.image, pngData: prepared.pngData, rect: rect, screen: screen)),
                            session: session)
            } catch {
                guard !Task.isCancelled, let self, self.session == session else { return }
                self.captureTask = nil
                self.finish(.failure(error is CancellationError ? Failure.captureFailed : error), session: session)
            }
        }
    }

    private func finish(_ result: Result<CapturedRegion, Error>?, session: UUID) {
        guard self.session == session, let completion else { return }
        self.completion = nil
        captureTask?.cancel()
        captureTask = nil
        if let displayChangeObserver { NotificationCenter.default.removeObserver(displayChangeObserver) }
        if let activationObserver { NSWorkspace.shared.notificationCenter.removeObserver(activationObserver) }
        displayChangeObserver = nil
        activationObserver = nil
        closeOverlays()
        completion(result)
    }

    private func closeOverlays() {
        for panel in overlays { panel.orderOut(nil) }
        overlays.removeAll()
    }

    private static func waitForOverlayRemoval(_ ids: Set<CGWindowID>) async throws {
        for _ in 0..<8 {
            try Task.checkCancellation()
            if let windows = CGWindowListCopyWindowInfo(.optionOnScreenOnly, kCGNullWindowID) as? [[String: Any]],
               !windows.contains(where: { row in
                   guard let number = row[kCGWindowNumber as String] as? CGWindowID else { return false }
                   return ids.contains(number)
               }) { return }
            try await Task.sleep(for: .milliseconds(16))
        }
        throw Failure.captureFailed
    }

    private static func captureImage(_ rect: NSRect, screen: NSScreen, desktopTop: CGFloat) async throws -> CGImage {
        guard CGPreflightScreenCaptureAccess() else { throw Failure.permissionRequired }
        let quartz = ScreenRegionGeometry.quartzRect(rect, desktopTop: desktopTop)
        do {
            if #available(macOS 15.2, *) {
                return try await SCScreenshotManager.captureImage(in: quartz)
            } else if #available(macOS 14.0, *) {
                guard let number = screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber else {
                    throw Failure.displayUnavailable
                }
                let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
                try Task.checkCancellation()
                guard let display = content.displays.first(where: { $0.displayID == number.uint32Value }) else {
                    throw Failure.displayUnavailable
                }
                let local = ScreenRegionGeometry.displayRect(rect, within: screen.frame)
                let filter = SCContentFilter(display: display, excludingWindows: [])
                let scale = CGFloat(filter.pointPixelScale)
                guard scale.isFinite, scale > 0 else { throw Failure.captureFailed }
                let configuration = SCStreamConfiguration()
                configuration.sourceRect = local
                configuration.width = Int(ceil(local.width * scale))
                configuration.height = Int(ceil(local.height * scale))
                configuration.showsCursor = false
                return try await SCScreenshotManager.captureImage(contentFilter: filter, configuration: configuration)
            } else {
                guard let image = CGWindowListCreateImage(quartz, .optionOnScreenOnly, kCGNullWindowID, .bestResolution) else {
                    throw Failure.captureFailed
                }
                return image
            }
        } catch is CancellationError {
            throw CancellationError()
        } catch let error as Failure {
            throw error
        } catch {
            throw CGPreflightScreenCaptureAccess() ? Failure.captureFailed : Failure.permissionRequired
        }
    }
}

enum ScreenRegionGeometry {
    static func selection(from first: CGPoint, to last: CGPoint, within bounds: CGRect) -> CGRect? {
        guard [first.x, first.y, last.x, last.y].allSatisfy(\.isFinite) else { return nil }
        let drag = CGRect(x: min(first.x, last.x), y: min(first.y, last.y),
                          width: abs(last.x - first.x), height: abs(last.y - first.y))
        let selected = drag.intersection(bounds)
        guard selected.width >= 3, selected.height >= 3 else { return nil }
        return selected
    }

    static func quartzRect(_ rect: CGRect, desktopTop: CGFloat) -> CGRect {
        CGRect(x: rect.minX, y: desktopTop - rect.maxY, width: rect.width, height: rect.height)
    }

    static func displayRect(_ rect: CGRect, within screen: CGRect) -> CGRect {
        CGRect(x: rect.minX - screen.minX, y: screen.maxY - rect.maxY, width: rect.width, height: rect.height)
    }
}

@MainActor
private final class RegionSelectionPanel: NSPanel {
    var onCancel: (() -> Void)?

    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }

    override func sendEvent(_ event: NSEvent) {
        if event.type == .keyDown, event.keyCode == kVK_Escape {
            onCancel?()
            return
        }
        super.sendEvent(event)
    }
}

@MainActor
private final class RegionSelectionView: NSView {
    private let instruction = NSAttributedString(string: "拖动框选 · Esc 取消", attributes: [
        .font: NSFont.systemFont(ofSize: 12, weight: .medium), .foregroundColor: NSColor.white
    ])
    private lazy var instructionSize = instruction.size()
    private var start: NSPoint?
    private var selected: NSRect?
    var onSelection: ((NSRect) -> Void)?

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        setAccessibilityElement(true)
        setAccessibilityRole(.group)
        setAccessibilityLabel("框选截图区域")
        setAccessibilityHelp("拖动框选当前显示器的截图区域。按 Escape 取消。")
    }

    required init?(coder: NSCoder) { nil }
    override var acceptsFirstResponder: Bool { true }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func resetCursorRects() {
        addCursorRect(bounds, cursor: .crosshair)
    }

    override func mouseDown(with event: NSEvent) {
        start = convert(event.locationInWindow, from: nil)
        select(nil)
    }

    override func mouseDragged(with event: NSEvent) {
        guard let start else { return }
        select(ScreenRegionGeometry.selection(from: start, to: convert(event.locationInWindow, from: nil), within: bounds))
    }

    override func mouseUp(with event: NSEvent) {
        guard start != nil else { return }
        mouseDragged(with: event)
        start = nil
        guard let selected, let window else { return }
        onSelection?(window.convertToScreen(convert(selected, to: nil)))
    }

    override func draw(_ dirtyRect: NSRect) {
        NSGraphicsContext.current?.cgContext.clear(dirtyRect)
        let shade = NSBezierPath(rect: bounds)
        if let selected { shade.appendRect(selected) }
        shade.windingRule = .evenOdd
        NSColor.black.withAlphaComponent(0.28).setFill()
        shade.fill()

        if let selected {
            let outline = NSBezierPath(rect: selected.insetBy(dx: 0.75, dy: 0.75))
            outline.lineWidth = 1.5
            NSColor.white.setStroke()
            outline.stroke()
        }

        let textSize = instructionSize
        let label = NSRect(x: bounds.midX - textSize.width / 2, y: bounds.maxY - 42 - textSize.height,
                           width: textSize.width, height: textSize.height)
        let backdrop = label.insetBy(dx: -10, dy: -6)
        if dirtyRect.intersects(backdrop) {
            NSColor.black.withAlphaComponent(0.8).setFill()
            NSBezierPath(roundedRect: backdrop, xRadius: 7, yRadius: 7).fill()
            instruction.draw(in: label)
        }
    }

    private func select(_ next: NSRect?) {
        guard next != selected else { return }
        let changed = next.map { selected?.union($0) ?? $0 } ?? selected
        selected = next
        if let changed { setNeedsDisplay(changed.insetBy(dx: -2, dy: -2).intersection(bounds)) }
    }
}
