using Fido2NetLib;

namespace Archieve.Server.Auth;

/// <summary>What the server asked an authenticator for, until the answer arrives.</summary>
public abstract record PasskeyChallenge(string Origin);

/// <summary>A new passkey for this user.</summary>
public sealed record PasskeyCreation(string Origin, Guid UserId, CredentialCreateOptions Options) : PasskeyChallenge(Origin);

/// <summary>A sign-in, by whoever has a passkey.</summary>
public sealed record PasskeySignIn(string Origin, AssertionOptions Options) : PasskeyChallenge(Origin);

/// <summary>Open passkey challenges, each for a single use. Kept in memory only.</summary>
public sealed class PasskeyChallenges(TimeProvider time)
{
    /// <summary>For each kind.</summary>
    public const int MaxOpen = 1000;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, (PasskeyChallenge Challenge, DateTimeOffset Until)> _open = [];

    /// <returns>The token that gets the challenge back.</returns>
    public string Add(PasskeyChallenge challenge)
    {
        var token = Tokens.Create();
        var now = time.GetUtcNow();
        lock (_open)
        {
            foreach (var old in _open.Where(c => c.Value.Until <= now).Select(c => c.Key).ToList())
                _open.Remove(old);
            // Anyone may ask for a sign-in, so there is a bound. Each kind has its own, so that sign-ins cannot push
            // out new passkeys. All live equally long: the first to end is the oldest.
            var same = _open.Where(c => c.Value.Challenge.GetType() == challenge.GetType()).ToList();
            if (same.Count >= MaxOpen)
                _open.Remove(same.MinBy(c => c.Value.Until).Key);
            _open[token] = (challenge, now + Lifetime);
        }
        return token;
    }

    /// <summary>Removes the challenge, whatever becomes of the answer.</summary>
    /// <returns>Null if the token is unknown or expired.</returns>
    public PasskeyChallenge? Take(string? token)
    {
        lock (_open)
            return token is not null && _open.Remove(token, out var entry) && entry.Until > time.GetUtcNow()
                ? entry.Challenge
                : null;
    }
}
