import Foundation

/// `GET /device/policy` and `POST /device/consent` for a Mac that uses Entra ID. The request
/// carries the Entra token of the signed-in person in `X-Jazz-Entra-Token` and the device id of
/// the bundle. There is no device-key request signing, so a Mac without Entra ID gets no policy.
/// Same protocol as `EntraConsentTransport` of the Windows client.
public struct EntraConsentTransport: ConsentTransport {
    public static let deviceIdHeader = "X-Jazz-Device-Id"
    public static let clientVersionHeader = "X-Jazz-Client-Version"
    public static let osUserHeader = "X-Jazz-Os-User"

    private let transport: JazzServerTransport
    private let tokens: EntraTokenSource
    private let settings: @Sendable () -> EntraEnrollmentSettings?
    private let deviceId: @Sendable () -> String?
    private let userName: @Sendable () -> String
    private let clientVersion: String
    private let language: String

    /// `settings` and `deviceId` are read on every call, so a new enrollment applies at once.
    public init(
        transport: JazzServerTransport,
        tokens: EntraTokenSource,
        settings: @escaping @Sendable () -> EntraEnrollmentSettings?,
        deviceId: @escaping @Sendable () -> String?,
        clientVersion: String,
        language: String = UiLanguage.english,
        userName: @escaping @Sendable () -> String = { NSUserName() }
    ) {
        self.transport = transport
        self.tokens = tokens
        self.settings = settings
        self.deviceId = deviceId
        self.clientVersion = clientVersion
        self.language = language
        self.userName = userName
    }

    public func resolveIdentity() async -> ConsentIdentity? {
        let user = userName()
        guard !user.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
            let settings = settings()
        else { return nil }
        // When macOS cannot give a token now, the person stays unknown for this round. There is
        // no fallback to the local user key, so a short token failure cannot split one person
        // into two.
        guard let token = await token(settings), let person = EntraPerson.read(token) else {
            return nil
        }
        return ConsentIdentity.forEntra(
            tenantId: person.tenantId, objectId: person.objectId, userName: user)
    }

    public func fetchPolicy(identity: ConsentIdentity, ifNoneMatch: String?) async
        -> PolicyFetchResult
    {
        guard let response = await send("GET", \.policyURL, identity, nil, ifNoneMatch) else {
            return .unavailable
        }
        switch response.statusCode {
        case 200:
            return .ok(
                json: String(decoding: response.body, as: UTF8.self), etag: response.headers["etag"])
        case 304: return .notModified
        case 426: return .clientTooOld
        default: return .unavailable
        }
    }

    public func postDecision(identity: ConsentIdentity, post: DecisionPost) async
        -> ConsentPostResult
    {
        let body = post.requestBody(consentKey: identity.consentKey)
        guard let response = await send("POST", \.consentURL, identity, body, nil) else {
            return .unavailable
        }
        switch response.statusCode {
        case 200: return .accepted
        case 403: return .refused
        case 426: return .clientTooOld
        default: return .unavailable
        }
    }

    private func send(
        _ method: String,
        _ url: KeyPath<EntraEnrollmentSettings, URL>,
        _ identity: ConsentIdentity,
        _ body: Data?,
        _ ifNoneMatch: String?
    ) async -> JazzServerResponse? {
        guard identity.route == .entra, let settings = settings(),
            let deviceId = deviceId(), !deviceId.isEmpty,
            let token = await token(settings)
        else { return nil }

        var headers = [
            EntraBundleClient.entraTokenHeader: token,
            Self.deviceIdHeader: deviceId,
            Self.clientVersionHeader: clientVersion,
            "User-Agent": "JazzCapture/" + clientVersion,
        ]
        if Self.isPlainASCII(identity.qualifiedUser) {
            headers[Self.osUserHeader] = identity.qualifiedUser
        }
        headers[UiLanguage.headerName] = language
        if let ifNoneMatch { headers["If-None-Match"] = ifNoneMatch }
        if body != nil { headers["Content-Type"] = "application/json" }
        return try? await transport.send(
            JazzServerRequest(method: method, url: settings[keyPath: url], headers: headers, body: body),
            maximumResponseBytes: DevicePolicy.maximumDocumentBytes)
    }

    private func token(_ settings: EntraEnrollmentSettings) async -> String? {
        guard let token = try? await tokens.acquireSilent(settings), !token.isEmpty else {
            return nil
        }
        return token
    }

    private static func isPlainASCII(_ value: String) -> Bool {
        value.unicodeScalars.allSatisfy { (0x20...0x7E).contains($0.value) }
    }
}
