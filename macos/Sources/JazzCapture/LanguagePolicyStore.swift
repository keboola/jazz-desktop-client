import Foundation
import JazzCaptureCore

/// Reads the UI language from macOS managed preferences, once per process.
enum LanguagePolicyStore {
  static func read() -> LanguagePolicyRead {
    LanguagePolicyConfiguration.read(ManagedSettings.source)
  }
}