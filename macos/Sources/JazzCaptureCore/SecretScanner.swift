import Foundation

/// The field a scanned value came from; the password-like check applies to typed text only.
public enum SecretField: Sendable {
    case typedText
    case title
    case url
}

/// The scanned text and the number of replacements. Never the text or the rule that matched.
public struct SecretScanResult: Equatable, Sendable {
    public let text: String
    public let count: Int

    public init(text: String, count: Int) {
        self.text = text
        self.count = count
    }
}

/// Rule-based secret scanner (`contract/secret-rules.json`), run on typed text, window titles and
/// document URLs after the masking in ``Sensitivity`` and ``ObservedDocumentURL``.
///
/// The Windows client and the Jazz server run the same vectors
/// (`contract/secret-rules.vectors.json`), so the steps run in contract order: the named rules in
/// file order, then the entropy check, then (typed text only) the password-like check. The scanner
/// never throws and fails closed: a pattern that runs out of time replaces the whole value, counted
/// as one replacement.
public struct SecretScanner {
    /// The scanner built from the copy of the contract rules compiled into this module.
    public static let shared = try! SecretScanner(json: Data(SecretScannerRules.json.utf8))

    /// NSRegularExpression has no match timeout, so `.reportProgress` checks this limit (the
    /// Windows scanner's 250 ms regex timeout) while each pattern runs.
    static let matchTimeout: TimeInterval = 0.25

