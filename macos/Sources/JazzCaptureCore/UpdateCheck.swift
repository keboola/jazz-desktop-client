import Foundation

/// Pure logic for the in-app update check against GitHub Releases
/// (`GET https://api.github.com/repos/keboola/jazz-desktop-client/releases`): pick a newer
/// stable release that carries a macOS pkg, compare versions, and throttle the check to
/// once a day. No networking, no UserDefaults. The system layer fetches, persists the
/// last-check stamp, downloads the pkg, and replaces the app.
///
/// Failure policy: anything unexpected (malformed JSON, unparsable versions, a release
/// with no trusted macOS asset) means "no update".
public enum UpdateCheck {
    public static let repositoryOwner = "keboola"
    public static let repositoryName = "jazz-desktop-client"
    public static let maximumPackageBytes: Int64 = 100 * 1024 * 1024
    public static let maximumFeedBytes = 1_048_576

    /// A newer release the client can download and install.
    public struct AvailableRelease: Equatable, Sendable {
        public let version: String
        public let tagName: String
        public let htmlURL: URL
        public let packageURL: URL
        public let sha256: String
        public let size: Int64
        /// True when the asset name ends in `-macos-unsigned.pkg`.
        public let unsigned: Bool

        public init(
            version: String, tagName: String, htmlURL: URL, packageURL: URL,
            sha256: String, size: Int64, unsigned: Bool
        ) {
            self.version = version
            self.tagName = tagName
            self.htmlURL = htmlURL
            self.packageURL = packageURL
            self.sha256 = sha256
            self.size = size
            self.unsigned = unsigned
        }
    }

    /// Minimum spacing between two checks: at most once a day, persisted across launches.
    public static let checkInterval: TimeInterval = 24 * 60 * 60

    /// Highest stable release newer than `current` that carries a trusted macOS pkg.
    /// Prefers `JazzCapture-{version}-macos.pkg` and falls back to the `-unsigned` name
    /// this repository publishes while Apple signing secrets are absent.
    public static func tryGetNewer(current: String, releasesJSON data: Data) -> AvailableRelease? {
        guard numericCore(current) != nil else { return nil }
        guard let items = try? JSONSerialization.jsonObject(with: data) as? [[String: Any]] else {
            return nil
        }
        var best: AvailableRelease?
        for item in items {
            if isTrue(item["draft"]) || isTrue(item["prerelease"]) { continue }
            guard
                let tag = item["tag_name"] as? String,
                tag.hasPrefix("v"),
                isStrictVersion(String(tag.dropFirst())),
                isNewer(current: current, latest: tag),
                let html = item["html_url"] as? String,
                let page = allowlistedURL(
                    html,
                    path: "/\(repositoryOwner)/\(repositoryName)/releases/tag/\(tag)"),
                let asset = readPkgAsset(item, tag: tag, version: String(tag.dropFirst()))
            else { continue }
            if best == nil || isNewer(current: best!.tagName, latest: tag) {
                best = AvailableRelease(
                    version: String(tag.dropFirst()),
                    tagName: tag,
                    htmlURL: page,
                    packageURL: asset.url,
                    sha256: asset.sha256,
                    size: asset.size,
                    unsigned: asset.unsigned)
            }
        }
        return best
    }

    /// Semver-ish "is `latest` strictly newer than `current`?", tolerant of a leading
    /// `v`/`V` and of unequal component counts (`1.2` == `1.2.0`). Prerelease/build
    /// suffixes (`-rc.1`, `+5`) are stripped before comparing, and equal numeric cores are
    /// never "newer". Either side unparsable (e.g. the `"dev"` placeholder of an unbundled
    /// build) → false.
    public static func isNewer(current: String, latest: String) -> Bool {
        guard
            let currentCore = numericCore(current),
            let latestCore = numericCore(latest)
        else { return false }
        for i in 0..<max(currentCore.count, latestCore.count) {
            let c = i < currentCore.count ? currentCore[i] : 0
            let l = i < latestCore.count ? latestCore[i] : 0
            if l != c { return l > c }
        }
        return false
    }

