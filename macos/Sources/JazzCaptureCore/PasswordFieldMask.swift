import Foundation

/// The outcome of looking up password fields for one screenshot.
///
/// A failed lookup is not the same as "no password fields". The capture path must drop the
/// frame when it cannot prove the password rectangles, because an unmasked frame may contain
/// the secret.
public enum PasswordFieldLookup: Equatable, Sendable {
    /// The lookup finished. An empty list means the window has no password field.
    /// A `nil` entry means a password field was found but its rectangle could not be read.
    case found([CaptureRectangle?])
    /// The lookup errored, timed out, or could not read a password field.
    case failed
}

/// An axis-aligned rectangle in frame pixels, origin at the top-left of the frame.
public struct PixelRect: Equatable, Sendable {
    public let x: Int
    public let y: Int
    public let width: Int
    public let height: Int

    public init(x: Int, y: Int, width: Int, height: Int) {
        self.x = x
        self.y = y
        self.width = width
        self.height = height
    }
}

/// Maps password-field screen rectangles onto a captured frame and paints those pixels black.
///
/// Accessibility reports frames in points, top-left origin, y-down, including negative
/// coordinates on a display placed above or to the left of the primary. The captured image is
/// in pixels, so the conversion subtracts the capture origin and scales by
/// `frameSize / captureSize`. That scale is the Retina factor when the capture size is in points.
public enum PasswordFieldMask {
    /// Bytes per pixel of the 32-bit BGRA buffers this masker paints.
    public static let bytesPerPixel = 4

    /// Converts one password-field rectangle from screen coordinates into frame pixels.
    public static func toFramePixels(
        field: CaptureRectangle,
        capture: CaptureRectangle,
        frameWidth: Int,
        frameHeight: Int
    ) -> PixelRect? {
        guard
            frameWidth > 0,
            frameHeight > 0,
            capture.width > 0,
            capture.height > 0,
            field.width > 0,
            field.height > 0,
            isFinite(field),
            isFinite(capture)
        else { return nil }

        let scaleX = Double(frameWidth) / capture.width
        let scaleY = Double(frameHeight) / capture.height

        let left = (field.x - capture.x) * scaleX
        let top = (field.y - capture.y) * scaleY
        let right = (field.x + field.width - capture.x) * scaleX
        let bottom = (field.y + field.height - capture.y) * scaleY

        // Floor the start and ceil the end so a fractional edge still covers the whole field.
        var x0 = Int(floor(left))
        var y0 = Int(floor(top))
        var x1 = Int(ceil(right))
        var y1 = Int(ceil(bottom))

        x0 = min(max(x0, 0), frameWidth)
        y0 = min(max(y0, 0), frameHeight)
        x1 = min(max(x1, 0), frameWidth)
        y1 = min(max(y1, 0), frameHeight)

        if x1 <= x0 || y1 <= y0 { return nil }
        return PixelRect(x: x0, y: y0, width: x1 - x0, height: y1 - y0)
    }

    /// Paints every password field black, or refuses the frame when the lookup cannot be trusted.
    ///
    /// Returns `true` when `pixels` is safe to encode. Returns `false` when the caller must drop
    /// the frame. A failed lookup, a missing rectangle, or a buffer that does not match the
    /// declared size all refuse the frame.
    public static func mask(
        pixels: inout [UInt8],
        width: Int,
        height: Int,
        stride: Int,
        capture: CaptureRectangle,
        lookup: PasswordFieldLookup
    ) -> Bool {
        switch lookup {
        case .failed:
            return false
        case .found(let fields):
            guard
                width > 0,
                height > 0,
                stride >= width * bytesPerPixel,
                pixels.count >= ((height - 1) * stride) + (width * bytesPerPixel)
            else { return false }

            for field in fields {
                guard let field else { return false }
                if let rect = toFramePixels(
                    field: field,
                    capture: capture,
                    frameWidth: width,
                    frameHeight: height)
                {
                    fillBlack(pixels: &pixels, stride: stride, rect: rect)
                }
            }
            return true
        }
    }

    /// Fills `rect` with opaque black.
    public static func fillBlack(pixels: inout [UInt8], stride: Int, rect: PixelRect) {
        for y in rect.y..<(rect.y + rect.height) {
            let row = y * stride
            for x in rect.x..<(rect.x + rect.width) {
                let offset = row + (x * bytesPerPixel)
                pixels[offset] = 0
                pixels[offset + 1] = 0
                pixels[offset + 2] = 0
                pixels[offset + 3] = 255
            }
        }
    }

    private static func isFinite(_ rect: CaptureRectangle) -> Bool {
        rect.x.isFinite && rect.y.isFinite && rect.width.isFinite && rect.height.isFinite
    }
}
