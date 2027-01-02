import CryptoKit
import Foundation
import JazzCaptureCore

struct PkgUpdateApplyResult: Equatable {
    let installed: Bool
    let error: String?

    static let ok = PkgUpdateApplyResult(installed: true, error: nil)
    static func failed(_ error: String) -> PkgUpdateApplyResult {
        PkgUpdateApplyResult(installed: false, error: error)
    }
}

/// Downloads an allowlisted GitHub pkg, verifies length and SHA-256, expands it, checks a
/// Developer ID signature when one is present, and replaces the running app with rollback.
final class PkgUpdateApplier {
    typealias Expand = (URL, URL) throws -> URL
    typealias SignatureOK = (URL) -> Bool
    typealias Replace = (URL, URL) throws -> Void

    private let expand: Expand
    private let signatureOK: SignatureOK
    private let replace: Replace

    init(
        expand: Expand? = nil,
        signatureOK: SignatureOK? = nil,
        replace: Replace? = nil
    ) {
        self.expand = expand ?? PkgUpdateApplier.expandPkg
        self.signatureOK = signatureOK ?? PkgUpdateApplier.signatureAcceptable
        self.replace = replace ?? { current, newApp in
            try AppBundleReplacer.replace(currentApp: current, with: newApp)
        }
    }

    func apply(
        release: UpdateCheck.AvailableRelease,
        updatesDirectory: URL,
        currentApp: URL,
        session: URLSession
    ) async -> PkgUpdateApplyResult {
        if release.size <= 0 || release.size > UpdateCheck.maximumPackageBytes {
            return .failed(UiText.get("Update_PackageTooLarge"))
        }

        let fileName = release.packageURL.lastPathComponent
        let destination = updatesDirectory.appendingPathComponent(fileName)
        let temporary = destination.appendingPathExtension("part")
        let fileManager = FileManager.default

        do {
            try fileManager.createDirectory(at: updatesDirectory, withIntermediateDirectories: true)
            if let error = await download(
                release: release, temporary: temporary, session: session)
            {
                try? fileManager.removeItem(at: temporary)
                return error
            }
            if fileManager.fileExists(atPath: destination.path) {
                try fileManager.removeItem(at: destination)
            }
            try fileManager.moveItem(at: temporary, to: destination)
        } catch {
            try? fileManager.removeItem(at: temporary)
            return .failed(UiText.get("Update_SaveFailed"))
        }

        let expanded = updatesDirectory.appendingPathComponent("expanded-\(release.version)")
        try? fileManager.removeItem(at: expanded)
        let newApp: URL
        do {
            newApp = try expand(destination, expanded)
        } catch {
            try? fileManager.removeItem(at: destination)
            try? fileManager.removeItem(at: expanded)
            return .failed(UiText.get("Update_InstallerStartFailed"))
        }

        guard signatureOK(newApp) else {
            try? fileManager.removeItem(at: expanded)
            return .failed(UiText.get("Update_Failed"))
        }

        do {
            try replace(currentApp, newApp)
        } catch {
            try? fileManager.removeItem(at: expanded)
            return .failed(UiText.get("Update_InstallerStartFailed"))
        }
        try? fileManager.removeItem(at: expanded)
        return .ok
    }

    private func download(
        release: UpdateCheck.AvailableRelease, temporary: URL, session: URLSession
    ) async -> PkgUpdateApplyResult? {
        do {
            let (data, response) = try await session.data(from: release.packageURL)
            guard let http = response as? HTTPURLResponse, (200..<300).contains(http.statusCode)
            else { return .failed(UiText.get("Update_DownloadFailed")) }
            if let declared = http.value(forHTTPHeaderField: "Content-Length").flatMap(Int64.init),
                declared != release.size
            {
                return .failed(UiText.get("Update_SizeMismatch"))
            }
            if Int64(data.count) != release.size {
                return .failed(UiText.get("Update_SizeMismatch"))
            }
            let actual = SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
            if actual != release.sha256.lowercased() {
                return .failed(UiText.get("Update_ChecksumMismatch"))
            }
            try data.write(to: temporary, options: .atomic)
            return nil
        } catch {
            return .failed(UiText.get("Update_DownloadFailed"))
        }
    }

    static func expandPkg(_ pkg: URL, into directory: URL) throws -> URL {
        try FileManager.default.createDirectory(
            at: directory.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? FileManager.default.removeItem(at: directory)
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/sbin/pkgutil")
        process.arguments = ["--expand-full", pkg.path, directory.path]
        try process.run()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else {
            throw CocoaError(.fileReadCorruptFile)
        }
        let expected = directory.appendingPathComponent("Applications/Jazz Capture.app")
        if FileManager.default.fileExists(atPath: expected.path) { return expected }
        if let found = findApp(in: directory) { return found }
        throw CocoaError(.fileNoSuchFile)
    }

    /// Unsigned and ad-hoc apps pass. A bundle with a Team ID must verify.
    static func signatureAcceptable(_ app: URL) -> Bool {
        let describe = run("/usr/bin/codesign", ["-dv", "--verbose=4", app.path])
        let text = describe.stderr + describe.stdout
        let teamSet =
            text.contains("TeamIdentifier=") && !text.contains("TeamIdentifier=not set")
        if !teamSet { return true }
        return run("/usr/bin/codesign", ["--verify", "--deep", "--strict", app.path]).status == 0
    }

    private static func findApp(in directory: URL) -> URL? {
        let enumerator = FileManager.default.enumerator(
            at: directory, includingPropertiesForKeys: [.isDirectoryKey])
        while let url = enumerator?.nextObject() as? URL {
            if url.lastPathComponent == "Jazz Capture.app" { return url }
        }
        return nil
    }

    private static func run(_ launchPath: String, _ arguments: [String]) -> (
        status: Int32, stdout: String, stderr: String
    ) {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: launchPath)
        process.arguments = arguments
        let out = Pipe()
        let err = Pipe()
        process.standardOutput = out
        process.standardError = err
        do {
            try process.run()
            process.waitUntilExit()
        } catch {
            return (1, "", "")
        }
        let stdout = String(data: out.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
        let stderr = String(data: err.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
        return (process.terminationStatus, stdout, stderr)
    }
}
