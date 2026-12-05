import AppKit
import ApplicationServices
import Carbon.HIToolbox

@MainActor
enum SelectedTextCapture {
    struct Capture: Sendable {
        let text: String
        // AppKit global screen points, with the origin at the primary display's bottom-left.
        let bounds: CGRect?
    }

    enum Failure: LocalizedError, Equatable, Sendable {
        case noSelection
        case permissionRequired
        case targetChanged
        case protectedSelection
        case selectionUnavailable
        case cancelled

        var errorDescription: String? {
            switch self {
            case .noSelection:
                return "没有读到选中的文字。请先在原应用中选中文字，也可以手动粘贴。"
            case .permissionRequired:
                return "请在「系统设置 → 隐私与安全性 → 辅助功能」允许 futools 读取选区，或手动粘贴文字。"
            case .targetChanged:
                return "原应用或输入焦点已切换。请重新选中文字，也可以手动粘贴。"
            case .protectedSelection:
                return "此处是受保护的输入框，无法读取选中的文字。"
            case .selectionUnavailable:
                return "当前应用未提供可读取的选中文字。可以先复制，再手动粘贴。"
            case .cancelled:
                return "已取消读取选中的文字。"
            }
        }
    }

    static func read(from target: NSRunningApplication?) async -> Result<String, Failure> {
        await query(from: target, includesBounds: false).map(\.text)
    }

    static func capture(from target: NSRunningApplication?) async -> Result<Capture, Failure> {
        let screens = NSScreen.screens.map(\.frame)
        let result = await query(from: target, includesBounds: true)
        let unchanged = screens == NSScreen.screens.map(\.frame)
        return result.map { selection in
            let bounds = unchanged ? selection.quartzBounds.flatMap { appKitBounds($0, screens: screens) } : nil
            return Capture(text: selection.text, bounds: bounds)
        }
    }

    private static func query(from target: NSRunningApplication?, includesBounds: Bool) async -> Result<RawCapture, Failure> {
        guard !Task.isCancelled else { return .failure(.cancelled) }
        guard let target, isFrontmost(target) else { return .failure(.targetChanged) }
        guard AXIsProcessTrusted() else { return .failure(.permissionRequired) }

        let pid = target.processIdentifier
        let query = Task.detached(priority: .userInitiated) { readSelection(pid: pid, includesBounds: includesBounds) }
        let result = await withTaskCancellationHandler {
            await query.value
        } onCancel: {
            query.cancel()
        }
        guard !Task.isCancelled else { return .failure(.cancelled) }
        guard isFrontmost(target) else { return .failure(.targetChanged) }
        return result
    }

    private static func isFrontmost(_ target: NSRunningApplication) -> Bool {
        !target.isTerminated && NSWorkspace.shared.frontmostApplication?.processIdentifier == target.processIdentifier
    }

    private typealias Attribute = (error: AXError, value: CFTypeRef?)
    private nonisolated static let webAreaRole = "AXWebArea"

    private struct RawCapture: Sendable {
        let text: String
        let quartzBounds: CGRect?
    }

    private nonisolated static func readSelection(pid: pid_t, includesBounds: Bool) -> Result<RawCapture, Failure> {
        guard !Task.isCancelled else { return .failure(.cancelled) }
        let application = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(application, 0.15)
        let focus = attribute(kAXFocusedUIElementAttribute, on: application)
        if focus.error == .noValue || focus.error == .attributeUnsupported {
            return readFocusedWebSelection(in: application, pid: pid, includesBounds: includesBounds)
        }
        guard focus.error == .success, let raw = focus.value, CFGetTypeID(raw) == AXUIElementGetTypeID() else {
            return .failure(failure(for: focus.error))
        }
        let element = raw as! AXUIElement
        var owner: pid_t = 0
        guard AXUIElementGetPid(element, &owner) == .success, owner == pid else {
            return .failure(.targetChanged)
        }
        AXUIElementSetMessagingTimeout(element, 0.15)

        var quartzBounds: CGRect?
        let inspectRange: ((AXValue) -> Void)? = includesBounds ? { range in
            quartzBounds = rectangle(kAXBoundsForRangeParameterizedAttribute, for: range, on: element)
        } : nil
        let native = selection(
            attribute: { attribute($0, on: element) },
            stringForRange: { parameterizedAttribute(kAXStringForRangeParameterizedAttribute, for: $0, on: element) },
            inspectRange: inspectRange
        )
        let result: Result<RawCapture, Failure>
        if native == .failure(.selectionUnavailable) || native == .failure(.noSelection),
           attribute(kAXRoleAttribute, on: element).value as? String == webAreaRole {
            result = readWebSelection(from: element, includesBounds: includesBounds)
        } else {
            result = native.map { RawCapture(text: $0, quartzBounds: quartzBounds) }
        }
        guard !Task.isCancelled else { return .failure(.cancelled) }
        guard case .success = result else { return result }

        let latestFocus = attribute(kAXFocusedUIElementAttribute, on: application)
        guard latestFocus.error != .apiDisabled else { return .failure(.permissionRequired) }
        guard latestFocus.error == .success, let current = latestFocus.value, CFEqual(current, element) else {
            return .failure(.targetChanged)
        }
        return result
    }

