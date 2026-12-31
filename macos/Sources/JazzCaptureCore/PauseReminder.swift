import Foundation

/// When Jazz reminds the person that capture is paused, and how often. Same rule as the Windows
/// tray (`TrayHost.IsPauseReminderDue`): a reminder repeats while the administrator allows capture
/// and the person stopped a capture that would otherwise run.
public enum PauseReminder {
    /// The interval when the device policy does not set `pauseReminderMinutes`.
    public static let defaultMinutes = 30

    /// The reminder interval in seconds, or nil when the policy turns the reminder off (0).
    public static func interval(policyMinutes: Int?) -> TimeInterval? {
        let minutes = policyMinutes ?? defaultMinutes
        return minutes > 0 ? TimeInterval(minutes) * 60 : nil
    }

    /// True while a reminder is due: capture is allowed but not running because the person stopped
    /// it, in continuous mode or in session mode with capture at launch on. A stop of a session the
    /// person started by hand is not a pause.
    public static func isDue(
        captureEnabled: Bool,
        mayRecord: Bool,
        capturing: Bool,
        pausedByUser: Bool,
        continuous: Bool,
        captureAtLaunch: Bool
    ) -> Bool {
        captureEnabled && mayRecord && !capturing && pausedByUser && (continuous || captureAtLaunch)
    }
}
