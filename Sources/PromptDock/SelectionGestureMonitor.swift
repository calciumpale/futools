import AppKit
import Carbon.HIToolbox

@MainActor
final class SelectionGestureMonitor {
    var onSelection: ((NSRunningApplication, NSPoint) -> Void)?
    var onDismiss: (() -> Void)?
    var isPointInsideToolbar: ((NSPoint) -> Bool)?

    private struct Press {
        let application: NSRunningApplication
        let origin: NSPoint
        let clickCount: Int
        var dragged = false
    }

    private static let dragThreshold: CGFloat = 6
    private static let mouseDown: NSEvent.EventTypeMask = [.leftMouseDown, .rightMouseDown, .otherMouseDown]
    private let activationNotifications = NSWorkspace.shared.notificationCenter
    private var activationObserver: NSObjectProtocol?
    private var eventMonitors: [Any] = []
    private var press: Press?

    deinit {
        eventMonitors.forEach(NSEvent.removeMonitor)
        if let activationObserver { activationNotifications.removeObserver(activationObserver) }
    }

    func start() {
        guard activationObserver == nil else { return }
        activationObserver = activationNotifications.addObserver(
            forName: NSWorkspace.didActivateApplicationNotification, object: nil, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.dismiss() }
        }

        let pointerEvents = Self.mouseDown.union([.leftMouseUp, .leftMouseDragged, .scrollWheel])
        if let monitor = NSEvent.addGlobalMonitorForEvents(matching: pointerEvents, handler: { [weak self] event in
            MainActor.assumeIsolated {
                self?.handleGlobalPointer(event, at: Self.screenPoint(for: event), target: NSWorkspace.shared.frontmostApplication)
            }
        }) {
            eventMonitors.append(monitor)
        }

        // Global key monitoring depends on Accessibility. Keep pointer monitoring independent of it.
        if let monitor = NSEvent.addGlobalMonitorForEvents(matching: .keyDown, handler: { [weak self] event in
            MainActor.assumeIsolated {
                self?.handleGlobalKey(event, at: NSEvent.mouseLocation, target: NSWorkspace.shared.frontmostApplication)
            }
        }) {
            eventMonitors.append(monitor)
        }

        let localEvents = Self.mouseDown.union([.leftMouseUp, .keyDown, .scrollWheel])
        if let monitor = NSEvent.addLocalMonitorForEvents(matching: localEvents, handler: { [weak self] event in
            MainActor.assumeIsolated { self?.handleLocal(event) }
            return event
        }) {
            eventMonitors.append(monitor)
        }
    }

    func stop() {
        eventMonitors.forEach(NSEvent.removeMonitor)
        eventMonitors = []
        if let activationObserver { activationNotifications.removeObserver(activationObserver) }
        activationObserver = nil
        press = nil
    }

    private func handleGlobalPointer(_ event: NSEvent, at point: NSPoint, target: @autoclosure () -> NSRunningApplication?) {
        switch event.type {
        case .leftMouseDown:
            press = nil
            guard isPointInsideToolbar?(point) != true else { return }
            if let application = Self.externalApplication(target()) {
                press = Press(application: application, origin: point, clickCount: Self.clickCount(for: event))
            }
            onDismiss?()
        case .leftMouseDragged:
            if let origin = press?.origin, Self.movedEnough(from: origin, to: point) { press?.dragged = true }
        case .leftMouseUp:
            guard let press else { return }
            self.press = nil
            guard press.application.processIdentifier == Self.externalApplication(target())?.processIdentifier else { return }
            let clickCount = max(press.clickCount, Self.clickCount(for: event))
            if press.dragged || Self.movedEnough(from: press.origin, to: point) || (2...3).contains(clickCount) {
                onSelection?(press.application, point)
            }
        case .rightMouseDown, .otherMouseDown, .scrollWheel:
            if isPointInsideToolbar?(point) != true { dismiss() }
        default:
            break
        }
    }

    private func handleGlobalKey(_ event: NSEvent, at point: NSPoint, target: @autoclosure () -> NSRunningApplication?) {
        let application = Self.isSelectionKey(event) ? Self.externalApplication(target()) : nil
        dismiss()
        if let application { onSelection?(application, point) }
    }

    private func handleLocal(_ event: NSEvent) {
        press = nil
        if event.type == .keyDown || (event.type != .leftMouseUp && isPointInsideToolbar?(Self.screenPoint(for: event)) != true) {
            onDismiss?()
        }
    }

    private func dismiss() {
        press = nil
        onDismiss?()
    }

    private static func externalApplication(_ application: NSRunningApplication?) -> NSRunningApplication? {
        guard let application, application.processIdentifier != ProcessInfo.processInfo.processIdentifier,
              !application.isTerminated else { return nil }
        return application
    }

    private static func screenPoint(for event: NSEvent) -> NSPoint {
        if event.type == .scrollWheel { return NSEvent.mouseLocation }
        return event.window?.convertPoint(toScreen: event.locationInWindow) ?? event.locationInWindow
    }

    private static func movedEnough(from start: NSPoint, to end: NSPoint) -> Bool {
        let dx = end.x - start.x
        let dy = end.y - start.y
        return dx * dx + dy * dy >= Self.dragThreshold * Self.dragThreshold
    }

    private static func clickCount(for event: NSEvent) -> Int {
        max(event.clickCount, Int(event.cgEvent?.getIntegerValueField(.mouseEventClickState) ?? 0))
    }

    private static func isSelectionKey(_ event: NSEvent) -> Bool {
        let flags = event.modifierFlags
        switch Int(event.keyCode) {
        case kVK_LeftArrow, kVK_RightArrow, kVK_UpArrow, kVK_DownArrow, kVK_Home, kVK_End, kVK_PageUp, kVK_PageDown:
            return flags.contains(.shift)
        default:
            guard flags.contains(.command), flags.intersection([.shift, .option, .control]).isEmpty else { return false }
            return event.charactersIgnoringModifiers?.lowercased() == "a"
        }
    }
}
