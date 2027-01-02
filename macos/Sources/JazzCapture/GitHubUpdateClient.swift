import Foundation
import JazzCaptureCore

/// Best-effort public release polling. It has no authority over local capture.
final class GitHubUpdateClient {
    static let releasesURL = URL(
        string:
            "https://api.github.com/repos/\(UpdateCheck.repositoryOwner)/\(UpdateCheck.repositoryName)/releases"
    )!

    private let session: URLSession
    private let currentVersion: () -> String
    private let lastCheck: () -> Date?
    private let recordCheck: (Date) -> Void
    private let clock: () -> Date
    private let interval: TimeInterval

    init(
        session: URLSession = GitHubUpdateClient.defaultSession,
        currentVersion: @escaping () -> String = { AppInfo.shortVersion },
        lastCheck: @escaping () -> Date? = { AgentSettings.shared.lastUpdateCheckAt },
        recordCheck: @escaping (Date) -> Void = { AgentSettings.shared.lastUpdateCheckAt = $0 },
        clock: @escaping () -> Date = Date.init,
        interval: TimeInterval = UpdateCheck.checkInterval
    ) {
        self.session = session
        self.currentVersion = currentVersion
        self.lastCheck = lastCheck
        self.recordCheck = recordCheck
        self.clock = clock
        self.interval = interval
    }

    private static let defaultSession: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 8
        config.timeoutIntervalForResource = 15
        return URLSession(configuration: config)
    }()

    /// One poll. Writes the throttle stamp before the request so a failure cannot loop.
    func check() async -> UpdateCheck.AvailableRelease? {
        let now = clock()
        guard UpdateCheck.shouldCheck(now: now, lastCheck: lastCheck(), interval: interval) else {
            return nil
        }
        recordCheck(now)

        var request = URLRequest(url: Self.releasesURL)
        request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        request.setValue("JazzCapture/\(currentVersion())", forHTTPHeaderField: "User-Agent")
        guard
            let (data, response) = try? await session.data(for: request),
            let http = response as? HTTPURLResponse,
            (200..<300).contains(http.statusCode),
            data.count <= UpdateCheck.maximumFeedBytes
        else { return nil }
        if let declared = http.value(forHTTPHeaderField: "Content-Length").flatMap(Int.init),
            declared > UpdateCheck.maximumFeedBytes
        {
            return nil
        }
        return UpdateCheck.tryGetNewer(current: currentVersion(), releasesJSON: data)
    }
}
