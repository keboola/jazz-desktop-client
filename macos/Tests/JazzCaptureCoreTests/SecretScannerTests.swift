import XCTest

@testable import JazzCaptureCore

/// Runs the shared vectors of `contract/secret-rules.vectors.json` through ``SecretScanner``. The
/// Windows client and the Jazz server run the same vectors against their own scanners.
final class SecretScannerTests: XCTestCase {
    private struct ContractNotFound: Error {}

    private struct Vectors: Decodable {
        struct Vector: Decodable {
            let rule: String
            let field: String
            let input: String
            let expected: String
            let count: Int
        }
        let vectors: [Vector]
    }

    /// Walk up from this source file to the repository's `contract/<name>`.
    private func contractFile(_ name: String) throws -> URL {
        var dir = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
        for _ in 0..<8 {
            let candidate = dir.appendingPathComponent("contract/\(name)")
            if FileManager.default.fileExists(atPath: candidate.path) { return candidate }
            dir = dir.deletingLastPathComponent()
        }
        XCTFail("contract/\(name) not found above \(#filePath)")
        throw ContractNotFound()
    }

    private func vectors() throws -> [Vectors.Vector] {
        let data = try Data(contentsOf: contractFile("secret-rules.vectors.json"))
        return try JSONDecoder().decode(Vectors.self, from: data).vectors
    }

    func testVectorsProduceExpectedTextAndCount() throws {
        let fields: [String: SecretField] = ["typedText": .typedText, "title": .title, "url": .url]
        let all = try vectors()
        XCTAssertFalse(all.isEmpty)
        for (index, vector) in all.enumerated() {
            let field = try XCTUnwrap(fields[vector.field], "vector \(index): unknown field")
            let result = SecretScanner.shared.scan(vector.input, field: field)
            XCTAssertEqual(result.text, vector.expected, "vector \(index) (\(vector.rule), \(vector.field))")
            XCTAssertEqual(
                result.count, vector.count, "vector \(index) (\(vector.rule), \(vector.field)) count")
        }
    }

    func testCompiledRulesAreTheContractFile() throws {
        let contract = try Data(contentsOf: contractFile("secret-rules.json"))
        XCTAssertEqual(
            Data(SecretScannerRules.json.utf8), contract,
            "SecretScannerRules.swift must hold contract/secret-rules.json byte for byte")
        XCTAssertEqual(SecretScanner.shared.version, 1)
        XCTAssertEqual(SecretScanner.shared.replacement, "[SECRET]")
    }

    func testVectorsCoverEveryRule() throws {
        let rules = try XCTUnwrap(
            JSONSerialization.jsonObject(with: Data(contentsOf: contractFile("secret-rules.json")))
                as? [String: Any])
        let ids = try XCTUnwrap(rules["rules"] as? [[String: Any]]).compactMap { $0["id"] as? String }
        let covered = Set(try vectors().map(\.rule))
        for id in ids + ["entropy", "passwordLike"] {
            XCTAssertTrue(covered.contains(id), "no vector for \(id)")
        }
    }

    func testScanIsIdempotent() {
        let input = "password=Sup3r&Secret1 AKIAIOSFODNN7EXAMPLE"
        let first = SecretScanner.shared.scan(input, field: .title)
        let second = SecretScanner.shared.scan(first.text, field: .title)

        XCTAssertEqual(first.count, 2)
        XCTAssertEqual(second.text, first.text)
        XCTAssertEqual(second.count, 0)
    }

    func testNilAndEmptyInputAreReturnedAsEmpty() {
        XCTAssertEqual(
            SecretScanner.shared.scan(nil, field: .title), SecretScanResult(text: "", count: 0))
        XCTAssertEqual(
            SecretScanner.shared.scan("", field: .url), SecretScanResult(text: "", count: 0))
    }

