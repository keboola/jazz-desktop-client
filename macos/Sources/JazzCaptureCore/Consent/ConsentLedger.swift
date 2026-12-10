import Foundation

/// The raw values are the ledger file spelling; ``wireValue`` is the `POST /device/consent` one.
public enum ConsentDecision: String, Codable, Equatable, Sendable {
    case agreed = "Agreed"
    case declined = "Declined"
    case withdrawn = "Withdrawn"

    public var wireValue: String { rawValue.lowercased() }
}

/// One decision of the person. `posted` is false until the server accepted it. A declined or
/// withdrawn answer applies at once and is posted again until it is accepted.
public struct ConsentAnswer: Codable, Equatable, Sendable {
    public var decision: ConsentDecision
    public var textVersion: String?
    public var textHash: String?
    public var captureMode: String?
    public var at: Date
    public var posted: Bool

    public init(
        decision: ConsentDecision, textVersion: String?, textHash: String?, captureMode: String?,
        at: Date, posted: Bool
    ) {
        self.decision = decision
        self.textVersion = textVersion
        self.textHash = textHash
        self.captureMode = captureMode
        self.at = at
        self.posted = posted
    }
}

/// What this computer knows about one person: the last answer and the notices already shown.
public struct PersonConsentState: Codable, Equatable, Sendable {
    public var answer: ConsentAnswer?
    public var companyNoticeVersion: String?
    public var modeNoticeMarker: String?

    public init(answer: ConsentAnswer?, companyNoticeVersion: String?, modeNoticeMarker: String?) {
        self.answer = answer
        self.companyNoticeVersion = companyNoticeVersion
        self.modeNoticeMarker = modeNoticeMarker
    }

    public static let empty = PersonConsentState(
        answer: nil, companyNoticeVersion: nil, modeNoticeMarker: nil)
}

/// The `consent-state.json` file, with the field names of the Windows client. A broken file
/// reads as empty and never grants consent.
public struct ConsentLedger: Codable, Equatable, Sendable {
    public static let currentSchema = 1

    public var schema: Int
    public var lastIdentity: ConsentIdentity?
    public var people: [String: PersonConsentState]
    public var policyETag: String?

    public init(
        schema: Int = ConsentLedger.currentSchema,
        lastIdentity: ConsentIdentity? = nil,
        people: [String: PersonConsentState] = [:],
        policyETag: String? = nil
    ) {
        self.schema = schema
        self.lastIdentity = lastIdentity
        self.people = people
        self.policyETag = policyETag
    }

    public static var empty: ConsentLedger { ConsentLedger() }

    public func person(_ storeKey: String) -> PersonConsentState {
        people[storeKey] ?? .empty
    }

    public func toJSON() -> String {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        encoder.dateEncodingStrategy = .custom { date, encoder in
            var container = encoder.singleValueContainer()
            try container.encode(
                Date.ISO8601FormatStyle(includingFractionalSeconds: true).format(date))
        }
        guard let data = try? encoder.encode(self) else { return "{}" }
        return String(decoding: data, as: UTF8.self)
    }

    public static func parse(_ json: String?) -> ConsentLedger {
        guard let json, !json.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            return .empty
        }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .custom { decoder in
            let container = try decoder.singleValueContainer()
            let text = try container.decode(String.self)
            for style in [
                Date.ISO8601FormatStyle(includingFractionalSeconds: true),
                Date.ISO8601FormatStyle(),
            ] {
                if let date = try? style.parse(text) { return date }
            }
            throw DecodingError.dataCorruptedError(
                in: container, debugDescription: "Not an ISO 8601 time: \(text)")
        }
        guard let ledger = try? decoder.decode(ConsentLedger.self, from: Data(json.utf8)),
            ledger.schema == currentSchema
        else { return .empty }
        return ledger
    }
}
