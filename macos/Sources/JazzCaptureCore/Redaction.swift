import Foundation

/// Capture-all policy with a privacy denylist: the whole desktop is captured during a
/// session (process discovery spans many apps you can't predict), EXCEPT apps the user
/// excludes (password managers, banking, …). Secure fields are always masked on top of this.
/// Consent is at the session level — the user explicitly starts/stops capture.
public struct RedactionPolicy: Sendable {
    /// The person's exclusions: exact bundle ids.
    public var denylist: Set<String>
    /// The exclusions the administrator enforces through the device policy
    /// (`protection.enforcedExcludedApps`). The server sends the same list to Windows, so they match
    /// like `ApplicationDenylist` there: an entry excludes every bundle id that contains it,
    /// ignoring case (`1password` excludes `com.1password.1password`).
    public var enforced: [String]

    public init(denylist: Set<String> = [], enforced: [String] = []) {
        self.denylist = denylist
        self.enforced = enforced
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
    }

    /// Capture every app except those on the denylist or matched by an enforced entry. A nil
    /// bundle id can't be attributed, so it is skipped.
    public func isCaptureAllowed(bundleID: String?) -> Bool {
        guard let bundleID, !bundleID.isEmpty else { return false }
        return !denylist.contains(bundleID) && !matchesEnforced(bundleID)
    }

    public func matchesEnforced(_ bundleID: String) -> Bool {
        enforced.contains { bundleID.range(of: $0, options: .caseInsensitive) != nil }
    }

    /// The exact denylist plus every bundle id of `candidates` that an enforced entry matches, for
    /// filters that need concrete bundle ids (the screenshot display fallback).
    public func deniedBundleIDs(among candidates: Set<String>) -> Set<String> {
        denylist.union(candidates.filter(matchesEnforced))
    }

    /// Every entry, for the capture policy that the archive records.
    public var allEntries: [String] {
        Array(denylist.union(enforced)).sorted()
    }

    /// Re-evaluate after Accessibility resolves the real owner. The actual owner always wins over
    /// an earlier Workspace/frontmost hint, closing focused-field and overlay attribution leaks.
    public func isCaptureAllowed(
        preliminaryBundleID: String?,
        actualOwnerBundleID: String?
    ) -> Bool {
        isCaptureAllowed(bundleID: actualOwnerBundleID ?? preliminaryBundleID)
    }
}

public struct TypedTextRedaction: Equatable, Sendable {
    public let value: String
    /// True only when sensitive content was replaced, never merely because the value originated
    /// from keyboard capture.
    public let wasMasked: Bool

    public init(value: String, wasMasked: Bool) {
        self.value = value
        self.wasMasked = wasMasked
    }
}

public enum Sensitivity {
    /// AX subroles that are always sensitive (password / secure entry).
    static let secureSubroles: Set<String> = ["AXSecureTextField"]
    private static let sensitiveLabelTokens = [
        "password", "passcode", "secret", "token", "api key", "apikey",
        "card number", "cvv", "ssn", "pin", "credential",
    ]

    /// A field is sensitive if it's a secure text field, or its label looks like a secret.
    public static func isSensitiveField(role: String?, subrole: String?, label: String?) -> Bool {
        if let subrole, secureSubroles.contains(subrole) {
            return true
        }
        let haystack = (label ?? "").lowercased()
        return !haystack.isEmpty && sensitiveLabelTokens.contains { haystack.contains($0) }
    }

    /// Trim + cap a captured string so a stray huge AX value never bloats an event.
    public static func sanitize(_ value: String?, maxLength: Int = 200) -> String? {
        guard let value else { return nil }
        let trimmed = value.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty { return nil }
        return trimmed.count > maxLength ? String(trimmed.prefix(maxLength)) + "…" : trimmed
    }

    /// Redact a string the user TYPED before it is stored: mask e-mail addresses and long digit
    /// runs (card / SSN / phone / PIN-like), then trim + cap. Secure/sensitive fields are dropped
    /// entirely upstream (the typing is never buffered); this is the second line of defence for
    /// ordinary fields. Raw secrets are never stored or exported. Guided execution consumes only
    /// an approved RunbookVersion and never treats captured text as an instruction to type.
    public static func redactTyped(_ value: String?, maxLength: Int = 200) -> String? {
        redactTypedWithDisposition(value, maxLength: maxLength)?.value
    }

    /// Redact typed text while preserving whether masking actually changed the evidence. The
    /// archive contract uses `inputMasked` to mean that replacement occurred; ordinary business
    /// text must remain reviewable and therefore cannot be labelled as masked.
    public static func redactTypedWithDisposition(
        _ value: String?,
        maxLength: Int = 200
    ) -> TypedTextRedaction? {
        guard let value else { return nil }
        let noEmail = value.replacingOccurrences(
            of: #"[\w.+-]+@[\w.-]+\.\w+"#, with: "•••@•••", options: .regularExpression
        )
        let noLongDigits = maskDigitRuns(noEmail, minRun: 7)
        guard let sanitized = sanitize(noLongDigits, maxLength: maxLength) else { return nil }
        return TypedTextRedaction(
            value: sanitized,
            wasMasked: noEmail != value || noLongDigits != noEmail)
    }

    /// The typed-text pipeline with secret masking: the scanner reads the raw text first, then the
    /// e-mail and digit-run masks and the length cap apply. In the other order the digit mask
    /// changes a token id of 7 or more digits, and the `keboola-token` rule no longer matches the
    /// secret after it. `scanner` nil means secret masking is off.
    public static func redactTypedScanningSecrets(
        _ value: String?,
        scanner: SecretScanner?,
        maxLength: Int = 200
    ) -> (redaction: TypedTextRedaction, secretsMasked: Int)? {
        guard let value else { return nil }
        let scanned = scanner?.scan(value, field: .typedText)
        guard let redaction = redactTypedWithDisposition(scanned?.text ?? value, maxLength: maxLength)
        else { return nil }
        let secrets = scanned?.count ?? 0
        return (
            TypedTextRedaction(value: redaction.value, wasMasked: redaction.wasMasked || secrets > 0),
            secrets
        )
    }

    /// Admit rendered AX read-back only for the same non-sensitive field whose keystrokes are
    /// buffered. A focus change followed by Enter/shortcut must not replace an ordinary typing run
    /// with the complete value of a different field, especially a password field.
    public static func typingReconciliationValue(
        _ observedValue: String?,
        observedFocusIdentity: String,
        bufferedFocusIdentity: String?,
        role: String?,
        subrole: String?,
        label: String?
    ) -> String? {
        guard
            let bufferedFocusIdentity,
            observedFocusIdentity == bufferedFocusIdentity,
            !isSensitiveField(role: role, subrole: subrole, label: label)
        else { return nil }
        return observedValue
    }

    /// Replace runs of >= ``minRun`` ASCII digits with same-length bullets, leaving short numbers
    /// (years, quantities, small calculator input) intact.
    static func maskDigitRuns(_ string: String, minRun: Int) -> String {
        var out = ""
        var run = ""
        func flush() {
            out += run.count >= minRun ? String(repeating: "•", count: run.count) : run
            run = ""
        }
        for ch in string {
            if ch.isASCII, ch.isNumber {
                run.append(ch)
            } else {
                flush()
                out.append(ch)
            }
        }
        flush()
        return out
    }
}
