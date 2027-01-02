import XCTest

@testable import JazzCaptureCore

final class ConsentEvaluatorTests: XCTestCase {
    private typealias F = ConsentFixtures

    override func setUp() {
        super.setUp()
        UiText.locale = Locale(identifier: "en")
    }

    private func evaluate(
        _ policy: DevicePolicy?, _ person: PersonConsentState = .empty, tooOld: Bool = false
    ) -> ConsentVerdict {
        ConsentEvaluator.evaluate(
            policy: policy, refusedAsTooOld: tooOld, clientVersion: F.currentVersion, person: person)
    }

    func testNoPolicyAndNoCacheMeansNoRecording() {
        let verdict = evaluate(nil)

        XCTAssertFalse(verdict.mayRecord)
        XCTAssertEqual(verdict.status, .notSetUp)
        XCTAssertEqual(verdict.statusText, "Not set up")
    }

    func testAwaitingAdminFirstRunSaysSetupNotFinished() {
        let policy = DevicePolicy(
            status: DevicePolicy.statusAwaitingAdminFirstRun, refreshSeconds: 300,
            minClientVersion: nil, mode: nil, consent: nil)

        let verdict = evaluate(policy)

        XCTAssertFalse(verdict.mayRecord)
        XCTAssertEqual(verdict.statusText, "Setup not finished")
    }

    func testActivePolicyWithoutModeOrConsentRecordsNothing() {
        XCTAssertFalse(evaluate(DevicePolicy(
            status: "active", refreshSeconds: 300, minClientVersion: nil, mode: nil, consent: nil)
        ).mayRecord)
        XCTAssertFalse(evaluate(DevicePolicy(
            status: "active", refreshSeconds: 300, minClientVersion: nil, mode: .session,
            consent: nil)
        ).mayRecord)
    }

    func testOlderClientRecordsNothingAndSaysSo() {
        let verdict = evaluate(
            F.active(.companyWide, minClientVersion: "0.28.0"), F.answered(.agreed, "0.3"))

        XCTAssertFalse(verdict.mayRecord)
        XCTAssertEqual(verdict.statusText, "Update required")
    }

    func testServerAnswer426RecordsNothingEvenWithoutPolicy() {
        XCTAssertEqual(evaluate(nil, tooOld: true).status, .updateRequired)
        XCTAssertFalse(evaluate(F.active(.companyWide), tooOld: true).mayRecord)
    }

    func testPerPersonNeverAnsweredAsksAndDoesNotRecord() {
        let verdict = evaluate(F.active(.perPerson))

        XCTAssertFalse(verdict.mayRecord)
        XCTAssertEqual(verdict.prompt, .ask)
        XCTAssertNotNil(verdict.offeredText)
    }

    func testPerPersonAgreedToCurrentVersionRecords() {
        let verdict = evaluate(F.active(.perPerson), F.answered(.agreed, "0.3"))

        XCTAssertTrue(verdict.mayRecord)
        XCTAssertEqual(verdict.prompt, ConsentPrompt.none)
        XCTAssertTrue(verdict.canWithdraw)
    }

    func testNewTextVersionAsksAgainOnlyAPersonWhoAgreed() {
        let policy = F.active(.perPerson, text: F.text("0.4"))

        let agreed = evaluate(policy, F.answered(.agreed, "0.3"))
        let declined = evaluate(policy, F.answered(.declined, "0.3"))
        let withdrawn = evaluate(policy, F.answered(.withdrawn, "0.3"))

        XCTAssertEqual(agreed.prompt, .reask)
        XCTAssertFalse(agreed.mayRecord)
        XCTAssertEqual(declined.prompt, ConsentPrompt.none)
        XCTAssertFalse(declined.mayRecord)
        XCTAssertEqual(withdrawn.prompt, ConsentPrompt.none)
        XCTAssertFalse(withdrawn.mayRecord)
    }

    func testAHashMismatchShowsAnErrorAndRecordsNothing() {
        let verdict = evaluate(F.active(.perPerson, text: F.brokenHash("0.3")))

        XCTAssertEqual(verdict.status, .textError)
        XCTAssertFalse(verdict.mayRecord)
        XCTAssertEqual(verdict.prompt, ConsentPrompt.none)
        XCTAssertNil(verdict.offeredText)
    }

