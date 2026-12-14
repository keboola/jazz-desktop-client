import AppKit
import Foundation
import JazzCaptureCore
import MSAL

/// The Microsoft Authentication Library. On a Mac that Intune manages, the Microsoft Enterprise
/// SSO plug-in (Company Portal) answers through MSAL, so the token comes from the person's
/// macOS work-account sign-in without a prompt; this is the macOS form of the Windows WAM broker.
final class MSALEntraTokenSource: EntraTokenSource, @unchecked Sendable {
    /// `organizations`: any work or school tenant, as `AzureAdMultipleOrgs` on Windows.
    static let authorityURL = URL(string: "https://login.microsoftonline.com/organizations")!

    private let lock = NSLock()
    private var application: MSALPublicClientApplication?
    private var applicationClientId: String?
    private var cached: (scope: String, token: String, expiresOn: Date)?
    private var accountName: String?

    /// Name (UPN) of the work account of the last token MSAL issued; nil before the first token.
    var signedInAccountName: String? {
        lock.lock()
        defer { lock.unlock() }
        return accountName
    }

    func acquireSilent(_ settings: EntraEnrollmentSettings) async throws -> String? {
        if let token = cachedToken(scope: settings.scope) { return token }
        let app = try await MainActor.run { try self.app(settings.clientId) }
        guard let account = try await account(app) else { return nil }
        let parameters = MSALSilentTokenParameters(scopes: [settings.scope], account: account)
        do {
            let result: MSALResult = try await withCheckedThrowingContinuation { continuation in
                DispatchQueue.main.async {
                    app.acquireTokenSilent(with: parameters) { result, error in
                        if let result { continuation.resume(returning: result) }
                        else { continuation.resume(throwing: error ?? CancellationError()) }
                    }
                }
            }
            return remember(result, scope: settings.scope)
        } catch let error as NSError
            where error.domain == MSALErrorDomain
            && error.code == MSALError.interactionRequired.rawValue
        {
            return nil
        }
    }

    func acquireInteractive(_ settings: EntraEnrollmentSettings) async throws -> String? {
        let app = try await MainActor.run { try self.app(settings.clientId) }
        do {
            let result: MSALResult = try await withCheckedThrowingContinuation { continuation in
                DispatchQueue.main.async {
                    let anchor = SignInAnchorWindow.shared.viewController()
                    let web = MSALWebviewParameters(authPresentationViewController: anchor)
                    let parameters = MSALInteractiveTokenParameters(
                        scopes: [settings.scope], webviewParameters: web)
                    app.acquireToken(with: parameters) { result, error in
                        SignInAnchorWindow.shared.close()
                        if let result { continuation.resume(returning: result) }
                        else { continuation.resume(throwing: error ?? CancellationError()) }
                    }
                }
            }
            return remember(result, scope: settings.scope)
        } catch let error as NSError
            where error.domain == MSALErrorDomain && error.code == MSALError.userCanceled.rawValue
        {
            return nil
        }
    }

    @MainActor
    private func app(_ clientId: String) throws -> MSALPublicClientApplication {
        lock.lock()
        defer { lock.unlock() }
        if let application, applicationClientId == clientId { return application }
        let authority = try MSALAADAuthority(url: Self.authorityURL)
        let config = MSALPublicClientApplicationConfig(
            clientId: clientId, redirectUri: nil, authority: authority)
        // The app's own keychain group: no shared-group entitlement, which an unsigned build
        // cannot have.
        config.cacheConfig.keychainSharingGroup = Bundle.main.bundleIdentifier ?? "dev.jazz.capture"
        let created = try MSALPublicClientApplication(configuration: config)
        application = created
        applicationClientId = clientId
        cached = nil
        return created
    }

    /// The account MSAL already knows, else the work account the SSO plug-in reports.
    private func account(_ app: MSALPublicClientApplication) async throws -> MSALAccount? {
        if let known = try? app.allAccounts().first { return known }
        return await withCheckedContinuation { continuation in
            DispatchQueue.main.async {
                // Also accounts this app has no token for yet: the SSO plug-in issues one silently.
                let parameters = MSALAccountEnumerationParameters()
                parameters.returnOnlySignedInAccounts = false
                app.accountsFromDevice(for: parameters) { accounts, _ in
                    continuation.resume(returning: accounts?.first)
                }
            }
        }
    }

    private func cachedToken(scope: String) -> String? {
        lock.lock()
        defer { lock.unlock() }
        guard let cached, cached.scope == scope, cached.expiresOn.timeIntervalSinceNow > 5 * 60
        else { return nil }
        return cached.token
    }

    private func remember(_ result: MSALResult, scope: String) -> String {
        lock.lock()
        defer { lock.unlock() }
        accountName = result.account.username
        if let expiresOn = result.expiresOn {
            cached = (scope, result.accessToken, expiresOn)
        }
        return result.accessToken
    }
}

/// A small window that anchors the Microsoft sign-in sheet; a menu-bar app has no window of its own.
@MainActor
private final class SignInAnchorWindow {
    static let shared = SignInAnchorWindow()
    private var window: NSWindow?

    func viewController() -> NSViewController {
        let controller = NSViewController()
        controller.view = NSView(frame: NSRect(x: 0, y: 0, width: 420, height: 120))
        let label = NSTextField(labelWithString: "Signing in to Jazz with your work account…")
        label.frame = NSRect(x: 20, y: 50, width: 380, height: 20)
        controller.view.addSubview(label)
        let window = NSWindow(contentViewController: controller)
        window.title = "Jazz Capture"
        window.styleMask = [.titled]
        window.center()
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
        self.window = window
        return controller
    }

