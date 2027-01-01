import Foundation
import Security

/// The company setting "identity in recordings": the `recordingIdentity` object of the device
/// policy. Same as `RecordingIdentityMode` of the Windows client.
public enum RecordingIdentityMode: String, Equatable, Sendable {
    /// Recordings carry the real user and machine names.
    case email
    /// Recordings carry a random ID created on this Mac for this macOS account, and no device ID.
    case anonymous
}

/// The user and machine names one capture puts on its records.
public struct RecordingLabels: Equatable, Sendable {
    /// `enduser.id` and `service.instance.id`.
    public var user: String
    /// `host.name`.
    public var host: String
    /// Anonymous mode: the records carry no `device.id`.
    public var anonymous: Bool

    public init(user: String, host: String, anonymous: Bool = false) {
        self.user = user
        self.host = host
        self.anonymous = anonymous
    }
}

/// Who a recording belongs to. Port of the Windows `RecordingUser`: in anonymous mode the random
/// ID of this account is both user and machine; otherwise the real names. On macOS the email
/// already comes from Settings, filled from the Entra ID account (`EntraUserEmail.prefill`).
public enum RecordingUser {
    public static func resolve(
        user: String,
        host: String,
        mode: RecordingIdentityMode,
        anonymousId: () -> String
    ) -> RecordingLabels {
        guard mode == .anonymous else { return RecordingLabels(user: user, host: host) }
        let id = anonymousId()
        return RecordingLabels(user: id, host: id, anonymous: true)
    }
}

/// The anonymous label: `a-` and 128 random bits in lower-case base32 without padding, the same
/// form as the Windows `AnonymousRecordingId`. Random, never derived from a name or an ID.
public enum AnonymousRecordingId {
    private static let alphabet = Array("abcdefghijklmnopqrstuvwxyz234567")

    public static func create() -> String {
        var bytes = [UInt8](repeating: 0, count: 16)
        let status = SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes)
        precondition(status == errSecSuccess, "SecRandomCopyBytes failed: \(status)")
        return "a-" + base32(bytes)
    }

    public static func isValid(_ value: String?) -> Bool {
        guard let value else { return false }
        return value.range(of: #"^a-[a-z2-7]{25}[aeimquy4]$"#, options: .regularExpression) != nil
    }

    static func base32(_ bytes: [UInt8]) -> String {
        var text = ""
        var buffer = 0
        var bits = 0
        for byte in bytes {
            buffer = ((buffer << 8) | Int(byte)) & 0xFFF
            bits += 8
            while bits >= 5 {
                text.append(alphabet[(buffer >> (bits - 5)) & 31])
                bits -= 5
            }
        }
        if bits > 0 { text.append(alphabet[(buffer << (5 - bits)) & 31]) }
        return text
    }
}
