import Foundation
import XCTest

@testable import JazzCaptureCore

/// Pins the macOS string catalog to the Windows `Strings.resx` trio and to keys used in code.
final class UiTextResourceTests: XCTestCase {
  private struct Catalog: Decodable {
    struct Entry: Decodable {
      struct Localization: Decodable {
        struct Unit: Decodable { let value: String }
        let stringUnit: Unit
      }
      let localizations: [String: Localization]
    }
    let strings: [String: Entry]

    init(strings: [String: Entry]) { self.strings = strings }
  }

  private static func catalogURL() -> URL? {
    let bundles = [Bundle.module, Bundle(for: JazzCaptureCoreBundleToken.self)]
    for bundle in bundles {
      if let url = bundle.url(forResource: "UiStrings", withExtension: "xcstrings") { return url }
      if let url = bundle.url(
        forResource: "UiStrings", withExtension: "xcstrings", subdirectory: "Localization")
      { return url }
    }
    return nil
  }

  private lazy var catalog: Catalog = {
    guard let url = Self.catalogURL() else {
      XCTFail("UiStrings.xcstrings missing from test bundle")
      return Catalog(strings: [:])
    }
    let data = (try? Data(contentsOf: url)) ?? Data()
    return (try? JSONDecoder().decode(Catalog.self, from: data)) ?? Catalog(strings: [:])
  }()

  private func text(_ key: String, language: String) -> String {
    guard let entry = catalog.strings[key]?.localizations[language]?.stringUnit.value else {
      XCTFail("Missing \(key) for \(language)")
      return ""
    }
    return entry
  }

  func testEveryTranslationHasTheSameKeys() {
    let keys = Set(catalog.strings.keys)
    XCTAssertEqual(keys.count, 209)
    for language in ["cs", "sk"] {
      for key in keys {
        XCTAssertNotNil(catalog.strings[key]?.localizations[language], key)
      }
    }
  }

  func testPlaceholdersMatchEnglishInEveryTranslation() {
    let placeholder = try! NSRegularExpression(pattern: #"%\d+\$[@d]"#)
    func placeholders(_ value: String) -> [String] {
      let range = NSRange(value.startIndex..., in: value)
      return placeholder.matches(in: value, range: range).map {
        String(value[Range($0.range, in: value)!])
      }
    }
    for key in catalog.strings.keys.sorted() {
      let english = text(key, language: "en")
      let expected = placeholders(english)
      for language in ["cs", "sk"] {
        XCTAssertEqual(placeholders(text(key, language: language)), expected, key)
        XCTAssertFalse(text(key, language: language).trimmingCharacters(in: .whitespaces).isEmpty, key)
      }
    }
  }

  func testCommonCancelTranslates() {
  XCTAssertEqual(UiText.get("Common_Cancel", locale: Locale(identifier: "en")), "Cancel")
  XCTAssertEqual(UiText.get("Common_Cancel", locale: Locale(identifier: "cs")), "Zrušit")
  XCTAssertEqual(UiText.get("Common_Cancel", locale: Locale(identifier: "sk")), "Zrušiť")
  }

  func testWithoutChosenLanguageTextsAreEnglish() {
    UiText.locale = nil
    XCTAssertEqual(UiText.get("Common_Cancel"), "Cancel")
    XCTAssertEqual(UiText.format("Review_ArchiveFormat", "x"), "Archive x")
  }

  func testRecordingFormatUsesElapsedAndEventCount() {
    UiText.locale = Locale(identifier: "en")
    XCTAssertEqual(UiText.recordingFormat(elapsed: "2:34", events: 47), "REC 2:34 - 47 events")
    UiText.locale = Locale(identifier: "cs")
    XCTAssertEqual(
      UiText.recordingFormat(elapsed: "1:02:05", events: 7), "ZÁZNAM 1:02:05 - událostí: 7")
  }
}