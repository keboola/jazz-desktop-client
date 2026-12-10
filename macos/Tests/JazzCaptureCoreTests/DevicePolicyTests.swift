import XCTest

@testable import JazzCaptureCore

final class DevicePolicyTests: XCTestCase {
    private typealias F = ConsentFixtures

    func testHashMatchesWhenSha256OfTheUtf8BodyIsEqual() {
        let body = "# Souhlas\n\nŽluťoučký kůň."
        // Independent value: `printf` of the body piped to `sha256sum`.
        let text = ServedText(
            version: "0.3",
            sha256: "edc8da93f2a97cd3b234aea2f7bd6b76e2be4bfda1851731c95b340318971dd0",
            body: body)
        XCTAssertEqual(ServedText.sha256Hex(of: body), text.sha256)
        XCTAssertTrue(text.hashMatches())
    }

    func testHashMatchIgnoresTheCaseOfTheServedHex() {
        var text = F.text("0.3")
        text.sha256 = text.sha256.uppercased()

        XCTAssertTrue(text.hashMatches())
    }

    func testAChangedBodyFailsTheHashCheck() {
        var text = F.text("0.3", "You agree.")
        text.body = "You agree. "

        XCTAssertFalse(text.hashMatches())
    }

    func testKnownVector() {
        let text = ServedText(
            version: "1",
            sha256: "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            body: "abc")

        XCTAssertTrue(text.hashMatches())
    }

    func testEntraPersonIsReadFromTheTokenClaims() throws {
        let person = try XCTUnwrap(EntraPerson.read(F.token()))

        XCTAssertEqual(person.tenantId, F.tenant)
        XCTAssertEqual(person.objectId, F.person)
    }

    func testEntraPersonIsLowerCase() throws {
        let person = try XCTUnwrap(EntraPerson.read(F.token(tenant: F.tenant.uppercased().replacingOccurrences(of: "1", with: "A"))))

        XCTAssertEqual(person.tenantId, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")
    }

    func testAnUnreadableTokenNamesNoPerson() {
        for token in ["", "not-a-token", "a.%%%.c", "a.e30.c"] {
            XCTAssertNil(EntraPerson.read(token), token)
        }
    }

    func testTheLocalKeyIsTheSameForAnyCaseOfTheName() {
        let upper = ConsentIdentity.forLocalUser("JNovak")
        let lower = ConsentIdentity.forLocalUser("jnovak")

        XCTAssertEqual(upper, lower)
        XCTAssertEqual(upper.route, .local)
        XCTAssertEqual(upper.consentKey, "jnovak")
        XCTAssertEqual(upper.qualifiedUser, "jnovak")
    }

    func testTheEntraKeyIsTenantAndObject() {
        let identity = ConsentIdentity.forEntra(
            tenantId: F.tenant, objectId: F.person, userName: "JNovak")

        XCTAssertEqual(identity.route, .entra)
        XCTAssertEqual(identity.consentKey, F.tenant + "/" + F.person)
        XCTAssertEqual(identity.storeKey, "entra:" + F.tenant + "/" + F.person)
        XCTAssertEqual(identity.qualifiedUser, "jnovak")
        XCTAssertNotEqual(
            identity.storeKey,
            ConsentIdentity.forEntra(
                tenantId: "99999999-9999-9999-9999-999999999999", objectId: F.person, userName: "x"
            ).storeKey)
    }

    func testParsesTheServedPolicy() throws {
        let text = F.text("0.3")
        let notice = F.text("1", "# Notice")
        let json = F.policyJSON([
            "policy": "company_wide",
            "key": "entra_tid_oid",
            "text": [
                "language": "en", "variant": "continuous", "version": text.version,
                "sha256": text.sha256, "body": text.body,
            ],
            "notice": F.servedObject(notice),
            "reask": ["onTextVersion": "agreed_only"],
        ])

        let policy = try XCTUnwrap(DevicePolicy.parse(json))

        XCTAssertEqual(policy.status, "active")
        XCTAssertEqual(policy.mode, .continuous)
        XCTAssertEqual(policy.refreshSeconds, 120)
        XCTAssertEqual(policy.minClientVersion, "0.20.0")
        XCTAssertEqual(policy.consent?.policy, .companyWide)
        XCTAssertEqual(policy.consent?.text, text)
        XCTAssertEqual(policy.consent?.notice, notice)
        XCTAssertNil(policy.consent?.modeNotice)
    }

    func testClampsTheRefreshIntervalAndRejectsForeignDocuments() throws {
        let policy = try XCTUnwrap(DevicePolicy.parse(
            "{\"kind\":\"jazz-windows-client-policy\",\"schema\":1,\"status\":\"active\",\"consentRefreshSeconds\":1}"))
        XCTAssertEqual(policy.refreshSeconds, DevicePolicy.minimumRefreshSeconds)
        XCTAssertNil(policy.consent)
        XCTAssertEqual(DevicePolicy.parse(
            "{\"kind\":\"jazz-windows-client-policy\",\"schema\":1,\"status\":\"active\",\"consentRefreshSeconds\":99999}"
        )?.refreshSeconds, DevicePolicy.maximumRefreshSeconds)

        let rejected = [
            "not-json",
            "[]",
            "{\"kind\":\"other\",\"schema\":1,\"status\":\"active\"}",
            "{\"kind\":\"jazz-windows-client-policy\",\"schema\":2,\"status\":\"active\"}",
            "{\"kind\":\"jazz-windows-client-policy\",\"schema\":\"1\",\"status\":\"active\"}",
            "{\"kind\":\"jazz-windows-client-policy\",\"schema\":1}",
            "{\"kind\":\"jazz-windows-client-policy\",\"schema\":1,\"status\":\"\"}",
        ]
        for json in rejected {
            XCTAssertNil(DevicePolicy.parse(json), json)
        }
    }

    func testATooLargeDocumentIsRejected() {
        let huge = "{\"kind\":\"jazz-windows-client-policy\",\"schema\":1,\"status\":\"active\",\"x\":\""
            + String(repeating: "a", count: DevicePolicy.maximumDocumentBytes) + "\"}"

        XCTAssertNil(DevicePolicy.parse(huge))
    }

    func testAnUnknownConsentPolicyOrIncompleteTextIsIgnored() throws {
        let unknown = try XCTUnwrap(DevicePolicy.parse(
            F.policyJSON(["policy": "everyone", "text": ["version": "1"]])))
        XCTAssertNil(unknown.consent)

        let partial = try XCTUnwrap(DevicePolicy.parse(
            F.policyJSON(["policy": "per_person", "text": ["version": "1"]])))
        XCTAssertNotNil(partial.consent)
        XCTAssertNil(partial.consent?.text)
    }

    func testComparesClientVersions() {
        let cases: [(String, String?, Bool)] = [
            ("0.26.9", "0.27.0", true),
            ("0.27.0", "0.27.0", false),
            ("0.27.1", "0.27.0", false),
            ("1.0.0", "0.99.0", false),
            ("0.27", "0.27.0", false),
            ("0.27.0", nil, false),
            ("0.27.0", "garbage", false),
            ("0.9.0", "0.10.0", true),
        ]
        for (current, minimum, expected) in cases {
            XCTAssertEqual(
                ClientVersion.isBelow(current, minimum), expected, "\(current) < \(minimum ?? "nil")")
        }
    }

    func testTheLedgerRoundTripsAndABrokenFileGrantsNothing() throws {
        let identity = ConsentIdentity.forLocalUser("jnovak")
        let state = PersonConsentState(
            answer: ConsentAnswer(
                decision: .agreed, textVersion: "0.3", textHash: "abc", captureMode: "session",
                at: Date(timeIntervalSince1970: 1_795_428_000.25), posted: true),
            companyNoticeVersion: "1", modeNoticeMarker: "1/session")
        let ledger = ConsentLedger(lastIdentity: identity, people: [identity.storeKey: state])

        let read = ConsentLedger.parse(ledger.toJSON())

        XCTAssertEqual(read.lastIdentity, identity)
        XCTAssertEqual(read.person(identity.storeKey), state)
        XCTAssertEqual(ConsentLedger.parse("{broken").person(identity.storeKey), .empty)
        XCTAssertEqual(ConsentLedger.parse(nil).person(identity.storeKey), .empty)
        XCTAssertEqual(
            ConsentLedger.parse("{\"schema\":9,\"people\":{}}").person(identity.storeKey), .empty)
    }

    func testTheLedgerUsesTheFieldNamesOfTheWindowsFile() throws {
        let identity = ConsentIdentity.forEntra(
            tenantId: F.tenant, objectId: F.person, userName: "jnovak")
        let ledger = ConsentLedger(
            lastIdentity: identity,
            people: [identity.storeKey: F.answered(.withdrawn, "0.3", posted: false)],
            policyETag: "\"4-abc\"")

        let object = try XCTUnwrap(
            try JSONSerialization.jsonObject(with: Data(ledger.toJSON().utf8)) as? [String: Any])

        XCTAssertEqual(object["schema"] as? Int, 1)
        XCTAssertEqual(object["policyETag"] as? String, "\"4-abc\"")
        let last = try XCTUnwrap(object["lastIdentity"] as? [String: Any])
        XCTAssertEqual(last["route"] as? String, "Entra")
        XCTAssertEqual(last["storeKey"] as? String, identity.storeKey)
        XCTAssertEqual(last["consentKey"] as? String, identity.consentKey)
        let people = try XCTUnwrap(object["people"] as? [String: Any])
        let person = try XCTUnwrap(people[identity.storeKey] as? [String: Any])
        let answer = try XCTUnwrap(person["answer"] as? [String: Any])
        XCTAssertEqual(answer["decision"] as? String, "Withdrawn")
        XCTAssertEqual(answer["textVersion"] as? String, "0.3")
        XCTAssertEqual(answer["captureMode"] as? String, "continuous")
        XCTAssertEqual(answer["posted"] as? Bool, false)
        XCTAssertEqual(answer["at"] as? String, "1970-01-01T00:00:00.000Z")
    }

    func testTheLedgerReadsAFileWrittenByTheWindowsClient() throws {
        // `JsonSerializer` output of the Windows `ConsentLedger`, with nulls and a +00:00 offset.
        let json = """
            {"schema":1,"lastIdentity":{"route":"Entra","storeKey":"entra:t/o","consentKey":"t/o",\
            "qualifiedUser":"azuread\\\\jnovak","windowsSid":null},"people":{"entra:t/o":{"answer":\
            {"decision":"Agreed","textVersion":"0.3","textHash":"abc","captureMode":"continuous",\
            "at":"2026-11-23T10:00:00+00:00","posted":true},"companyNoticeVersion":null,\
            "modeNoticeMarker":null}},"policyETag":null}
            """

        let ledger = ConsentLedger.parse(json)

        XCTAssertEqual(ledger.lastIdentity?.consentKey, "t/o")
        let answer = try XCTUnwrap(ledger.person("entra:t/o").answer)
        XCTAssertEqual(answer.decision, .agreed)
        XCTAssertEqual(answer.at, Date(timeIntervalSince1970: 1_795_428_000))
        XCTAssertNil(ledger.policyETag)
    }

    func testAcceptsBothSpellingsOfTheRecordingMode() {
        for property in ["recording_mode", "recordingMode"] {
            let policy = DevicePolicy.parse(
                "{\"kind\":\"jazz-windows-client-policy\",\"schema\":1,\"status\":\"active\",\"\(property)\":\"session\"}")

            XCTAssertEqual(policy?.mode, .session, property)
        }
    }

    func testTheCachedPolicyHoldsNeitherTheFilesTokenNorTheStreamUrl() throws {
        let json = "{\"kind\":\"jazz-windows-client-policy\",\"schema\":1,\"status\":\"active\",\"streamUrl\":\"https://stream.example/secret\",\"filesToken\":{\"tokenId\":\"t1\",\"token\":\"secret-token\",\"expiresAt\":\"2026-11-23T11:00:00Z\"},\"capture\":{\"enabled\":false},\"consentRefreshSeconds\":120}"

        let cached = DevicePolicyDocument.withoutSecrets(json)

        XCTAssertFalse(cached.contains("secret"))
        let policy = try XCTUnwrap(DevicePolicy.parse(cached))
        XCTAssertEqual(policy, DevicePolicy.parse(json))
        XCTAssertEqual(policy.operations?.captureEnabled, false)
    }

    func testTheDecisionBodyHasTheFieldNamesOfTheWindowsClient() throws {
        let body = DecisionPost(
            decision: .agreed, textVersion: "0.3",
            textHash: "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            captureMode: "continuous"
        ).requestBody(consentKey: F.tenant + "/" + F.person)
        let object = try XCTUnwrap(try JSONSerialization.jsonObject(with: body) as? [String: String])

        XCTAssertEqual(
            object,
            [
                "consentKey": F.tenant + "/" + F.person,
                "decision": "agreed",
                "textVersion": "0.3",
                "textHash": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                "captureMode": "continuous",
            ])

        let withdrawn = DecisionPost(
            decision: .withdrawn, textVersion: nil, textHash: nil, captureMode: "session"
        ).requestBody(consentKey: "jnovak")
        XCTAssertEqual(
            try JSONSerialization.jsonObject(with: withdrawn) as? [String: String],
            ["consentKey": "jnovak", "decision": "withdrawn", "captureMode": "session"])
    }
}
