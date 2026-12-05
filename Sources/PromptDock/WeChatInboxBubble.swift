import AppKit
import SwiftUI

@MainActor
final class WeChatInboxBubble {
    private static let displayDuration: Duration = .seconds(5)
    private static let margin: CGFloat = 8
    private static let preferredWidth: CGFloat = 264

    private var panel: NSPanel?
    private var hideTask: Task<Void, Never>?

    deinit { hideTask?.cancel() }

    func show(title: String, detail: String, from button: NSStatusBarButton?, avoiding occupied: NSRect? = nil) {
        guard let placement = Self.placement(from: button) else {
            dismiss()
            return
        }

        let visible = placement.screen.visibleFrame
        let width = min(Self.preferredWidth, visible.width - 2 * Self.margin)
        guard width > 0 else {
            dismiss()
            return
        }
        let host = NSHostingView(rootView: WeChatInboxReceipt(title: title, detail: detail, width: width))
        let size = NSSize(width: width, height: ceil(host.fittingSize.height))
        guard let frame = Self.frame(for: size, visible: visible, anchor: placement.anchor) else {
            dismiss()
            return
        }

        hideTask?.cancel()
        let panel = self.panel ?? Self.makePanel()
        self.panel = panel
        host.sizingOptions = []
        panel.contentView = host
        panel.setFrame(occupied.map { Self.avoid($0, from: frame, in: visible) } ?? frame, display: panel.isVisible)
        DockWindowMotion.present(panel) {
            if !panel.isVisible { panel.orderFrontRegardless() }
        }
        hideTask = Task { @MainActor [weak self, weak panel] in
            do { try await Task.sleep(for: Self.displayDuration) } catch { return }
            guard let self, let panel, self.panel === panel else { return }
            self.hideTask = nil
            DockWindowMotion.close(panel) { [weak self, weak panel] in
                guard let self, let panel, self.panel === panel else { return }
                self.panel = nil
            }
        }
    }

    func dismiss() {
        hideTask?.cancel()
        hideTask = nil
        if let panel { DockWindowMotion.hide(panel) }
        panel = nil
    }

    func avoid(_ occupied: NSRect) {
        guard let panel, let screen = panel.screen else { return }
        let frame = Self.avoid(occupied, from: panel.frame, in: screen.visibleFrame)
        if frame != panel.frame { panel.setFrame(frame, display: panel.isVisible) }
    }

    private static func avoid(_ occupied: NSRect, from frame: NSRect, in visible: NSRect) -> NSRect {
        guard frame.intersects(occupied) else { return frame }
        let left = frame.offsetBy(dx: occupied.minX - margin - frame.maxX, dy: 0)
        let right = frame.offsetBy(dx: occupied.maxX + margin - frame.minX, dy: 0)
        let below = frame.offsetBy(dx: 0, dy: occupied.minY - margin - frame.maxY)
        return [left, right, below].first(where: visible.insetBy(dx: margin, dy: margin).contains) ?? frame
    }

    private static func placement(from button: NSStatusBarButton?) -> (screen: NSScreen, anchor: NSRect?)? {
        if let button, !button.isHiddenOrHasHiddenAncestor, let window = button.window, window.isVisible {
            let anchor = window.convertToScreen(button.convert(button.bounds, to: nil))
            if !anchor.isEmpty, let screen = NSScreen.screens.first(where: { $0.frame.intersects(anchor) }) {
                return (screen, anchor)
            }
        }
        guard let screen = NSScreen.main ?? NSScreen.screens.first else { return nil }
        return (screen, nil)
    }

    private static func frame(for size: NSSize, visible: NSRect, anchor: NSRect?) -> NSRect? {
        let available = visible.insetBy(dx: margin, dy: margin)
        let top = min(available.maxY, (anchor?.minY ?? visible.maxY) - margin)
        let rightAligned = available.maxX - size.width
        let preferredLeft = anchor.map { $0.midX - size.width / 2 } ?? rightAligned
        guard size.width > 0, size.height > 0, size.width <= available.width,
              top - size.height >= available.minY else { return nil }
        let left = min(max(available.minX, preferredLeft), rightAligned)
        return NSRect(x: left, y: top - size.height, width: size.width, height: size.height)
    }

    private static func makePanel() -> NSPanel {
        let panel = NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.title = "微信收件回执"
        panel.level = .floating
        panel.hidesOnDeactivate = false
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.ignoresMouseEvents = true
        panel.animationBehavior = .none
        panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient, .ignoresCycle]
        return panel
    }
}

private struct WeChatInboxReceipt: View {
    let title: String
    let detail: String
    let width: CGFloat

    @Environment(\.colorScheme) private var scheme

    var body: some View {
        let colors = DockColors(dark: scheme == .dark)
        return HStack(alignment: .top, spacing: 9) {
            Image(systemName: "tray.and.arrow.down")
                .font(.system(size: 15, weight: .medium))
                .foregroundStyle(colors.accent)
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 3) {
                Text(verbatim: title)
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(colors.ink)
                    .lineLimit(1)
                if !detail.isEmpty {
                    Text(verbatim: detail)
                        .font(.system(size: 12))
                        .foregroundStyle(colors.secondary)
                        .lineLimit(2)
                }
            }
            .fixedSize(horizontal: false, vertical: true)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 10)
        .frame(width: width, alignment: .leading)
        .background(colors.surface, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .accessibilityElement(children: .combine)
    }
}
