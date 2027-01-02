using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Archieve.Server.Auth;

/// <summary>Time-based codes of authenticator apps (RFC 6238): SHA1, 6 digits, 30 seconds.</summary>
public static class Totp
{
    public const int Digits = 6;
    public const int SecretBytes = 20;
    private const int Period = 30;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static long Step(DateTimeOffset time) => time.ToUnixTimeSeconds() / Period;

    public static string Code(byte[] secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        var hash = HMACSHA1.HashData(secret, counter);
        var number = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(hash[^1] & 0x0f)) & 0x7fffffff;
        return (number % 1_000_000).ToString("D6");
    }

    /// <summary>The time step of the code, one step before and after now included, or null if it is wrong.</summary>
    public static long? Match(byte[] secret, string code, DateTimeOffset now)
    {
        var given = Encoding.UTF8.GetBytes(code);
        long? match = null;
        // Always all three, so that the time does not tell which one it was.
        for (var step = Step(now) - 1; step <= Step(now) + 1; step++)
            if (CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Code(secret, step)), given))
                match = step;
        return match;
    }

    /// <summary>Base32 without padding, for whole groups of 5 bytes only.</summary>
    public static string Encode(byte[] bytes)
    {
        var text = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in bytes)
        {
            buffer = ((buffer << 8) | b) & 0xfff;
            for (bits += 8; bits >= 5; bits -= 5)
                text.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
        }
        return text.ToString();
    }

    /// <summary>Null if the text is not the Base32 form of a secret.</summary>
    public static byte[]? DecodeSecret(string? text)
    {
        if (text?.Length != SecretBytes * 8 / 5)
            return null;
        var bytes = new byte[SecretBytes];
        int buffer = 0, bits = 0, length = 0;
        foreach (var c in text)
        {
            var value = Alphabet.IndexOf(char.ToUpperInvariant(c));
            if (value < 0)
                return null;
            buffer = ((buffer << 5) | value) & 0xfff;
            bits += 5;
            if (bits >= 8)
                bytes[length++] = (byte)(buffer >> (bits -= 8));
        }
        return bytes;
    }
}
