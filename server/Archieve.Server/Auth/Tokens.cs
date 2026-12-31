using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Archieve.Server.Auth;

/// <summary>Random secrets for sessions and invites. The database only ever sees their hash.</summary>
public static class Tokens
{
    public static string Create() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    // A plain hash is enough: the input is 256 random bits, not a guessable password.
    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
