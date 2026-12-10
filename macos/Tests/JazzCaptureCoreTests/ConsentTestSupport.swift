import Foundation

@testable import JazzCaptureCore

enum ConsentFixtures {
    static let currentVersion = "0.27.0"
    static let tenant = "11111111-1111-1111-1111-111111111111"
    static let person = "22222222-2222-2222-2222-222222222222"

    static func text(_ version: String, _ body: String = "# Consent\n\nYou agree.") -> ServedText {
        ServedText(version: version, sha256: ServedText.sha256Hex(of: body), body: body)
    }

    static func brokenHash(_ version: String) -> ServedText {
        ServedText(
            version: version, sha256: String(repeating: "0", count: 64),
            body: "# Consent\n\nThe body was changed.")
    }

    static func active(
        _ policy: ConsentPolicyKind,
        text served: ServedText? = nil,
        notice: ServedText? = nil,
        modeNotice: ServedText? = nil,
        mode: RecordingMode = .continuous,
        minClientVersion: String? = nil
    ) -> DevicePolicy {
        DevicePolicy(
            status: DevicePolicy.statusActive,
            refreshSeconds: 300,
            minClientVersion: minClientVersion,
            mode: mode,
            consent: ConsentSettings(
                policy: policy, text: served ?? text("0.3"), notice: notice, modeNotice: modeNotice))
    }

    static func answered(_ decision: ConsentDecision, _ version: String?, posted: Bool = true)
        -> PersonConsentState
    {
        PersonConsentState(
            answer: ConsentAnswer(
                decision: decision, textVersion: version, textHash: nil, captureMode: "continuous",
                at: Date(timeIntervalSince1970: 0), posted: posted),
            companyNoticeVersion: nil, modeNoticeMarker: nil)
    }

    static func policyJSON(
        _ consent: [String: Any], status: String = "active", mode: String = "continuous",
        extra: String? = nil
    ) -> String {
        let data = try! JSONSerialization.data(withJSONObject: consent, options: [.sortedKeys])
        let consentJSON = String(decoding: data, as: UTF8.self)
        return "{\"kind\":\"jazz-windows-client-policy\",\"schema\":1,\"configVersion\":4,\"status\":\""
            + status + "\",\"consentRefreshSeconds\":120,\"minClientVersion\":\"0.20.0\",\"modeNotice\":null"
            + (mode.isEmpty ? "" : ",\"recording_mode\":\"" + mode + "\"")
            + ",\"consent\":" + consentJSON + (extra ?? "") + "}"
    }

    static func servedObject(_ text: ServedText) -> [String: Any] {
        ["version": text.version, "sha256": text.sha256, "body": text.body]
    }

    static func entraIdentity() -> ConsentIdentity {
        ConsentIdentity.forEntra(tenantId: tenant, objectId: person, userName: "JNovak")
    }

    /// An unsigned token whose payload names `tid` and `oid`.
    static func token(tenant: String = tenant, person: String = person) -> String {
        let payload = Data("{\"tid\":\"\(tenant)\",\"oid\":\"\(person)\"}".utf8).base64EncodedString()
            .replacingOccurrences(of: "=", with: "")
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
        return "e30." + payload + ".sig"
    }
}

/// A one-time signal: `wait()` returns once `fire()` was called.
actor ConsentSignal {
    private var fired = false
    private var waiters: [CheckedContinuation<Void, Never>] = []

    func wait() async {
        if fired { return }
        await withCheckedContinuation { waiters.append($0) }
    }

    func fire() {
        fired = true
        for waiter in waiters { waiter.resume() }
        waiters.removeAll()
    }
}

final class FakeConsentStorage: ConsentStorage, @unchecked Sendable {
    private let lock = NSLock()
    private var ledgerValue: String?
    private var policyValue: String?

    var ledger: String? { lock.withLock { ledgerValue } }
    var policy: String? { lock.withLock { policyValue } }

    func readLedger() throws -> String? { ledger }
    func writeLedger(_ json: String) throws { lock.withLock { ledgerValue = json } }
    func readPolicy() throws -> String? { policy }
    func writePolicy(_ json: String) throws { lock.withLock { policyValue = json } }
}

final class FakeConsentTransport: ConsentTransport, @unchecked Sendable {
    private let lock = NSLock()
    private var state = State()

    private struct State {
        var identity: ConsentIdentity? = ConsentFixtures.entraIdentity()
        var fetch = PolicyFetchResult.unavailable
        var nextPost = ConsentPostResult.accepted
        var posts: [DecisionPost] = []
        var ifNoneMatch: [String?] = []
        var fetchStarted: ConsentSignal?
        var fetchBlock: ConsentSignal?
    }

    var identity: ConsentIdentity? {
        get { lock.withLock { state.identity } }
        set { lock.withLock { state.identity = newValue } }
    }
    var fetch: PolicyFetchResult {
        get { lock.withLock { state.fetch } }
        set { lock.withLock { state.fetch = newValue } }
    }
    var nextPost: ConsentPostResult {
        get { lock.withLock { state.nextPost } }
        set { lock.withLock { state.nextPost = newValue } }
    }
    var posts: [DecisionPost] {
        get { lock.withLock { state.posts } }
        set { lock.withLock { state.posts = newValue } }
    }
    var ifNoneMatch: [String?] { lock.withLock { state.ifNoneMatch } }

    /// The next fetch fires `started`, then waits for `block` before it answers.
    func blockNextFetch(started: ConsentSignal, block: ConsentSignal) {
        lock.withLock {
            state.fetchStarted = started
            state.fetchBlock = block
        }
    }

    func resolveIdentity() async -> ConsentIdentity? { identity }

    func fetchPolicy(identity: ConsentIdentity, ifNoneMatch: String?) async -> PolicyFetchResult {
        let (answer, started, block) = lock.withLock { () -> (PolicyFetchResult, ConsentSignal?, ConsentSignal?) in
            state.ifNoneMatch.append(ifNoneMatch)
            defer {
                state.fetchStarted = nil
                state.fetchBlock = nil
            }
            return (state.fetch, state.fetchStarted, state.fetchBlock)
        }
        if let started { await started.fire() }
        if let block { await block.wait() }
        return answer
    }

    func postDecision(identity: ConsentIdentity, post: DecisionPost) async -> ConsentPostResult {
        lock.withLock {
            state.posts.append(post)
            return state.nextPost
        }
    }
}

/// Collects every published verdict.
final class VerdictRecorder: @unchecked Sendable {
    private let lock = NSLock()
    private var values: [ConsentVerdict] = []

    var verdicts: [ConsentVerdict] { lock.withLock { values } }
    func append(_ verdict: ConsentVerdict) { lock.withLock { values.append(verdict) } }
    func clear() { lock.withLock { values.removeAll() } }
}
