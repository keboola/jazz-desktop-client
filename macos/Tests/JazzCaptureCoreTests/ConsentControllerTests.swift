import XCTest

@testable import JazzCaptureCore

final class ConsentControllerTests: XCTestCase {
    private typealias F = ConsentFixtures

    private var storage = FakeConsentStorage()
    private var transport = FakeConsentTransport()
    private var recorder = VerdictRecorder()
    private let now = Date(timeIntervalSince1970: 1_795_428_000)  // 2026-11-23T10:00:00Z

    override func setUp() {
        super.setUp()
        UiText.locale = Locale(identifier: "en")
        storage = FakeConsentStorage()
        transport = FakeConsentTransport()
        recorder = VerdictRecorder()
    }

    private func create() async -> ConsentController {
        let now = now
        let recorder = recorder
        let controller = ConsentController(
            transport: transport, storage: storage, clientVersion: F.currentVersion,
            clock: { now }, publish: { recorder.append($0) })
        await controller.load()
        return controller
    }

    private func servePolicy(
        _ kind: ConsentPolicyKind, text: ServedText? = nil, notice: ServedText? = nil,
        modeNotice: ServedText? = nil, mode: String = "continuous"
    ) {
        var consent: [String: Any] = [
            "policy": kind == .perPerson ? "per_person" : "company_wide",
            "key": "entra_tid_oid",
            "text": F.servedObject(text ?? F.text("0.3")),
            "reask": ["onTextVersion": "agreed_only"],
        ]
        if let notice { consent["notice"] = F.servedObject(notice) }
        if let modeNotice { consent["modeNotice"] = F.servedObject(modeNotice) }
        transport.fetch = .ok(json: F.policyJSON(consent, mode: mode), etag: nil)
    }

    private func agree(_ controller: ConsentController) async -> ConsentActionOutcome {
        let current = await controller.current
        return await controller.agree(
            shown: current.offeredText ?? F.text("none"), shownMode: current.mode ?? .continuous)
    }

    private func acknowledge(_ controller: ConsentController, _ kind: ConsentNotice) async {
        let current = await controller.current
        await controller.acknowledgeNotice(
            kind, shownText: current.noticeText ?? F.text("none"),
            shownMode: current.mode ?? .continuous)
    }

    func testNothingIsRecordedBeforeThePolicyArrives() async {
        let controller = await create()
        let first = await controller.current
        XCTAssertEqual(first.status, .notSetUp)

        await controller.refresh()

        let current = await controller.current
        XCTAssertEqual(current.status, .notSetUp)
        XCTAssertFalse(current.mayRecord)
    }

    func testPerPersonStaysOffUntilThePersonAgreesAndNothingIsPostedBefore() async {
        servePolicy(.perPerson)
        let controller = await create()

        await controller.refresh()
        await controller.refresh()

        let current = await controller.current
        XCTAssertEqual(current.prompt, .ask)
        XCTAssertFalse(current.mayRecord)
        XCTAssertTrue(transport.posts.isEmpty)
    }

    func testAgreeingPostsTheVersionTheHashAndTheModeThenRecords() async {
        let text = F.text("0.3")
        servePolicy(.perPerson, text: text)
        let controller = await create()
        await controller.refresh()

        let outcome = await agree(controller)

        XCTAssertEqual(outcome, .done)
        XCTAssertEqual(
            transport.posts,
            [DecisionPost(
                decision: .agreed, textVersion: "0.3", textHash: text.sha256,
                captureMode: "continuous")])
        let mayRecord = await controller.current.mayRecord
        XCTAssertTrue(mayRecord)
    }

    func testARefusedOrUnreachableServerLeavesTheAgreeingPersonNotRecording() async {
        servePolicy(.perPerson)
        let controller = await create()
        await controller.refresh()

        transport.nextPost = .refused
        let refused = await agree(controller)
        XCTAssertEqual(refused, .refused)
        transport.nextPost = .unavailable
        let unavailable = await agree(controller)
        XCTAssertEqual(unavailable, .unavailable)

        let current = await controller.current
        XCTAssertFalse(current.mayRecord)
        XCTAssertEqual(current.prompt, .ask)
    }

