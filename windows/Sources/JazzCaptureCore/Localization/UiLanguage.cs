using System.Globalization;

namespace JazzCaptureCore.Localization;

/// <summary>Where the effective UI language came from.</summary>
public enum UiLanguageSource
{
    /// <summary>No choice anywhere: the Windows display language decided.</summary>
    Windows,

    /// <summary>The user chose a language in Settings.</summary>
    User,

    /// <summary>An administrator set the <c>Language</c> policy value.</summary>
    Policy,
}

/// <summary>The language the client shows its UI in for this process, and who decided it.</summary>
/// <param name="Language">One of <see cref="UiLanguage.Czech"/>, <see cref="UiLanguage.Slovak"/>, <see cref="UiLanguage.English"/>.</param>
/// <param name="Source">Who decided it.</param>
public sealed record UiLanguageDecision(string Language, UiLanguageSource Source)
{
    /// <summary>English, decided by nobody. Used where no decision was passed in.</summary>
    public static UiLanguageDecision Default { get; } = new(UiLanguage.English, UiLanguageSource.Windows);
}

/// <summary>
/// The UI languages of the Windows client and the rule that picks one. The language codes are also
/// the values of the <c>X-Jazz-Language</c> request header, the <c>Language</c> policy value and the
/// <c>language</c> key in <c>settings.json</c>.
/// </summary>
/// <remarks>
/// Precedence: a valid policy value, then the user's choice in Settings, then the Windows display
/// language (Czech gives <c>cs</c>, Slovak gives <c>sk</c>, anything else gives <c>en</c>). A policy
/// value that is not one of the three codes is ignored, like an absent one.
/// </remarks>
public static class UiLanguage
{
    public const string Czech = "cs";
    public const string Slovak = "sk";
    public const string English = "en";

    /// <summary>The user setting value that means "follow the Windows display language".</summary>
    public const string Automatic = "auto";

    /// <summary>The request header that carries the effective language to the Jazz server.</summary>
    public const string HeaderName = "X-Jazz-Language";

    /// <summary>Reads a language code. Accepts <c>cs</c>, <c>sk</c> and <c>en</c>, any case, surrounding spaces ignored.</summary>
    public static bool TryParse(string? raw, out string language)
    {
        string value = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        language = value is Czech or Slovak or English ? value : string.Empty;
        return language.Length > 0;
    }

    /// <summary>Reads a user setting: a language code or <see cref="Automatic"/>.</summary>
    public static bool TryParseChoice(string? raw, out string choice)
    {
        if (string.Equals(raw?.Trim(), Automatic, StringComparison.OrdinalIgnoreCase))
        {
            choice = Automatic;
            return true;
        }

        return TryParse(raw, out choice);
    }

    /// <summary>Maps a Windows display language to a client language.</summary>
    public static string FromCulture(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return culture.TwoLetterISOLanguageName switch
        {
            Czech => Czech,
            Slovak => Slovak,
            _ => English,
        };
    }

    /// <summary>Picks the effective language.</summary>
    /// <param name="policy">The raw policy value, or <see langword="null"/> when there is none.</param>
    /// <param name="userChoice">The user's setting: a language code or <see cref="Automatic"/>.</param>
    /// <param name="windowsUiCulture">The Windows display language.</param>
    public static UiLanguageDecision Resolve(string? policy, string? userChoice, CultureInfo windowsUiCulture)
    {
        ArgumentNullException.ThrowIfNull(windowsUiCulture);
        if (TryParse(policy, out string managed))
        {
            return new UiLanguageDecision(managed, UiLanguageSource.Policy);
        }

        if (TryParse(userChoice, out string chosen))
        {
            return new UiLanguageDecision(chosen, UiLanguageSource.User);
        }

        return new UiLanguageDecision(FromCulture(windowsUiCulture), UiLanguageSource.Windows);
    }
}
