using System.IO;
using System.Security;
using JazzCaptureCore.Localization;

namespace JazzCapture;

/// <summary>Outcome of reading the <c>Language</c> policy value.</summary>
/// <param name="Language">The managed language code, or <see langword="null"/> when no location holds a valid one.</param>
/// <param name="Detail">Diagnostic detail when a value was present but not usable. Never contains the raw value.</param>
public sealed record LanguagePolicyRead(string? Language, string? Detail);

/// <summary>
/// Reads the UI language an administrator set. Precedence: <c>HKLM\Software\Policies\Keboola\Jazz\Language</c>,
/// then <c>HKCU\Software\Keboola\Jazz\Policy\Language</c>, then none. A value is a string: <c>cs</c>,
/// <c>sk</c> or <c>en</c>. A value that is set but not one of these is ignored, and the next location
/// is read. Read once per process; a change takes effect at the next launch.
/// </summary>
public sealed class LanguagePolicyStore
{
    public const string ManagedPolicyKey = CaptureAtLaunchPolicyStore.ManagedPolicyKey;
    public const string UserPolicyKey = CaptureAtLaunchPolicyStore.InstallerPreferenceKey;
    public const string ValueName = "Language";
    public const string ManagedHive = CaptureAtLaunchPolicyStore.ManagedHive;
    public const string UserHive = CaptureAtLaunchPolicyStore.InstallerHive;

    private readonly Func<string, string, string, string?> _read;

    public LanguagePolicyStore(Func<string, string, string, string?>? read = null)
    {
        _read = read ?? CommandCenterUrlPolicyStore.DefaultRead;
    }

    public LanguagePolicyRead Read()
    {
        (string? managed, string? managedDetail) = ReadOne(ManagedHive, ManagedPolicyKey);
        if (managed is not null)
        {
            return new LanguagePolicyRead(managed, null);
        }

        (string? user, string? userDetail) = ReadOne(UserHive, UserPolicyKey);
        return new LanguagePolicyRead(user, user is not null ? null : managedDetail ?? userDetail);
    }

    private (string? Language, string? Detail) ReadOne(string hive, string key)
    {
        string? raw;
        try
        {
            raw = _read(hive, key, ValueName);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            return (null, FormattableString.Invariant($"{hive}\\{key}\\{ValueName} could not be read ({ex.GetType().Name})."));
        }

        if (raw is null || string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        return UiLanguage.TryParse(raw, out string language)
            ? (language, null)
            : (null, FormattableString.Invariant($"{hive}\\{key}\\{ValueName} is set but is not cs, sk or en."));
    }
}