    func testAgreeIsNotAvailableWhenNothingIsOffered() async {
        servePolicy(.companyWide)
        let controller = await create()
        await controller.refresh()

        let outcome = await agree(controller)

        XCTAssertEqual(outcome, .notAvailable)
        XCTAssertTrue(transport.posts.isEmpty)
    }

    func testCompanyWideNeverPostsAgreedOnItsOwn() async {
        servePolicy(.companyWide, notice: F.text("1", "# Jazz records your work"))
        let controller = await create()

        await controller.refresh()
        await acknowledge(controller, .companyWide)
        await controller.refresh()

        let mayRecord = await controller.current.mayRecord
        XCTAssertTrue(mayRecord)
        XCTAssertTrue(transport.posts.isEmpty)
    }

    func testTheCompanyWideNoticeIsShownOnceAndSurvivesARestart() async {
        servePolicy(.companyWide, notice: F.text("1", "# Jazz records your work"))
        let controller = await create()
        await controller.refresh()
        let shown = await controller.current.notice
        XCTAssertEqual(shown, .companyWide)

        await acknowledge(controller, .companyWide)
        let restarted = await create()

        let notice = await controller.current.notice
        let restartedCurrent = await restarted.current
        XCTAssertEqual(notice, ConsentNotice.none)
        XCTAssertEqual(restartedCurrent.notice, ConsentNotice.none)
        XCTAssertTrue(restartedCurrent.mayRecord)
    }

    func testWithdrawingStopsRecordingBeforeTheServerAnswersAndPostsWithdrawn() async {
        servePolicy(.companyWide)
        let controller = await create()
        await controller.refresh()

        transport.nextPost = .unavailable
        _ = await controller.withdraw()

        let current = await controller.current
        XCTAssertFalse(current.mayRecord)
        XCTAssertEqual(current.status, .withdrawn)
        XCTAssertEqual(transport.posts.map(\.decision), [.withdrawn])
    }

    func testAWithdrawalThatCouldNotBePostedIsPostedAgainOnTheNextRefresh() async {
        servePolicy(.perPerson)
        let controller = await create()
        await controller.refresh()
        _ = await agree(controller)
        transport.nextPost = .unavailable
        _ = await controller.withdraw()
        transport.posts = []

        transport.nextPost = .accepted
        await controller.refresh()
        await controller.refresh()

        XCTAssertEqual(transport.posts.map(\.decision), [.withdrawn])
        let mayRecord = await controller.current.mayRecord
        XCTAssertFalse(mayRecord)
    }

    func testAWithdrawnPersonIsNotAskedAgainAfterANewTextVersionAndCanGiveConsentAgain() async {
        servePolicy(.perPerson, text: F.text("0.3"))
        let controller = await create()
        await controller.refresh()
        _ = await agree(controller)
        _ = await controller.withdraw()

        servePolicy(.perPerson, text: F.text("0.4"))
        await controller.refresh()

        let current = await controller.current
        XCTAssertEqual(current.prompt, ConsentPrompt.none)
        XCTAssertTrue(current.canGiveConsent)
        XCTAssertFalse(current.mayRecord)

        transport.posts = []
        let outcome = await agree(controller)
        XCTAssertEqual(outcome, .done)
        XCTAssertEqual(transport.posts.map(\.textVersion), ["0.4"])
        let mayRecord = await controller.current.mayRecord
        XCTAssertTrue(mayRecord)
    }

    func testAgreedPersonIsAskedAgainAfterANewTextVersion() async {
        servePolicy(.perPerson, text: F.text("0.3"))
        let controller = await create()
        await controller.refresh()
        _ = await agree(controller)

        servePolicy(.perPerson, text: F.text("0.4"))
        await controller.refresh()

        let current = await controller.current
        XCTAssertEqual(current.prompt, .reask)
        XCTAssertFalse(current.mayRecord)
    }

