using System;
using System.Security.Cryptography;

namespace Solnet.Wallet.ManagedMlDsa;

// Keep provider selection independent of individual operation results. A bad signature
// or failure in a supported provider must never cause a second attempt with another.
internal sealed class MlDsa44Key : IDisposable
{
    private static readonly MLDsaParams Parameters = MLDsaParams.MLDsa44;
    private readonly MLDsa _native;
    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    private readonly byte[] _secret;
    private readonly byte[] _public;
    private readonly object _gate = new();
    private bool _disposed;

    internal bool IsManaged => _native == null;

    private static bool UseManaged(MlDsa44Provider provider) => provider switch
    {
        MlDsa44Provider.Automatic => !MLDsa.IsSupported,
        MlDsa44Provider.Managed => true,
        MlDsa44Provider.NativeOnly when MLDsa.IsSupported => false,
        MlDsa44Provider.NativeOnly => throw new PlatformNotSupportedException("Native ML-DSA-44 is required."),
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    internal MlDsa44Key(MlDsa44Provider provider, ReadOnlySpan<byte> xi)
    {
        if (xi.Length != 32) throw new ArgumentException("Expected a 32-byte private seed.", nameof(xi));
        if (!UseManaged(provider))
        {
            _native = MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa44, xi);
            return;
        }

        _secret = GC.AllocateArray<byte>(Parameters.SecretKeyBytes, pinned: true);
        _public = new byte[Parameters.PublicKeyBytes];
        try
        {
            MLDsaCore.KeyGen(Parameters, xi, _public, _secret, pairwiseConsistencyTest: true);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(_secret);
            throw;
        }
    }

    internal byte[] ExportMLDsaPublicKey()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return IsManaged ? (byte[])_public.Clone() : _native.ExportMLDsaPublicKey();
        }
    }

    internal byte[] SignData(byte[] message, byte[] address)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IsManaged) return _native.SignData(message, address);

            Span<byte> prefix = stackalloc byte[34];
            MLDsaCore.BuildExternalPrefix(address, prefix);
            Span<byte> rnd = stackalloc byte[MLDsaParams.SignSeedBytes];
            var signature = new byte[Parameters.SignatureBytes];
            try
            {
                RandomNumberGenerator.Fill(rnd);
                MLDsaCore.Sign(Parameters, _secret, prefix, message, rnd, signature);
                return signature;
            }
            finally { CryptographicOperations.ZeroMemory(rnd); }
        }
    }

    internal static bool Verify(byte[] key, byte[] message, byte[] signature, byte[] address, MlDsa44Provider provider)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!UseManaged(provider))
        {
            using var verifier = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa44, key);
            return verifier.VerifyData(message, signature, address);
        }

        Span<byte> prefix = stackalloc byte[34];
        MLDsaCore.BuildExternalPrefix(address, prefix);
        return MLDsaCore.Verify(Parameters, key, prefix, message, signature);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (IsManaged) CryptographicOperations.ZeroMemory(_secret);
            else _native.Dispose();
        }
    }
}
