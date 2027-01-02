import Foundation
import JazzCaptureCore

/// Applies the effective UI language for this process before any user-visible chrome is built.
enum UiLanguageApply {
  private(set) static var decision: UiLanguageDecision = .default

  @discardableResult
  static func bootstrap() -> UiLanguageDecision {
    let policy = LanguagePolicyStore.read()
    if let detail = policy.detail {
      NSLog("Jazz: %@", detail)
    }
    let resolved = UiLanguage.resolve(
      policy: policy.language,
      userChoice: AgentSettings.shared.uiLanguageChoice,
      systemLocale: .autoupdatingCurrent)
    decision = resolved
    UiText.locale = Locale(identifier: resolved.language)
    return resolved
  }
}