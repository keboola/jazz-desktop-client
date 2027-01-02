import XCTest

@testable import JazzCaptureCore

final class DeviceOperationsTests: XCTestCase {
    private typealias F = ConsentFixtures

    override func setUp() {
        super.setUp()
        UiText.locale = Locale(identifier: "en")
    }

    private func parse(_ json: String, file: StaticString = #filePath, line: UInt = #line)
        throws -> DevicePolicy
    {
        try XCTUnwrap(DevicePolicy.parse(json), file: file, line: line)
    }

    private func json(_ extra: String?) -> String {
        F.policyJSON(
            ["policy": "company_wide", "key": "entra_tid_oid", "text": F.servedObject(F.text("0.3"))],
            extra: extra)
    }

    private func operations(_ extra: String?) throws -> DeviceOperations {
        try XCTUnwrap(try parse(json(extra)).operations)
    }

    func testAServerWithoutTheNewFieldsMeansTodaysBehaviour() throws {
        let operations = try operations(nil)

        XCTAssertTrue(operations.captureEnabled)
        XCTAssertTrue(operations.autoUpdate)
        XCTAssertTrue(operations.enforcedExcludedApps.isEmpty)
        XCTAssertFalse(operations.forceMaskSecrets)
        XCTAssertNil(operations.pauseReminderMinutes)
        XCTAssertTrue(operations.captureScreenshots)
        XCTAssertTrue(operations.captureNarration)
        XCTAssertTrue(operations.captureClipboard)
        XCTAssertEqual(operations.offlineRetentionHours, 48)
        XCTAssertNil(operations.commandCenterURL)
        XCTAssertEqual(operations, .default)
    }

    func testCaptureOptionsRetentionAndWebAppAddressAreRead() throws {
        let operations = try operations(
            ",\"capture\":{\"enabled\":true,\"source\":\"company\",\"screenshots\":false,\"narration\":false,\"clipboard\":false}"
                + ",\"offline\":{\"retentionHours\":12}"
                + ",\"commandCenterUrl\":\"https://jazz-example.hub.us-east4.gcp.keboola.com/\"")

        XCTAssertTrue(operations.captureEnabled)
        XCTAssertFalse(operations.captureScreenshots)
        XCTAssertFalse(operations.captureNarration)
        XCTAssertFalse(operations.captureClipboard)
        XCTAssertEqual(operations.offlineRetentionHours, 12)
        XCTAssertEqual(
            operations.commandCenterURL, "https://jazz-example.hub.us-east4.gcp.keboola.com/")
        XCTAssertNotEqual(operations, .default)
    }

    func testRecordingIdentityIsAnonymousOnlyForTheExactMode() throws {
        XCTAssertEqual(try operations(nil).recordingIdentity, .email)
        XCTAssertEqual(
            try operations(",\"recordingIdentity\":{\"mode\":\"anonymous\"}").recordingIdentity,
            .anonymous)
        for extra in [
            ",\"recordingIdentity\":{\"mode\":\"email\"}",
            ",\"recordingIdentity\":{\"mode\":\"Anonymous\"}",
            ",\"recordingIdentity\":\"anonymous\"",
            ",\"recordingIdentity\":{}",
        ] {
            XCTAssertEqual(try operations(extra).recordingIdentity, .email, extra)
        }
    }

    func testAnUnreadableCaptureOptionRetentionOrAddressKeepsItsDefault() throws {
        let extras = [
            ",\"capture\":{\"screenshots\":\"no\",\"narration\":0,\"clipboard\":null}",
            ",\"offline\":{\"retentionHours\":0}",
            ",\"offline\":{\"retentionHours\":169}",
            ",\"offline\":{\"retentionHours\":\"24\"}",
            ",\"offline\":{\"retentionHours\":1.5}",
            ",\"offline\":48",
            ",\"commandCenterUrl\":\"http://jazz.example.com/\"",
            ",\"commandCenterUrl\":\"https://jazz.example.com\"",
            ",\"commandCenterUrl\":\"https://user@jazz.example.com/\"",
            ",\"commandCenterUrl\":\"/relative/\"",
            ",\"commandCenterUrl\":7",
        ]
        for extra in extras {
            XCTAssertEqual(try operations(extra), .default, extra)
        }
    }

    func testRetentionAcceptsTheContractBounds() throws {
        for hours in [1, 168] {
            XCTAssertEqual(
                try operations(",\"offline\":{\"retentionHours\":\(hours)}").offlineRetentionHours,
                hours)
        }
    }

    func testAllNewFieldsAreRead() throws {
        let operations = try operations(
            ",\"capture\":{\"enabled\":false,\"source\":\"department\"}"
                + ",\"update\":{\"auto\":false}"
                + ",\"protection\":{\"enforcedExcludedApps\":[\"1password\",\" Bitwarden \",\"1PASSWORD\",7],\"maskSecrets\":true,\"secretRulesVersion\":1}"
                + ",\"pauseReminderMinutes\":45")

        XCTAssertFalse(operations.captureEnabled)
        XCTAssertEqual(operations.captureSource, .department)
        XCTAssertFalse(operations.autoUpdate)
        XCTAssertEqual(operations.enforcedExcludedApps, ["1password", "Bitwarden"])
        XCTAssertTrue(operations.forceMaskSecrets)
        XCTAssertEqual(operations.pauseReminderMinutes, 45)
    }

    func testZeroMeansNoPauseReminderAndIsNotTheSameAsMissing() throws {
        XCTAssertEqual(try operations(",\"pauseReminderMinutes\":0").pauseReminderMinutes, 0)
    }

    func testAPauseReminderIsCappedAtOneDay() throws {
        XCTAssertEqual(try operations(",\"pauseReminderMinutes\":5000").pauseReminderMinutes, 1440)
    }

    func testAnUnreadableFieldKeepsItsDefault() throws {
        let extras = [
            ",\"pauseReminderMinutes\":-5",
            ",\"pauseReminderMinutes\":\"30\"",
            ",\"capture\":{\"enabled\":\"no\"}",
            ",\"capture\":\"off\"",
            ",\"update\":{\"auto\":0}",
            ",\"protection\":[]",
        ]
        for extra in extras {
            let operations = try operations(extra)

            XCTAssertTrue(operations.captureEnabled, extra)
            XCTAssertTrue(operations.autoUpdate, extra)
            XCTAssertFalse(operations.forceMaskSecrets, extra)
            XCTAssertNil(operations.pauseReminderMinutes, extra)
        }
    }

    func testAProtectionBlockWithoutMaskSecretsMasksByDefault() throws {
        XCTAssertTrue(
            try operations(",\"protection\":{\"enforcedExcludedApps\":[]}").forceMaskSecrets)
        XCTAssertFalse(try operations(",\"protection\":{\"maskSecrets\":false}").forceMaskSecrets)
    }

    func testCaptureOffStopsRecordingWhateverThePersonAnswered() throws {
        let policy = try parse(json(",\"capture\":{\"enabled\":false,\"source\":\"company\"}"))

        let verdict = ConsentEvaluator.evaluate(
            policy: policy, refusedAsTooOld: false, clientVersion: F.currentVersion,
            person: F.answered(.agreed, "0.3"))

        XCTAssertFalse(verdict.mayRecord)
        XCTAssertEqual(verdict.status, .captureOffByAdmin)
        XCTAssertEqual(verdict.statusText, "Recording turned off by your administrator")
        XCTAssertEqual(verdict.prompt, ConsentPrompt.none)
        XCTAssertEqual(verdict.notice, ConsentNotice.none)
        XCTAssertFalse(verdict.settings.captureEnabled)
    }

    func testCaptureOffDoesNotAskForConsent() {
        var policy = F.active(.perPerson)
        var off = DeviceOperations()
        off.captureEnabled = false
        policy.operations = off

        let verdict = ConsentEvaluator.evaluate(
            policy: policy, refusedAsTooOld: false, clientVersion: F.currentVersion, person: .empty)

        XCTAssertEqual(verdict.status, .captureOffByAdmin)
        XCTAssertEqual(verdict.prompt, ConsentPrompt.none)
    }

    func testCaptureOnAgainRecordsWithoutATimer() throws {
        let off = try parse(json(",\"capture\":{\"enabled\":false}"))
        let on = try parse(json(",\"capture\":{\"enabled\":true}"))

        XCTAssertFalse(ConsentEvaluator.evaluate(
            policy: off, refusedAsTooOld: false, clientVersion: F.currentVersion, person: .empty
        ).mayRecord)
        XCTAssertTrue(ConsentEvaluator.evaluate(
            policy: on, refusedAsTooOld: false, clientVersion: F.currentVersion, person: .empty
        ).mayRecord)
    }

    func testEveryVerdictCarriesTheOperationsOfItsPolicy() throws {
        let policy = try parse(json(",\"update\":{\"auto\":false}"))

        XCTAssertFalse(ConsentEvaluator.evaluate(
            policy: policy, refusedAsTooOld: false, clientVersion: F.currentVersion, person: .empty
        ).settings.autoUpdate)
        XCTAssertTrue(ConsentEvaluator.evaluate(
            policy: nil, refusedAsTooOld: false, clientVersion: F.currentVersion, person: .empty
        ).settings.autoUpdate)
    }

    func testTheControllerStopsAndResumesWithThePolicyAndNothingElse() async {
        let transport = FakeConsentTransport()
        let controller = ConsentController(
            transport: transport, storage: FakeConsentStorage(), clientVersion: F.currentVersion,
            clock: { Date(timeIntervalSince1970: 1_795_428_000) }, publish: { _ in })
        await controller.load()

        transport.fetch = .ok(json: json(",\"capture\":{\"enabled\":false}"), etag: nil)
        await controller.refresh()
        let off = await controller.current
        XCTAssertEqual(off.status, .captureOffByAdmin)
        XCTAssertFalse(off.mayRecord)

        await controller.refresh()
        let stillOff = await controller.current.mayRecord
        XCTAssertFalse(stillOff)

        transport.fetch = .ok(json: json(",\"capture\":{\"enabled\":true}"), etag: nil)
        await controller.refresh()
        let on = await controller.current.mayRecord
        XCTAssertTrue(on)
    }

    func testARaisedEpochIsReadAndAMissingOrBadEpochMeansNoReset() throws {
        XCTAssertEqual(try operations(",\"voiceConsentEpoch\":2").voiceConsentEpoch, 2)
        XCTAssertNil(try operations("").voiceConsentEpoch)
        XCTAssertNil(try operations(",\"voiceConsentEpoch\":-1").voiceConsentEpoch)
        XCTAssertNil(try operations(",\"voiceConsentEpoch\":\"3\"").voiceConsentEpoch)
    }
}
