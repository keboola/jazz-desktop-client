import Foundation
import XCTest

@testable import JazzCaptureCore

private final class ScriptedTransport: JazzServerTransport, @unchecked Sendable {
    private let lock = NSLock()
    private var responses: [JazzServerResponse]
    private(set) var requests: [JazzServerRequest] = []

    init(_ responses: [JazzServerResponse]) { self.responses = responses }

    func send(_ request: JazzServerRequest, maximumResponseBytes: Int) async throws -> JazzServerResponse {
        try next(request)
    }

    private func next(_ request: JazzServerRequest) throws -> JazzServerResponse {
        lock.lock()
        defer { lock.unlock() }
        requests.append(request)
        guard !responses.isEmpty else { throw Offline() }
        return responses.removeFirst()
    }
}

private struct Offline: Error {}

private struct FixedTokens: EntraTokenSource {
    let silent: String?
    let interactive: String?
    func acquireSilent(_ settings: EntraEnrollmentSettings) async throws -> String? { silent }
    func acquireInteractive(_ settings: EntraEnrollmentSettings) async throws -> String? { interactive }
}

final class EntraBundleEnrollmentTests: XCTestCase {
    private let settings = EntraEnrollmentSettings(
        serverURL: "https://jazz.example.com",
        clientId: "11111111-2222-3333-4444-555555555555",
        apiId: "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
        origin: .profile)

    private func json(_ value: Any, status: Int = 200) -> JazzServerResponse {
        JazzServerResponse(statusCode: status, body: try! JSONSerialization.data(withJSONObject: value))
    }

    private func client(_ transport: ScriptedTransport, silent: String? = "tok") -> EntraBundleClient {
        EntraBundleClient(
            transport: transport,
            tokens: FixedTokens(silent: silent, interactive: "itok"),
            clientVersion: "1.2.3",
            sleep: { _ in })
    }

