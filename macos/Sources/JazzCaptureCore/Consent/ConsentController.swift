import Foundation

public enum PolicyFetchResult: Equatable, Sendable {
    /// 200 with the policy document and its `ETag`.
    case ok(json: String, etag: String?)
    /// 304: the policy this client holds is current.
    case notModified
    /// 426: this client is older than `minClientVersion`.
    case clientTooOld
    case unavailable
}

public enum ConsentPostResult: Equatable, Sendable {
    case accepted
    /// The server refused the decision, for example `agreed` from a bulk-enrolled device.
    case refused
    case clientTooOld
    case unavailable
}

/// What one `POST /device/consent` carries besides the key.
public struct DecisionPost: Equatable, Sendable {
    public var decision: ConsentDecision
    public var textVersion: String?
    /// Lowercase hex.
    public var textHash: String?
    /// `continuous` or `session`.
    public var captureMode: String?

    public init(
        decision: ConsentDecision, textVersion: String?, textHash: String?, captureMode: String?
    ) {
        self.decision = decision
        self.textVersion = textVersion
        self.textHash = textHash
        self.captureMode = captureMode
    }

    /// The JSON body, with the field names of the Windows client. Absent values are left out.
    public func requestBody(consentKey: String) -> Data {
        var fields = ["consentKey": consentKey, "decision": decision.wireValue]
        if let textVersion { fields["textVersion"] = textVersion }
        if let textHash { fields["textHash"] = textHash }
        if let captureMode { fields["captureMode"] = captureMode }
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        return (try? encoder.encode(fields)) ?? Data()
    }
}

/// The server calls of the consent flow.
public protocol ConsentTransport: Sendable {
    /// The person, or nil when none can be named now (for example no work account token).
    func resolveIdentity() async -> ConsentIdentity?
    /// `GET /device/policy`. `ifNoneMatch` is the `ETag` of the policy this client holds, or nil.
    func fetchPolicy(identity: ConsentIdentity, ifNoneMatch: String?) async -> PolicyFetchResult
    /// `POST /device/consent`.
    func postDecision(identity: ConsentIdentity, post: DecisionPost) async -> ConsentPostResult
}

/// Two small files of the user: the ledger (`consent-state.json`) and the cached policy
/// (`device-policy.json`). A thrown error counts as a missing file on read and is ignored on
/// write.
public protocol ConsentStorage: Sendable {
    func readLedger() throws -> String?
    func writeLedger(_ json: String) throws
    func readPolicy() throws -> String?
    func writePolicy(_ json: String) throws
}

public enum ConsentActionOutcome: Equatable, Sendable {
    case done
    /// Nothing is offered now, or the offered text fails its hash check. Nothing was recorded.
    case notAvailable
    /// The server refused `agreed`. Nothing was recorded.
    case refused
    /// The text or the mode changed after the person saw it. Nothing was recorded. Ask again
    /// with the current offer.
    case offerChanged
    /// The server could not be reached. Nothing was recorded for `agreed`.
    case unavailable
}