    /// Whether a check is due: never checked, or the last one is at least ``interval``
    /// ago. A last-check stamp in the future (clock skew) reads as "recently checked".
    public static func shouldCheck(
        now: Date, lastCheck: Date?, interval: TimeInterval = checkInterval
    ) -> Bool {
        guard let lastCheck else { return true }
        return now.timeIntervalSince(lastCheck) >= interval
    }

    /// `"v1.2.3-rc.1"` → `[1, 2, 3]`; nil when any dot component is not a plain integer.
    static func numericCore(_ version: String) -> [Int]? {
        var s = version.trimmingCharacters(in: .whitespacesAndNewlines)
        if s.hasPrefix("v") || s.hasPrefix("V") { s.removeFirst() }
        if let cut = s.firstIndex(where: { $0 == "-" || $0 == "+" }) { s = String(s[..<cut]) }
        guard !s.isEmpty else { return nil }
        var core: [Int] = []
        for piece in s.split(separator: ".", omittingEmptySubsequences: false) {
            guard let n = Int(piece), n >= 0 else { return nil }
            core.append(n)
        }
        return core
    }

    private static func isStrictVersion(_ value: String) -> Bool {
        value.range(of: #"^[0-9]+\.[0-9]+\.[0-9]+$"#, options: .regularExpression) != nil
    }

    private static func readPkgAsset(
        _ release: [String: Any], tag: String, version: String
    ) -> (url: URL, sha256: String, size: Int64, unsigned: Bool)? {
        let signed = "JazzCapture-\(version)-macos.pkg"
        let unsigned = "JazzCapture-\(version)-macos-unsigned.pkg"
        if let asset = matchAsset(release, tag: tag, fileName: signed) {
            return (asset.url, asset.sha256, asset.size, false)
        }
        if let asset = matchAsset(release, tag: tag, fileName: unsigned) {
            return (asset.url, asset.sha256, asset.size, true)
        }
        return nil
    }

    private static func matchAsset(
        _ release: [String: Any], tag: String, fileName: String
    ) -> (url: URL, sha256: String, size: Int64)? {
        guard let assets = release["assets"] as? [[String: Any]] else { return nil }
        let expectedPath =
            "/\(repositoryOwner)/\(repositoryName)/releases/download/\(tag)/\(fileName)"
        for asset in assets {
            guard asset["name"] as? String == fileName else { continue }
            guard
                let download = asset["browser_download_url"] as? String,
                let url = allowlistedURL(download, path: expectedPath),
                let digest = asset["digest"] as? String,
                let sha256 = sha256Hex(digest),
                let size = int64(asset["size"]),
                size > 0, size <= maximumPackageBytes
            else { continue }
            return (url, sha256, size)
        }
        return nil
    }

    private static func allowlistedURL(_ value: String, path: String) -> URL? {
        guard let url = URL(string: value) else { return nil }
        guard
            url.scheme?.lowercased() == "https",
            url.host?.lowercased() == "github.com",
            url.port == nil,
            url.user == nil, url.password == nil,
            url.query == nil, url.fragment == nil,
            url.path == path
        else { return nil }
        return url
    }

    private static func sha256Hex(_ digest: String) -> String? {
        let prefix = "sha256:"
        guard digest.lowercased().hasPrefix(prefix) else { return nil }
        let hex = String(digest.dropFirst(prefix.count))
        let hexChars = CharacterSet(charactersIn: "0123456789abcdefABCDEF")
        guard hex.count == 64, hex.unicodeScalars.allSatisfy({ hexChars.contains($0) })
        else { return nil }
        return hex.lowercased()
    }

    private static func isTrue(_ value: Any?) -> Bool {
        if let flag = value as? Bool { return flag }
        if let number = value as? NSNumber { return number.boolValue }
        return false
    }

    private static func int64(_ value: Any?) -> Int64? {
        if let n = value as? Int64 { return n }
        if let n = value as? Int { return Int64(n) }
        if let n = value as? NSNumber { return n.int64Value }
        return nil
    }
}