    func testBinaryLookingInputIsScanned() {
        var random = SplitMix64(seed: 12345)
        let noise = (0..<10_000).map { _ in UInt16(truncatingIfNeeded: random.next()) }
        let bytes = (0..<8_000).map { _ in UInt8(truncatingIfNeeded: random.next()) }
        let inputs = [
            String(decoding: noise, as: UTF16.self),
            String(repeating: "\0", count: 5_000),
            String(repeating: "A", count: 20_000),
            String(repeating: "a.", count: 5_000),
            String(repeating: "http://a:", count: 10_000),
            String(repeating: "password=", count: 10_000),
            Data(bytes).base64EncodedString(),
            String(decoding: [0xD800] + Array(" lone surrogate ".utf16) + [0xDC00], as: UTF16.self),
        ]
        for field in [SecretField.typedText, .title, .url] {
            for input in inputs {
                XCTAssertFalse(SecretScanner.shared.scan(input, field: field).text.isEmpty)
            }
        }
    }

    func testTenKilobyteStringIsScannedQuickly() {
        let text = String(
            String(repeating: "The quick brown fox https://example.com/a/b?c=d ", count: 250)
                .prefix(10_000))
        for field in [SecretField.typedText, .title, .url] {
            _ = SecretScanner.shared.scan("warm up", field: field)
            let start = Date()
            let result = SecretScanner.shared.scan(text, field: field)
            let elapsed = Date().timeIntervalSince(start)

            XCTAssertEqual(result.count, 0)
            XCTAssertLessThan(elapsed, 2, "took \(elapsed) s")
        }
    }

    func testPatternPastTheTimeLimitReplacesTheWholeValue() throws {
        let rules = """
            {"version": 1, "replacement": "[SECRET]",
             "rules": [{"id": "slow", "pattern": "[a-z]*0"}],
             "entropy": {"minLength": 20, "base64MinBitsPerChar": 4.5, "hexMinBitsPerChar": 3.0,
                         "ignoreGuid": true},
             "passwordLike": {"minLength": 10, "maxLength": 64, "requireClasses": ["lower"]}}
            """
        let scanner = try SecretScanner(json: Data(rules.utf8))

        let result = scanner.scan(String(repeating: "a", count: 200_000), field: .title)

        XCTAssertEqual(result, SecretScanResult(text: "[SECRET]", count: 1))
    }

    /// The typed-text pipeline of the app: a Keboola token whose id has 7 digits must be masked,
    /// although the digit-run mask also matches that id.
    func testTypedPipelineMasksTokenWithSevenDigitId() throws {
        let token = "1234567-56789-aB3dE6gH9jK2mN5pQ8sT1vW4yZ7bC0dE3fG6hJ9k"
        let typed = try XCTUnwrap(
            Sensitivity.redactTypedScanningSecrets("token " + token, scanner: SecretScanner.shared))
        XCTAssertEqual(typed.redaction.value, "token [SECRET]")
        XCTAssertTrue(typed.redaction.wasMasked)
        XCTAssertEqual(typed.secretsMasked, 1)
        XCTAssertFalse(typed.redaction.value.contains("aB3dE6gH9jK2mN5pQ8sT"))
    }

    func testTypedPipelineKeepsDigitAndEmailMasks() throws {
        let typed = try XCTUnwrap(
            Sensitivity.redactTypedScanningSecrets(
                "call 1234567 or a@b.cz", scanner: SecretScanner.shared))
        XCTAssertEqual(typed.redaction.value, "call ••••••• or •••@•••")
        XCTAssertTrue(typed.redaction.wasMasked)
        XCTAssertEqual(typed.secretsMasked, 0)
    }

    func testTypedPipelineWithoutScannerOnlyRedacts() throws {
        let typed = try XCTUnwrap(
            Sensitivity.redactTypedScanningSecrets("order 42", scanner: nil))
        XCTAssertEqual(typed.redaction.value, "order 42")
        XCTAssertFalse(typed.redaction.wasMasked)
        XCTAssertEqual(typed.secretsMasked, 0)
    }
}

/// Seeded generator, so the noise inputs are the same on every run.
private struct SplitMix64 {
    private var state: UInt64

    init(seed: UInt64) { state = seed }

    mutating func next() -> UInt64 {
        state &+= 0x9E37_79B9_7F4A_7C15
        var z = state
        z = (z ^ (z >> 30)) &* 0xBF58_476D_1CE4_E5B9
        z = (z ^ (z >> 27)) &* 0x94D0_49BB_1331_11EB
        return z ^ (z >> 31)
    }
}
