import AppKit
import ApplicationServices
import Foundation
import JazzCaptureCore

/// Walks the Accessibility tree of one application and returns secure text field frames.
enum AccessibilityPasswordFields {
    /// Bound the walk so a hung or huge tree cannot hold the screenshot budget open.
    private static let maxDepth = 80
    private static let budget: TimeInterval = 1.5

    static func lookup(bundleID: String?) -> PasswordFieldLookup {
        guard
            let bundleID,
            let app = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID).first
        else { return .failed }

        let root = AXUIElementCreateApplication(app.processIdentifier)
        AXUIElementSetMessagingTimeout(root, 0.3)
        var fields: [CaptureRectangle?] = []
        let deadline = Date().addingTimeInterval(budget)
        guard collect(root, depth: 0, deadline: deadline, into: &fields) else {
            return .failed
        }
        return .found(fields)
    }

    /// Returns false when the walk cannot finish honestly: timeout, depth cap, or an AX error
    /// other than a missing children attribute.
    private static func collect(
        _ element: AXUIElement,
        depth: Int,
        deadline: Date,
        into fields: inout [CaptureRectangle?]
    ) -> Bool {
        if Date() > deadline { return false }
        if depth > maxDepth { return false }

        if isSecure(element) {
            if let frame = Accessibility.frame(of: element) {
                fields.append(
                    CaptureRectangle(
                        x: Double(frame.origin.x),
                        y: Double(frame.origin.y),
                        width: Double(frame.size.width),
                        height: Double(frame.size.height)))
            } else {
                // A secure field with no rectangle cannot be painted. Fail closed.
                fields.append(nil)
            }
        }

        var childrenRef: CFTypeRef?
        let status = AXUIElementCopyAttributeValue(
            element, kAXChildrenAttribute as CFString, &childrenRef)
        if status == .attributeUnsupported || status == .noValue {
            return true
        }
        if status != .success {
            return false
        }
        guard let children = childrenRef as? [AXUIElement] else { return false }
        for child in children {
            if !collect(child, depth: depth + 1, deadline: deadline, into: &fields) {
                return false
            }
        }
        return true
    }

    private static func isSecure(_ element: AXUIElement) -> Bool {
        Accessibility.stringAttr(element, kAXSubroleAttribute as String) == "AXSecureTextField"
    }
}

/// Production locator used by the screenshot path.
struct AccessibilityPasswordFieldLocator: PasswordFieldLocating {
    func findPasswordFields(bundleID: String?) -> PasswordFieldLookup {
        AccessibilityPasswordFields.lookup(bundleID: bundleID)
    }
}
