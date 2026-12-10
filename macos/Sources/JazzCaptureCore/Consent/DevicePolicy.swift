import Foundation

/// A text the server serves: the body, its version and the SHA-256 the server computed.
public struct ServedText: Equatable, Sendable {
    public var version: String
    public var sha256: String
    public var body: String

    public init(version: String, sha256: String, body: String) {
        self.version = version
        self.sha256 = sha256
        self.body = body
    }

    /// True when SHA-256 of the UTF-8 bytes of `body` equals `sha256`, in any case.
    public func hashMatches() -> Bool {
        ServedText.sha256Hex(of: body) == sha256.lowercased()
    }

    /// Lowercase hex SHA-256 of the UTF-8 bytes of `text`.
    public static func sha256Hex(of text: String) -> String {
        var hasher = JazzArchiveSHA256()
        hasher.update(Data(text.utf8))
        return hasher.finalizeHex()
    }
}

public enum ConsentPolicyKind: Equatable, Sendable {
    case perPerson
    case companyWide
}

public struct ConsentSettings: Equatable, Sendable {
    public var policy: ConsentPolicyKind
    public var text: ServedText?
    public var notice: ServedText?
    public var modeNotice: ServedText?

    public init(
        policy: ConsentPolicyKind, text: ServedText?, notice: ServedText?, modeNotice: ServedText?
    ) {
        self.policy = policy
        self.text = text
        self.notice = notice
        self.modeNotice = modeNotice
    }
}

/// The answer of `GET /device/policy`. The client takes the capture mode, the consent policy
/// and every text from here. It builds none of them in.
public struct DevicePolicy: Equatable, Sendable {
    public static let kind = "jazz-windows-client-policy"
    public static let schema = 1
    public static let statusActive = "active"
    public static let statusAwaitingAdminFirstRun = "awaiting_admin_first_run"
    public static let defaultRefreshSeconds = 300
    public static let minimumRefreshSeconds = 30
    public static let maximumRefreshSeconds = 3600
    public static let maximumDocumentBytes = 512 * 1024

    public var status: String
    public var refreshSeconds: Int
    public var minClientVersion: String?
    public var mode: RecordingMode?
    public var consent: ConsentSettings?
    public var operations: DeviceOperations?

    public init(
        status: String,
        refreshSeconds: Int,
        minClientVersion: String?,
        mode: RecordingMode?,
        consent: ConsentSettings?,
        operations: DeviceOperations? = nil
    ) {
        self.status = status
        self.refreshSeconds = refreshSeconds
        self.minClientVersion = minClientVersion
        self.mode = mode
        self.consent = consent
        self.operations = operations
    }

    /// Nil for anything that is not a policy document of this kind and schema.
    public static func parse(_ json: String) -> DevicePolicy? {
        guard json.utf8.count <= maximumDocumentBytes,
            let root = PolicyJSON.object(json),
            PolicyJSON.string(root, "kind") == kind,
            PolicyJSON.int32(root, "schema") == schema,
            let status = PolicyJSON.string(root, "status"), !status.isEmpty
        else { return nil }

        var refresh = defaultRefreshSeconds
        if let seconds = PolicyJSON.int32(root, "consentRefreshSeconds") {
            refresh = min(max(seconds, minimumRefreshSeconds), maximumRefreshSeconds)
        }
        let mode = RecordingMode.parse(
            PolicyJSON.string(root, "recording_mode") ?? PolicyJSON.string(root, "recordingMode"))
        return DevicePolicy(
            status: status,
            refreshSeconds: refresh,
            minClientVersion: PolicyJSON.string(root, "minClientVersion"),
            mode: mode,
            consent: parseConsent(root),
            operations: DeviceOperations.parse(root))
    }

    private static func parseConsent(_ root: [String: JazzArchiveJSONValue]) -> ConsentSettings? {
        guard let consent = PolicyJSON.object(root, "consent") else { return nil }
        let kind: ConsentPolicyKind
        switch PolicyJSON.string(consent, "policy") {
        case "per_person": kind = .perPerson
        case "company_wide": kind = .companyWide
        default: return nil
        }
        return ConsentSettings(
            policy: kind,
            text: text(consent, "text"),
            notice: text(consent, "notice"),
            modeNotice: text(consent, "modeNotice"))
    }

    private static func text(_ parent: [String: JazzArchiveJSONValue], _ name: String) -> ServedText? {
        guard let element = PolicyJSON.object(parent, name),
            let version = PolicyJSON.string(element, "version"), !version.isEmpty,
            let sha256 = PolicyJSON.string(element, "sha256"), !sha256.isEmpty,
            let body = PolicyJSON.string(element, "body"), !body.isEmpty
        else { return nil }
        return ServedText(version: version, sha256: sha256, body: body)
    }
}

/// Compares dotted client versions such as `0.27.1`.
public enum ClientVersion {
    /// True when `current` is older than `minimum`. An unreadable value is not older.
    public static func isBelow(_ current: String, _ minimum: String?) -> Bool {
        guard let minimum, !minimum.trimmingCharacters(in: .whitespaces).isEmpty,
            let have = components(current), let need = components(minimum)
        else { return false }
        return have.lexicographicallyPrecedes(need)
    }

    /// Two to four non-negative numbers, padded to four, as .NET `Version` reads them.
    private static func components(_ value: String) -> [Int32]? {
        let parts = value.split(separator: ".", omittingEmptySubsequences: false)
        guard (2...4).contains(parts.count) else { return nil }
        var numbers: [Int32] = []
        for part in parts {
            guard !part.isEmpty, part.allSatisfy({ $0.isASCII && $0.isNumber }),
                let number = Int32(part)
            else { return nil }
            numbers.append(number)
        }
        while numbers.count < 4 { numbers.append(0) }
        return numbers
    }
}

/// Secrets in a served policy document. They are read once and never cached.
public enum DevicePolicyDocument {
    static let secretFields = ["filesToken", "streamUrl"]

    /// The policy without `filesToken` and `streamUrl`, so no secret reaches the cache file.
    public static func withoutSecrets(_ json: String) -> String {
        guard var root = PolicyJSON.object(json) else { return json }
        for field in secretFields { root.removeValue(forKey: field) }
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        guard let data = try? encoder.encode(JazzArchiveJSONValue.object(root)) else { return json }
        return String(decoding: data, as: UTF8.self)
    }
}

/// Typed reads of the policy document. A value of the wrong JSON type reads as missing.
enum PolicyJSON {
    static func object(_ json: String) -> [String: JazzArchiveJSONValue]? {
        guard case .object(let root)? = try? JSONDecoder().decode(
            JazzArchiveJSONValue.self, from: Data(json.utf8))
        else { return nil }
        return root
    }

    static func object(_ parent: [String: JazzArchiveJSONValue], _ name: String)
        -> [String: JazzArchiveJSONValue]?
    {
        if case .object(let value)? = parent[name] { return value }
        return nil
    }

    static func string(_ parent: [String: JazzArchiveJSONValue], _ name: String) -> String? {
        if case .string(let value)? = parent[name] { return value }
        return nil
    }

    static func bool(_ parent: [String: JazzArchiveJSONValue], _ name: String) -> Bool? {
        if case .bool(let value)? = parent[name] { return value }
        return nil
    }

    /// An integer in the 32-bit range, as .NET `TryGetInt32` reads it.
    static func int32(_ parent: [String: JazzArchiveJSONValue], _ name: String) -> Int? {
        if case .integer(let value)? = parent[name], let small = Int32(exactly: value) {
            return Int(small)
        }
        return nil
    }
}
