import Foundation

/// Fleet recording behaviour: always-on capture or explicit start/stop sessions.
/// Same as `RecordingMode` of the Windows client.
public enum RecordingMode: String, Codable, Equatable, Sendable {
    case session
    case continuous

    /// Reads `session` or `continuous` in any case, from the device policy or from a
    /// configuration profile. Any other value, or nil, gives nil.
    public static func parse(_ value: String?) -> RecordingMode? {
        guard let value else { return nil }
        return RecordingMode(rawValue: value.lowercased())
    }
}

/// Where the effective recording mode came from.
public enum RecordingModeSource: Equatable, Sendable {
    case `default`
    case managedPolicy
    case remotePolicy
}

/// The recording mode a running client applies. The mode of the device policy wins over the
/// configuration profile; both fall back to ``RecordingMode/session``.
public struct EffectiveRecordingMode: Equatable, Sendable {
    public let mode: RecordingMode
    public let source: RecordingModeSource
    public let usingDocumentedDefault: Bool

    public init(mode: RecordingMode, source: RecordingModeSource, usingDocumentedDefault: Bool) {
        self.mode = mode
        self.source = source
        self.usingDocumentedDefault = usingDocumentedDefault
    }

    public static let sessionDefault = EffectiveRecordingMode(
        mode: .session, source: .default, usingDocumentedDefault: true)

    public static func resolve(
        remotePolicyMode: RecordingMode?, managedPolicyMode: RecordingMode?
    ) -> EffectiveRecordingMode {
        if let remotePolicyMode {
            return EffectiveRecordingMode(
                mode: remotePolicyMode, source: .remotePolicy, usingDocumentedDefault: false)
        }
        if let managedPolicyMode {
            return EffectiveRecordingMode(
                mode: managedPolicyMode, source: .managedPolicy, usingDocumentedDefault: false)
        }
        return sessionDefault
    }

    public var trayDescription: String {
        if usingDocumentedDefault { return UiText.get("RecordingMode_SessionDefault") }
        return mode == .continuous
            ? UiText.get("RecordingMode_Continuous")
            : UiText.get("RecordingMode_Session")
    }
}

/// The one-time decision after the startup safety checks: may startup start capture once.
/// Credentials, enrollment and login items are not inputs: none of them is consent to capture.
public enum CaptureStartupDecision {
    /// Continuous mode starts unless the person paused it. Session mode starts only with
    /// capture at launch on and not paused.
    public static func shouldStart(
        ownsSingleInstance: Bool,
        initializationSucceeded: Bool,
        recoveryCompleted: Bool,
        captureAtLaunchEnabled: Bool,
        captureAtLaunchPaused: Bool,
        recordingMode: RecordingMode = .session
    ) -> Bool {
        let wantsCapture = recordingMode == .continuous
            ? !captureAtLaunchPaused
            : captureAtLaunchEnabled && !captureAtLaunchPaused
        return ownsSingleInstance && initializationSucceeded && recoveryCompleted && wantsCapture
    }
}