    func testPerPersonWithoutServedTextRecordsNothing() {
        let policy = DevicePolicy(
            status: "active", refreshSeconds: 300, minClientVersion: nil, mode: .session,
            consent: ConsentSettings(policy: .perPerson, text: nil, notice: nil, modeNotice: nil))

        XCTAssertEqual(evaluate(policy, F.answered(.agreed, "0.3")).status, .textError)
    }

    func testCompanyWideRecordsWithoutPrompt() {
        let verdict = evaluate(F.active(.companyWide))

        XCTAssertTrue(verdict.mayRecord)
        XCTAssertEqual(verdict.prompt, ConsentPrompt.none)
        XCTAssertEqual(verdict.notice, ConsentNotice.none)
        XCTAssertTrue(verdict.canWithdraw)
    }

    func testCompanyWideShowsTheNoticeOnceAndStillRecords() {
        let notice = F.text("1", "# Jazz records your work")
        let policy = F.active(.companyWide, notice: notice)

        let first = evaluate(policy)
        var seen = PersonConsentState.empty
        seen.companyNoticeVersion = "1"
        let later = evaluate(policy, seen)

        XCTAssertTrue(first.mayRecord)
        XCTAssertEqual(first.notice, .companyWide)
        XCTAssertEqual(first.noticeText, notice)
        XCTAssertEqual(later.notice, ConsentNotice.none)
    }

    func testANoticeThatFailsItsHashStopsRecording() {
        let verdict = evaluate(F.active(.companyWide, notice: F.brokenHash("1")))

        XCTAssertEqual(verdict.status, .textError)
        XCTAssertFalse(verdict.mayRecord)
    }

    func testAPersonalDeclineOrWithdrawalBeatsCompanyWideConsent() {
        for decision in [ConsentDecision.declined, .withdrawn] {
            let verdict = evaluate(F.active(.companyWide), F.answered(decision, "0.3"))

            XCTAssertFalse(verdict.mayRecord)
            XCTAssertFalse(verdict.canWithdraw)
            XCTAssertTrue(verdict.canGiveConsent)
            XCTAssertNotNil(verdict.offeredText)
        }
    }

    func testGiveConsentAgainIsNotOfferedWhenTheTextFailsItsHash() {
        let verdict = evaluate(
            F.active(.perPerson, text: F.brokenHash("0.3")), F.answered(.withdrawn, "0.3"))

        XCTAssertFalse(verdict.canGiveConsent)
        XCTAssertNil(verdict.offeredText)
    }

    func testACaptureModeChangeNeverChangesConsentOrAsksAgain() {
        let person = F.answered(.agreed, "0.3")

        let continuous = evaluate(F.active(.perPerson, mode: .continuous), person)
        let session = evaluate(
            F.active(.perPerson, text: F.text("0.3", "# Session variant"), mode: .session), person)

        XCTAssertTrue(continuous.mayRecord)
        XCTAssertTrue(session.mayRecord)
        XCTAssertEqual(session.prompt, ConsentPrompt.none)
        XCTAssertEqual(session.mode, .session)
    }

    func testTheModeNoticeIsShownOncePerNoticeVersionAndMode() {
        let modeNotice = F.text("1", "The mode changed.")
        let person = F.answered(.agreed, "0.3")
        let continuous = F.active(.perPerson, modeNotice: modeNotice, mode: .continuous)
        let session = F.active(.perPerson, modeNotice: modeNotice, mode: .session)

        let unseen = evaluate(continuous, person)
        var seen = person
        seen.modeNoticeMarker = ConsentEvaluator.modeNoticeMarker(modeNotice, mode: .continuous)

        XCTAssertEqual(unseen.notice, .modeChange)
        XCTAssertTrue(unseen.mayRecord)
        XCTAssertEqual(evaluate(continuous, seen).notice, ConsentNotice.none)
        XCTAssertEqual(evaluate(session, seen).notice, .modeChange)
    }

    func testNoModeNoticeIsShownToAPersonWhoIsNotRecording() {
        let modeNotice = F.text("1", "The mode changed.")

        let declined = evaluate(
            F.active(.perPerson, modeNotice: modeNotice), F.answered(.declined, "0.3"))
        let waiting = evaluate(F.active(.perPerson, modeNotice: modeNotice))

        XCTAssertEqual(declined.notice, ConsentNotice.none)
        XCTAssertEqual(waiting.notice, ConsentNotice.none)
    }
}
