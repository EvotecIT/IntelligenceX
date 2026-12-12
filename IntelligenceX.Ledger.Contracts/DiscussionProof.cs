using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>A P-256 session signature. The authenticated machine must also pin the first public key for this session.</summary>
public sealed record DiscussionProof(string PublicKey, string Signature, string? Attestation = null) {
    private const DSASignatureFormat Format = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;

    /// <summary>Sign every command field apart from the proof, using the same wire contract as the receiver.</summary>
    public static DiscussionProof Create(DiscussionCommand command, ECDsa key) {
        var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        if (!IsSessionKey(publicKey)) throw new CryptographicException("Expected a P-256 discussion key.");
        return new(publicKey, Convert.ToBase64String(key.SignHash(Digest(command), Format)));
    }

    /// <summary>Checks the command signature only. Session binding and freshness are enforced by the receiver.</summary>
    public bool Verify(DiscussionCommand command) {
        if (!IsSessionKey(PublicKey) || Signature is not { Length: 88 }) return false;
        try {
            var bytes = Convert.FromBase64String(PublicKey);
            var signature = Convert.FromBase64String(Signature);
            if (signature.Length != 64 || Convert.ToBase64String(signature) != Signature) return false;
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            return read == bytes.Length && Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) == PublicKey &&
                key.VerifyHash(Digest(command), signature, Format);
        } catch (Exception error) when (error is CryptographicException or FormatException or ArgumentException) {
            return false;
        }
    }

    /// <summary>Bind the verified session key and signature to this host and this exact intent.</summary>
    public DiscussionProof Attest(string hostToken, DiscussionCommand command) {
        if (string.IsNullOrWhiteSpace(hostToken)) throw new ArgumentException("Missing host credential.", nameof(hostToken));
        return this with { Attestation = HostMac(hostToken, command) };
    }

    /// <summary>Verify host provenance independently of signature and freshness checks.</summary>
    public bool AttestedBy(string hostToken, DiscussionCommand command) =>
        Attestation is { Length: 44 } && IsSessionKey(PublicKey) && Signature is { Length: 88 } && !string.IsNullOrWhiteSpace(hostToken) &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Attestation), Encoding.ASCII.GetBytes(HostMac(hostToken, command)));

    private string HostMac(string hostToken, DiscussionCommand command) {
        var secret = Encoding.UTF8.GetBytes(hostToken);
        try {
            using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, secret);
            hash.AppendData("IntelligenceX.Ledger.Discussion.Host.v1\0"u8);
            hash.AppendData(Digest(command)); // Includes the native sender provider, session and timestamp.
            hash.AppendData(Encoding.UTF8.GetBytes(PublicKey));
            hash.AppendData(Encoding.UTF8.GetBytes(Signature));
            return Convert.ToBase64String(hash.GetHashAndReset());
        } finally { CryptographicOperations.ZeroMemory(secret); }
    }

    // The DER header identifies id-ecPublicKey, prime256v1 and a fixed-size uncompressed point.
    private static bool IsSessionKey(string value) => value is { Length: 124 } &&
        value.StartsWith("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE", StringComparison.Ordinal);

    private static byte[] Digest(DiscussionCommand command) {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("IntelligenceX.Ledger.Discussion.v1\0"u8);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(command with { Proof = null }, LedgerReadJson.Default.DiscussionCommand));
        return hash.GetHashAndReset();
    }
}
