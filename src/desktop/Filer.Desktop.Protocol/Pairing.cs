using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Filer.Desktop.Protocol;

/// <summary>
/// The one-time pairing secret: 20 Crockford base32 characters (100 bits). The same value is carried
/// by the QR code and typed by hand in the manual fallback, and it is never sent over the network.
/// </summary>
public sealed class PairingSecret
{
    public const int Length = 20;
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private PairingSecret(string canonical) => Canonical = canonical;

    public string Canonical { get; }

    /// <summary>Grouped for reading aloud or typing: XXXXX-XXXXX-XXXXX-XXXXX.</summary>
    public string Display => string.Join('-', Canonical.Chunk(5).Select(c => new string(c)));

    public static PairingSecret Create() => new(RandomNumberGenerator.GetString(Alphabet, Length));

    public static PairingSecret Parse(string input)
    {
        var text = input.Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal)
            .ToUpperInvariant().Replace('O', '0').Replace('I', '1').Replace('L', '1');
        if (text.Length != Length || text.Any(c => !Alphabet.Contains(c)))
            throw new FilerException(ErrorCodes.AuthenticationFailed, "The pairing code is not valid.");
        return new PairingSecret(text);
    }

    /// <summary>Never reveals the secret, so accidental interpolation into a log is harmless.</summary>
    public override string ToString() => "[pairing secret]";
}

/// <summary>Everything both sides bind their proofs to.</summary>
public sealed record HandshakeTranscript(byte[] ServerFingerprint, byte[] ClientNonce, byte[] ServerNonce, byte[] ClientPublicKey)
{
    public byte[] ClientProof(PairingSecret secret, Guid sessionId) => Proof("FWP1 pair client", secret, sessionId);

    public byte[] ServerProof(PairingSecret secret, Guid sessionId) => Proof("FWP1 pair server", secret, sessionId);

    /// <summary>The bytes the client signs with its device key.</summary>
    public byte[] SignedBytes() => Build("FWP1 auth client", null);

    public bool VerifySignature(byte[] signature)
    {
        try
        {
            using var key = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = ClientPublicKey[1..33], Y = ClientPublicKey[33..65] },
            });
            return key.VerifyData(SignedBytes(), signature, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            return false; // Not a point on the curve. Windows CNG reports that as "not supported".
        }
    }

    private byte[] Proof(string label, PairingSecret secret, Guid sessionId) =>
        HMACSHA256.HashData(Encoding.ASCII.GetBytes(secret.Canonical), Build(label, sessionId));

    // Every field after the label has a fixed size, so the encoding is unambiguous.
    private byte[] Build(string label, Guid? sessionId) =>
    [
        .. Encoding.ASCII.GetBytes(label), 0,
        .. sessionId?.ToByteArray(bigEndian: true) ?? [],
        .. ServerFingerprint, .. ClientNonce, .. ServerNonce, .. KeyFingerprint.OfPublicKey(ClientPublicKey),
    ];
}

/// <summary>SHA-256 over the DER SubjectPublicKeyInfo of a P-256 key.</summary>
public static class KeyFingerprint
{
    private static readonly byte[] P256SpkiPrefix =
        Convert.FromHexString("3059301306072A8648CE3D020106082A8648CE3D030107034200");

    public static byte[] OfPublicKey(byte[] x963) => SHA256.HashData([.. P256SpkiPrefix, .. x963]);

    public static byte[] OfSpki(byte[] spki) => SHA256.HashData(spki);
}

/// <summary>Contents of the pairing QR code.</summary>
public sealed record PairingPayload(
    IReadOnlyList<string> Hosts, int Port, Guid SessionId, PairingSecret Secret, byte[] ServerFingerprint, DateTimeOffset ExpiresAt)
{
    private const string Prefix = "filer://pair?";

    public string ToUri()
    {
        var hosts = string.Concat(Hosts.Select(h => $"&h={Uri.EscapeDataString(h)}"));
        return string.Create(CultureInfo.InvariantCulture,
            $"{Prefix}v=1{hosts}&p={Port}&s={SessionId:N}&t={Secret.Canonical}" +
            $"&f={Convert.ToHexStringLower(ServerFingerprint)}&e={ExpiresAt.ToUnixTimeSeconds()}");
    }

    public static PairingPayload Parse(string uri)
    {
        if (uri.Length > 1024 || !uri.StartsWith(Prefix, StringComparison.Ordinal))
            throw Invalid();
        var pairs = uri[Prefix.Length..].Split('&').Select(p => p.Split('=', 2)).ToList();
        if (pairs.Any(p => p.Length != 2))
            throw Invalid();

        string Single(string key) =>
            pairs.Where(p => p[0] == key).Select(p => p[1]).ToList() is [var only] ? only : throw Invalid();

        var hosts = pairs.Where(p => p[0] == "h").Select(p => Uri.UnescapeDataString(p[1])).ToList();
        if (Single("v") != "1")
            throw new FilerException(ErrorCodes.UnsupportedVersion, "Unsupported pairing code version.");
        if (hosts.Count is < 1 or > 8 || hosts.Any(h => h.Length is < 1 or > 253) ||
            !ushort.TryParse(Single("p"), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0 ||
            !Guid.TryParseExact(Single("s"), "N", out var session) ||
            !long.TryParse(Single("e"), NumberStyles.None, CultureInfo.InvariantCulture, out var expires) ||
            expires > 253402300799 || Single("f") is not { Length: 64 } hex || !hex.All(char.IsAsciiHexDigit))
            throw Invalid();
        return new PairingPayload(hosts, port, session, PairingSecret.Parse(Single("t")),
            Convert.FromHexString(hex), DateTimeOffset.FromUnixTimeSeconds(expires));
    }

    public override string ToString() => "[pairing payload]";

    private static FilerException Invalid() => new(ErrorCodes.ProtocolError, "This is not a Filer pairing code.");
}
