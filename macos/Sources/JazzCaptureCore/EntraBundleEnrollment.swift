import Foundation

/// One HTTP exchange with the Jazz server. The app sends it through the no-redirect
/// ``JazzCredentialSafeHTTPSession``; tests answer from a script.
public struct JazzServerRequest: Equatable, Sendable {
    public let method: String
    public let url: URL
    public let headers: [String: String]
    public let body: Data?

    public init(method: String, url: URL, headers: [String: String], body: Data? = nil) {
        self.method = method
        self.url = url
        self.headers = headers
        self.body = body
    }
}

public struct JazzServerResponse: Equatable, Sendable {
    public let statusCode: Int
    /// Lowercased header names.
    public let headers: [String: String]
    public let body: Data

    public init(statusCode: Int, headers: [String: String] = [:], body: Data = Data()) {
        self.statusCode = statusCode
        self.headers = Dictionary(
            headers.map { ($0.key.lowercased(), $0.value) }, uniquingKeysWith: { _, last in last })
        self.body = body
    }
}

public protocol JazzServerTransport: Sendable {
    /// Throws for a network failure or a body over `maximumResponseBytes`.
    func send(_ request: JazzServerRequest, maximumResponseBytes: Int) async throws
        -> JazzServerResponse
}

/// Gets an access token for the Jazz API for the signed-in work account.
public protocol EntraTokenSource: Sendable {
    /// The token, or nil when no token can be issued without the person's interaction.
    func acquireSilent(_ settings: EntraEnrollmentSettings) async throws -> String?
    /// Shows the Microsoft sign-in once. Nil when the person closed it.
    func acquireInteractive(_ settings: EntraEnrollmentSettings) async throws -> String?
}

public enum EntraBundleOutcome: Equatable, Sendable {
    case signInRequired
    case refused
    case unavailable
    case received
}

/// A fetch result. ``description`` never prints the bundle, which holds secrets.
public struct EntraBundleResult: Equatable, Sendable, CustomStringConvertible {
    public let outcome: EntraBundleOutcome
    public let reason: String
    public let bundleJSON: Data?

    public init(_ outcome: EntraBundleOutcome, _ reason: String, bundleJSON: Data? = nil) {
        self.outcome = outcome
        self.reason = reason
        self.bundleJSON = bundleJSON
    }

    public var description: String { "EntraBundleResult(\(outcome), \(reason))" }
}

/// Starts the server's bundle job with the person's Entra token and polls it until the one-time
/// bundle arrives. The caller still verifies the bundle and its Storage token before it stores it.
/// Same protocol as `EntraBundleClient` of the Windows client.
public struct EntraBundleClient: Sendable {
    /// The Data App proxy in front of the Jazz server does not pass `Authorization` to the app.
    public static let entraTokenHeader = "X-Jazz-Entra-Token"
    public static let maximumResponseBytes = 64 * 1024
    public static let pollInterval: TimeInterval = 2
    public static let maximumPolls = 90
    public static let defaultPollDeadline: TimeInterval = 3 * 60

    private let transport: JazzServerTransport
    private let tokens: EntraTokenSource
    private let clientVersion: String
    private let sleep: @Sendable (TimeInterval) async throws -> Void
    private let now: @Sendable () -> Date
    private let pollDeadline: TimeInterval

    public init(
        transport: JazzServerTransport,
        tokens: EntraTokenSource,
        clientVersion: String,
        pollDeadline: TimeInterval = EntraBundleClient.defaultPollDeadline,
        now: @escaping @Sendable () -> Date = { Date() },
        sleep: @escaping @Sendable (TimeInterval) async throws -> Void = {
            try await Task.sleep(nanoseconds: UInt64($0 * 1_000_000_000))
        }
    ) {
        self.transport = transport
        self.tokens = tokens
        self.clientVersion = clientVersion
        self.pollDeadline = pollDeadline
        self.now = now
        self.sleep = sleep
    }

