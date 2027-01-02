import XCTest

@testable import JazzCaptureCore

private struct ConsentOffline: Error {}

private final class ConsentServer: JazzServerTransport, @unchecked Sendable {
    private let lock = NSLock()
    private let response: JazzServerResponse?
    private var seen: [JazzServerRequest] = []
    private var limits: [Int] = []

    /// Nil answers every request with a network failure.
    init(_ response: JazzServerResponse?) { self.response = response }

    var requests: [JazzServerRequest] { lock.withLock { seen } }
    var maximumBytes: [Int] { lock.withLock { limits } }

    func send(_ request: JazzServerRequest, maximumResponseBytes: Int) async throws
        -> JazzServerResponse
    {
        try lock.withLock {
            seen.append(request)
            limits.append(maximumResponseBytes)
            guard let response, response.body.count <= maximumResponseBytes else {
                throw ConsentOffline()
            }
            return response
        }
    }
}

private struct ConsentTokens: EntraTokenSource {
    let token: String?
    func acquireSilent(_ settings: EntraEnrollmentSettings) async throws -> String? { token }
    func acquireInteractive(_ settings: EntraEnrollmentSettings) async throws -> String? { token }
}

final class EntraConsentTransportTests: XCTestCase {
    private typealias F = ConsentFixtures
    private static let server = "https://jazz.example.test"
    private static let textHash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
    private static let settings = EntraEnrollmentSettings(
        serverURL: server, clientId: "0c89b602-6c0c-40f4-bea8-977e470211ca",
        apiId: "7b1c8f2e-3a4d-4e5f-9a6b-0c1d2e3f4a5b", origin: .profile)

    private func create(
        _ server: ConsentServer,
        token: String? = "token-value",
        deviceId: String? = "dev-1",
        settings: EntraEnrollmentSettings? = EntraConsentTransportTests.settings,
        userName: String = "JNovak"
    ) -> EntraConsentTransport {
        EntraConsentTransport(
            transport: server, tokens: ConsentTokens(token: token), settings: { settings },
            deviceId: { deviceId }, clientVersion: "0.27.0", language: "sk", userName: { userName })
    }

    private func response(_ status: Int, _ body: String = "{}", headers: [String: String] = [:])
        -> ConsentServer
    {
        ConsentServer(JazzServerResponse(statusCode: status, headers: headers, body: Data(body.utf8)))
    }

    func testFetchesThePolicyWithTheEntraTokenDeviceIdVersionAndOsUser() async throws {
        let server = response(
            200, "{\"kind\":\"jazz-windows-client-policy\"}", headers: ["ETag": "\"4-abc\""])

        let result = await create(server).fetchPolicy(identity: F.entraIdentity(), ifNoneMatch: nil)

        XCTAssertEqual(
            result, .ok(json: "{\"kind\":\"jazz-windows-client-policy\"}", etag: "\"4-abc\""))
        XCTAssertEqual(server.requests.count, 1)
        let request = try XCTUnwrap(server.requests.first)
        XCTAssertEqual(request.method, "GET")
        XCTAssertEqual(request.url.absoluteString, Self.server + "/device/policy")
        XCTAssertEqual(request.headers["X-Jazz-Entra-Token"], "token-value")
        XCTAssertEqual(request.headers["X-Jazz-Device-Id"], "dev-1")
        XCTAssertEqual(request.headers["X-Jazz-Client-Version"], "0.27.0")
        XCTAssertEqual(request.headers["X-Jazz-Os-User"], "jnovak")
        XCTAssertEqual(request.headers[UiLanguage.headerName], "sk")
        XCTAssertNil(request.headers["If-None-Match"])
        XCTAssertNil(request.body)
        XCTAssertEqual(server.maximumBytes, [DevicePolicy.maximumDocumentBytes])
    }

    func testMapsPolicyStatusCodes() async {
        let cases: [(Int, PolicyFetchResult)] = [
            (426, .clientTooOld), (403, .unavailable), (503, .unavailable), (304, .notModified),
        ]
        for (status, expected) in cases {
            let result = await create(response(status))
                .fetchPolicy(identity: F.entraIdentity(), ifNoneMatch: nil)
            XCTAssertEqual(result, expected, "\(status)")
        }
    }

    func testTheEtagIsSentAsIfNoneMatch() async {
        let server = response(304, "")

        let result = await create(server).fetchPolicy(identity: F.entraIdentity(), ifNoneMatch: "\"4-abc\"")

        XCTAssertEqual(result, .notModified)
        XCTAssertEqual(server.requests.first?.headers["If-None-Match"], "\"4-abc\"")
    }

