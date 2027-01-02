import Foundation

/// Values an administrator sets for the `dev.jazz.capture` preference domain, normally with a
/// configuration profile (Intune for macOS, Jamf, …). This is the macOS form of the Windows
/// `HKLM\Software\Policies\Keboola\Jazz` and `HKCU\Software\Keboola\Jazz\Policy` keys: a value a
/// profile forces ranks like HKLM, a value the user's own preferences hold (`defaults write`)
/// ranks like HKCU, and the values built into the app come last.
public enum ManagedConfiguration {
    public static let domain = "dev.jazz.capture"

    public enum Key {
        public static let enrollmentServerURL = "EnrollmentServerUrl"
        public static let entraClientId = "EntraClientId"
        public static let entraApiId = "EntraApiId"
        public static let recordingMode = "RecordingMode"
        public static let captureAtLaunch = "CaptureAtLaunch"
        public static let deliveryPolicy = "DeliveryPolicy"
        /// UI language: `cs`, `sk`, or `en`. Forced by a configuration profile or set in user
        /// preferences for this domain (Windows: `Language` under the Keboola Jazz policy keys).
        public static let language = "Language"
    }

    /// Where a value came from, for the status text.
    public enum Origin: String, Equatable, Sendable {
        case profile = "configuration profile"
        case userPreference = "user preference"
        case builtIn = "built-in"
    }
}

/// Reads one preference domain. The app uses `CFPreferences`; tests use a dictionary.
public protocol ManagedPreferenceSource {
    func value(forKey key: String) -> Any?
    /// True when a configuration profile forces the key, so the user cannot change it.
    func isForced(_ key: String) -> Bool
}

/// A preference source backed by two dictionaries, for tests and previews.
public struct StaticManagedPreferenceSource: ManagedPreferenceSource {
    public var forced: [String: Any]
    public var user: [String: Any]

    public init(forced: [String: Any] = [:], user: [String: Any] = [:]) {
        self.forced = forced
        self.user = user
    }

    public func value(forKey key: String) -> Any? { forced[key] ?? user[key] }
    public func isForced(_ key: String) -> Bool { forced[key] != nil }
}

// MARK: - Entra ID enrollment settings

/// The Jazz server and the two Entra app registrations: the desktop client (`clientId`) and the
/// Jazz API whose scope the client asks for (`apiId`). None of these is a secret.
public struct EntraEnrollmentSettings: Equatable, Sendable {
    public static let scopeName = "Jazz.Device.Enroll"

    public let serverURL: String
    public let clientId: String
    public let apiId: String
    public let origin: ManagedConfiguration.Origin

    /// `{apiId}/Jazz.Device.Enroll`. The GUID form, as on Windows: the `api://` form is refused for
    /// a client that asks a token for a separate API registration with admin consent.
    public var scope: String { apiId + "/" + Self.scopeName }

    public var startURL: URL { URL(string: serverURL + "/device/entra/bundle/start")! }

    public func statusURL(jobId: String) -> URL {
        let escaped = jobId.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed.subtracting(
            CharacterSet(charactersIn: "/"))) ?? jobId
        return URL(string: serverURL + "/device/entra/bundle/status/" + escaped)!
    }

    public var policyURL: URL { URL(string: serverURL + "/device/policy")! }
    public var consentURL: URL { URL(string: serverURL + "/device/consent")! }
}

public struct EntraEnrollmentRead: Equatable, Sendable {
    public let settings: EntraEnrollmentSettings?
    /// Set when a source holds an incomplete or invalid set. It is shown, not treated as "off".
    public let detail: String?
}

public enum EntraEnrollmentConfiguration {
    static let keys = [
        ManagedConfiguration.Key.enrollmentServerURL,
        ManagedConfiguration.Key.entraClientId,
        ManagedConfiguration.Key.entraApiId,
    ]

    /// Reads the three values as one set from one place: a profile that forces any of them decides
    /// (an invalid forced set does not fall back), then the user's preferences, then `builtIn`.
    public static func read(
        _ source: ManagedPreferenceSource,
        builtIn: (url: String?, clientId: String?, apiId: String?) = (nil, nil, nil)
    ) -> EntraEnrollmentRead {
        if keys.contains(where: source.isForced) {
            return validate(
                url: source.isForced(keys[0]) ? source.value(forKey: keys[0]) : nil,
                clientId: source.isForced(keys[1]) ? source.value(forKey: keys[1]) : nil,
                apiId: source.isForced(keys[2]) ? source.value(forKey: keys[2]) : nil,
                origin: .profile)
        }
        let user = validate(
            url: source.value(forKey: keys[0]),
            clientId: source.value(forKey: keys[1]),
            apiId: source.value(forKey: keys[2]),
            origin: .userPreference)
        if user.settings != nil || user.detail != nil { return user }
        return validate(
            url: builtIn.url, clientId: builtIn.clientId, apiId: builtIn.apiId, origin: .builtIn)
    }

