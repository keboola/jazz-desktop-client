using System.Text.Json;

namespace JazzCaptureCore.Consent;

/// <summary>The company setting "identity in recordings": the <c>recordingIdentity</c> object of the device policy.</summary>
public enum RecordingIdentityMode
{
    /// <summary>Recordings carry the real user and machine names (today's behaviour).</summary>
    Email,

    /// <summary>
    /// Recordings carry a random ID created on this device for this Windows profile, and no device
    /// ID. The server never gets anything to compute or reverse it from.
    /// </summary>
    Anonymous,
}

public static class RecordingIdentityPolicy
{
    /// <returns>
    /// <see cref="RecordingIdentityMode.Anonymous"/> only for <c>{"mode": "anonymous"}</c>. An absent
    /// object, another shape or another mode gives <see cref="RecordingIdentityMode.Email"/>, which is
    /// today's behaviour.
    /// </returns>
    internal static RecordingIdentityMode Parse(JsonElement root) =>
        root.TryGetProperty("recordingIdentity", out JsonElement identity)
        && identity.ValueKind == JsonValueKind.Object
        && identity.TryGetProperty("mode", out JsonElement mode)
        && mode.ValueKind == JsonValueKind.String
        && mode.GetString() == "anonymous"
            ? RecordingIdentityMode.Anonymous
            : RecordingIdentityMode.Email;
}