    func testNoTokenNoDeviceNoSettingsOrTheLocalRouteSendsNothing() async {
        let server = response(200)
        let local = ConsentIdentity.forLocalUser("jnovak")
        let declined = DecisionPost(decision: .declined, textVersion: nil, textHash: nil, captureMode: nil)

        let noToken = await create(server, token: nil).fetchPolicy(identity: F.entraIdentity(), ifNoneMatch: nil)
        let noDevice = await create(server, deviceId: nil).fetchPolicy(identity: F.entraIdentity(), ifNoneMatch: nil)
        let emptyDevice = await create(server, deviceId: "").fetchPolicy(identity: F.entraIdentity(), ifNoneMatch: nil)
        let noSettings = await create(server, settings: nil).fetchPolicy(identity: F.entraIdentity(), ifNoneMatch: nil)
        let localFetch = await create(server).fetchPolicy(identity: local, ifNoneMatch: nil)
        let localPost = await create(server).postDecision(identity: local, post: declined)

        XCTAssertEqual(
            [noToken, noDevice, emptyDevice, noSettings, localFetch],
            Array(repeating: PolicyFetchResult.unavailable, count: 5))
        XCTAssertEqual(localPost, .unavailable)
        XCTAssertTrue(server.requests.isEmpty)
    }

    func testAPolicyThatIsTooLargeIsNotUsed() async {
        let huge = "{\"x\":\"" + String(repeating: "a", count: DevicePolicy.maximumDocumentBytes) + "\"}"

        let result = await create(response(200, huge))
            .fetchPolicy(identity: F.entraIdentity(), ifNoneMatch: nil)

        XCTAssertEqual(result, .unavailable)
    }

    func testPostsTheDecisionWithTextVersionHashAndMode() async throws {
        let server = response(200)

        let result = await create(server).postDecision(
            identity: F.entraIdentity(),
            post: DecisionPost(
                decision: .agreed, textVersion: "0.3", textHash: Self.textHash,
                captureMode: "continuous"))

        XCTAssertEqual(result, .accepted)
        let request = try XCTUnwrap(server.requests.first)
        XCTAssertEqual(request.method, "POST")
        XCTAssertEqual(request.url.absoluteString, Self.server + "/device/consent")
        XCTAssertEqual(request.headers["Content-Type"], "application/json")
        let body = try XCTUnwrap(
            try JSONSerialization.jsonObject(with: XCTUnwrap(request.body)) as? [String: String])
        XCTAssertEqual(
            body,
            [
                "consentKey": F.tenant + "/" + F.person, "decision": "agreed", "textVersion": "0.3",
                "textHash": Self.textHash, "captureMode": "continuous",
            ])
    }

    func testMapsConsentStatusCodes() async {
        let cases: [(Int, ConsentPostResult)] = [
            (200, .accepted), (403, .refused), (426, .clientTooOld), (422, .unavailable),
            (502, .unavailable),
        ]
        let post = DecisionPost(decision: .declined, textVersion: nil, textHash: nil, captureMode: nil)
        for (status, expected) in cases {
            let result = await create(response(status)).postDecision(identity: F.entraIdentity(), post: post)
            XCTAssertEqual(result, expected, "\(status)")
        }
    }

    func testANetworkErrorIsUnavailable() async {
        let result = await create(ConsentServer(nil))
            .fetchPolicy(identity: F.entraIdentity(), ifNoneMatch: nil)

        XCTAssertEqual(result, .unavailable)
    }

    func testANonAsciiUserNameIsNotSentAsAHeader() async {
        let server = response(200)
        let identity = ConsentIdentity.forEntra(tenantId: F.tenant, objectId: F.person, userName: "Novák")

        _ = await create(server).fetchPolicy(identity: identity, ifNoneMatch: nil)

        XCTAssertNotNil(server.requests.first)
        XCTAssertNil(server.requests.first?.headers["X-Jazz-Os-User"])
    }

    func testTheEntraPersonIsTheTenantAndObjectOfTheToken() async {
        let identity = await create(response(200), token: F.token()).resolveIdentity()

        XCTAssertEqual(
            identity,
            ConsentIdentity.forEntra(tenantId: F.tenant, objectId: F.person, userName: "JNovak"))
    }

    func testAMissingOrUnreadableTokenNamesNoPersonAndNeverFallsBackToTheLocalKey() async {
        let noToken = await create(response(200), token: nil).resolveIdentity()
        let badToken = await create(response(200), token: "not-a-token").resolveIdentity()

        XCTAssertNil(noToken)
        XCTAssertNil(badToken)
    }

    func testWithoutEntraTheTransportNamesNoPerson() async {
        let identity = await create(response(200), token: F.token(), settings: nil).resolveIdentity()

        XCTAssertNil(identity)
    }
}
