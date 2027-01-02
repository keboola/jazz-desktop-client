import Foundation

public enum ConsentStatus: Equatable, Sendable {
    /// No valid policy and none cached.
    case notSetUp
    /// The admin has not finished the first run.
    case setupNotFinished
    /// The client is older than `minClientVersion`.
    case updateRequired
    /// A served text is missing or fails its hash check.
    case textError
    case awaitingAnswer
    /// The person agreed to an older text version.
    case awaitingNewAnswer
    case agreed
    case companyWide
    case declined
    case withdrawn
    /// The server policy turned capture off for this person.
    case captureOffByAdmin
}

public enum ConsentPrompt: Equatable, Sendable {
    case none
    /// First ask. The person never answered.
    case ask
    /// A new text version asks a person who agreed before.
    case reask
}

public enum ConsentNotice: Equatable, Sendable {
    case none
    case companyWide
    case modeChange
}

/// What the client does now. Pure data: the UI only shows it.
public struct ConsentVerdict: Equatable, Sendable {
    public static var captureOffText: String { UiText.get("Consent_CaptureOffByAdmin") }

    public var status: ConsentStatus
    public var mayRecord: Bool
    public var mode: RecordingMode?
    public var prompt: ConsentPrompt
    public var notice: ConsentNotice
    public var canWithdraw: Bool
    public var canGiveConsent: Bool
    /// The verified text for the prompt and for "Give consent again". Nil when none is offered.
    public var offeredText: ServedText?
    /// The verified text of `notice`.
    public var noticeText: ServedText?
    public var operations: DeviceOperations?

    public init(
        status: ConsentStatus,
        mayRecord: Bool,
        mode: RecordingMode?,
        prompt: ConsentPrompt,
        notice: ConsentNotice,
        canWithdraw: Bool,
        canGiveConsent: Bool,
        offeredText: ServedText?,
        noticeText: ServedText?,
        operations: DeviceOperations? = nil
    ) {
        self.status = status
        self.mayRecord = mayRecord
        self.mode = mode
        self.prompt = prompt
        self.notice = notice
        self.canWithdraw = canWithdraw
        self.canGiveConsent = canGiveConsent
        self.offeredText = offeredText
        self.noticeText = noticeText
        self.operations = operations
    }

    public static func noRecording(_ status: ConsentStatus, mode: RecordingMode? = nil)
        -> ConsentVerdict
    {
        ConsentVerdict(
            status: status, mayRecord: false, mode: mode, prompt: .none, notice: .none,
            canWithdraw: false, canGiveConsent: false, offeredText: nil, noticeText: nil)
    }

    /// The operational settings of the policy behind this verdict. Today's defaults when there
    /// is none.
    public var settings: DeviceOperations { operations ?? .default }

    public var statusText: String {
        switch status {
        case .notSetUp: return UiText.get("Consent_NotSetUp")
        case .setupNotFinished: return UiText.get("Consent_SetupNotFinished")
        case .updateRequired: return UiText.get("Consent_UpdateRequired")
        case .textError: return UiText.get("Consent_TextError")
        case .awaitingAnswer, .awaitingNewAnswer: return UiText.get("Consent_AwaitingAnswer")
        case .declined: return UiText.get("Consent_Declined")
        case .withdrawn: return UiText.get("Consent_Withdrawn")
        case .captureOffByAdmin: return ConsentVerdict.captureOffText
        case .companyWide: return UiText.get("Consent_CompanyWide")
        case .agreed: return UiText.get("Consent_Agreed")
        }
    }
}

/// The decision state machine. It has no I/O and no clock: the same inputs give the same verdict.
public enum ConsentEvaluator {
    /// - Parameters:
    ///   - policy: The latest valid policy, fetched or cached. Nil when there is none.
    ///   - refusedAsTooOld: The server answered 426 to this client.
    public static func evaluate(
        policy: DevicePolicy?,
        refusedAsTooOld: Bool,
        clientVersion: String,
        person: PersonConsentState
    ) -> ConsentVerdict {
        var verdict = evaluateCore(
            policy: policy, refusedAsTooOld: refusedAsTooOld, clientVersion: clientVersion,
            person: person)
        verdict.operations = policy?.operations
        return verdict
    }

