import Foundation

/// Where the server resolved `capture.enabled` from. Display and debugging only.
public enum CaptureSource: Equatable, Sendable {
    case unknown
    case company
    case department
    case person
}

/// The operational settings the Jazz server hands out in the device policy: capture on/off, the
/// screenshot, narration and clipboard switches, the automatic update switch, the enforced
/// exclusions, forced secret masking, the pause reminder, the offline retention and the Jazz web
/// app address. Every field has the value of a client that never received it, so an older
/// server changes nothing.
public struct DeviceOperations: Equatable, Sendable {
    public static let maximumPauseReminderMinutes = 24 * 60
    public static let defaultOfflineRetentionHours = 48
    public static let minimumOfflineRetentionHours = 1
    public static let maximumOfflineRetentionHours = 168

    /// What a policy without any of the new fields means: today's behaviour.
    public static let `default` = DeviceOperations()

    /// False means the client does not record and keeps checking the policy.
    public var captureEnabled = true
    public var captureSource = CaptureSource.unknown
    /// False means the client takes no screenshots. True means the user setting decides.
    public var captureScreenshots = true
    /// False means voice narration is not available and the client does not ask for voice
    /// consent. True means the user setting decides.
    public var captureNarration = true
    /// False means a paste event carries no clipboard text. The event itself stays.
    public var captureClipboard = true
    /// How long undelivered events are kept, in hours. The size limits stay in the client.
    public var offlineRetentionHours = DeviceOperations.defaultOfflineRetentionHours
    /// The Jazz web app address for every "open Jazz" link: absolute `https`, ending with `/`.
    /// Nil when the server does not know it.
    public var commandCenterURL: String?
    /// The company setting "identity in recordings" (`recordingIdentity.mode`).
    public var recordingIdentity = RecordingIdentityMode.email
    /// False means the client neither downloads nor installs updates.
    public var autoUpdate = true
    /// Normalized denylist entries the user cannot remove.
    public var enforcedExcludedApps: [String] = []
    /// True when the secret scanner must run and the user cannot turn it off.
    public var forceMaskSecrets = false
    /// The pause reminder in minutes. 0 means none. Nil means the server did not say.
    public var pauseReminderMinutes: Int?
    /// The company voice-consent epoch. A higher value asks again for voice consent.
    /// Nil means no reset.
    public var voiceConsentEpoch: Int?

    public init() {}

    /// Reads the operational top-level fields of the policy. A missing or unreadable field keeps
    /// its default.
    static func parse(_ root: [String: JazzArchiveJSONValue]) -> DeviceOperations {
        var operations = DeviceOperations()
        if let capture = PolicyJSON.object(root, "capture") {
            operations.captureEnabled = PolicyJSON.bool(capture, "enabled") ?? true
            operations.captureScreenshots = PolicyJSON.bool(capture, "screenshots") ?? true
            operations.captureNarration = PolicyJSON.bool(capture, "narration") ?? true
            operations.captureClipboard = PolicyJSON.bool(capture, "clipboard") ?? true
            switch PolicyJSON.string(capture, "source") {
            case "company": operations.captureSource = .company
            case "department": operations.captureSource = .department
            case "person": operations.captureSource = .person
            default: operations.captureSource = .unknown
            }
        }

        if let update = PolicyJSON.object(root, "update"), let auto = PolicyJSON.bool(update, "auto") {
            operations.autoUpdate = auto
        }

        if let protection = PolicyJSON.object(root, "protection") {
            if case .array(let apps)? = protection["enforcedExcludedApps"] {
                operations.enforcedExcludedApps = normalizeExcludedApps(apps.compactMap {
                    if case .string(let value) = $0 { return value }
                    return nil
                })
            }
            // The contract default for a policy that has a protection block is true.
            operations.forceMaskSecrets = PolicyJSON.bool(protection, "maskSecrets") != false
        }

        if let minutes = PolicyJSON.int32(root, "pauseReminderMinutes"), minutes >= 0 {
            operations.pauseReminderMinutes = min(minutes, maximumPauseReminderMinutes)
        }

        if let epoch = PolicyJSON.int32(root, "voiceConsentEpoch"), epoch >= 0 {
            operations.voiceConsentEpoch = epoch
        }

        if let offline = PolicyJSON.object(root, "offline"),
            let hours = PolicyJSON.int32(offline, "retentionHours"),
            (minimumOfflineRetentionHours...maximumOfflineRetentionHours).contains(hours)
        {
            operations.offlineRetentionHours = hours
        }

        if let url = normalizeCommandCenterURL(PolicyJSON.string(root, "commandCenterUrl")),
            url.hasSuffix("/")
        {
            operations.commandCenterURL = url
        }
        if PolicyJSON.string(PolicyJSON.object(root, "recordingIdentity") ?? [:], "mode") == "anonymous" {
            operations.recordingIdentity = .anonymous
        }
        return operations
    }

    /// Trimmed, blanks dropped, de-duplicated ignoring case (the first spelling stays), sorted
    /// ignoring case. Same rule as `ApplicationDenylist.Normalize` of the Windows client.
    static func normalizeExcludedApps(_ entries: [String]) -> [String] {
        var seen = Set<String>()
        var kept: [String] = []
        for entry in entries {
            let trimmed = entry.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty, seen.insert(trimmed.uppercased()).inserted else { continue }
            kept.append(trimmed)
        }
        return kept.sorted { $0.uppercased() < $1.uppercased() }
    }

    /// The trimmed value when it is an absolute `https` URL with a host and no user info.
    static func normalizeCommandCenterURL(_ raw: String?) -> String? {
        guard let value = raw?.trimmingCharacters(in: .whitespacesAndNewlines), !value.isEmpty,
            let components = URLComponents(string: value),
            components.scheme?.lowercased() == "https",
            let host = components.host, !host.isEmpty,
            components.user == nil, components.password == nil
        else { return nil }
        return value
    }
}
