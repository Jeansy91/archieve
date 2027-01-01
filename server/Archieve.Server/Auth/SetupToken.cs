using System.Security.Cryptography;
using System.Text;

namespace Archieve.Server.Auth;

/// <summary>
/// Shows that whoever creates the admin account can read the server's log. Kept in memory only, so every start
/// without accounts has a new one.
/// </summary>
public sealed class SetupToken
{
    private volatile string? _value;

    /// <summary>Null once there is an account.</summary>
    public string? Value => _value;

    public string Create() => _value = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public void Forget() => _value = null;

    public bool Matches(string? input) =>
        _value is { } value &&
        CryptographicOperations.FixedTimeEquals(Hash(value), Hash(input?.Trim().ToLowerInvariant() ?? ""));

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
}