    func close() {
        window?.close()
        window = nil
    }
}

/// The no-redirect URLSession behind every Jazz server call.
struct URLSessionJazzServerTransport: JazzServerTransport {
    private static let session: JazzCredentialSafeHTTPSession = {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForRequest = 30
        return JazzCredentialSafeHTTPSession(configuration: configuration)
    }()

    func send(_ request: JazzServerRequest, maximumResponseBytes: Int) async throws
        -> JazzServerResponse
    {
        var urlRequest = URLRequest(url: request.url)
        urlRequest.httpMethod = request.method
        urlRequest.httpBody = request.body
        for (name, value) in request.headers { urlRequest.setValue(value, forHTTPHeaderField: name) }
        let (data, response) = try await Self.session.boundedData(
            for: urlRequest, maximumResponseBytes: maximumResponseBytes)
        guard let http = response as? HTTPURLResponse else {
            throw JazzCredentialSafeHTTPSessionError.missingResponse
        }
        var headers: [String: String] = [:]
        for (name, value) in http.allHeaderFields {
            if let name = name as? String, let value = value as? String { headers[name] = value }
        }
        return JazzServerResponse(statusCode: http.statusCode, headers: headers, body: data)
    }
}

/// Keeps this Mac's device bundle current through Entra ID: it asks the Jazz server for a bundle
/// with the person's work-account token when none is stored or the stored one ends within 15
/// minutes, and imports it through the same verified path as a pasted MVP bundle.
@MainActor
final class EntraProvisioner {
    static let shared = EntraProvisioner()

    let tokens = MSALEntraTokenSource()
    var onStatusChange: (() -> Void)?

    /// Set by the app; imports a bundle and reports whether it was accepted.
    var importBundle: ((String) async -> Bool)?

    private(set) var statusLine: String?
    private(set) var signInRequired = false
    private var loop: Task<Void, Never>?
    private var failures = 0
    private var nextAttempt = Date.distantPast
    /// One fetch at a time: the timer and the menu action must not interleave and restore an
    /// older expiry over a newer one.
    private var tickInFlight = false

    var settings: EntraEnrollmentSettings? { ManagedSettings.entraEnrollment().settings }

    func start() {
        guard loop == nil else { return }
        loop = Task { @MainActor [weak self] in
            while !Task.isCancelled {
                await self?.tick(interactive: false)
                try? await Task.sleep(nanoseconds: 60 * 1_000_000_000)
            }
        }
    }

    /// The menu action: shows the Microsoft sign-in once and fetches a bundle right away.
    func signInInteractively() {
        Task { @MainActor in await tick(interactive: true) }
    }

    private func tick(interactive: Bool) async {
        guard !tickInFlight else { return }
        tickInFlight = true
        defer { tickInFlight = false }
        let read = ManagedSettings.entraEnrollment()
        guard let settings = read.settings else {
            update(read.detail, signIn: false)
            return
        }
        let expiresAt = AgentSettings.shared.entraBundleExpiresAt
        guard interactive || EntraBundleSchedule.needsBundle(expiresAt: expiresAt, now: Date())
        else { return }
        guard interactive || Date() >= nextAttempt else { return }

        let client = EntraBundleClient(
            transport: URLSessionJazzServerTransport(),
            tokens: tokens,
            clientVersion: AppInfo.shortVersion)
        let result = await client.fetch(
            settings, hostName: AgentSettings.shared.instanceName, interactive: interactive)
        guard result.outcome == .received, let bytes = result.bundleJSON,
            let text = String(data: bytes, encoding: .utf8)
        else {
            failures += 1
            nextAttempt = Date().addingTimeInterval(
                EntraBundleSchedule.retryAfter(result.outcome, failures: failures))
            update(result.reason, signIn: result.outcome == .signInRequired)
            return
        }
        // The expiry is stored before the import, because it also selects live delivery, which
        // the import reads to decide whether the Mac is connected.
        let previousExpiry = AgentSettings.shared.entraBundleExpiresAt
        guard case let .success(bundle) = DeviceBundle.parse(text),
            let expiry = Self.parseDate(bundle.expiresAt)
        else {
            failures += 1
            nextAttempt = Date().addingTimeInterval(
                EntraBundleSchedule.retryAfter(.unavailable, failures: failures))
            update("The Jazz server sent a device bundle that is not valid.", signIn: false)
            return
        }
        AgentSettings.shared.entraBundleExpiresAt = expiry
        if await importBundle?(text) ?? false {
            if let email = EntraUserEmail.prefill(
                current: AgentSettings.shared.userEmail,
                accountName: tokens.signedInAccountName)
            {
                AgentSettings.shared.userEmail = email
            }
            failures = 0
            nextAttempt = .distantPast
            update(nil, signIn: false)
        } else {
            AgentSettings.shared.entraBundleExpiresAt = previousExpiry
            failures += 1
            nextAttempt = Date().addingTimeInterval(
                EntraBundleSchedule.retryAfter(.unavailable, failures: failures))
            update("The device bundle from the Jazz server did not verify.", signIn: false)
        }
    }

    private func update(_ line: String?, signIn: Bool) {
        guard line != statusLine || signIn != signInRequired else { return }
        statusLine = line
        signInRequired = signIn
        onStatusChange?()
    }

    static func parseDate(_ value: String) -> Date? {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = formatter.date(from: value) { return date }
        formatter.formatOptions = [.withInternetDateTime]
        return formatter.date(from: value)
    }
}
