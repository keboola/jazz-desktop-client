import CryptoKit
import Foundation
import XCTest

@testable import JazzCapture
@testable import JazzCaptureCore

final class PkgUpdateApplierTests: XCTestCase {
    private var root: URL!

    override func setUp() {
        super.setUp()
        root = FileManager.default.temporaryDirectory
            .appendingPathComponent("jazz-pkg-update-\(UUID().uuidString)", isDirectory: true)
        try? FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
    }

    override func tearDown() {
        UpdateClientURLProtocol.reset()
        try? FileManager.default.removeItem(at: root)
        super.tearDown()
    }

    func testDownloadsVerifiesAndReplacesApp() async throws {
        let payload = Data("fake-pkg-bytes".utf8)
        let release = makeRelease(payload)
        var replaced = false
        let current = root.appendingPathComponent("Jazz Capture.app")
        try FileManager.default.createDirectory(at: current, withIntermediateDirectories: true)
        try Data("old".utf8).write(to: current.appendingPathComponent("marker"))

        UpdateClientURLProtocol.handler = { _ in (200, payload, [:]) }
        let applier = PkgUpdateApplier(
            expand: { _, directory in
                let app = directory.appendingPathComponent("Jazz Capture.app")
                try FileManager.default.createDirectory(at: app, withIntermediateDirectories: true)
                try Data("new".utf8).write(to: app.appendingPathComponent("marker"))
                return app
            },
            signatureOK: { _ in true },
            replace: { currentApp, newApp in
                replaced = true
                try AppBundleReplacer.replace(currentApp: currentApp, with: newApp)
            })

        let result = await applier.apply(
            release: release,
            updatesDirectory: root.appendingPathComponent("updates"),
            currentApp: current,
            session: session())

        XCTAssertTrue(result.installed)
        XCTAssertNil(result.error)
        XCTAssertTrue(replaced)
        XCTAssertEqual(
            try String(contentsOf: current.appendingPathComponent("marker"), encoding: .utf8), "new")
        XCTAssertFalse(
            FileManager.default.fileExists(
                atPath: AppBundleReplacer.backupURL(for: current).path))
    }

    func testRejectsChecksumMismatchWithoutReplacing() async throws {
        let payload = Data("fake-pkg-bytes".utf8)
        let release = makeRelease(payload, sha256: String(repeating: "b", count: 64))
        var replaced = false
        UpdateClientURLProtocol.handler = { _ in (200, payload, [:]) }
        let applier = PkgUpdateApplier(
            expand: { _, _ in
                replaced = true
                return self.root
            },
            signatureOK: { _ in true },
            replace: { _, _ in replaced = true })

        let result = await applier.apply(
            release: release,
            updatesDirectory: root.appendingPathComponent("updates"),
            currentApp: root.appendingPathComponent("Jazz Capture.app"),
            session: session())

        XCTAssertFalse(result.installed)
        XCTAssertEqual(result.error, "Update file did not match its checksum.")
        XCTAssertFalse(replaced)
    }

    func testRejectsOversizedBodyWithoutReplacing() async {
        let payload = Data("fake-pkg-bytes".utf8)
        let release = makeRelease(payload, size: Int64(payload.count - 1))
        var replaced = false
        UpdateClientURLProtocol.handler = { _ in (200, payload, [:]) }
        let applier = PkgUpdateApplier(
            expand: { _, _ in
                replaced = true
                return self.root
            },
            signatureOK: { _ in true },
            replace: { _, _ in replaced = true })

        let result = await applier.apply(
            release: release,
            updatesDirectory: root.appendingPathComponent("updates"),
            currentApp: root.appendingPathComponent("Jazz Capture.app"),
            session: session())

        XCTAssertFalse(result.installed)
        XCTAssertEqual(result.error, "Update package size did not match the release.")
        XCTAssertFalse(replaced)
    }

    func testHttpFailureDoesNotReplace() async {
        let payload = Data("fake-pkg-bytes".utf8)
        let release = makeRelease(payload)
        var replaced = false
        UpdateClientURLProtocol.handler = { _ in (404, Data(), [:]) }
        let applier = PkgUpdateApplier(
            expand: { _, _ in
                replaced = true
                return self.root
            },
            signatureOK: { _ in true },
            replace: { _, _ in replaced = true })

        let result = await applier.apply(
            release: release,
            updatesDirectory: root.appendingPathComponent("updates"),
            currentApp: root.appendingPathComponent("Jazz Capture.app"),
            session: session())

        XCTAssertFalse(result.installed)
        XCTAssertEqual(result.error, "Update download failed.")
        XCTAssertFalse(replaced)
    }

    func testReplaceFailureRestoresPreviousApp() throws {
        let current = root.appendingPathComponent("Jazz Capture.app")
        try FileManager.default.createDirectory(at: current, withIntermediateDirectories: true)
        try Data("old".utf8).write(to: current.appendingPathComponent("marker"))
        let missing = root.appendingPathComponent("missing.app")

        XCTAssertThrowsError(
            try AppBundleReplacer.replace(currentApp: current, with: missing))
        XCTAssertEqual(
            try String(contentsOf: current.appendingPathComponent("marker"), encoding: .utf8), "old")
        XCTAssertFalse(
            FileManager.default.fileExists(
                atPath: AppBundleReplacer.backupURL(for: current).path))
    }

    func testRestoreIfNeededPutsBackupBackWhenLiveAppIsMissing() throws {
        let current = root.appendingPathComponent("Jazz Capture.app")
        let backup = AppBundleReplacer.backupURL(for: current)
        try FileManager.default.createDirectory(at: backup, withIntermediateDirectories: true)
        try Data("old".utf8).write(to: backup.appendingPathComponent("marker"))

        AppBundleReplacer.restoreIfNeeded(currentApp: current)

        XCTAssertEqual(
            try String(contentsOf: current.appendingPathComponent("marker"), encoding: .utf8), "old")
        XCTAssertFalse(FileManager.default.fileExists(atPath: backup.path))
    }

    private func session() -> URLSession {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [UpdateClientURLProtocol.self]
        return URLSession(configuration: configuration)
    }

    private func makeRelease(
        _ payload: Data, sha256: String? = nil, size: Int64? = nil
    ) -> UpdateCheck.AvailableRelease {
        let hash = sha256 ?? SHA256.hash(data: payload).map { String(format: "%02x", $0) }.joined()
        return UpdateCheck.AvailableRelease(
            version: "0.26.6",
            tagName: "v0.26.6",
            htmlURL: URL(string: "https://github.com/keboola/jazz-desktop-client/releases/tag/v0.26.6")!,
            packageURL: URL(
                string:
                    "https://github.com/keboola/jazz-desktop-client/releases/download/v0.26.6/JazzCapture-0.26.6-macos-unsigned.pkg"
            )!,
            sha256: hash,
            size: size ?? Int64(payload.count),
            unsigned: true)
    }
}
