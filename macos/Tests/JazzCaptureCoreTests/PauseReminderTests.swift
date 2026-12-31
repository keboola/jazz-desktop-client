import XCTest

@testable import JazzCaptureCore

final class PauseReminderTests: XCTestCase {
    func testIntervalDefaultsToThirtyMinutesAndZeroTurnsItOff() {
        XCTAssertEqual(PauseReminder.interval(policyMinutes: nil), 30 * 60)
        XCTAssertEqual(PauseReminder.interval(policyMinutes: 5), 5 * 60)
        XCTAssertNil(PauseReminder.interval(policyMinutes: 0))
    }

    func testDueOnlyWhenThePersonPausedACaptureThatWouldOtherwiseRun() {
        func due(
            enabled: Bool = true, mayRecord: Bool = true, capturing: Bool = false,
            paused: Bool = true, continuous: Bool = false, atLaunch: Bool = false
        ) -> Bool {
            PauseReminder.isDue(
                captureEnabled: enabled, mayRecord: mayRecord, capturing: capturing,
                pausedByUser: paused, continuous: continuous, captureAtLaunch: atLaunch)
        }
        XCTAssertTrue(due(continuous: true))
        XCTAssertTrue(due(atLaunch: true))
        XCTAssertFalse(due(), "a stop of a session started by hand is not a pause")
        XCTAssertFalse(due(paused: false, continuous: true), "the policy stopped it, not the person")
        XCTAssertFalse(due(capturing: true, continuous: true))
        XCTAssertFalse(due(enabled: false, continuous: true))
        XCTAssertFalse(due(mayRecord: false, continuous: true))
    }
}