    // Whitespace and the quote and bracket characters the contract splits tokens on.
    private static let tokenPattern = try! NSRegularExpression(
        pattern: #"[^\s"'<>()\[\]{},;]+"#)
    // Pieces of a URL token: path segments, query parts, fragment, host and userinfo.
    private static let urlPiecePattern = try! NSRegularExpression(pattern: "[^/?&#:@]+")

    /// The `version` of the rules file.
    public let version: Int
    /// The text written in place of a secret.
    public let replacement: String

    private let rules: [(id: String, pattern: NSRegularExpression)]
    private let entropyMinLength: Int
    private let base64MinBits: Double
    private let hexMinBits: Double
    private let ignoreGuid: Bool
    private let passwordMinLength: Int
    private let passwordMaxLength: Int
    private let passwordClasses: [String]

    private struct RulesFile: Decodable {
        struct Rule: Decodable {
            let id: String
            let pattern: String
        }
        struct Entropy: Decodable {
            let minLength: Int
            let base64MinBitsPerChar: Double
            let hexMinBitsPerChar: Double
            let ignoreGuid: Bool
        }
        struct PasswordLike: Decodable {
            let minLength: Int
            let maxLength: Int
            let requireClasses: [String]
        }
        let version: Int
        let replacement: String
        let rules: [Rule]
        let entropy: Entropy
        let passwordLike: PasswordLike
    }

    private struct TimedOut: Error {}

    /// Builds a scanner from the bytes of a rules file. Throws when the file or a pattern is unusable.
    public init(json: Data) throws {
        let file = try JSONDecoder().decode(RulesFile.self, from: json)
        version = file.version
        replacement = file.replacement
        rules = try file.rules.map {
            (id: $0.id, pattern: try NSRegularExpression(pattern: $0.pattern))
        }
        entropyMinLength = file.entropy.minLength
        base64MinBits = file.entropy.base64MinBitsPerChar
        hexMinBits = file.entropy.hexMinBitsPerChar
        ignoreGuid = file.entropy.ignoreGuid
        passwordMinLength = file.passwordLike.minLength
        passwordMaxLength = file.passwordLike.maxLength
        passwordClasses = file.passwordLike.requireClasses
    }

    /// Replaces every detected secret in `text`, which is already masked by ``Sensitivity``.
    public func scan(_ text: String?, field: SecretField) -> SecretScanResult {
        guard let text, !text.isEmpty else { return SecretScanResult(text: "", count: 0) }
        var count = 0
        var current = text
        do {
            for rule in rules {
                current = try Self.replace(rule.pattern, in: current) {
                    replaceRuleMatch(rule.id, $0, count: &count)
                }
            }
            current = try replaceHighEntropyTokens(current, field: field, count: &count)
        } catch {
            return SecretScanResult(text: replacement, count: 1)
        }
        if field == .typedText, isPasswordLike(current) {
            current = replacement
            count += 1
        }
        return SecretScanResult(text: current, count: count)
    }

    private func replaceRuleMatch(_ ruleId: String, _ value: String, count: inout Int) -> String {
        let match = value as NSString
        if ruleId == "secret-assignment" {
            // Keep the key name, the delimiter and the whitespace after it; replace only the value.
            let delimiter = match.rangeOfCharacter(from: CharacterSet(charactersIn: ":="))
            var valueStart = delimiter.location + 1
            while valueStart < match.length, Self.isWhiteSpace(match.character(at: valueStart)) {
                valueStart += 1
            }
            if match.substring(from: valueStart) == replacement { return value }
            count += 1
            return match.substring(to: valueStart) + replacement
        }
        count += 1
        if ruleId == "url-credentials" {
            // Keep the scheme; the host stays because the match ends at the '@'.
            return match.substring(to: match.range(of: "://").location + 3) + replacement + "@"
        }
        return replacement
    }

    private func replaceHighEntropyTokens(
        _ text: String, field: SecretField, count: inout Int
    ) throws -> String {
        var replaced = 0
        let result = try Self.replace(Self.tokenPattern, in: text) { token in
            if field != .url, (token as NSString).range(of: "://").location == NSNotFound {
                return checkToken(token, replaced: &replaced)
            }
            // A URL is checked per path segment and query value, never as one token.
            return try Self.replace(Self.urlPiecePattern, in: token) { piece in
                let value = piece as NSString
                let equals = value.range(of: "=").location
                if equals == NSNotFound { return checkToken(piece, replaced: &replaced) }
                return value.substring(to: equals + 1)
                    + checkToken(value.substring(from: equals + 1), replaced: &replaced)
            }
        }
        count += replaced
        return result
    }

    private func checkToken(_ token: String, replaced: inout Int) -> String {
        guard isHighEntropy(Array(token.utf16)) else { return token }
        replaced += 1
        return replacement
    }

    private func isHighEntropy(_ token: [UInt16]) -> Bool {
        if token.count < entropyMinLength { return false }
        if ignoreGuid, Self.isGuid(token) { return false }
        if token.allSatisfy(Self.isHexChar) {
            return Self.shannonEntropy(token) >= hexMinBits
        }
        return token.allSatisfy(Self.isBase64Char) && Self.shannonEntropy(token) >= base64MinBits
    }

    private func isPasswordLike(_ text: String) -> Bool {
        let units = Array(text.utf16)
        if units.count < passwordMinLength || units.count > passwordMaxLength { return false }
        // Text that already holds a replacement was scanned; do not count it a second time.
        if (text as NSString).range(of: replacement).location != NSNotFound { return false }
        var lower = false, upper = false, digit = false, symbol = false
        for c in units {
            if Self.isWhiteSpace(c) { return false }
            lower = lower || (0x61...0x7A).contains(c)
            upper = upper || (0x41...0x5A).contains(c)
            digit = digit || (0x30...0x39).contains(c)
            symbol = symbol || ((0x21...0x7E).contains(c) && !Self.isAsciiLetterOrDigit(c))
        }
        return passwordClasses.allSatisfy { required in
            switch required {
            case "lower": return lower
            case "upper": return upper
            case "digit": return digit
            case "symbol": return symbol
            default: return false
            }
        }
    }

    /// Replaces every match of `pattern` in `text` with `transform(matchedText)`, like .NET
    /// `Regex.Replace` with a match evaluator. Throws ``TimedOut`` past ``matchTimeout``.
    private static func replace(
        _ pattern: NSRegularExpression, in text: String, with transform: (String) throws -> String
    ) throws -> String {
        let source = text as NSString
        let deadline = ProcessInfo.processInfo.systemUptime + matchTimeout
        var ranges: [NSRange] = []
        var timedOut = false
        pattern.enumerateMatches(
            in: text, options: .reportProgress, range: NSRange(location: 0, length: source.length)
        ) { match, _, stop in
            if ProcessInfo.processInfo.systemUptime > deadline {
                timedOut = true
                stop.pointee = true
            } else if let match {
                ranges.append(match.range)
            }
        }
        if timedOut { throw TimedOut() }
        var result = ""
        var last = 0
        for range in ranges {
            result += source.substring(with: NSRange(location: last, length: range.location - last))
            result += try transform(source.substring(with: range))
            last = NSMaxRange(range)
        }
        return result + source.substring(from: last)
    }

    private static func isGuid(_ token: [UInt16]) -> Bool {
        guard token.count == 36 else { return false }
        let dash = "-".utf16.first!
        for (index, c) in token.enumerated() {
            let isDash = index == 8 || index == 13 || index == 18 || index == 23
            if isDash ? c != dash : !isHexChar(c) { return false }
        }
        return true
    }

    private static func isAsciiLetterOrDigit(_ c: UInt16) -> Bool {
        (0x30...0x39).contains(c) || (0x41...0x5A).contains(c) || (0x61...0x7A).contains(c)
    }

    private static func isHexChar(_ c: UInt16) -> Bool {
        (0x30...0x39).contains(c) || (0x41...0x46).contains(c) || (0x61...0x66).contains(c)
    }

    private static let base64Symbols = Set("+/=_-".utf16)

    private static func isBase64Char(_ c: UInt16) -> Bool {
        isAsciiLetterOrDigit(c) || base64Symbols.contains(c)
    }

    private static func isWhiteSpace(_ c: UInt16) -> Bool {
        Unicode.Scalar(c)?.properties.isWhitespace ?? false
    }

    /// Bits per character, summed in first-occurrence order so the result does not depend on
    /// dictionary iteration order.
    private static func shannonEntropy(_ token: [UInt16]) -> Double {
        var order: [UInt16] = []
        var counts: [UInt16: Int] = [:]
        for c in token {
            if counts[c] == nil { order.append(c) }
            counts[c, default: 0] += 1
        }
        let length = Double(token.count)
        return order.reduce(0.0) { bits, c in
            let p = Double(counts[c]!) / length
            return bits - p * log2(p)
        }
    }
}
