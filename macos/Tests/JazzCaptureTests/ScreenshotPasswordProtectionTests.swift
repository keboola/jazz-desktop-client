import CoreGraphics
import XCTest

@testable import JazzCapture
@testable import JazzCaptureCore

/// Fail-closed password masking, driven by a fake locator so the test does not need Accessibility.
final class ScreenshotPasswordProtectionTests: XCTestCase {
    func testAFakeLocatorMasksTheReportedField() {
        var pixels = whiteFrame(width: 8, height: 4)
        let locator = FakePasswordFieldLocator(
            lookup: .found([CaptureRectangle(x: 2, y: 1, width: 3, height: 2)]))
        XCTAssertTrue(
            ScreenshotPasswordProtection.protect(
                pixels: &pixels,
                width: 8,
                height: 4,
                stride: 32,
                capture: CaptureRectangle(x: 0, y: 0, width: 8, height: 4),
                bundleID: "com.example.app",
                locator: locator))
        XCTAssertEqual(locator.calls, 1)
        XCTAssertTrue(isBlack(pixels, width: 8, x: 2, y: 1))
        XCTAssertFalse(isBlack(pixels, width: 8, x: 0, y: 0))
    }

    func testAFailedLookupDropsTheFrame() {
        var pixels = whiteFrame(width: 4, height: 4)
        let locator = FakePasswordFieldLocator(lookup: .failed)
        XCTAssertFalse(
            ScreenshotPasswordProtection.protect(
                pixels: &pixels,
                width: 4,
                height: 4,
                stride: 16,
                capture: CaptureRectangle(x: 0, y: 0, width: 4, height: 4),
                bundleID: "com.example.app",
                locator: locator))
    }

    func testMaskPasswordFieldsPaintsTheFakeFieldOnTheImage() {
        let image = whiteImage(width: 8, height: 4)
        let locator = FakePasswordFieldLocator(
            lookup: .found([CaptureRectangle(x: 2, y: 1, width: 3, height: 2)]))
        let masked = ScreenCapture.maskPasswordFields(
            image,
            capture: CaptureRectangle(x: 0, y: 0, width: 8, height: 4),
            bundleID: "com.example.app",
            locator: locator)
        XCTAssertNotNil(masked)
        XCTAssertTrue(isBlack(masked!, x: 2, yFromTop: 1))
        XCTAssertFalse(isBlack(masked!, x: 0, yFromTop: 0))
    }

    func testMaskPasswordFieldsDropsTheFrameWhenLookupFails() {
        let image = whiteImage(width: 4, height: 4)
        let locator = FakePasswordFieldLocator(lookup: .failed)
        XCTAssertNil(
            ScreenCapture.maskPasswordFields(
                image,
                capture: CaptureRectangle(x: 0, y: 0, width: 4, height: 4),
                bundleID: "com.example.app",
                locator: locator))
    }

    func testALocatorTimeoutDropsTheFrame() {
        var pixels = whiteFrame(width: 4, height: 4)
        let locator = FakePasswordFieldLocator(lookup: .failed)
        XCTAssertFalse(
            ScreenshotPasswordProtection.protect(
                pixels: &pixels,
                width: 4,
                height: 4,
                stride: 16,
                capture: CaptureRectangle(x: 0, y: 0, width: 4, height: 4),
                bundleID: nil,
                locator: locator))
        XCTAssertNil(locator.lastBundleID)
    }

    private func whiteFrame(width: Int, height: Int) -> [UInt8] {
        [UInt8](repeating: 255, count: width * height * 4)
    }

    private func isBlack(_ pixels: [UInt8], width: Int, x: Int, y: Int) -> Bool {
        let offset = ((y * width) + x) * 4
        return pixels[offset] == 0 && pixels[offset + 1] == 0 && pixels[offset + 2] == 0
    }

    private func whiteImage(width: Int, height: Int) -> CGImage {
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        let ctx = CGContext(
            data: nil,
            width: width,
            height: height,
            bitsPerComponent: 8,
            bytesPerRow: 0,
            space: colorSpace,
            bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
        ctx.setFillColor(gray: 1, alpha: 1)
        ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
        return ctx.makeImage()!
    }

    private func isBlack(_ image: CGImage, x: Int, yFromTop: Int) -> Bool {
        guard
            let data = image.dataProvider?.data,
            let ptr = CFDataGetBytePtr(data)
        else { return false }
        let bytesPerPixel = image.bitsPerPixel / 8
        let y = image.height - 1 - yFromTop
        let offset = (y * image.bytesPerRow) + (x * bytesPerPixel)
        return ptr[offset] == 0 && ptr[offset + 1] == 0 && ptr[offset + 2] == 0
    }
}

private final class FakePasswordFieldLocator: PasswordFieldLocating {
    private let lookup: PasswordFieldLookup
    private(set) var calls = 0
    private(set) var lastBundleID: String?

    init(lookup: PasswordFieldLookup) {
        self.lookup = lookup
    }

    func findPasswordFields(bundleID: String?) -> PasswordFieldLookup {
        calls += 1
        lastBundleID = bundleID
        return lookup
    }
}