    func testADeclineSurvivesARestartAndIsNotAskedAgain() async {
        servePolicy(.perPerson)
        let controller = await create()
        await controller.refresh()
        _ = await controller.decline()
        transport.fetch = .unavailable

        let restarted = await create()
        await restarted.refresh()

        let current = await restarted.current
        XCTAssertEqual(current.status, .declined)
        XCTAssertEqual(current.prompt, ConsentPrompt.none)
        XCTAssertEqual(transport.posts.map(\.decision), [.declined])
    }

    func testAnAgreementSurvivesARestartAndAnOfflineStartUsesTheCachedPolicy() async {
        servePolicy(.perPerson)
        let controller = await create()
        await controller.refresh()
        _ = await agree(controller)
        transport.fetch = .unavailable
        transport.identity = nil

        let restarted = await create()

        let current = await restarted.current
        XCTAssertTrue(current.mayRecord)
        XCTAssertEqual(current.status, .agreed)
    }

    func testOfflineWithNoCachedPolicyRecordsNothing() async {
        transport.fetch = .unavailable
        let controller = await create()

        await controller.refresh()

        let mayRecord = await controller.current.mayRecord
        XCTAssertFalse(mayRecord)
    }

    func testAnInvalidPolicyDoesNotReplaceTheCachedOne() async {
        servePolicy(.companyWide)
        let controller = await create()
        await controller.refresh()
        transport.fetch = .ok(json: "<html>proxy error</html>", etag: nil)

        await controller.refresh()

        let mayRecord = await controller.current.mayRecord
        XCTAssertTrue(mayRecord)
    }

    func testASecondPersonOnTheSameComputerGetsTheirOwnPrompt() async {
        servePolicy(.perPerson)
        let first = await create()
        await first.refresh()
        _ = await agree(first)

        transport.identity = ConsentIdentity.forLocalUser("PDvorak")
        let second = await create()
        await second.refresh()

        let current = await second.current
        XCTAssertEqual(current.prompt, .ask)
        XCTAssertFalse(current.mayRecord)
    }

    func testServerAnswer426StopsRecordingAndAFetchedPolicyClearsIt() async {
        servePolicy(.companyWide)
        let controller = await create()
        await controller.refresh()

        transport.fetch = .clientTooOld
        await controller.refresh()
        let tooOld = await controller.current
        XCTAssertEqual(tooOld.status, .updateRequired)
        XCTAssertFalse(tooOld.mayRecord)

        servePolicy(.companyWide)
        await controller.refresh()
        let mayRecord = await controller.current.mayRecord
        XCTAssertTrue(mayRecord)
    }

    func testAPolicyThatAwaitsTheAdminSaysSetupNotFinished() async {
        transport.fetch = .ok(
            json: F.policyJSON([:], status: "awaiting_admin_first_run", mode: ""), etag: nil)
        let controller = await create()

        await controller.refresh()

        let current = await controller.current
        XCTAssertEqual(current.statusText, "Setup not finished")
        XCTAssertFalse(current.mayRecord)
    }

    func testAHashMismatchPostsNothingAndOffersNothing() async {
        let broken = F.brokenHash("0.3")
        transport.fetch = .ok(
            json: F.policyJSON([
                "policy": "per_person", "key": "entra_tid_oid", "text": F.servedObject(broken),
            ]),
            etag: nil)
        let controller = await create()
        await controller.refresh()

        let outcome = await agree(controller)

        let status = await controller.current.status
        XCTAssertEqual(status, .textError)
        XCTAssertEqual(outcome, .notAvailable)
        XCTAssertTrue(transport.posts.isEmpty)
    }

    func testTheRefreshIntervalFollowsTheServedValue() async {
        servePolicy(.companyWide)
        let controller = await create()
        let before = await controller.refreshInterval
        XCTAssertEqual(before, 300)

        await controller.refresh()

        let after = await controller.refreshInterval
        XCTAssertEqual(after, 120)
    }

