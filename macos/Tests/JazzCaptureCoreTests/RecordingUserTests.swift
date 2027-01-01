import XCTest

@testable import JazzCaptureCore

final class RecordingUserTests: XCTestCase {
    func testEmailModeKeepsTheRealNamesAndNeverCreatesAnId() {
        let labels = RecordingUser.resolve(
            user: "jan@example.com", host: "mac-1", mode: .email,
            anonymousId: { XCTFail("no ID in email mode"); return "" })
        XCTAssertEqual(labels, RecordingLabels(user: "jan@example.com", host: "mac-1"))
    }

    func testAnonymousModeReplacesUserAndHostWithTheId() {
        let labels = RecordingUser.resolve(
            user: "jan@example.com", host: "mac-1", mode: .anonymous, anonymousId: { "a-x" })
        XCTAssertEqual(labels, RecordingLabels(user: "a-x", host: "a-x", anonymous: true))
    }

    func testIdsAreRandomAndWellFormed() {
        let first = AnonymousRecordingId.create()
        let second = AnonymousRecordingId.create()
        XCTAssertNotEqual(first, second)
        XCTAssertTrue(AnonymousRecordingId.isValid(first), first)
        XCTAssertEqual(first.count, 28)
        XCTAssertFalse(AnonymousRecordingId.isValid(nil))
        XCTAssertFalse(AnonymousRecordingId.isValid("a-" + String(repeating: "b", count: 26)))
        XCTAssertFalse(AnonymousRecordingId.isValid(first.uppercased()))
    }

    func testBase32MatchesTheWindowsEncoding() {
        XCTAssertEqual(AnonymousRecordingId.base32([UInt8](repeating: 0, count: 16)), String(repeating: "a", count: 26))
        // RFC 4648 "foobar" = MZXW6YTBOI, lower-cased.
        XCTAssertEqual(AnonymousRecordingId.base32(Array("foobar".utf8)), "mzxw6ytboi")
    }
}
