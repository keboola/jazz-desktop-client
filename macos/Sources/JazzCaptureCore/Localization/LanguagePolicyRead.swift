import Foundation

/// Outcome of reading the `Language` policy value from managed preferences.
public struct LanguagePolicyRead: Equatable, Sendable {
  public let language: String?
  /// Diagnostic detail when a value was present but not usable. Never contains the raw value.
  public let detail: String?

  public init(language: String?, detail: String?) {
    self.language = language
    self.detail = detail
  }
}

/// Separates a configuration profile layer from the user's own values in the same preference domain.
public protocol LayeredManagedPreferenceSource: ManagedPreferenceSource {
  func managedLayerValue(forKey key: String) -> Any?
  func userLayerValue(forKey key: String) -> Any?
}

extension StaticManagedPreferenceSource: LayeredManagedPreferenceSource {
  public func managedLayerValue(forKey key: String) -> Any? { forced[key] }
  public func userLayerValue(forKey key: String) -> Any? { user[key] }
}

/// Reads the UI language an administrator set. Precedence matches Windows: profile (`Language`),
/// then user preference in the Jazz capture domain, then none.
public enum LanguagePolicyConfiguration {
  public static func read(_ source: LayeredManagedPreferenceSource) -> LanguagePolicyRead {
    let key = ManagedConfiguration.Key.language
    let (managedLang, managedDetail) = parse(source.managedLayerValue(forKey: key), origin: .profile)
    if managedLang != nil { return LanguagePolicyRead(language: managedLang, detail: nil) }

    let (userLang, userDetail) = parse(source.userLayerValue(forKey: key), origin: .userPreference)
    if userLang != nil { return LanguagePolicyRead(language: userLang, detail: nil) }
    return LanguagePolicyRead(language: nil, detail: managedDetail ?? userDetail)
  }

  private static func parse(_ raw: Any?, origin: ManagedConfiguration.Origin) -> (String?, String?) {
    guard let string = raw as? String else { return (nil, nil) }
    let trimmed = string.trimmingCharacters(in: .whitespacesAndNewlines)
    if trimmed.isEmpty { return (nil, nil) }
    if let language = UiLanguage.tryParse(trimmed) { return (language, nil) }
    return (
      nil,
      "The \(origin.rawValue) \(ManagedConfiguration.Key.language) is set but is not cs, sk or en.")
  }
}