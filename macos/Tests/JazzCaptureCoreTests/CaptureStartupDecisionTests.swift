import XCTest

@testable import JazzCaptureCore

final class CaptureStartupDecisionTests: XCTestCase {
    func testStartsOnlyAfterEveryStartupSafetyCondition() {
        let cases: [(Bool, Bool, Bool, Bool, Bool, Bool)] = [
            (true, true, true, true, false, true),
            (false, true, true, true, false, false),
            (true, false, true, true, false, false),
            (true, true, false, true, false, false),
            (true, true, true, false, false, false),
            (true, true, true, true, true, false),
        ]
        for (owns, initialized, recovered, enabled, paused, expected) in cases {
            XCTAssertEqual(
                CaptureStartupDecision.shouldStart(
                    ownsSingleInstance: owns, initializationSucceeded: initialized,
                    recoveryCompleted: recovered, captureAtLaunchEnabled: enabled,
                    captureAtLaunchPaused: paused),
                expected)
        }
    }

    func testCredentialsAndLoginRegistrationAreNotDecisionInputs() {
        // The small signature is the policy: neither a device credential nor a login item can
        // stand in for consent to capture.
        XCTAssertFalse(CaptureStartupDecision.shouldStart(
            ownsSingleInstance: true, initializationSucceeded: true, recoveryCompleted: true,
            captureAtLaunchEnabled: false, captureAtLaunchPaused: false))
    }
}
