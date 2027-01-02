using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text.Json;
using Archieve.Server.Data;
using Fido2NetLib;
using Fido2NetLib.Objects;

namespace Archieve.Server.Auth;

/// <summary>
/// Passkeys (WebAuthn) under the address the browser has open. Each one needs PIN or fingerprint, so it
/// stands for both factors of a sign-in.
/// </summary>
public sealed class Passkeys
{
    private readonly Fido2 _fido;

    private Passkeys(string origin, string rpId)
    {
        Origin = origin;
        RpId = rpId;
        _fido = new Fido2(new Fido2Configuration
        {
            RPName = "Archieve",
            RPID = rpId,
            Origins = new HashSet<string> { origin },
            Timeout = (uint)PasskeyChallenges.Lifetime.TotalMilliseconds,
        });
    }

    /// <summary>Scheme, host and port of the page, as the browser sends them.</summary>
    public string Origin { get; }

    /// <summary>The relying party ID: the host name that passkeys are made for.</summary>
    public string RpId { get; }

    /// <summary>
    /// Takes the relying party from the "Origin" header, so that nothing has to be configured. The "Host"
    /// header would not do, reverse proxies rewrite it.
    /// </summary>
    /// <remarks>
    /// Trusting the header is safe: an authenticator only offers a passkey to pages of the RP ID it was made
    /// for, and the server compares that ID with the stored one. Whoever sends a made-up origin without a
    /// browser still needs a signature of the passkey for exactly that ID.
    /// </remarks>
    /// <returns>Null if passkeys do not work there: they need HTTPS (or localhost) and a host name.</returns>
    public static Passkeys? For(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.Host == "localhost")
            || uri.HostNameType != UriHostNameType.Dns
            || uri.UserInfo.Length > 0
            // Nothing but scheme, host and port, written the way browsers write them.
            || origin != uri.GetLeftPart(UriPartial.Authority))
            return null;
        return new Passkeys(origin, uri.IdnHost.ToLowerInvariant());
    }

    /// <summary>What the authenticator knows the account as.</summary>
    public static byte[] UserHandle(Guid user) => user.ToByteArray();

    public CredentialCreateOptions CreationOptions(User user, IEnumerable<byte[]> existing) =>
        _fido.RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User { Id = UserHandle(user.Id), Name = user.Name, DisplayName = user.Name },
            ExcludeCredentials = [.. existing.Select(id => new PublicKeyCredentialDescriptor(id))],
            AuthenticatorSelection = new AuthenticatorSelection
            {
                // Found by the authenticator itself, so that nobody has to type a name to sign in.
                ResidentKey = ResidentKeyRequirement.Required,
                UserVerification = UserVerificationRequirement.Required,
            },
            AttestationPreference = AttestationConveyancePreference.None,
            PubKeyCredParams = [PubKeyCredParam.ES256, PubKeyCredParam.Ed25519, PubKeyCredParam.RS256],
        });

    public AssertionOptions SignInOptions() =>
        _fido.GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = [],
            UserVerification = UserVerificationRequirement.Required,
        });

    /// <summary>Checks a new passkey. Whether it is known already is up to the caller.</summary>
    /// <returns>Null if it does not pass.</returns>
    public async Task<RegisteredPublicKeyCredential?> VerifyCreationAsync(
        AuthenticatorAttestationRawResponse credential, CredentialCreateOptions options, CancellationToken ct)
    {
        try
        {
            return await _fido.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = credential,
                OriginalOptions = options,
                IsCredentialIdUniqueToUserCallback = (_, _) => Task.FromResult(true),
            }, ct);
        }
        catch (Exception e) when (IsBadInput(e))
        {
            return null;
        }
    }

    /// <summary>Checks the signature of a sign-in with a stored passkey.</summary>
    /// <returns>The new value of the counter, or null if it does not pass.</returns>
    public async Task<uint?> VerifySignInAsync(
        AuthenticatorAssertionRawResponse credential, AssertionOptions options, Passkey passkey, CancellationToken ct)
    {
        try
        {
            var result = await _fido.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = credential,
                OriginalOptions = options,
                StoredPublicKey = passkey.PublicKey,
                StoredSignatureCounter = (uint)passkey.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = (p, _) =>
                    Task.FromResult(p.UserHandle.AsSpan().SequenceEqual(UserHandle(passkey.UserId))),
            }, ct);
            return result.SignCount;
        }
        catch (Exception e) when (IsBadInput(e))
        {
            return null;
        }
    }

    /// <summary>Reads what the browser got from the authenticator, in WebAuthn's JSON form.</summary>
    /// <returns>Null if it is not that.</returns>
    public static T? Read<T>(JsonElement? credential) where T : class
    {
        try
        {
            return credential?.Deserialize<T>(JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // What the library and the parsers below it throw for input that is broken or made up.
    private static bool IsBadInput(Exception e) => e is Fido2VerificationException or JsonException or FormatException
        or CborContentException or CryptographicException or ArgumentException or InvalidCastException
        or KeyNotFoundException;
}