    func testAModeChangeDoesNotAskAndShowsTheModeNoticeOnce() async {
        let modeNotice = F.text("1", "The mode changed.")
        servePolicy(.perPerson, modeNotice: modeNotice, mode: "continuous")
        let controller = await create()
        await controller.refresh()
        _ = await agree(controller)
        let afterAgree = await controller.current.notice
        XCTAssertEqual(afterAgree, ConsentNotice.none)

        servePolicy(.perPerson, modeNotice: modeNotice, mode: "session")
        transport.posts = []
        await controller.refresh()

        let changed = await controller.current
        XCTAssertTrue(changed.mayRecord)
        XCTAssertEqual(changed.prompt, ConsentPrompt.none)
        XCTAssertEqual(changed.notice, .modeChange)

        await acknowledge(controller, .modeChange)
        await controller.refresh()

        let notice = await controller.current.notice
        XCTAssertEqual(notice, ConsentNotice.none)
        XCTAssertTrue(transport.posts.isEmpty)
    }

    func testTheEtagIsSentAfterAFetchAndANotModifiedAnswerKeepsThePolicy() async {
        servePolicy(.companyWide)
        if case .ok(let json, _) = transport.fetch {
            transport.fetch = .ok(json: json, etag: "\"4-abc\"")
        }
        let controller = await create()
        await controller.refresh()

        transport.fetch = .notModified
        await controller.refresh()

        XCTAssertEqual(transport.ifNoneMatch, [nil, "\"4-abc\""])
        let mayRecord = await controller.current.mayRecord
        XCTAssertTrue(mayRecord)
        XCTAssertEqual(ConsentLedger.parse(storage.ledger).policyETag, "\"4-abc\"")
    }

    func testTheCachedPolicyHoldsNoFilesTokenOrStreamUrl() async throws {
        servePolicy(.companyWide)
        guard case .ok(var json, _) = transport.fetch else { return XCTFail("no policy") }
        json.removeLast()
        json += ",\"streamUrl\":\"https://stream.example/secret\",\"filesToken\":{\"tokenId\":\"t\","
            + "\"token\":\"secret\",\"expiresAt\":\"2026-11-23T11:00:00Z\"}}"
        transport.fetch = .ok(json: json, etag: nil)
        let controller = await create()

        await controller.refresh()

        let mayRecord = await controller.current.mayRecord
        XCTAssertTrue(mayRecord)
        let cached = try XCTUnwrap(storage.policy)
        XCTAssertFalse(cached.contains("secret"))
        XCTAssertNotNil(DevicePolicy.parse(cached))
    }

    func testAnAgreementIsNotRecordedWhenTheTextChangedAfterThePersonSawIt() async throws {
        servePolicy(.perPerson, text: F.text("0.3"))
        let controller = await create()
        await controller.refresh()
        let offer = await controller.current.offeredText
        let shown = try XCTUnwrap(offer)
        servePolicy(.perPerson, text: F.text("0.4"))
        await controller.refresh()

        let outcome = await controller.agree(shown: shown, shownMode: .continuous)

        XCTAssertEqual(outcome, .offerChanged)
        XCTAssertTrue(transport.posts.isEmpty)
        let current = await controller.current
        XCTAssertFalse(current.mayRecord)
        XCTAssertEqual(current.offeredText?.version, "0.4")
        let again = await agree(controller)
        XCTAssertEqual(again, .done)
        XCTAssertEqual(transport.posts.map(\.textVersion), ["0.4"])
    }

    func testAnAgreementIsNotRecordedWhenOnlyTheBodyOrTheModeChanged() async throws {
        servePolicy(.perPerson, text: F.text("0.3", "# Continuous variant"), mode: "continuous")
        let controller = await create()
        await controller.refresh()
        let offer = await controller.current.offeredText
        let shown = try XCTUnwrap(offer)

        servePolicy(.perPerson, text: F.text("0.3", "# Session variant"), mode: "session")
        await controller.refresh()
        let bodyChanged = await controller.agree(shown: shown, shownMode: .continuous)
        XCTAssertEqual(bodyChanged, .offerChanged)

        servePolicy(.perPerson, text: F.text("0.3", "# Continuous variant"), mode: "session")
        await controller.refresh()
        let modeChanged = await controller.agree(shown: shown, shownMode: .continuous)
        XCTAssertEqual(modeChanged, .offerChanged)

        XCTAssertTrue(transport.posts.isEmpty)
        let mayRecord = await controller.current.mayRecord
        XCTAssertFalse(mayRecord)
    }

