using System;
using System.Security.Cryptography;

namespace Solnet.Wallet;

/// <summary>SIMD-0759 wire identifiers.</summary>
public enum SignatureScheme : byte
{
    /// <summary>Ed25519 using the account address as public key.</summary>
    Ed25519 = 0,
    /// <summary>FIPS 204 ML-DSA-44 with inline public key and bump.</summary>
    MlDsa44 = 1
}

/// <summary>Signs the complete serialized message, including its version byte.</summary>
public interface ITransactionSigner
{
    /// <summary>On-chain account address.</summary>
    PublicKey PublicKey { get; }
    /// <summary>Wire signature scheme.</summary>
    SignatureScheme Scheme { get; }
    /// <summary>Address derivation bump, ignored for Ed25519.</summary>
    byte Bump { get; }
    /// <summary>Raw public verification key.</summary>
    byte[] SigningKey { get; }
    /// <summary>Returns a detached signature using the scheme's signing context.</summary>
    byte[] Sign(byte[] message);
}

/// <summary>SIMD-0759 signer backed by the .NET platform ML-DSA provider.</summary>
public sealed class MlDsa44Account : ITransactionSigner, IDisposable
{
    /// <summary>Encoded verification key length in bytes.</summary>
    public const int KeyLength = 1312;
    /// <summary>Detached signature length in bytes.</summary>
    public const int SignatureLength = 2420;
    private readonly MLDsa _key;
    private readonly byte[] _address;

    /// <summary>Whether this runtime has a native ML-DSA provider.</summary>
    public static bool IsSupported => MLDsa.IsSupported;
    /// <inheritdoc/>
    public PublicKey PublicKey => new((byte[])_address.Clone());
    /// <inheritdoc/>
    public SignatureScheme Scheme => SignatureScheme.MlDsa44;
    /// <inheritdoc/>
    public byte Bump { get; }
    /// <inheritdoc/>
    public byte[] SigningKey => _key.ExportMLDsaPublicKey();

    /// <summary>Derive from a secret 32-byte wallet seed. Defaults to the highest valid bump.</summary>
    public MlDsa44Account(ReadOnlySpan<byte> seed, byte? bump = null)
        : this(ImportWalletSeed(seed), bump) { }

    /// <summary>Import an already derived FIPS 204 private seed (xi) without applying the wallet domain twice.</summary>
    public static MlDsa44Account FromPrivateSeed(ReadOnlySpan<byte> xi, byte? bump = null)
    {
        if (xi.Length != 32) throw new ArgumentException("Expected a 32-byte private seed.", nameof(xi));
        return new MlDsa44Account(MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa44, xi), bump);
    }

    private static MLDsa ImportWalletSeed(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != 32) throw new ArgumentException("Expected a 32-byte seed.", nameof(seed));
        if (!IsSupported) throw new PlatformNotSupportedException("ML-DSA requires a supported .NET platform provider.");
        ReadOnlySpan<byte> domain = "solana-ml-dsa-44-key-derive-v1"u8;
        Span<byte> input = stackalloc byte[domain.Length + 32];
        Span<byte> xi = stackalloc byte[32];
        try
        {
            domain.CopyTo(input);
            seed.CopyTo(input[domain.Length..]);
            SHA256.HashData(input, xi);
            return MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa44, xi);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            CryptographicOperations.ZeroMemory(xi);
        }

    }

    private MlDsa44Account(MLDsa privateKey, byte? bump)
    {
        _key = privateKey;
        try
        {
            byte[] key = SigningKey;
            for (int candidate = bump ?? byte.MaxValue; candidate >= 0; candidate--)
            {
                if (TryDeriveAddress(key, (byte)candidate, out PublicKey address))
                {
                    Bump = (byte)candidate;
                    _address = address.KeyBytes;
                    return;
                }
                if (bump.HasValue) break;
            }
            throw new ArgumentException("Could not derive an off-curve address.", nameof(bump));
        }
        catch
        {
            _key.Dispose();
            throw;
        }
    }

    /// <summary>Derive a System Program PDA using the supplied bump, including noncanonical bumps.</summary>
    public static bool TryDeriveAddress(byte[] key, byte bump, out PublicKey address)
    {
        address = null;
        return key?.Length == KeyLength && PublicKey.TryCreateProgramAddress(
            ["typed-signer"u8.ToArray(), [(byte)SignatureScheme.MlDsa44], SHA256.HashData(key), [bump]],
            new PublicKey(new byte[32]), out address);
    }

    /// <inheritdoc/>
    public byte[] Sign(byte[] message) => _key.SignData(message, _address);

    /// <summary>Check the signer address binding and the FIPS 204 signature with address context.</summary>
    public static bool Verify(PublicKey address, byte[] key, byte bump, byte[] message, byte[] signature)
    {
        if (signature?.Length != SignatureLength || !TryDeriveAddress(key, bump, out var derived)
            || derived.Key != address?.Key) return false;
        if (!IsSupported) throw new PlatformNotSupportedException("ML-DSA requires a supported .NET platform provider.");
        using MLDsa verifier = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa44, key);
        return verifier.VerifyData(message, signature, derived.KeyBytes);
    }

    /// <inheritdoc/>
    public void Dispose() => _key.Dispose();
}
