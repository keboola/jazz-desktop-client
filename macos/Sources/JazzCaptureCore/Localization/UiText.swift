import Foundation

/// Anchors ``Bundle(for:)`` for resources declared on ``JazzCaptureCore``.
final class JazzCaptureCoreBundleToken: NSObject {}

/// User-visible texts of the macOS client, read from ``UiStrings.xcstrings`` (English, Czech, Slovak).
///
/// ``locale`` is set once at startup from ``UiLanguage/resolve(policy:userChoice:systemLocale:)``.
/// Until it is set every text is English, whatever the language of the machine, so tests and early
/// startup code do not depend on the macOS display language.
public enum UiText {
  private static let fallback = Locale(identifier: "en")

  /// Loaded once from the bundled string catalog (same keys as the Windows `Strings.resx` trio).
  private enum Catalog {
    static let values: [String: [String: String]] = load()

    private static func catalogURL(in bundle: Bundle) -> URL? {
      bundle.url(forResource: "UiStrings", withExtension: "xcstrings")
        ?? bundle.url(
          forResource: "UiStrings", withExtension: "xcstrings", subdirectory: "Localization")
    }

    private static func load() -> [String: [String: String]] {
      let candidates = [Bundle.module, Bundle(for: JazzCaptureCoreBundleToken.self)]
      let bundle = candidates.first { catalogURL(in: $0) != nil } ?? Bundle.module
      guard let url = catalogURL(in: bundle),
        let data = try? Data(contentsOf: url),
        let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
        let strings = root["strings"] as? [String: [String: Any]]
      else { return [:] }

      var table: [String: [String: String]] = [:]
      for (key, entry) in strings {
        guard let localizations = entry["localizations"] as? [String: [String: Any]] else { continue }
        var perLanguage: [String: String] = [:]
        for (language, payload) in localizations {
          guard let unit = payload["stringUnit"] as? [String: Any],
            let value = unit["value"] as? String
          else { continue }
          perLanguage[language] = value
        }
        if !perLanguage.isEmpty { table[key] = perLanguage }
      }
      return table
    }

    static func text(_ key: String, language: String) -> String? {
      guard let entry = values[key] else { return nil }
      return entry[language] ?? entry["en"]
    }
  }

  /// The UI language of this process, or `nil` for English.
  public static var locale: Locale?

  private static var languageCode: String {
    locale?.language.languageCode?.identifier ?? fallback.language.languageCode?.identifier ?? "en"
  }

  /// The text for `key`. A missing key returns the key itself.
  public static func get(_ key: String) -> String {
    Catalog.text(key, language: languageCode) ?? key
  }

  /// The text for `key` in an explicit language (used by tests).
  public static func get(_ key: String, locale: Locale) -> String {
    let code = locale.language.languageCode?.identifier ?? "en"
    return Catalog.text(key, language: code) ?? key
  }

  /// The text for `key` with `String(format:)` placeholders filled in (catalog values use `%@`, `%d`, …).
  public static func format(_ key: String, _ args: CVarArg...) -> String {
    let pattern = get(key)
    return String(format: pattern, locale: locale ?? fallback, arguments: args)
  }

  /// Recording tray / menu-bar line: formats ``Tray_RecordingFormat`` with a pre-rendered elapsed
  /// time and an event count (the Windows resource uses a custom TimeSpan format in .NET).
  public static func recordingFormat(elapsed: String, events: Int) -> String {
    format("Tray_RecordingFormat", elapsed, events)
  }
}