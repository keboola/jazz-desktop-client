import XCTest

@testable import JazzCaptureCore

final class LanguagePolicyConfigurationTests: XCTestCase {
  private let key = ManagedConfiguration.Key.language

  func testNoValueAnywhereMeansNoPolicy() {
    let read = LanguagePolicyConfiguration.read(StaticManagedPreferenceSource())
    XCTAssertNil(read.language)
    XCTAssertNil(read.detail)
  }

  func testProfileWinsOverUserPreference() {
    let source = StaticManagedPreferenceSource(forced: [key: "sk"], user: [key: "cs"])
    XCTAssertEqual(LanguagePolicyConfiguration.read(source).language, "sk")
  }

  func testUserPreferenceIsReadWhenProfileSilent() {
    let source = StaticManagedPreferenceSource(user: [key: " CS "])
    XCTAssertEqual(LanguagePolicyConfiguration.read(source).language, "cs")
    XCTAssertNil(LanguagePolicyConfiguration.read(source).detail)
  }

  func testInvalidProfileValueIsIgnoredWithoutEchoing() {
    let source = StaticManagedPreferenceSource(forced: [key: "klingon"])
    let read = LanguagePolicyConfiguration.read(source)
    XCTAssertNil(read.language)
    XCTAssertEqual(read.detail?.contains(key), true)
    XCTAssertEqual(read.detail?.contains("klingon"), false)
  }

  func testInvalidProfileFallsThroughToValidUserValue() {
    let source = StaticManagedPreferenceSource(forced: [key: "de"], user: [key: "sk"])
    let read = LanguagePolicyConfiguration.read(source)
    XCTAssertEqual(read.language, "sk")
    XCTAssertNil(read.detail)
  }
}