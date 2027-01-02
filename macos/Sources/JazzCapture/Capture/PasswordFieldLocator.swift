import Foundation
import JazzCaptureCore

/// Finds password fields for one screenshot. Production uses Accessibility; tests use a fake.
protocol PasswordFieldLocating {
    func findPasswordFields(bundleID: String?) -> PasswordFieldLookup
}

/// Applies a password-field lookup to a BGRA frame before the frame is encoded.
enum ScreenshotPasswordProtection {
    /// Masks password fields in `pixels`, or returns false so the caller drops the frame.
    static func protect(
        pixels: inout [UInt8],
        width: Int,
        height: Int,
        stride: Int,
        capture: CaptureRectangle,
        bundleID: String?,
        locator: PasswordFieldLocating
    ) -> Bool {
        let lookup = locator.findPasswordFields(bundleID: bundleID)
        return PasswordFieldMask.mask(
            pixels: &pixels,
            width: width,
            height: height,
            stride: stride,
            capture: capture,
            lookup: lookup)
    }
}
