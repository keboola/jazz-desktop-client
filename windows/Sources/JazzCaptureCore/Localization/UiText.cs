using System.Globalization;
using System.Resources;

[assembly: NeutralResourcesLanguage(JazzCaptureCore.Localization.UiLanguage.English)]

namespace JazzCaptureCore.Localization;

/// <summary>
/// The user-visible texts of the Windows client, read from <c>Localization/Strings.resx</c> (English)
/// and its <c>cs</c> and <c>sk</c> satellites.
/// </summary>
/// <remarks>
/// <see cref="Culture"/> is set once at startup from <see cref="UiLanguage.Resolve"/>. Until it is set
/// every text is English, whatever the language of the machine, so tests and early startup code do
/// not depend on the Windows display language.
/// </remarks>
public static class UiText
{
    private static readonly ResourceManager Resources =
        new("JazzCaptureCore.Localization.Strings", typeof(UiText).Assembly);

    /// <summary>The UI language of this process, or <see langword="null"/> for English.</summary>
    public static CultureInfo? Culture { get; set; }

    /// <summary>The text for <paramref name="key"/>. A missing key returns the key itself.</summary>
    public static string Get(string key) =>
        Resources.GetString(key, Culture ?? CultureInfo.InvariantCulture) ?? key;

    /// <summary>The text for <paramref name="key"/> in an explicit language (used by tests).</summary>
    public static string Get(string key, CultureInfo culture) =>
        Resources.GetString(key, culture) ?? key;

    /// <summary>The text for <paramref name="key"/> with <c>{0}</c>-style placeholders filled in.</summary>
    public static string Format(string key, params object?[] args) =>
        string.Format(Culture ?? CultureInfo.InvariantCulture, Get(key), args);
}
