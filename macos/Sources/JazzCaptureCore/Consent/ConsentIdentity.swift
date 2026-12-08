import Foundation

public enum ConsentRoute: String, Codable, Equatable, Sendable {
    /// The device uses Entra ID. The person is the tenant ID plus the object ID.
    case entra = "Entra"
    /// No Entra ID. The person is the local macOS user.
    case local = "Local"
}

/// The person a consent answer belongs to: `tid` + `oid` on a device with Entra ID, else the
/// local user name. The JSON names match `lastIdentity` in the Windows `consent-state.json`.
public struct ConsentIdentity: Codable, Equatable, Sendable {
    public let route: ConsentRoute
    /// Key of the local answer in the ledger.
    public let storeKey: String
    /// Value of `consentKey` in `POST /device/consent`.
    public let consentKey: String
    /// Lower case local user name, sent as `X-Jazz-Os-User`.
    public let qualifiedUser: String

    public init(route: ConsentRoute, storeKey: String, consentKey: String, qualifiedUser: String) {
        self.route = route
        self.storeKey = storeKey
        self.consentKey = consentKey
        self.qualifiedUser = qualifiedUser
    }

    public static func forEntra(tenantId: String, objectId: String, userName: String)
        -> ConsentIdentity
    {
        let person = tenantId.lowercased() + "/" + objectId.lowercased()
        return ConsentIdentity(
            route: .entra, storeKey: "entra:" + person, consentKey: person,
            qualifiedUser: qualify(userName))
    }

    /// A Mac without Entra ID. The Windows client keys this route by the Windows SID; macOS
    /// keys it by the user name.
    public static func forLocalUser(_ userName: String) -> ConsentIdentity {
        let user = qualify(userName)
        return ConsentIdentity(
            route: .local, storeKey: "user:" + user, consentKey: user, qualifiedUser: user)
    }

    /// Case does not change the person: `JNovak` and `jnovak` are one key.
    public static func qualify(_ userName: String) -> String {
        userName.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    }
}

/// Reads the person from the claims of the Entra access token the client already holds.
public enum EntraPerson {
    /// The client only reads its own token to name the person, without verification. The server
    /// verifies the token and takes the person from the verified claims.
    public static func read(_ jwt: String) -> (tenantId: String, objectId: String)? {
        let parts = jwt.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count >= 2 else { return nil }
        var payload = parts[1].replacingOccurrences(of: "-", with: "+")
            .replacingOccurrences(of: "_", with: "/")
        payload += String(repeating: "=", count: (4 - payload.count % 4) % 4)
        guard let data = Data(base64Encoded: payload),
            let claims = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
            let tid = claims["tid"] as? String, let tenant = UUID(uuidString: tid),
            let oid = claims["oid"] as? String, let person = UUID(uuidString: oid)
        else { return nil }
        return (tenant.uuidString.lowercased(), person.uuidString.lowercased())
    }
}
