import Foundation

/// The user's description of the finished state of a label, typed when the label is ended.
public enum LabelEndState {
    /// The contract bound (`labelEndState` / `endState.text` maxLength), in Unicode code points.
    public static let maxLength = 1000
    /// Appended when the text is cut, like the Windows client.
    public static let truncationSuffix = "…"

    /// Trims the text and bounds its length. Returns nil for blank text, which means "skipped".
    /// A cut never splits a character, and the result including the suffix has at most
    /// ``maxLength`` code points.
    public static func sanitize(_ raw: String?) -> String? {
        guard let trimmed = raw?.trimmingCharacters(in: .whitespacesAndNewlines),
            !trimmed.isEmpty
        else { return nil }
        guard trimmed.unicodeScalars.count > maxLength else { return trimmed }
        let budget = maxLength - truncationSuffix.unicodeScalars.count
        var kept = ""
        var used = 0
        for character in trimmed {
            let size = character.unicodeScalars.count
            if used + size > budget { break }
            kept.append(character)
            used += size
        }
        return kept + truncationSuffix
    }
}
