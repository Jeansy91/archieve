using System.Buffers.Binary;
using System.Buffers.Text;
using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NSec.Cryptography;

namespace Archieve.Server.Tests;

/// <summary>What a test changes in an otherwise correct answer.</summary>
public sealed record Tamper
{
    public string? Origin { get; init; }
    public byte[]? Challenge { get; init; }
    public string? RpId { get; init; }
    public bool UserVerified { get; init; } = true;
    public bool BreakSignature { get; init; }
    public byte[]? UserHandle { get; init; }
    public uint? SignCount { get; init; }
}

/// <summary>A passkey in software: one credential, answering in WebAuthn's JSON form like a browser would.</summary>
public sealed class SoftAuthenticator : IDisposable
{
    public const int Es256 = -7;
    public const int EdDsa = -8;
    public const int Rs256 = -257;

    private readonly int _algorithm;
    private readonly ECDsa? _ecdsa;
    private readonly RSA? _rsa;
    private readonly Key? _ed25519;
    private byte[] _userHandle = [];
    private uint _signCount;

    public SoftAuthenticator(string origin, int algorithm = Es256)
    {
        Origin = origin;
        _algorithm = algorithm;
        if (algorithm == Es256)
            _ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        else if (algorithm == Rs256)
            _rsa = RSA.Create(2048);
        else
            _ed25519 = Key.Create(SignatureAlgorithm.Ed25519);
    }

    public string Origin { get; }
    public byte[] CredentialId { get; } = RandomNumberGenerator.GetBytes(32);

    public JsonObject Create(JsonElement options, Tamper? tamper = null)
    {
        tamper ??= new Tamper();
        _userHandle = Base64Url.DecodeFromChars(options.GetProperty("user").GetProperty("id").GetString());
        var rpId = options.GetProperty("rp").GetProperty("id").GetString()!;

        var idLength = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(idLength, (ushort)CredentialId.Length);
        // No AAGUID, then the credential itself.
        byte[] attested = [.. new byte[16], .. idLength, .. CredentialId, .. PublicKey()];
        var authData = AuthData(rpId, 0x40, attested, tamper);

        var cbor = new CborWriter();
        cbor.WriteStartMap(3);
        cbor.WriteTextString("fmt");
        cbor.WriteTextString("none");
        cbor.WriteTextString("attStmt");
        cbor.WriteStartMap(0);
        cbor.WriteEndMap();
        cbor.WriteTextString("authData");
        cbor.WriteByteString(authData);
        cbor.WriteEndMap();

        return Answer(new JsonObject
        {
            ["clientDataJSON"] = Encode(ClientData("webauthn.create", options, tamper)),
            ["attestationObject"] = Encode(cbor.Encode()),
            ["transports"] = new JsonArray("internal"),
        });
    }

    public JsonObject Get(JsonElement options, Tamper? tamper = null)
    {
        tamper ??= new Tamper();
        var authData = AuthData(options.GetProperty("rpId").GetString()!, 0, [], tamper);
        var clientData = ClientData("webauthn.get", options, tamper);
        var signature = Sign([.. authData, .. SHA256.HashData(clientData)]);
        if (tamper.BreakSignature)
            signature[^1] ^= 1;

        return Answer(new JsonObject
        {
            ["clientDataJSON"] = Encode(clientData),
            ["authenticatorData"] = Encode(authData),
            ["signature"] = Encode(signature),
            ["userHandle"] = Encode(tamper.UserHandle ?? _userHandle),
        });
    }

    public void Dispose()
    {
        _ecdsa?.Dispose();
        _rsa?.Dispose();
        _ed25519?.Dispose();
    }

    public static string Encode(byte[] bytes) => Base64Url.EncodeToString(bytes);

    private JsonObject Answer(JsonObject response) => new()
    {
        ["id"] = Encode(CredentialId),
        ["rawId"] = Encode(CredentialId),
        ["type"] = "public-key",
        ["response"] = response,
        ["clientExtensionResults"] = new JsonObject(),
        ["authenticatorAttachment"] = "platform",
    };

    private byte[] ClientData(string type, JsonElement options, Tamper tamper) =>
        Encoding.UTF8.GetBytes(new JsonObject
        {
            ["type"] = type,
            ["challenge"] = tamper.Challenge is { } other ? Encode(other) : options.GetProperty("challenge").GetString(),
            ["origin"] = tamper.Origin ?? Origin,
            ["crossOrigin"] = false,
        }.ToJsonString());

    private byte[] AuthData(string rpId, int flags, byte[] attested, Tamper tamper)
    {
        var count = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(count, tamper.SignCount ?? ++_signCount);
        // User present, and verified unless the test says otherwise.
        flags |= tamper.UserVerified ? 0x05 : 0x01;
        return [.. SHA256.HashData(Encoding.UTF8.GetBytes(tamper.RpId ?? rpId)), (byte)flags, .. count, .. attested];
    }

    private byte[] Sign(byte[] data) =>
        _ecdsa?.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
        ?? _rsa?.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        ?? SignatureAlgorithm.Ed25519.Sign(_ed25519!, data);

    /// <summary>The public key as a COSE key.</summary>
    private byte[] PublicKey()
    {
        var cbor = new CborWriter();
        if (_ecdsa is not null)
        {
            var point = _ecdsa.ExportParameters(false).Q;
            WriteKey(cbor, 2, [(-1, 1), (-2, point.X!), (-3, point.Y!)]);
        }
        else if (_rsa is not null)
        {
            var key = _rsa.ExportParameters(false);
            WriteKey(cbor, 3, [(-1, key.Modulus!), (-2, key.Exponent!)]);
        }
        else
        {
            WriteKey(cbor, 1, [(-1, 6), (-2, _ed25519!.PublicKey.Export(KeyBlobFormat.RawPublicKey))]);
        }
        return cbor.Encode();
    }

    private void WriteKey(CborWriter cbor, int type, (int Label, object Value)[] parameters)
    {
        cbor.WriteStartMap(parameters.Length + 2);
        cbor.WriteInt32(1);
        cbor.WriteInt32(type);
        cbor.WriteInt32(3);
        cbor.WriteInt32(_algorithm);
        foreach (var (label, value) in parameters)
        {
            cbor.WriteInt32(label);
            if (value is byte[] bytes)
                cbor.WriteByteString(bytes);
            else
                cbor.WriteInt32((int)value);
        }
        cbor.WriteEndMap();
    }
}
