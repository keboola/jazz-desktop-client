import XCTest

@testable import JazzCaptureCore

/// Pins the password-field mask: screen rectangles become black pixels, and a lookup that
/// cannot be trusted drops the frame.
final class PasswordFieldMaskTests: XCTestCase {
    private let window = CaptureRectangle(x: 100, y: 50, width: 200, height: 100)

    func testAFieldInsideTheWindowMapsToLocalPixels() {
        let rect = PasswordFieldMask.toFramePixels(
            field: CaptureRectangle(x: 120, y: 70, width: 40, height: 20),
            capture: window,
            frameWidth: 200,
            frameHeight: 100)
        XCTAssertEqual(rect, PixelRect(x: 20, y: 20, width: 40, height: 20))
    }

    func testRetinaScaleDoublesThePixelRectangle() {
        // Window is 200x100 points; the frame is 400x200 pixels, so every edge doubles.
        let rect = PasswordFieldMask.toFramePixels(
            field: CaptureRectangle(x: 120, y: 70, width: 40, height: 20),
            capture: window,
            frameWidth: 400,
            frameHeight: 200)
        XCTAssertEqual(rect, PixelRect(x: 40, y: 40, width: 80, height: 40))
    }

    func testADisplayLeftOfThePrimaryKeepsNegativeScreenOrigins() {
        let capture = CaptureRectangle(x: -1920, y: 0, width: 800, height: 600)
        let rect = PasswordFieldMask.toFramePixels(
            field: CaptureRectangle(x: -1900, y: 40, width: 100, height: 24),
            capture: capture,
            frameWidth: 800,
            frameHeight: 600)
        XCTAssertEqual(rect, PixelRect(x: 20, y: 40, width: 100, height: 24))
    }

    func testAFieldClippedByTheWindowEdgeStaysInsideTheFrame() {
        let rect = PasswordFieldMask.toFramePixels(
            field: CaptureRectangle(x: 280, y: 70, width: 40, height: 20),
            capture: window,
            frameWidth: 200,
            frameHeight: 100)
        XCTAssertEqual(rect, PixelRect(x: 180, y: 20, width: 20, height: 20))
    }

    func testMaskingPaintsTheFieldBlackAndLeavesTheRest() {
        var pixels = whiteFrame(width: 8, height: 4)
        let lookup = PasswordFieldLookup.found([
            CaptureRectangle(x: 2, y: 1, width: 3, height: 2)
        ])
        XCTAssertTrue(
            PasswordFieldMask.mask(
                pixels: &pixels,
                width: 8,
                height: 4,
                stride: 32,
                capture: CaptureRectangle(x: 0, y: 0, width: 8, height: 4),
                lookup: lookup))
        XCTAssertTrue(isBlack(pixels, width: 8, x: 2, y: 1))
        XCTAssertTrue(isBlack(pixels, width: 8, x: 4, y: 2))
        XCTAssertFalse(isBlack(pixels, width: 8, x: 0, y: 0))
        XCTAssertFalse(isBlack(pixels, width: 8, x: 7, y: 3))
    }

    func testAFailedLookupRefusesTheFrame() {
        var pixels = whiteFrame(width: 4, height: 4)
        let original = pixels
        XCTAssertFalse(
            PasswordFieldMask.mask(
                pixels: &pixels,
                width: 4,
                height: 4,
                stride: 16,
                capture: CaptureRectangle(x: 0, y: 0, width: 4, height: 4),
                lookup: .failed))
        XCTAssertEqual(pixels, original)
    }

    func testAPasswordFieldWithoutBoundsRefusesTheFrame() {
        var pixels = whiteFrame(width: 4, height: 4)
        XCTAssertFalse(
            PasswordFieldMask.mask(
                pixels: &pixels,
                width: 4,
                height: 4,
                stride: 16,
                capture: CaptureRectangle(x: 0, y: 0, width: 4, height: 4),
                lookup: .found([nil])))
    }

    func testAnEmptyLookupLeavesTheFrameUnchanged() {
        var pixels = whiteFrame(width: 4, height: 4)
        let original = pixels
        XCTAssertTrue(
            PasswordFieldMask.mask(
                pixels: &pixels,
                width: 4,
                height: 4,
                stride: 16,
                capture: CaptureRectangle(x: 0, y: 0, width: 4, height: 4),
                lookup: .found([])))
        XCTAssertEqual(pixels, original)
    }

    private func whiteFrame(width: Int, height: Int) -> [UInt8] {
        [UInt8](repeating: 255, count: width * height * 4)
    }

    private func isBlack(_ pixels: [UInt8], width: Int, x: Int, y: Int) -> Bool {
        let offset = ((y * width) + x) * 4
        return pixels[offset] == 0 && pixels[offset + 1] == 0 && pixels[offset + 2] == 0
    }
}