    static func validate(
        url: Any?, clientId: Any?, apiId: Any?, origin: ManagedConfiguration.Origin
    ) -> EntraEnrollmentRead {
        let rawURL = trimmed(url)
        let rawClient = trimmed(clientId)
        let rawApi = trimmed(apiId)
        if rawURL.isEmpty && rawClient.isEmpty && rawApi.isEmpty {
            return EntraEnrollmentRead(settings: nil, detail: nil)
        }
        guard let server = normalizeServerURL(rawURL),
            let client = canonicalGUID(rawClient),
            let api = canonicalGUID(rawApi)
        else {
            return EntraEnrollmentRead(
                settings: nil,
                detail: "The \(origin.rawValue) needs \(keys[0]) (an https URL), "
                    + "\(keys[1]) and \(keys[2]) (GUIDs).")
        }
        return EntraEnrollmentRead(
            settings: EntraEnrollmentSettings(
                serverURL: server, clientId: client, apiId: api, origin: origin),
            detail: nil)
    }

    /// An absolute https URL with a host, no user info, query or fragment; trailing `/` removed.
    public static func normalizeServerURL(_ raw: String) -> String? {
        guard !raw.isEmpty, !raw.contains("?"), !raw.contains("#"), !raw.contains(" "),
            let components = URLComponents(string: raw),
            components.scheme?.lowercased() == "https",
            let host = components.host, !host.isEmpty,
            components.user == nil, components.password == nil
        else { return nil }
        var value = raw
        while value.hasSuffix("/") { value.removeLast() }
        return value
    }

    /// Lowercase `8-4-4-4-12` form, or nil.
    public static func canonicalGUID(_ raw: String) -> String? {
        guard raw.count == 36, let uuid = UUID(uuidString: raw) else { return nil }
        return uuid.uuidString.lowercased()
    }

    private static func trimmed(_ value: Any?) -> String {
        (value as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
    }
}

// MARK: - Capture at launch, recording mode, delivery

/// What an administrator set for capture at launch. `true` turns it on; `false` has no opinion
/// and falls through to the user's setting (a profile cannot force it off, as on Windows); any
/// other value forces it off at that rank.
public enum ManagedCaptureAtLaunch: Equatable, Sendable {
    case notSet
    case enabled
    case malformed

    public static func read(_ source: ManagedPreferenceSource) -> ManagedCaptureAtLaunch {
        let key = ManagedConfiguration.Key.captureAtLaunch
        guard source.isForced(key), let value = source.value(forKey: key) else { return .notSet }
        if let flag = value as? Bool { return flag ? .enabled : .notSet }
        if let number = value as? Int { return number == 1 ? .enabled : number == 0 ? .notSet : .malformed }
        return .malformed
    }

    /// The effective value: the profile when it has an opinion, else the user's own choice.
    public func effective(userChoice: Bool) -> Bool {
        switch self {
        case .enabled: return true
        case .malformed: return false
        case .notSet: return userChoice
        }
    }
}

/// The admin's choice of delivery, from `DeliveryPolicy` = `live` | `archive`.
public enum ManagedDeliveryPolicy: String, Equatable, Sendable {
    case live
    case archive

    public static func read(_ source: ManagedPreferenceSource) -> ManagedDeliveryPolicy? {
        let key = ManagedConfiguration.Key.deliveryPolicy
        guard source.isForced(key), let raw = source.value(forKey: key) as? String else { return nil }
        return ManagedDeliveryPolicy(
            rawValue: raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased())
    }
}

public enum EffectiveDelivery {
    /// The profile decides when it sets `DeliveryPolicy`. Otherwise a Mac that got its device
    /// bundle through Entra ID delivers live, as the Windows client does; any other Mac keeps the
    /// user's own choice.
    public static func usesLiveDelivery(
        managed: ManagedDeliveryPolicy?, entraProvisioned: Bool, userChoiceIsLive: Bool
    ) -> Bool {
        switch managed {
        case .live: return true
        case .archive: return false
        case nil: return entraProvisioned || userChoiceIsLive
        }
    }
}
