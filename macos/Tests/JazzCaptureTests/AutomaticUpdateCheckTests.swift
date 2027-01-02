import Foundation
import XCTest

@testable import JazzCapture
@testable import JazzCaptureCore

final class AutomaticUpdateCheckTests: XCTestCase {
    private let release = UpdateCheck.AvailableRelease(
        version: "9.9.9",
        tagName: "v9.9.9",
        htmlURL: URL(string: "https://github.com/keboola/jazz-desktop-client/releases/tag/v9.9.9")!,
        packageURL: URL(
            string:
                "https://github.com/keboola/jazz-desktop-client/releases/download/v9.9.9/JazzCapture-9.9.9-macos-unsigned.pkg"
        )!,
        sha256: String(repeating: "a", count: 64),
        size: 12,
        unsigned: true)

    func testWhenAutomaticUpdatesAreOffNothingIsCheckedDownloadedOrInstalled() async {
        var checks = 0
        var applies = 0
        let gate = AutomaticUpdateCheck(
            autoUpdateAllowed: { false },
            check: {
                checks += 1
                return self.release
            },
            announceAndApply: { _ in applies += 1 })

        await gate.run()

        XCTAssertEqual(checks, 0)
        XCTAssertEqual(applies, 0)
    }

    func testWhenAutomaticUpdatesAreOnANewReleaseIsApplied() async {
        var applied: [UpdateCheck.AvailableRelease] = []
        let gate = AutomaticUpdateCheck(
            autoUpdateAllowed: { true },
            check: { self.release },
            announceAndApply: { applied.append($0) })

        await gate.run()

        XCTAssertEqual(applied, [release])
    }

    func testWhenThereIsNoNewReleaseNothingIsApplied() async {
        var applies = 0
        let gate = AutomaticUpdateCheck(
            autoUpdateAllowed: { true },
            check: { nil },
            announceAndApply: { _ in applies += 1 })

        await gate.run()

        XCTAssertEqual(applies, 0)
    }

    func testAPolicyThatTurnsUpdatesOffDuringTheCheckStopsTheInstall() async {
        var allowed = true
        var applies = 0
        let gate = AutomaticUpdateCheck(
            autoUpdateAllowed: { allowed },
            check: {
                allowed = false
                return self.release
            },
            announceAndApply: { _ in applies += 1 })

        await gate.run()

        XCTAssertEqual(applies, 0)
    }
}
