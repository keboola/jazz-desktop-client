import Foundation

/// Where the effective UI language came from.
public enum UiLanguageSource: Equatable, Sendable {
    /// No choice anywhere: the macOS display language decided.
    case system
    /// The user chose a language in Settings.
    case user
    /// An administrator set the `Language` policy value.
    case policy
}

/// The language the client shows its UI in for this process, and who decided it.
public struct UiLanguageDecision: Equatable, Sendable {
  public let language: String
  public let source: UiLanguageSource

  public init(language: String, source: UiLanguageSource) {
    self.language = language
    self.source = source
  }

  /// English, decided by nobody. Used where no decision was passed in.
  public static let `default` = UiLanguageDecision(language: UiLanguage.english, source: .system)
}

/// UI language codes and the rule that picks one. Codes match `X-Jazz-Language`, the `Language`
/// policy value, and the `language` user-defaults key.
public enum UiLanguage {
  public static let czech = "cs"
  public static let slovak = "sk"
  public static let english = "en"

  /// The user setting that means "follow the macOS display language".
  public static let automatic = "auto"

  /// Request header that carries the effective language to the Jazz server.
  public static let headerName = "X-Jazz-Language"

  /// Reads a language code: `cs`, `sk`, or `en` (any case, surrounding spaces ignored).
  public static func tryParse(_ raw: String?) -> String? {
    let value = raw?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() ?? ""
    switch value {
    case czech, slovak, english: return value
    default: return nil
    }
  }

  /// Reads a user setting: a language code or ``automatic``.
  public static func tryParseChoice(_ raw: String?) -> String? {
    if raw?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() == automatic {
      return automatic
    }
    return tryParse(raw)
  }

  /// Maps a macOS display language to a client language.
  public static func from(locale: Locale) -> String {
    switch locale.language.languageCode?.identifier {
    case czech: return czech
    case slovak: return slovak
    default: return english
    }
  }

  /// Picks the effective language.
  public static func resolve(
    policy: String?,
    userChoice: String?,
    systemLocale: Locale
  ) -> UiLanguageDecision {
    if let managed = tryParse(policy) {
      return UiLanguageDecision(language: managed, source: .policy)
    }
    if let chosen = tryParse(userChoice) {
      return UiLanguageDecision(language: chosen, source: .user)
    }
    return UiLanguageDecision(language: from(locale: systemLocale), source: .system)
  }
}