/// Runs the consent flow: fetch the policy, apply the answers of the person, post each decision.
/// It never posts `agreed` by itself: ``agree(shown:shownMode:)`` is the only path, and the app
/// calls it only from the click of the person. Calls run one at a time, in order.
public actor ConsentController {
    private let transport: ConsentTransport
    private let storage: ConsentStorage
    private let clientVersion: String
    private let clock: @Sendable () -> Date
    private let publish: @Sendable (ConsentVerdict) -> Void

    private var ledger = ConsentLedger.empty
    private var policy: DevicePolicy?
    private var refusedAsTooOld = false
    private var identity: ConsentIdentity?
    private var verdict = ConsentVerdict.noRecording(.notSetUp)

    private var busy = false
    private var waiters: [CheckedContinuation<Void, Never>] = []

    /// `publish` is called with every new verdict, on the controller's executor.
    public init(
        transport: ConsentTransport,
        storage: ConsentStorage,
        clientVersion: String,
        clock: @escaping @Sendable () -> Date = { Date() },
        publish: @escaping @Sendable (ConsentVerdict) -> Void
    ) {
        self.transport = transport
        self.storage = storage
        self.clientVersion = clientVersion
        self.clock = clock
        self.publish = publish
    }

    public var current: ConsentVerdict { verdict }

    /// How long to wait before the next ``refresh()``: the served `consentRefreshSeconds`.
    public var refreshInterval: TimeInterval {
        TimeInterval(policy?.refreshSeconds ?? DevicePolicy.defaultRefreshSeconds)
    }

    /// Reads the stored answer and the cached policy. Call once, before the first refresh.
    public func load() async {
        await enter()
        defer { leave() }
        ledger = ConsentLedger.parse((try? storage.readLedger()) ?? nil)
        identity = ledger.lastIdentity
        policy = ((try? storage.readPolicy()) ?? nil).flatMap(DevicePolicy.parse)
        publishVerdict()
    }

    /// Fetches the policy, posts decisions that are still waiting, and applies the result.
    public func refresh() async {
        await enter()
        defer { leave() }
        if let resolved = await transport.resolveIdentity(), resolved != identity {
            identity = resolved
            ledger.lastIdentity = resolved
            ledger.policyETag = nil
            save()
        }
        if let identity {
            let held = policy != nil ? ledger.policyETag : nil
            applyFetch(await transport.fetchPolicy(identity: identity, ifNoneMatch: held))
            await postPending(identity)
        }
        publishVerdict()
    }

    /// The person clicked "I agree". The decision is recorded locally only after the server
    /// accepted it, so a refused or unreachable server leaves the person not recording. The
    /// agreement is for the text and the mode the person was shown. When the offer changed
    /// since, nothing is recorded.
    public func agree(shown: ServedText, shownMode: RecordingMode) async -> ConsentActionOutcome {
        await enter()
        defer { leave() }
        guard let identity, let text = verdict.offeredText, text.hashMatches(),
            let mode = policy?.mode
        else { return .notAvailable }
        if text != shown || mode != shownMode { return .offerChanged }

        let answer = makeAnswer(.agreed, text: text, mode: mode, posted: true)
        switch await transport.postDecision(identity: identity, post: Self.post(answer)) {
        case .accepted:
            // The person has just read the text of this mode, so the mode notice is not shown
            // again for it.
            let modeNotice = policy?.consent?.modeNotice
            store(identity) { state in
                state.answer = answer
                if let modeNotice {
                    state.modeNoticeMarker = ConsentEvaluator.modeNoticeMarker(modeNotice, mode: mode)
                }
            }
            publishVerdict()
            return .done
        case .clientTooOld:
            refusedAsTooOld = true
            publishVerdict()
            return .unavailable
        case .refused:
            return .refused
        case .unavailable:
            return .unavailable
        }
    }

    /// The person clicked "I don't agree". Recording stays off, with or without the server.
    public func decline() async -> ConsentActionOutcome {
        await recordOwnDecision(.declined)
    }

    /// The person chose "Withdraw consent". Recording stops before the server is asked.
    public func withdraw() async -> ConsentActionOutcome {
        await recordOwnDecision(.withdrawn)
    }

    /// The person closed the notice. This never records an answer and never posts. Only the
    /// notice the person saw is marked as seen. When the served notice changed since, nothing is
    /// marked.
    public func acknowledgeNotice(
        _ shown: ConsentNotice, shownText: ServedText, shownMode: RecordingMode
    ) async {
        await enter()
        defer { leave() }
        guard let identity, shown != .none, let current = policy?.mode,
            let consent = policy?.consent,
            verdict.notice == shown, verdict.noticeText == shownText, current == shownMode
        else { return }

        store(identity) { state in
            if shown == .companyWide {
                state.companyNoticeVersion = consent.notice?.version
            }
            // The company-wide notice describes the mode of now.
            if let modeNotice = consent.modeNotice {
                state.modeNoticeMarker = ConsentEvaluator.modeNoticeMarker(modeNotice, mode: current)
            }
        }
        publishVerdict()
    }

    private func recordOwnDecision(_ decision: ConsentDecision) async -> ConsentActionOutcome {
        await enter()
        defer { leave() }
        guard let identity, let mode = policy?.mode else {
            publishVerdict()
            return .notAvailable
        }

        // A withdrawal is never lost: it counts while the person has not declined or withdrawn
        // already, also when a refresh changed the verdict after the person chose it.
        let current = ledger.person(identity.storeKey).answer?.decision
        let allowed = decision == .withdrawn
            ? current != .declined && current != .withdrawn
            : verdict.prompt != .none || verdict.canGiveConsent
        guard allowed else {
            publishVerdict()
            return .notAvailable
        }

        let answer = makeAnswer(decision, text: policy?.consent?.text, mode: mode, posted: false)
        store(identity) { $0.answer = answer }
        publishVerdict()

        switch await transport.postDecision(identity: identity, post: Self.post(answer)) {
        case .accepted:
            var posted = answer
            posted.posted = true
            store(identity) { $0.answer = posted }
        case .clientTooOld:
            refusedAsTooOld = true
            publishVerdict()
        case .refused, .unavailable:
            break
        }
        // A decline or withdrawal applies on this computer at once. An answer the server did not
        // take yet is posted again by refresh().
        return .done
    }

    private func applyFetch(_ fetched: PolicyFetchResult) {
        switch fetched {
        case .clientTooOld:
            refusedAsTooOld = true
        case .notModified:
            if policy != nil { refusedAsTooOld = false }
        case .ok(let json, let etag):
            guard let parsed = DevicePolicy.parse(json) else { return }
            refusedAsTooOld = false
            policy = parsed
            ledger.policyETag = etag
            save()
            // The cache never holds the Files token or the stream URL of a signed policy.
            try? storage.writePolicy(DevicePolicyDocument.withoutSecrets(json))
        case .unavailable:
            break
        }
    }

    private func postPending(_ identity: ConsentIdentity) async {
        guard let answer = ledger.person(identity.storeKey).answer, !answer.posted,
            answer.decision != .agreed
        else { return }
        switch await transport.postDecision(identity: identity, post: Self.post(answer)) {
        case .accepted:
            var posted = answer
            posted.posted = true
            store(identity) { $0.answer = posted }
        case .clientTooOld:
            refusedAsTooOld = true
        case .refused, .unavailable:
            break
        }
    }

    private func makeAnswer(
        _ decision: ConsentDecision, text: ServedText?, mode: RecordingMode, posted: Bool
    ) -> ConsentAnswer {
        ConsentAnswer(
            decision: decision,
            textVersion: text?.version,
            textHash: text?.sha256.lowercased(),
            captureMode: mode.rawValue,
            at: clock(),
            posted: posted)
    }

    private static func post(_ answer: ConsentAnswer) -> DecisionPost {
        DecisionPost(
            decision: answer.decision, textVersion: answer.textVersion,
            textHash: answer.textHash, captureMode: answer.captureMode)
    }

    private func store(_ identity: ConsentIdentity, _ change: (inout PersonConsentState) -> Void) {
        var state = ledger.person(identity.storeKey)
        change(&state)
        ledger.people[identity.storeKey] = state
        save()
    }

    private func save() {
        try? storage.writeLedger(ledger.toJSON())
    }

    private func publishVerdict() {
        if let identity {
            verdict = ConsentEvaluator.evaluate(
                policy: policy, refusedAsTooOld: refusedAsTooOld, clientVersion: clientVersion,
                person: ledger.person(identity.storeKey))
        } else {
            verdict = .noRecording(refusedAsTooOld ? .updateRequired : .notSetUp)
        }
        publish(verdict)
    }

    /// One call at a time: an actor alone would interleave calls at each `await`.
    private func enter() async {
        if busy {
            await withCheckedContinuation { waiters.append($0) }
        } else {
            busy = true
        }
    }

    private func leave() {
        if waiters.isEmpty {
            busy = false
        } else {
            waiters.removeFirst().resume()
        }
    }
}