    private nonisolated static func readFocusedWebSelection(
        in application: AXUIElement, pid: pid_t, includesBounds: Bool
    ) -> Result<RawCapture, Failure> {
        let focusedWindow = attribute(kAXFocusedWindowAttribute, on: application)
        guard focusedWindow.error == .success, let raw = focusedWindow.value,
              CFGetTypeID(raw) == AXUIElementGetTypeID() else {
            return .failure(failure(for: focusedWindow.error))
        }
        let window = raw as! AXUIElement
        guard let webArea = focusedWebArea(in: window, pid: pid) else { return .failure(.selectionUnavailable) }
        let result = readWebSelection(from: webArea, includesBounds: includesBounds)
        guard case .success = result else { return result }

        let latestWindow = attribute(kAXFocusedWindowAttribute, on: application)
        guard latestWindow.error != .apiDisabled else { return .failure(.permissionRequired) }
        let latestFocus = attribute(kAXFocusedUIElementAttribute, on: application)
        guard latestFocus.error != .apiDisabled else { return .failure(.permissionRequired) }
        let isStillFocused = latestFocus.error == .noValue || latestFocus.error == .attributeUnsupported
            || latestFocus.value.map { CFEqual($0, webArea) } == true
        guard let currentWindow = latestWindow.value, CFEqual(currentWindow, window), isStillFocused,
              attribute(kAXFocusedAttribute, on: webArea).value as? Bool == true else {
            return .failure(.targetChanged)
        }
        return result
    }

    private nonisolated static func focusedWebArea(in window: AXUIElement, pid: pid_t) -> AXUIElement? {
        // Examine only containment nodes in the active window. Do not enter documents, tabs, or other windows.
        let containers = [kAXWindowRole, kAXGroupRole, kAXScrollAreaRole, kAXSplitGroupRole, kAXLayoutAreaRole]
        let maximumNodes = 28
        let deadline = ContinuousClock.now.advanced(by: .milliseconds(350))
        var queue = [window]
        var cursor = 0
        var match: AXUIElement?
        while cursor < queue.count {
            guard !Task.isCancelled, ContinuousClock.now < deadline else { return nil }
            let element = queue[cursor]
            cursor += 1
            var owner: pid_t = 0
            guard AXUIElementGetPid(element, &owner) == .success, owner == pid else { continue }
            AXUIElementSetMessagingTimeout(element, 0.075)
            let role = attribute(kAXRoleAttribute, on: element)
            if role.value as? String == webAreaRole {
                if attribute(kAXFocusedAttribute, on: element).value as? Bool == true {
                    guard match == nil else { return nil }
                    match = element
                }
            } else if let name = role.value as? String, containers.contains(name) {
                let remaining = maximumNodes - queue.count
                var children: CFArray?
                let error = AXUIElementCopyAttributeValues(element, kAXChildrenAttribute as CFString,
                                                           0, remaining + 1, &children)
                guard error == .success || error == .noValue || error == .attributeUnsupported else { return nil }
                let descendants = children as? [AXUIElement] ?? []
                guard descendants.count <= remaining else { return nil }
                queue += descendants
            }
        }
        return match
    }

    private nonisolated static func readWebSelection(from webArea: AXUIElement, includesBounds: Bool) -> Result<RawCapture, Failure> {
        guard !IsSecureEventInputEnabled() else { return .failure(.protectedSelection) }
        // Browser accessibility implementations may expose an opaque marker range for a static page selection.
        // Pass it back to the same verified element without reading the whole document or touching the clipboard.
        let marker = attribute("AXSelectedTextMarkerRange", on: webArea)
        guard marker.error == .success, let range = marker.value else {
            return .failure(marker.error == .noValue ? .noSelection : failure(for: marker.error))
        }
        let value = parameterizedAttribute("AXStringForTextMarkerRange", for: range, on: webArea)
        guard value.error == .success, let text = value.value as? String else { return .failure(failure(for: value.error)) }
        guard !text.isEmpty else { return .failure(.noSelection) }
        let bounds = includesBounds ? rectangle("AXBoundsForTextMarkerRange", for: range, on: webArea) : nil
        return .success(RawCapture(text: text, quartzBounds: bounds))
    }

