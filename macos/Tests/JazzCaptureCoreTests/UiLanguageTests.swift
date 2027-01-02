import XCTest

@testable import JazzCaptureCore

final class UiLanguageTests: XCTestCase {
  func testSystemLocaleMapsToCzechSlovakOrEnglish() {
    let cases: [(String, String)] = [
      ("cs-CZ", "cs"), ("cs", "cs"), ("sk-SK", "sk"), ("en-US", "en"), ("en-GB", "en"),
      ("de-DE", "en"), ("pl-PL", "en"),
    ]
    for (identifier, expected) in cases {
      let locale = Locale(identifier: identifier)
      XCTAssertEqual(UiLanguage.from(locale: locale), expected)
      XCTAssertEqual(
        UiLanguage.resolve(policy: nil, userChoice: UiLanguage.automatic, systemLocale: locale),
        UiLanguageDecision(language: expected, source: .system))
    }
  }

  func testUserChoiceWinsOverSystem() {
    XCTAssertEqual(
      UiLanguage.resolve(policy: nil, userChoice: "sk", systemLocale: Locale(identifier: "cs-CZ")),
      UiLanguageDecision(language: "sk", source: .user))
  }

  func testPolicyWinsOverUserAndSystem() {
    XCTAssertEqual(
      UiLanguage.resolve(policy: "en", userChoice: "sk", systemLocale: Locale(identifier: "cs-CZ")),
      UiLanguageDecision(language: "en", source: .policy))
  }

  func testUnknownPolicyValueIsIgnored() {
    for policy in ["de", "", "   ", "auto", "cs-CZ"] {
      XCTAssertEqual(
        UiLanguage.resolve(policy: policy, userChoice: "sk", systemLocale: Locale(identifier: "en-US")),
        UiLanguageDecision(language: "sk", source: .user))
    }
  }

  func testAutomaticUserChoiceFollowsSystem() {
    for choice in ["de", nil, "auto"] as [String?] {
      XCTAssertEqual(
        UiLanguage.resolve(policy: nil, userChoice: choice, systemLocale: Locale(identifier: "cs-CZ")),
        UiLanguageDecision(language: "cs", source: .system))
    }
  }

  func testParseLanguageCodes() {
    XCTAssertEqual(UiLanguage.tryParse("cs"), "cs")
    XCTAssertEqual(UiLanguage.tryParse(" SK "), "sk")
    XCTAssertEqual(UiLanguage.tryParse("En"), "en")
    XCTAssertNil(UiLanguage.tryParse("auto"))
    XCTAssertEqual(UiLanguage.tryParseChoice("AUTO"), UiLanguage.automatic)
  }

  func testHeaderNameIsTheServerContract() {
    XCTAssertEqual(UiLanguage.headerName, "X-Jazz-Language")
  }
}