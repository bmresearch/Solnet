using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Solnet.Wallet;

// FIPS 202 SHAKE for runtimes that lack native SHA-3 as well as ML-DSA.
// Internal to ML-DSA. State uses little-endian lanes, independent of host byte order.
internal sealed class MlDsaShake : IDisposable
{
    private readonly ulong[] _lanes = new ulong[25];
    private readonly int _rate;
    private int _position;
    private bool _squeezing;

    internal MlDsaShake(bool shake128 = false) => _rate = shake128 ? 168 : 136;

    internal void Absorb(ReadOnlySpan<byte> data)
    {
        if (_squeezing) throw new InvalidOperationException();
        foreach (byte b in data)
        {
            _lanes[_position >> 3] ^= (ulong)b << (8 * (_position & 7));
            if (++_position == _rate)
            {
                Permute();
                _position = 0;
            }
        }
    }

    internal byte Next()
    {
        if (!_squeezing)
        {
            _lanes[_position >> 3] ^= 0x1FUL << (8 * (_position & 7));
            _lanes[(_rate >> 3) - 1] ^= 1UL << 63;
            _position = _rate;
            _squeezing = true;
        }
        if (_position == _rate)
        {
            Permute();
            _position = 0;
        }
        int pos = _position++;
        return (byte)(_lanes[pos >> 3] >> (8 * (pos & 7)));
    }

    internal void Squeeze(Span<byte> output)
    {
        for (int i = 0; i < output.Length; i++) output[i] = Next();
    }

    private void Permute()
    {
        ReadOnlySpan<ulong> constants = [
            0x0000000000000001, 0x0000000000008082, 0x800000000000808A, 0x8000000080008000,
            0x000000000000808B, 0x0000000080000001, 0x8000000080008081, 0x8000000000008009,
            0x000000000000008A, 0x0000000000000088, 0x0000000080008009, 0x000000008000000A,
            0x000000008000808B, 0x800000000000008B, 0x8000000000008089, 0x8000000000008003,
            0x8000000000008002, 0x8000000000000080, 0x000000000000800A, 0x800000008000000A,
            0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008
        ];
        ReadOnlySpan<int> rotations = [
             0,  1, 62, 28, 27, 36, 44,  6, 55, 20,  3, 10, 43,
            25, 39, 41, 45, 15, 21,  8, 18,  2, 61, 56, 14
        ];
        Span<ulong> a = _lanes;
        Span<ulong> b = stackalloc ulong[25];
        Span<ulong> parity = stackalloc ulong[5];
        try
        {
            foreach (ulong rc in constants)
            {
                for (int x = 0; x < 5; x++)
                    parity[x] = a[x] ^ a[x + 5] ^ a[x + 10] ^ a[x + 15] ^ a[x + 20];
                for (int x = 0; x < 5; x++)
                {
                    ulong delta = parity[(x + 4) % 5] ^ BitOperations.RotateLeft(parity[(x + 1) % 5], 1);
                    for (int y = 0; y < 5; y++)
                    {
                        int i = x + 5 * y;
                        b[y + 5 * ((2 * x + 3 * y) % 5)] = BitOperations.RotateLeft(a[i] ^ delta, rotations[i]);
                    }
                }
                for (int row = 0; row < 25; row += 5)
                    for (int x = 0; x < 5; x++)
                        a[row + x] = b[row + x] ^ (~b[row + (x + 1) % 5] & b[row + (x + 2) % 5]);
                a[0] ^= rc;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(b));
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(parity));
        }
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(_lanes.AsSpan()));
}