    nonisolated static func selection(
        attribute: (String) -> (error: AXError, value: CFTypeRef?),
        stringForRange: (AXValue) -> (error: AXError, value: CFTypeRef?),
        inspectRange: ((AXValue) -> Void)? = nil
    ) -> Result<String, Failure> {
        let role = attribute(kAXRoleAttribute)
        guard role.error == .success, let roleName = role.value as? String else {
            return .failure(failure(for: role.error))
        }
        if roleName == kAXSecureTextFieldSubrole { return .failure(.protectedSelection) }
        let subrole = attribute(kAXSubroleAttribute)
        switch subrole.error {
        case .success:
            if subrole.value as? String == kAXSecureTextFieldSubrole {
                return .failure(.protectedSelection)
            }
        case .noValue, .attributeUnsupported:
            break
        default:
            return .failure(failure(for: subrole.error))
        }

        let selected = attribute(kAXSelectedTextAttribute)
        let selectedText = selected.value as? String
        if selected.error == .success, let selectedText, !selectedText.isEmpty {
            if let inspectRange, let range = decodedRange(attribute(kAXSelectedTextRangeAttribute)), range.length > 0 {
                inspectRange(range.value)
            }
            return .success(selectedText)
        }
        if selected.error == .apiDisabled || selected.error == .invalidUIElement {
            return .failure(failure(for: selected.error))
        }

        let selectedRange = attribute(kAXSelectedTextRangeAttribute)
        if selectedRange.error == .apiDisabled || selectedRange.error == .invalidUIElement {
            return .failure(failure(for: selectedRange.error))
        }
        guard selectedRange.error == .success, let raw = selectedRange.value,
              CFGetTypeID(raw) == AXValueGetTypeID() else {
            let noText = selected.error == .noValue || selectedText?.isEmpty == true || selectedRange.error == .noValue
            return .failure(noText ? .noSelection : .selectionUnavailable)
        }

        guard let range = decodedRange(selectedRange) else { return .failure(.selectionUnavailable) }
        guard range.length > 0 else { return .failure(.noSelection) }

        let rangeText = stringForRange(range.value)
        guard rangeText.error == .success, let text = rangeText.value as? String, !text.isEmpty else {
            return .failure(failure(for: rangeText.error))
        }
        inspectRange?(range.value)
        return .success(text)
    }

    private nonisolated static func decodedRange(_ attribute: Attribute) -> (value: AXValue, length: Int)? {
        guard attribute.error == .success, let raw = attribute.value, CFGetTypeID(raw) == AXValueGetTypeID() else {
            return nil
        }
        let value = raw as! AXValue
        var range = CFRange()
        guard AXValueGetValue(value, .cfRange, &range),
              range.location >= 0, range.length >= 0, range.length <= Int.max - range.location else { return nil }
        return (value, range.length)
    }

    private nonisolated static func rectangle(_ name: String, for parameter: CFTypeRef, on element: AXUIElement) -> CGRect? {
        let attribute = parameterizedAttribute(name, for: parameter, on: element)
        guard attribute.error == .success, let raw = attribute.value, CFGetTypeID(raw) == AXValueGetTypeID() else {
            return nil
        }
        var rect = CGRect.zero
        return AXValueGetValue(raw as! AXValue, .cgRect, &rect) ? rect : nil
    }

    nonisolated static func appKitBounds(_ rect: CGRect, screens: [CGRect]) -> CGRect? {
        guard let primary = screens.first, !rect.isNull, !rect.isInfinite,
              rect.origin.x.isFinite, rect.origin.y.isFinite, rect.size.width.isFinite, rect.size.height.isFinite,
              rect.size.width > 0, rect.size.height > 0, rect.maxX.isFinite, rect.maxY.isFinite else {
            return nil
        }
        let y = primary.maxY - rect.maxY
        guard y.isFinite else { return nil }
        let converted = CGRect(x: rect.minX, y: y, width: rect.width, height: rect.height)
        guard screens.contains(where: { !$0.intersection(converted).isEmpty }) else { return nil }
        return converted
    }

    private nonisolated static func parameterizedAttribute(
        _ name: String, for parameter: CFTypeRef, on element: AXUIElement
    ) -> Attribute {
        guard !Task.isCancelled else { return (.failure, nil) }
        var value: CFTypeRef?
        let error = AXUIElementCopyParameterizedAttributeValue(element, name as CFString, parameter, &value)
        return (error, value)
    }

    private nonisolated static func attribute(_ name: String, on element: AXUIElement) -> Attribute {
        guard !Task.isCancelled else { return (.failure, nil) }
        var value: CFTypeRef?
        let error = AXUIElementCopyAttributeValue(element, name as CFString, &value)
        return (error, value)
    }

    private nonisolated static func failure(for error: AXError) -> Failure {
        switch error {
        case .apiDisabled: return .permissionRequired
        case .invalidUIElement: return .targetChanged
        default: return .selectionUnavailable
        }
    }
}
