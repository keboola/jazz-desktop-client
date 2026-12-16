using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace JazzCaptureCore;

/// <summary>
/// The user and machine label of a recording in anonymous mode: <c>a-</c> and 128 random bits in
/// lower-case base32 without padding. It is random, not derived from any name or ID, so nobody can
/// compute it back from a person, a machine or a device.
/// </summary>
public static partial class AnonymousRecordingId
{
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    /// <summary>A new ID from the operating system's cryptographic random number generator.</summary>
    public static string Create() => "a-" + Base32(RandomNumberGenerator.GetBytes(16));

    public static bool IsValid(string? value) => value is not null && Pattern().IsMatch(value);

    private static string Base32(byte[] bytes)
    {
        var text = new System.Text.StringBuilder((bytes.Length * 8 + 4) / 5);
        int buffer = 0;
        int bits = 0;
        foreach (byte value in bytes)
        {
            buffer = ((buffer << 8) | value) & 0xFFF;
            bits += 8;
            while (bits >= 5)
            {
                text.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0) text.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return text.ToString();
    }

    // 128 bits are 26 base32 characters; the last one carries 3 bits and 2 zero bits.
    [GeneratedRegex(@"^a-[a-z2-7]{25}[aeimquy4]\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
