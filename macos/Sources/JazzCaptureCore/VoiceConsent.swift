import Foundation

/// The person's lasting voice choice, persisted in settings. Same fields as the Windows
/// `HostSettings` narration trio (`NarrationEnabled`, `SuppressVoicePrompt`, `VoiceConsentEpoch`).
public struct VoiceConsentState: Equatable, Sendable {
    public var narrationEnabled: Bool
    public var suppressPrompt: Bool
    public var epoch: Int

    public init(narrationEnabled: Bool = false, suppressPrompt: Bool = false, epoch: Int = 0) {
        self.narrationEnabled = narrationEnabled
        self.suppressPrompt = suppressPrompt
        self.epoch = epoch
    }
}

/// Local voice-consent rules, ported from the Windows `VoiceConsent`. Capture never depends on the
/// prompt; a declined or skipped answer still opens the label without audio.
public enum VoiceConsent {
    public static func shouldPrompt(_ state: VoiceConsentState) -> Bool {
        !state.suppressPrompt
    }

    public static func recordWithoutPrompt(_ state: VoiceConsentState) -> Bool {
        state.suppressPrompt && state.narrationEnabled
    }

    /// Only "Don't ask again" makes the answer lasting; otherwise the next label asks again.
    public static func afterPrompt(
        _ state: VoiceConsentState, record: Bool, dontAskAgain: Bool
    ) -> VoiceConsentState {
        guard dontAskAgain else { return state }
        var next = state
        next.narrationEnabled = record
        next.suppressPrompt = true
        return next
    }

    /// On: voice is allowed and the next label asks again. Off: do not record and do not ask.
    public static func afterSettingsToggle(
        _ state: VoiceConsentState, enabled: Bool
    ) -> VoiceConsentState {
        var next = state
        next.narrationEnabled = enabled
        next.suppressPrompt = !enabled
        return next
    }

    /// A higher company epoch from the device policy clears the lasting answer and asks again.
    public static func afterPolicyEpoch(_ state: VoiceConsentState, epoch: Int) -> VoiceConsentState {
        guard epoch > state.epoch else { return state }
        return VoiceConsentState(narrationEnabled: false, suppressPrompt: false, epoch: epoch)
    }

    /// Whether a device policy that turns narration off ends the open label now, without the
    /// end-state question, so the microphone stops at once.
    public static func policyEndsNarratedLabel(
        captureNarration: Bool, capturing: Bool, narrationRecording: Bool
    ) -> Bool {
        !captureNarration && capturing && narrationRecording
    }
}
