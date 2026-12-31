import XCTest

@testable import JazzCaptureCore

/// Mirrors windows/Tests/JazzCaptureCoreTests/VoiceConsentTests.cs.
final class VoiceConsentTests: XCTestCase {
    func testPromptsOnlyUntilTheUserRecordsALastingChoice() {
        let fresh = VoiceConsentState()
        XCTAssertTrue(VoiceConsent.shouldPrompt(fresh))
        XCTAssertFalse(VoiceConsent.recordWithoutPrompt(fresh))

        let legacyOn = VoiceConsentState(narrationEnabled: true)
        XCTAssertTrue(VoiceConsent.shouldPrompt(legacyOn))
        XCTAssertFalse(VoiceConsent.recordWithoutPrompt(legacyOn))

        let once = VoiceConsent.afterPrompt(fresh, record: true, dontAskAgain: false)
        XCTAssertEqual(once, fresh, "an answer without Don't ask again is not stored")

        let always = VoiceConsent.afterPrompt(fresh, record: true, dontAskAgain: true)
        XCTAssertFalse(VoiceConsent.shouldPrompt(always))
        XCTAssertTrue(VoiceConsent.recordWithoutPrompt(always))

        let never = VoiceConsent.afterPrompt(fresh, record: false, dontAskAgain: true)
        XCTAssertFalse(VoiceConsent.shouldPrompt(never))
        XCTAssertFalse(VoiceConsent.recordWithoutPrompt(never))
    }

    func testEnablingVoiceInSettingsAsksAgainOnTheNextLabel() {
        let off = VoiceConsent.afterSettingsToggle(VoiceConsentState(), enabled: false)
        XCTAssertFalse(VoiceConsent.shouldPrompt(off))
        XCTAssertFalse(VoiceConsent.recordWithoutPrompt(off))

        let on = VoiceConsent.afterSettingsToggle(off, enabled: true)
        XCTAssertTrue(VoiceConsent.shouldPrompt(on))
        XCTAssertFalse(VoiceConsent.recordWithoutPrompt(on))
    }

    func testANewerPolicyEpochStartsAskingAgain() {
        let declined = VoiceConsent.afterPrompt(VoiceConsentState(), record: false, dontAskAgain: true)
        let reset = VoiceConsent.afterPolicyEpoch(declined, epoch: 2)
        XCTAssertEqual(reset.epoch, 2)
        XCTAssertTrue(VoiceConsent.shouldPrompt(reset))
        XCTAssertEqual(VoiceConsent.afterPolicyEpoch(reset, epoch: 2), reset)
        XCTAssertEqual(VoiceConsent.afterPolicyEpoch(reset, epoch: 1), reset)
    }

    func testNarrationOffEndsOnlyALabelWhoseMicrophoneRecords() {
        let cases: [(Bool, Bool, Bool, Bool)] = [
            (false, true, true, true),
            (true, true, true, false),
            (false, false, true, false),
            (false, true, false, false),
        ]
        for (captureNarration, capturing, recording, ends) in cases {
            XCTAssertEqual(
                VoiceConsent.policyEndsNarratedLabel(
                    captureNarration: captureNarration, capturing: capturing,
                    narrationRecording: recording),
                ends)
        }
    }
}
