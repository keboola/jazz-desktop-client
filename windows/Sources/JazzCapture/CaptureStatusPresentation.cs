using JazzCaptureCore.Localization;

namespace JazzCapture;

internal enum CapturePresentationState
{
    Idle,
    Recording,
    SafeStopPending,
    SafeStopFaulted,
}

internal readonly record struct CaptureStatusPresentation(
    CapturePresentationState State,
    bool ShowsRecording,
    string Status,
    string ActionText,
    bool ActionEnabled)
{
    internal static CaptureStatusPresentation Resolve(
        bool ownsActiveCapture,
        bool safeStopPending,
        bool safeStopFaulted)
    {
        if (safeStopFaulted)
        {
            return new CaptureStatusPresentation(
                CapturePresentationState.SafeStopFaulted,
                false,
                UiText.Get("Status_SafeStopFaulted"),
                UiText.Get("Status_SafeStopFaultedAction"),
                false);
        }

        if (safeStopPending)
        {
            return new CaptureStatusPresentation(
                CapturePresentationState.SafeStopPending,
                false,
                UiText.Get("Status_SafeStopPending"),
                UiText.Get("Status_RetrySafeStop"),
                true);
        }

        return ownsActiveCapture
            ? new CaptureStatusPresentation(
                CapturePresentationState.Recording,
                true,
                UiText.Get("Status_Recording"),
                UiText.Get("Tray_PauseCapture"),
                true)
            : new CaptureStatusPresentation(
                CapturePresentationState.Idle,
                false,
                UiText.Get("Status_Idle"),
                UiText.Get("Tray_ResumeCapture"),
                true);
    }
}
