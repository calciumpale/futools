import AppKit
import SwiftUI

@MainActor
final class SelectionQuickToolbar {
    var onTranslate: (() -> Void)?
    var onSearch: (() -> Void)?

    private var panel: SelectionQuickPanel?
    var isVisible: Bool { panel?.isVisible == true }

    func contains(_ point: NSPoint) -> Bool {
        guard let panel, panel.isVisible else { return false }
        return panel.frame.contains(point)
    }

    func show(near bounds: NSRect?, pointer: NSPoint) {
        let screens = NSScreen.screens
        let pointerScreen = screens.first { $0.frame.contains(pointer) }
        let screen: NSScreen?
        if let bounds, let pointerScreen, pointerScreen.frame.intersects(bounds) {
            screen = pointerScreen
        } else if let bounds {
            screen = screens.filter { $0.frame.intersects(bounds) }.max {
                Self.area($0.frame.intersection(bounds)) < Self.area($1.frame.intersection(bounds))
            } ?? pointerScreen ?? NSScreen.main
        } else {
            screen = pointerScreen ?? NSScreen.main
        }
        guard let screen else { return }
        let frame = Self.placement(near: bounds, pointer: pointer, in: screen.visibleFrame)
        let panel = self.panel ?? makePanel(frame: frame)
        self.panel = panel
        panel.setFrame(frame, display: panel.isVisible)
        DockWindowMotion.present(panel) { panel.orderFrontRegardless() }
        panel.invalidateShadow()
    }

    func dismiss() {
        if let panel { DockWindowMotion.hide(panel) }
    }

    private func makePanel(frame: NSRect) -> SelectionQuickPanel {
        let panel = SelectionQuickPanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel],
                                        backing: .buffered, defer: false)
        panel.title = "选中文字快捷操作"
        panel.isFloatingPanel = true
        panel.level = .floating
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.hidesOnDeactivate = false
        panel.becomesKeyOnlyIfNeeded = true
        panel.isExcludedFromWindowsMenu = true
        panel.isMovable = false
        panel.animationBehavior = .none
        panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient, .ignoresCycle]
        let host = SelectionQuickHostingView(rootView: SelectionQuickToolbarView(
            onTranslate: { [weak self] in self?.onTranslate?() },
            onSearch: { [weak self] in self?.onSearch?() }
        ))
        host.sizingOptions = []
        panel.contentView = host
        return panel
    }

    static func placement(near bounds: NSRect?, pointer: NSPoint, in visibleFrame: NSRect) -> NSRect {
        let edgeX = min(8, visibleFrame.width / 4)
        let edgeY = min(8, visibleFrame.height / 4)
        let area = visibleFrame.insetBy(dx: edgeX, dy: edgeY)
        let width = min(150, area.width)
        let height = min(37, area.height)
        let visibleSelection = bounds?.intersection(visibleFrame)
        let selection = visibleSelection.flatMap { $0.isEmpty ? nil : $0 }
        let anchor = selection.map {
            NSPoint(x: min(max(pointer.x, $0.minX), $0.maxX), y: min(max(pointer.y, $0.minY), $0.maxY))
        } ?? pointer
        let x = min(max(anchor.x - width / 2, area.minX), area.maxX - width)
        let y = min(max(anchor.y - height / 2, area.minY), area.maxY - height)
        let target = selection ?? NSRect(origin: pointer, size: .zero)

        func frame(_ x: CGFloat, _ y: CGFloat) -> NSRect { NSRect(x: x, y: y, width: width, height: height) }

        for gap in [CGFloat(7), 0] {
            let candidates = [
                frame(x, target.maxY + gap),
                frame(x, target.minY - height - gap),
                frame(target.maxX + gap, y),
                frame(target.minX - width - gap, y)
            ]
            if let first = candidates.first(where: area.contains) { return first }
        }

        // A selection covering most of a display can leave no full-width opening.
        let directions = [
            frame(x, area.maxY - height), frame(x, area.minY),
            frame(area.maxX - width, y), frame(area.minX, y),
            frame(area.maxX - width, area.maxY - height), frame(area.minX, area.maxY - height),
            frame(area.maxX - width, area.minY), frame(area.minX, area.minY)
        ]
        return directions.min {
            let first = Self.area($0.intersection(target))
            let second = Self.area($1.intersection(target))
            if first != second { return first < second }
            return hypot($0.midX - anchor.x, $0.midY - anchor.y) < hypot($1.midX - anchor.x, $1.midY - anchor.y)
        } ?? directions[0]
    }

    private static func area(_ rect: NSRect) -> CGFloat { rect.width * rect.height }
}

@MainActor
private final class SelectionQuickPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

@MainActor
private final class SelectionQuickHostingView: NSHostingView<SelectionQuickToolbarView> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

private struct SelectionQuickToolbarView: View {
    let onTranslate: () -> Void
    let onSearch: () -> Void

    @Environment(\.colorScheme) private var scheme
    private var colors: DockColors { DockColors(dark: scheme == .dark) }

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 10, style: .continuous)
        HStack(spacing: 4) {
            action("翻译", symbol: "globe", emphasized: true, perform: onTranslate)
                .help("用 DeepSeek 翻译选中文字")
            action("搜索", symbol: "magnifyingglass", perform: onSearch)
                .help("用 DeepSeek 联网搜索选中文字")
        }
        .padding(4)
        .background(colors.background, in: shape)
        .overlay { shape.strokeBorder(colors.outline).allowsHitTesting(false) }
    }

    private func action(_ title: String, symbol: String, emphasized: Bool = false,
                        perform: @escaping () -> Void) -> some View {
        Button(action: perform) {
            Label(title, systemImage: symbol)
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(emphasized ? colors.accent : colors.ink)
                .lineLimit(1)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(emphasized ? colors.selection : colors.control, in: RoundedRectangle(cornerRadius: 7))
                .contentShape(Rectangle())
        }
        .buttonStyle(DockPressStyle())
        .accessibilityLabel(title)
    }
}
