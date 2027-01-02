import Foundation

/// User-visible texts of the macOS client, read from ``UiStrings.xcstrings`` (English, Czech, Slovak).
///
/// ``locale`` is set once at startup from ``UiLanguage/resolve(policy:userChoice:systemLocale:)``.
/// Until it is set every text is English, whatever the language of the machine, so tests and early
/// startup code do not depend on the macOS display language.
public enum UiText {
  private static let fallback = Locale(identifier: "en")

  /// The UI language of this process, or `nil` for English.
  public static var locale: Locale?

  private static var effectiveLocale: Locale { locale ?? fallback }

  /// The text for `key`. A missing key returns the key itself.
  public static func get(_ key: String) -> String {
    get(key, locale: effectiveLocale)
  }

  /// The text for `key` in an explicit language (used by tests).
  public static func get(_ key: String, locale: Locale) -> String {
    let value = String(
      localized: String.LocalizationValue(key),
      bundle: .module,
      locale: locale)
    return value == key ? key : value
  }

  /// The text for `key` with `String(format:)` placeholders filled in (catalog values use `%@`, `%d`, …).
  public static func format(_ key: String, _ args: CVarArg...) -> String {
    String(format: get(key), locale: effectiveLocale, arguments: args)
  }

  /// Recording tray / menu-bar line: formats ``Tray_RecordingFormat`` with a pre-rendered elapsed
  /// time and an event count (the Windows resource uses a custom TimeSpan format in .NET).
  public static func recordingFormat(elapsed: String, events: Int) -> String {
    format("Tray_RecordingFormat", elapsed, events)
  }
}