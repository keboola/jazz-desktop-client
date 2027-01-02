import AppKit
import ApplicationServices
import CoreGraphics
import Foundation
import JazzCaptureCore

/// Finds secure text fields that can appear in one captured frame.
enum AccessibilityPasswordFields {
    /// Bound the walk so a hung tree cannot hold the screenshot budget open.
    private static let budget: TimeInterval = 1.5

    /// Window capture: walk every Accessibility window of the captured application.
    /// The captured window is not always the focused window, so a focused-only walk can miss it.
    static func lookupWindow(bundleID: String?) -> PasswordFieldLookup {
        guard
            let bundleID,
            let app = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID).first
        else { return .failed }

        let deadline = Date().addingTimeInterval(budget)
        var fields: [CaptureRectangle?] = []
        guard collectWindows(of: app.processIdentifier, intersecting: nil, deadline: deadline, into: &fields)
        else { return .failed }
        return .found(fields)
    }

    /// Display fallback: walk on-screen windows of every visible application except the ones
    /// ScreenCaptureKit already excluded. A password field in another app would otherwise stay
    /// in the frame.
    static func lookupDisplay(
        capture: CaptureRectangle,
        excludedBundleIDs: Set<String>
    ) -> PasswordFieldLookup {
        guard
            let info = CGWindowListCopyWindowInfo([.optionOnScreenOnly], kCGNullWindowID)
                as? [[String: Any]]
        else { return .failed }

        var pids = Set<pid_t>()
        for window in info {
            guard
                let pidNumber = window[kCGWindowOwnerPID as String] as? Int,
                let boundsDict = window[kCGWindowBounds as String] as? NSDictionary,
                let rect = CGRect(dictionaryRepresentation: boundsDict)
            else { return .failed }
            let pid = pid_t(pidNumber)
            let captureRect = CGRect(
                x: capture.x, y: capture.y, width: capture.width, height: capture.height)
            if rect.intersects(captureRect) {
                pids.insert(pid)
            }
        }

        let deadline = Date().addingTimeInterval(budget)
        var fields: [CaptureRectangle?] = []
        for pid in pids {
            if Date() > deadline { return .failed }
            if let bundleID = NSRunningApplication(processIdentifier: pid)?.bundleIdentifier,
                excludedBundleIDs.contains(bundleID)
            {
                continue
            }
            guard
                collectWindows(
                    of: pid, intersecting: capture, deadline: deadline, into: &fields)
            else { return .failed }
        }
        return .found(fields)
    }

    /// Walks the application's Accessibility windows. A missing window list fails closed.
    private static func collectWindows(
        of pid: pid_t,
        intersecting capture: CaptureRectangle?,
        deadline: Date,
        into fields: inout [CaptureRectangle?]
    ) -> Bool {
        let root = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(root, 0.3)
        guard
            let windows = Accessibility.copyAttr(root, kAXWindowsAttribute as String) as? [AXUIElement]
        else { return false }

        for window in windows {
            if Date() > deadline { return false }
            AXUIElementSetMessagingTimeout(window, 0.3)
            if let capture, let frame = Accessibility.frame(of: window) {
                let windowRect = CaptureRectangle(
                    x: Double(frame.origin.x),
                    y: Double(frame.origin.y),
                    width: Double(frame.size.width),
                    height: Double(frame.size.height))
                if !intersects(windowRect, capture) { continue }
            }
            if !collect(window, deadline: deadline, into: &fields) {
                return false
            }
        }
        return true
    }

    /// Iterative walk. Returns false on timeout or an AX error other than a missing children
    /// attribute. Depth is not capped: a browser tree can be deeper than the click-path search.
    private static func collect(
        _ root: AXUIElement,
        deadline: Date,
        into fields: inout [CaptureRectangle?]
    ) -> Bool {
        var stack = [root]
        while let element = stack.popLast() {
            if Date() > deadline { return false }

            if isSecure(element) {
                if let frame = Accessibility.frame(of: element) {
                    fields.append(
                        CaptureRectangle(
                            x: Double(frame.origin.x),
                            y: Double(frame.origin.y),
                            width: Double(frame.size.width),
                            height: Double(frame.size.height)))
                } else {
                    fields.append(nil)
                }
            }

            var childrenRef: CFTypeRef?
            let status = AXUIElementCopyAttributeValue(
                element, kAXChildrenAttribute as CFString, &childrenRef)
            if status == .attributeUnsupported || status == .noValue {
                continue
            }
            if status != .success {
                return false
            }
            guard let children = childrenRef as? [AXUIElement] else { return false }
            stack.append(contentsOf: children)
        }
        return true
    }

    private static func isSecure(_ element: AXUIElement) -> Bool {
        let role = Accessibility.stringAttr(element, kAXRoleAttribute as String)
        let subrole = Accessibility.stringAttr(element, kAXSubroleAttribute as String)
        return role == "AXSecureTextField" || subrole == "AXSecureTextField"
    }

    private static func intersects(_ a: CaptureRectangle, _ b: CaptureRectangle) -> Bool {
        a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height
    }
}

/// Production locator used by the screenshot path.
struct AccessibilityPasswordFieldLocator: PasswordFieldLocating {
    func findPasswordFields(bundleID: String?) -> PasswordFieldLookup {
        AccessibilityPasswordFields.lookupWindow(bundleID: bundleID)
    }
}