    func testStartsPollsAndReturnsBundle() async throws {
        let transport = ScriptedTransport([
            json(["jobId": "job/1"]),
            json(["status": "running"]),
            json(["status": "done", "bundle": ["kind": "jazz-device-bundle"]]),
        ])
        let result = await client(transport).fetch(settings, hostName: "mac-1", interactive: false)
        XCTAssertEqual(result.outcome, .received)
        let bundle = try JSONSerialization.jsonObject(with: XCTUnwrap(result.bundleJSON)) as? [String: String]
        XCTAssertEqual(bundle?["kind"], "jazz-device-bundle")
        XCTAssertFalse(result.description.contains("jazz-device-bundle"))

        XCTAssertEqual(transport.requests.count, 3)
        let start = transport.requests[0]
        XCTAssertEqual(start.method, "POST")
        XCTAssertEqual(start.headers["X-Jazz-Entra-Token"], "tok")
        XCTAssertNil(start.headers["Authorization"])
        XCTAssertEqual(start.headers["User-Agent"], "JazzCapture/1.2.3")
        XCTAssertEqual(String(data: start.body!, encoding: .utf8), #"{"hostName":"mac-1"}"#)
        XCTAssertEqual(
            transport.requests[1].url.absoluteString,
            "https://jazz.example.com/device/entra/bundle/status/job%2F1")
    }

    func testNoSilentTokenNeedsSignIn() async {
        let transport = ScriptedTransport([])
        let result = await client(transport, silent: nil).fetch(settings, hostName: "m", interactive: false)
        XCTAssertEqual(result.outcome, .signInRequired)
        XCTAssertTrue(transport.requests.isEmpty)
    }

    func testInteractiveUsesInteractiveToken() async {
        let transport = ScriptedTransport([json(["detail": ["code": "X"]], status: 500)])
        _ = await client(transport, silent: nil).fetch(settings, hostName: "m", interactive: true)
        XCTAssertEqual(transport.requests.first?.headers["X-Jazz-Entra-Token"], "itok")
    }

    func testRefusalsAndUnsafeCodes() async {
        let cases: [(JazzServerResponse, EntraBundleOutcome, String)] = [
            (json(["detail": ["code": "ENTRA_TENANT_NOT_ALLOWED"]], status: 403), .refused, "not enabled"),
            (json(["detail": ["code": "DEVICE_REVOKED"]], status: 409), .refused, "revoked"),
            (json(["detail": ["code": "<script>"]], status: 404), .refused, "(404)"),
            (json(["detail": ["code": "SOME_CODE"]], status: 422), .refused, "(SOME_CODE)"),
            (JazzServerResponse(statusCode: 502, body: Data("<html>".utf8)), .unavailable, "not available"),
        ]
        for (response, outcome, fragment) in cases {
            let result = await client(ScriptedTransport([response])).fetch(settings, hostName: "m", interactive: false)
            XCTAssertEqual(result.outcome, outcome)
            XCTAssertTrue(result.reason.contains(fragment), result.reason)
        }
    }

    func testJobErrorAndNetworkFailure() async {
        let error = await client(ScriptedTransport([json(["jobId": "j"]), json(["status": "error"])]))
            .fetch(settings, hostName: "m", interactive: false)
        XCTAssertEqual(error.outcome, .unavailable)

        let offline = await client(ScriptedTransport([])).fetch(settings, hostName: "m", interactive: false)
        XCTAssertEqual(offline.outcome, .unavailable)
    }

    func testPollDeadline() async {
        let clock = Clock()
        let transport = ScriptedTransport(
            [json(["jobId": "j"])] + Array(repeating: json(["status": "running"]), count: 100))
        let client = EntraBundleClient(
            transport: transport,
            tokens: FixedTokens(silent: "t", interactive: nil),
            clientVersion: "1",
            pollDeadline: 10,
            now: { clock.now },
            sleep: { clock.advance($0) })
        let result = await client.fetch(settings, hostName: "m", interactive: false)
        XCTAssertEqual(result.outcome, .unavailable)
        XCTAssertLessThan(transport.requests.count, 10)
    }

    func testSchedule() {
        let now = Date(timeIntervalSince1970: 1_000_000)
        XCTAssertTrue(EntraBundleSchedule.needsBundle(expiresAt: nil, now: now))
        XCTAssertTrue(EntraBundleSchedule.needsBundle(expiresAt: now.addingTimeInterval(14 * 60), now: now))
        XCTAssertFalse(EntraBundleSchedule.needsBundle(expiresAt: now.addingTimeInterval(16 * 60), now: now))
        XCTAssertEqual(EntraBundleSchedule.retryAfter(.signInRequired, failures: 0), 900)
        XCTAssertEqual(EntraBundleSchedule.retryAfter(.unavailable, failures: 0), 15)
        XCTAssertEqual(EntraBundleSchedule.retryAfter(.unavailable, failures: 2), 60)
        XCTAssertEqual(EntraBundleSchedule.retryAfter(.unavailable, failures: 9), 300)
    }

    func testUserEmailFromSignedInAccount() {
        XCTAssertEqual(
            EntraUserEmail.prefill(current: "", accountName: "jana.novak@contoso.com"),
            "jana.novak@contoso.com")
        XCTAssertEqual(
            EntraUserEmail.prefill(current: "  ", accountName: " jana.novak@contoso.com\n"),
            "jana.novak@contoso.com")
        // A value the user typed stays.
        XCTAssertNil(
            EntraUserEmail.prefill(current: "jana@example.com", accountName: "jana.novak@contoso.com"))
        // No account yet, or an account name that is not an email.
        XCTAssertNil(EntraUserEmail.prefill(current: "", accountName: nil))
        XCTAssertNil(EntraUserEmail.prefill(current: "", accountName: "jnovak"))
    }
}

private final class Clock: @unchecked Sendable {
    private let lock = NSLock()
    private var value = Date(timeIntervalSince1970: 0)
    var now: Date { lock.lock(); defer { lock.unlock() }; return value }
    func advance(_ seconds: TimeInterval) { lock.lock(); value += seconds; lock.unlock() }
}