    public func fetch(
        _ settings: EntraEnrollmentSettings, hostName: String, interactive: Bool
    ) async -> EntraBundleResult {
        let token: String?
        do {
            token = interactive
                ? try await tokens.acquireInteractive(settings)
                : try await tokens.acquireSilent(settings)
        } catch is CancellationError {
            return EntraBundleResult(.unavailable, "The sign-in was cancelled.")
        } catch {
            return EntraBundleResult(
                .unavailable, "macOS could not get a work account token right now.")
        }
        guard let token, !token.isEmpty else {
            return EntraBundleResult(
                .signInRequired,
                "Sign in with your work account: use \"Sign in with work account…\" in the Jazz menu.")
        }

        let deadline = now().addingTimeInterval(pollDeadline)
        do {
            let startBody = try JSONSerialization.data(
                withJSONObject: ["hostName": hostName], options: [.sortedKeys])
            let start = try await send("POST", settings.startURL, token, startBody)
            guard start.statusCode == 200 else { return Self.failure(start) }
            guard let object = Self.object(start.body),
                let jobId = object["jobId"] as? String, !jobId.isEmpty
            else { return EntraBundleResult(.unavailable, "The Jazz server sent an unexpected answer.") }

            for _ in 0..<Self.maximumPolls {
                guard now() < deadline else { break }
                try await sleep(Self.pollInterval)
                let status = try await send("GET", settings.statusURL(jobId: jobId), token, nil)
                guard status.statusCode == 200 else { return Self.failure(status) }
                let root = Self.object(status.body)
                switch root?["status"] as? String {
                case "running":
                    continue
                case "done":
                    guard let bundle = root?["bundle"] as? [String: Any],
                        let bytes = try? JSONSerialization.data(withJSONObject: bundle)
                    else { return EntraBundleResult(.unavailable, "The Jazz server sent an unexpected answer.") }
                    return EntraBundleResult(
                        .received, "The Jazz server issued a device bundle.", bundleJSON: bytes)
                case "error":
                    return EntraBundleResult(.unavailable, "The Jazz server could not issue a device bundle.")
                default:
                    return EntraBundleResult(.unavailable, "The Jazz server sent an unexpected answer.")
                }
            }
            return EntraBundleResult(.unavailable, "The Jazz server did not finish the device bundle in time.")
        } catch {
            return EntraBundleResult(.unavailable, "The Jazz server could not be reached.")
        }
    }

    private func send(_ method: String, _ url: URL, _ token: String, _ body: Data?) async throws
        -> JazzServerResponse
    {
        var headers = [
            Self.entraTokenHeader: token,
            "User-Agent": "JazzCapture/" + clientVersion,
        ]
        if body != nil { headers["Content-Type"] = "application/json" }
        return try await transport.send(
            JazzServerRequest(method: method, url: url, headers: headers, body: body),
            maximumResponseBytes: Self.maximumResponseBytes)
    }

    static func object(_ data: Data) -> [String: Any]? {
        (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
    }

    /// Maps a refusal. The server's `detail.code` goes into the menu text, so only a plain error
    /// code is accepted.
    static func failure(_ response: JazzServerResponse) -> EntraBundleResult {
        var code = (object(response.body)?["detail"] as? [String: Any])?["code"] as? String
        if let value = code,
            value.isEmpty || value.count > 40
                || !value.unicodeScalars.allSatisfy({
                    ("A"..."Z").contains($0) || ("0"..."9").contains($0) || $0 == "_"
                })
        {
            code = nil
        }
        switch (response.statusCode, code) {
        case (403, "ENTRA_TENANT_NOT_ALLOWED"):
            return EntraBundleResult(.refused, "Your organization is not enabled for Jazz.")
        case (409, "DEVICE_REVOKED"):
            return EntraBundleResult(.refused, "An administrator revoked this device.")
        case (401, _), (403, _), (404, _), (409, _), (422, _), (501, _):
            return EntraBundleResult(
                .refused,
                "The Jazz server refused the device bundle request (\(code ?? String(response.statusCode))).")
        default:
            return EntraBundleResult(.unavailable, "The Jazz server is not available right now.")
        }
    }
}

/// When to ask the server for a new bundle.
public enum EntraBundleSchedule {
    /// A bundle whose credential ends within this window is replaced before it ends.
    public static let refreshBefore: TimeInterval = 15 * 60

    public static func needsBundle(expiresAt: Date?, now: Date) -> Bool {
        guard let expiresAt else { return true }
        return expiresAt.timeIntervalSince(now) <= refreshBefore
    }

    /// Wait after a failed attempt. A missing sign-in or a refusal does not change by itself soon.
    public static func retryAfter(_ outcome: EntraBundleOutcome, failures: Int) -> TimeInterval {
        switch outcome {
        case .signInRequired, .refused:
            return 15 * 60
        case .unavailable, .received:
            return min(300, TimeInterval(15 << min(5, max(0, failures))))
        }
    }
}

/// The user email that an Entra ID sign-in sets.
public enum EntraUserEmail {
    /// The signed-in account name (the UPN, normally the work email) when no user email is set
    /// yet; nil keeps the current value. A value the user typed is never replaced.
    public static func prefill(current: String, accountName: String?) -> String? {
        guard current.trimmingCharacters(in: .whitespaces).isEmpty,
            let name = accountName?.trimmingCharacters(in: .whitespacesAndNewlines),
            name.contains("@")
        else { return nil }
        return name
    }
}
