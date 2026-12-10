import XCTest

@testable import JazzCaptureCore

final class LabelEndStateTests: XCTestCase {
    func testTrimsTheAnswer() {
        XCTAssertEqual(
            LabelEndState.sanitize("  All orders are booked.\n"), "All orders are booked.")
    }

    func testBlankOrMissingAnswerMeansSkipped() {
        XCTAssertNil(LabelEndState.sanitize(nil))
        XCTAssertNil(LabelEndState.sanitize(""))
        XCTAssertNil(LabelEndState.sanitize(" \n\t "))
    }

    func testLongAnswerIsBoundedToTheContractLimit() throws {
        let text = try XCTUnwrap(LabelEndState.sanitize(String(repeating: "x", count: 5000)))
        XCTAssertEqual(text.unicodeScalars.count, LabelEndState.maxLength)
        XCTAssertTrue(text.hasSuffix(LabelEndState.truncationSuffix))
    }

    func testCutNeverSplitsACharacter() throws {
        // Each flag is two code points; an odd budget must drop the whole last flag.
        let text = try XCTUnwrap(LabelEndState.sanitize(String(repeating: "🇨🇿", count: 600)))
        XCTAssertLessThanOrEqual(text.unicodeScalars.count, LabelEndState.maxLength)
        XCTAssertEqual(text.dropLast().count, 499)
    }

    func testEndStateIsOnTheEventPayloadOnlyWhenSet() throws {
        let withEndState = ActivityEvent(
            sessionId: "s", eventId: "e", timestamp: "2026-07-22T09:00:00.000Z",
            eventType: EventType.labelEnd.rawValue, url: "app://session",
            labelId: "l", label: "Book orders", labelEndState: "Orders are booked.")
        let encoded = try JSONSerialization.jsonObject(
            with: JSONEncoder().encode(withEndState)) as? [String: Any]
        XCTAssertEqual(encoded?["labelEndState"] as? String, "Orders are booked.")

        var skipped = withEndState
        skipped.labelEndState = nil
        let encodedSkipped = try JSONSerialization.jsonObject(
            with: JSONEncoder().encode(skipped)) as? [String: Any]
        XCTAssertNil(encodedSkipped?["labelEndState"])
    }
}
