import Foundation
import JazzCaptureCore

/// The `dev.jazz.capture` preference domain as macOS resolves it: a configuration profile
/// (managed preferences) first, then the user's own values.
struct SystemManagedPreferenceSource: LayeredManagedPreferenceSource {
    private let domain = ManagedConfiguration.domain as CFString

    func value(forKey key: String) -> Any? {
        CFPreferencesCopyAppValue(key as CFString, domain)
    }

    func isForced(_ key: String) -> Bool {
        CFPreferencesAppValueIsForced(key as CFString, domain)
    }

    func managedLayerValue(forKey key: String) -> Any? {
        isForced(key) ? value(forKey: key) : nil
    }

    func userLayerValue(forKey key: String) -> Any? {
        CFPreferencesCopyValue(
            key as CFString, domain, kCFPreferencesCurrentUser, kCFPreferencesAnyHost)
    }
}

enum ManagedSettings {
    static var source: LayeredManagedPreferenceSource = SystemManagedPreferenceSource()

    /// The values built into this build (Info.plist, stamped by build-app.sh). Empty by default:
    /// Entra ID enrollment then needs a profile or a user preference, as on Windows.
    static var builtInEntra: (url: String?, clientId: String?, apiId: String?) {
        let info = Bundle.main.infoDictionary
        return (
            info?["JazzDefaultEnrollmentServerUrl"] as? String,
            info?["JazzDefaultEntraClientId"] as? String,
            info?["JazzDefaultEntraApiId"] as? String
        )
    }

    static func entraEnrollment() -> EntraEnrollmentRead {
        EntraEnrollmentConfiguration.read(source, builtIn: builtInEntra)
    }

    static var captureAtLaunch: ManagedCaptureAtLaunch { ManagedCaptureAtLaunch.read(source) }

    static var deliveryPolicy: ManagedDeliveryPolicy? { ManagedDeliveryPolicy.read(source) }

    /// The profile's `RecordingMode` string, or nil when no profile forces it.
    static var recordingModeValue: String? {
        let key = ManagedConfiguration.Key.recordingMode
        guard source.isForced(key) else { return nil }
        return source.value(forKey: key) as? String
    }
}