    /// A person is told once per notice version and per capture mode. The marker changes with
    /// the mode and never changes the stored answer.
    public static func modeNoticeMarker(_ modeNotice: ServedText, mode: RecordingMode) -> String {
        modeNotice.version + "/" + mode.rawValue
    }

    private static func evaluateCore(
        policy: DevicePolicy?,
        refusedAsTooOld: Bool,
        clientVersion: String,
        person: PersonConsentState
    ) -> ConsentVerdict {
        if refusedAsTooOld
            || (policy.map { ClientVersion.isBelow(clientVersion, $0.minClientVersion) } ?? false)
        {
            return .noRecording(.updateRequired)
        }
        guard let policy else { return .noRecording(.notSetUp) }
        if policy.status == DevicePolicy.statusAwaitingAdminFirstRun {
            return .noRecording(.setupNotFinished)
        }
        guard policy.status == DevicePolicy.statusActive, let mode = policy.mode,
            let consent = policy.consent
        else { return .noRecording(.notSetUp) }

        // A switch, not a pause: off stays off while the policy says so, whatever the person answered.
        if policy.operations?.captureEnabled == false {
            return .noRecording(.captureOffByAdmin, mode: mode)
        }

        let answer = person.answer
        if let answer, answer.decision == .declined || answer.decision == .withdrawn {
            // A personal decline or withdrawal beats company-wide consent and every new text version.
            let again = consent.text.flatMap { $0.hashMatches() ? $0 : nil }
            return ConsentVerdict(
                status: answer.decision == .declined ? .declined : .withdrawn,
                mayRecord: false, mode: mode, prompt: .none, notice: .none, canWithdraw: false,
                canGiveConsent: again != nil, offeredText: again, noticeText: nil)
        }

        switch consent.policy {
        case .perPerson:
            return evaluatePerPerson(consent, mode: mode, answer: answer, person: person)
        case .companyWide:
            let pending = consent.notice.map { person.companyNoticeVersion != $0.version } ?? false
            return recording(
                .companyWide, consent, mode: mode, person: person, companyNoticePending: pending)
        }
    }

    private static func evaluatePerPerson(
        _ consent: ConsentSettings, mode: RecordingMode, answer: ConsentAnswer?,
        person: PersonConsentState
    ) -> ConsentVerdict {
        guard let text = consent.text, text.hashMatches() else {
            return .noRecording(.textError, mode: mode)
        }
        guard let answer else {
            return ConsentVerdict(
                status: .awaitingAnswer, mayRecord: false, mode: mode, prompt: .ask, notice: .none,
                canWithdraw: false, canGiveConsent: false, offeredText: text, noticeText: nil)
        }
        if answer.textVersion != text.version {
            return ConsentVerdict(
                status: .awaitingNewAnswer, mayRecord: false, mode: mode, prompt: .reask,
                notice: .none, canWithdraw: false, canGiveConsent: false, offeredText: text,
                noticeText: nil)
        }
        return recording(.agreed, consent, mode: mode, person: person, companyNoticePending: false)
    }

    private static func recording(
        _ status: ConsentStatus, _ consent: ConsentSettings, mode: RecordingMode,
        person: PersonConsentState, companyNoticePending: Bool
    ) -> ConsentVerdict {
        var kind = ConsentNotice.none
        var noticeText: ServedText?
        if companyNoticePending {
            kind = .companyWide
            noticeText = consent.notice
        } else if let modeNotice = consent.modeNotice,
            person.modeNoticeMarker != modeNoticeMarker(modeNotice, mode: mode)
        {
            kind = .modeChange
            noticeText = modeNotice
        }

        // A notice that cannot be shown as served stops recording, like a consent text that
        // fails its hash.
        if let noticeText, !noticeText.hashMatches() {
            return .noRecording(.textError, mode: mode)
        }
        return ConsentVerdict(
            status: status, mayRecord: true, mode: mode, prompt: .none, notice: kind,
            canWithdraw: true, canGiveConsent: false, offeredText: nil, noticeText: noticeText)
    }
}