    func testANoticeThatChangedAfterThePersonSawItIsNotMarkedAsSeen() async throws {
        servePolicy(.companyWide, notice: F.text("1", "# Notice one"))
        let controller = await create()
        await controller.refresh()
        let offer = await controller.current.noticeText
        let shown = try XCTUnwrap(offer)
        servePolicy(.companyWide, notice: F.text("2", "# Notice two"))
        await controller.refresh()

        await controller.acknowledgeNotice(.companyWide, shownText: shown, shownMode: .continuous)

        let current = await controller.current
        XCTAssertEqual(current.notice, .companyWide)
        XCTAssertEqual(current.noticeText?.version, "2")
        await acknowledge(controller, .companyWide)
        let notice = await controller.current.notice
        XCTAssertEqual(notice, ConsentNotice.none)
    }

    func testAModeNoticeForAnotherModeIsNotMarkedAsSeen() async {
        let modeNotice = F.text("1", "The mode changed.")
        servePolicy(.companyWide, modeNotice: modeNotice, mode: "continuous")
        let controller = await create()
        await controller.refresh()
        await acknowledge(controller, .companyWide)
        servePolicy(.companyWide, modeNotice: modeNotice, mode: "session")
        await controller.refresh()
        let changed = await controller.current.notice
        XCTAssertEqual(changed, .modeChange)

        await controller.acknowledgeNotice(.modeChange, shownText: modeNotice, shownMode: .continuous)

        let notice = await controller.current.notice
        XCTAssertEqual(notice, .modeChange)
    }

    func testAWithdrawalWhileANoticeIsOpenIsRecordedAndPosted() async {
        servePolicy(.companyWide, notice: F.text("1", "# Notice"))
        let controller = await create()
        await controller.refresh()
        let notice = await controller.current.notice
        XCTAssertEqual(notice, .companyWide)

        _ = await controller.withdraw()

        let current = await controller.current
        XCTAssertEqual(current.status, .withdrawn)
        XCTAssertFalse(current.mayRecord)
        XCTAssertEqual(transport.posts.map(\.decision), [.withdrawn])
    }

    func testAWithdrawalIsRecordedEvenWhenARefreshChangedTheVerdictAfterTheClick() async {
        servePolicy(.perPerson, text: F.text("0.3"))
        let controller = await create()
        await controller.refresh()
        _ = await agree(controller)
        servePolicy(.perPerson, text: F.text("0.4"))
        await controller.refresh()
        let canWithdraw = await controller.current.canWithdraw
        XCTAssertFalse(canWithdraw)

        _ = await controller.withdraw()

        let status = await controller.current.status
        XCTAssertEqual(status, .withdrawn)
        XCTAssertEqual(transport.posts.last?.decision, .withdrawn)
    }

    func testARefreshThatWasRunningBeforeTheWithdrawalCannotRestartRecording() async {
        servePolicy(.companyWide)
        let controller = await create()
        await controller.refresh()
        var guardState = WithdrawalGuard()
        recorder.clear()

        let started = ConsentSignal()
        let release = ConsentSignal()
        transport.blockNextFetch(started: started, block: release)
        let refresh = Task { await controller.refresh() }
        await started.wait()
        guardState.request()
        let withdraw = Task { await controller.withdraw() }
        await release.fire()
        await refresh.value
        _ = await withdraw.value
        let applied = recorder.verdicts.map { guardState.apply($0) }

        XCTAssertTrue(recorder.verdicts.contains { $0.mayRecord })
        XCTAssertTrue(applied.allSatisfy { !$0.mayRecord })
        XCTAssertFalse(guardState.isPending)
        let status = await controller.current.status
        XCTAssertEqual(status, .withdrawn)
    }
}
