import XCTest

@testable import JazzCaptureCore

final class WithdrawalGuardTests: XCTestCase {
    private func allowing() -> ConsentVerdict {
        ConsentEvaluator.evaluate(
            policy: ConsentFixtures.active(.companyWide), refusedAsTooOld: false,
            clientVersion: ConsentFixtures.currentVersion, person: .empty)
    }

    private func notAllowing() -> ConsentVerdict {
        ConsentEvaluator.evaluate(
            policy: ConsentFixtures.active(.companyWide), refusedAsTooOld: false,
            clientVersion: ConsentFixtures.currentVersion,
            person: ConsentFixtures.answered(.withdrawn, "0.3"))
    }

    func testWithoutAWithdrawalEveryVerdictPassesUnchanged() {
        var guardState = WithdrawalGuard()

        XCTAssertEqual(guardState.apply(allowing()), allowing())
        XCTAssertFalse(guardState.isPending)
    }

    func testAVerdictThatStillAllowsRecordingIsStaleAfterTheWithdrawalClick() {
        var guardState = WithdrawalGuard()
        guardState.request()

        let stale = guardState.apply(allowing())

        XCTAssertFalse(stale.mayRecord)
        XCTAssertFalse(stale.canWithdraw)
        XCTAssertEqual(stale.status, .withdrawn)
        XCTAssertTrue(guardState.isPending)
        XCTAssertFalse(guardState.apply(allowing()).mayRecord)
    }

    func testTheFirstVerdictThatDoesNotAllowRecordingEndsTheWait() {
        var guardState = WithdrawalGuard()
        guardState.request()

        let withdrawn = guardState.apply(notAllowing())

        XCTAssertEqual(withdrawn, notAllowing())
        XCTAssertFalse(guardState.isPending)
        XCTAssertTrue(guardState.apply(allowing()).mayRecord)
    }
}
