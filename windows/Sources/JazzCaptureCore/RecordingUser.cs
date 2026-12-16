using JazzCaptureCore.Consent;

namespace JazzCaptureCore;

/// <summary>The user and machine names one capture puts on its OTLP records.</summary>
/// <param name="User"><c>enduser.id</c> and <c>service.instance.id</c>.</param>
/// <param name="Host"><c>host.name</c>.</param>
/// <param name="Anonymous">
/// Anonymous mode: the records carry no <c>device.id</c>, and the user profile folder is hidden in
/// application paths.
/// </param>
public sealed record RecordingLabels(string User, string Host, bool Anonymous = false);

/// <summary>
/// The user a recording belongs to: <c>enduser.id</c> and <c>service.instance.id</c> on every OTLP
/// record, and the machine it was recorded on: <c>host.name</c>. The Jazz web app finds a person's
/// recordings by their Entra ID sign-in name, so a device with Entra ID enrollment labels recordings
/// with that name and not with the Windows login name. A company that chose anonymous recordings
/// gets the random ID of this Windows profile instead of both names.
/// </summary>
public static class RecordingUser
{
    /// <summary>The text that replaces the user profile folder in an anonymous recording.</summary>
    public const string ProfilePlaceholder = "%USERPROFILE%";

    /// <summary>
    /// In anonymous mode the random ID of this profile, as user and as machine. Otherwise the Entra
    /// ID account name (the UPN, normally the work email) on a device with Entra ID enrollment, else
    /// the Windows login name, and the real machine name.
    /// </summary>
    /// <param name="windowsUser">The Windows login name (<c>Environment.UserName</c>).</param>
    /// <param name="machineName">The machine name (<c>Environment.MachineName</c>).</param>
    /// <param name="entraConfigured">The device has Entra ID enrollment settings.</param>
    /// <param name="entraAccountName">
    /// The account name of the last Entra ID token, or <see langword="null"/> before the first one.
    /// A name that is not in email form is ignored.
    /// </param>
    /// <param name="mode">The <c>recordingIdentity</c> mode of the device policy.</param>
    /// <param name="anonymousId">Gives the random ID of this profile. Called only in anonymous mode.</param>
    public static RecordingLabels Resolve(
        string windowsUser,
        string machineName,
        bool entraConfigured,
        string? entraAccountName,
        RecordingIdentityMode mode,
        Func<string> anonymousId)
    {
        if (mode == RecordingIdentityMode.Anonymous)
        {
            string id = anonymousId();
            return new RecordingLabels(id, id, Anonymous: true);
        }

        string? name = entraAccountName?.Trim();
        string recordingUser = entraConfigured && !string.IsNullOrEmpty(name) && name.Contains('@') ? name : windowsUser;
        return new RecordingLabels(recordingUser, machineName);
    }

    /// <summary>
    /// Replaces the user profile folder (for example <c>C:\Users\jnovak</c>, which holds the Windows
    /// login name) with <see cref="ProfilePlaceholder"/> in the application path and the
    /// <c>app://</c> URL that the client adds to an event. Captured screen content is not changed.
    /// </summary>
    public static ActivityEvent HideProfileFolder(ActivityEvent activityEvent, string profileFolder)
    {
        string folder = profileFolder.TrimEnd('\\', '/');
        if (folder.Length == 0) return activityEvent;

        return activityEvent with
        {
            Url = Hide(activityEvent.Url, folder),
            Application = activityEvent.Application is { } application
                ? application with { Value = Hide(application.Value, folder) }
                : null,
        };
    }

    private static string Hide(string text, string folder)
    {
        int start = 0;
        var result = new System.Text.StringBuilder(text.Length);
        while (true)
        {
            int found = text.IndexOf(folder, start, StringComparison.OrdinalIgnoreCase);
            if (found < 0) break;
            int end = found + folder.Length;
            // Only the whole folder: C:\Users\jan must not change C:\Users\jana.
            if (end < text.Length && text[end] is not ('\\' or '/'))
            {
                result.Append(text, start, end - start);
                start = end;
                continue;
            }

            result.Append(text, start, found - start).Append(ProfilePlaceholder);
            start = end;
        }

        return result.Append(text, start, text.Length - start).ToString();
    }
}
