using System;
using Solnet.Wallet.ManagedMlDsa;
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

/// <summary>Provider policy for a single ML-DSA-44 account or verification operation.</summary>
public enum MlDsa44Provider
{
    /// <summary>Prefer native support and use managed code only when unavailable.</summary>
    Automatic,
    /// <summary>Require native support. Never fall back to the managed implementation.</summary>
    NativeOnly,
    /// <summary>Use the experimental managed implementation explicitly.</summary>
    Managed
}

/// <summary>SIMD-0759 signer using native ML-DSA when available and managed ML-DSA otherwise.</summary>
public sealed class MlDsa44Account : ITransactionSigner, IDisposable
{
    /// <summary>Encoded verification key length in bytes.</summary>
    public const int KeyLength = 1312;
    /// <summary>Detached signature length in bytes.</summary>
    public const int SignatureLength = 2420;
    private readonly MlDsa44Key _key;
    private readonly byte[] _address;

    /// <summary>ML-DSA-44 is available through either the platform or managed implementation.</summary>
    public static bool IsSupported => true;
    /// <summary>Whether the operating system supports the .NET ML-DSA API.</summary>
    public static bool IsNativeSupported => MLDsa.IsSupported;
    /// <summary>Whether this account uses Solnet's managed fallback.</summary>
    public bool IsManaged => _key.IsManaged;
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
        : this(MlDsa44Provider.Automatic, seed, bump) { }

    /// <summary>Derive a wallet key with a fixed signing provider policy.</summary>
    public MlDsa44Account(MlDsa44Provider provider, ReadOnlySpan<byte> seed, byte? bump = null)
        : this(ImportWalletSeed(provider, seed), bump) { }

    /// <summary>Import an already derived FIPS 204 private seed (xi) without applying the wallet domain twice.</summary>
    public static MlDsa44Account FromPrivateSeed(ReadOnlySpan<byte> xi, byte? bump = null)
        => FromPrivateSeed(MlDsa44Provider.Automatic, xi, bump);

    /// <summary>Import a FIPS 204 private seed with a fixed signing provider policy.</summary>
    public static MlDsa44Account FromPrivateSeed(MlDsa44Provider provider, ReadOnlySpan<byte> xi, byte? bump = null)
    {
        if (xi.Length != 32) throw new ArgumentException("Expected a 32-byte private seed.", nameof(xi));
        return new MlDsa44Account(new MlDsa44Key(provider, xi), bump);
    }

    private static MlDsa44Key ImportWalletSeed(MlDsa44Provider provider, ReadOnlySpan<byte> seed)
    {
        if (seed.Length != 32) throw new ArgumentException("Expected a 32-byte seed.", nameof(seed));
        ReadOnlySpan<byte> domain = "solana-ml-dsa-44-key-derive-v1"u8;
        Span<byte> input = stackalloc byte[domain.Length + 32];
        Span<byte> xi = stackalloc byte[32];
        try
        {
            domain.CopyTo(input);
            seed.CopyTo(input[domain.Length..]);
            SHA256.HashData(input, xi);
            return new MlDsa44Key(provider, xi);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            CryptographicOperations.ZeroMemory(xi);
        }
    }

    private MlDsa44Account(MlDsa44Key privateKey, byte? bump)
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
        => Verify(address, key, bump, message, signature, MlDsa44Provider.Automatic);

    /// <summary>Verify using the requested provider, with the address as signing context.</summary>
    public static bool Verify(PublicKey address, byte[] key, byte bump, byte[] message, byte[] signature,
        MlDsa44Provider provider)
    {
        if (signature?.Length != SignatureLength || key?.Length != KeyLength) return false;
        // Use the same key bytes for address derivation and signature verification.
        var publicKey = (byte[])key.Clone();
        if (!TryDeriveAddress(publicKey, bump, out var derived) || derived.Key != address?.Key) return false;
        return MlDsa44Key.Verify(publicKey, message, signature, derived.KeyBytes, provider);
    }

    /// <inheritdoc/>
    public void Dispose() => _key.Dispose();
}
