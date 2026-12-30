using Solnet.Wallet;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static Solnet.Rpc.Models.Message;

namespace Solnet.Rpc.Models;

public partial class VersionedTransaction
{
    /// <summary>Maximum supported wire size including the experimental SIMD-0791 profile.</summary>
    public const int MaxSupportedV2Size = 12 * 1024;

    /// <summary>Target cluster byte limit. New transactions default to the SIMD-0385 limit.</summary>
    public int MaxV2TransactionSize { get; set; } = 4096;

    private static int SlotSize(SignatureScheme scheme) => scheme switch
    {
        SignatureScheme.Ed25519 => 65,
        SignatureScheme.MlDsa44 => 2 + MlDsa44Account.KeyLength + MlDsa44Account.SignatureLength,
        _ => throw new FormatException($"Unknown signature scheme {(byte)scheme}.")
    };

    private static void CheckSize(int size, int limit)
    {
        if (limit is < 1 or > MaxSupportedV2Size) throw new ArgumentOutOfRangeException(nameof(limit));
        if (size > limit) throw new FormatException($"V2 transaction requires {size} bytes, limit is {limit}.");
    }

    /// <summary>Decode a signed or partially signed V2 transaction without verifying signatures.</summary>
    public static VersionedTransaction DeserializeV2(ReadOnlySpan<byte> data, int maxSize = MaxSupportedV2Size)
    {
        CheckSize(data.Length, maxSize);
        var message = VersionedMessage.DeserializeV2(data);
        var tx = Populate(message);
        tx.MaxV2TransactionSize = maxSize;
        var remaining = data[message.SerializedLength..];
        for (int i = 0; i < message.Header.RequiredSignatures; i++)
        {
            if (remaining.IsEmpty) throw new FormatException("Missing typed signature.");
            var scheme = (SignatureScheme)remaining[0];
            int length = SlotSize(scheme);
            if (remaining.Length < length) throw new FormatException("Truncated typed signature.");
            var slot = remaining[..length];
            var pair = new SignaturePubKeyPair { PublicKey = message.AccountKeys[i], Scheme = scheme };
            if (scheme == SignatureScheme.MlDsa44)
            {
                pair.Bump = slot[1];
                pair.SigningKey = slot.Slice(2, MlDsa44Account.KeyLength).ToArray();
                pair.Signature = slot[(2 + MlDsa44Account.KeyLength)..].ToArray();
            }
            else pair.Signature = slot[1..].ToArray();
            tx.Signatures.Add(pair);
            remaining = remaining[length..];
        }
        if (!remaining.IsEmpty) throw new FormatException("Trailing bytes after typed signatures.");
        return tx;
    }

    // Resolve by address, never by the order in which wallets signed.
    private SignaturePubKeyPair[] OrderedSlots(VersionedMessage message)
    {
        int count = message.Header.RequiredSignatures;
        if (Signatures?.Count != count) throw new FormatException("Expected one signature per required signer.");
        var ordered = new SignaturePubKeyPair[count];
        int size = message.SerializedLength;
        for (int i = 0; i < count; i++)
        {
            var pair = Signatures.Find(p => p?.PublicKey?.Key == message.AccountKeys[i].Key);
            size += ValidateSlot(pair);
            ordered[i] = pair;
        }
        CheckSize(size, MaxV2TransactionSize);
        return ordered;
    }

    private byte[] SerializeV2()
    {
        byte[] bytes = CompileMessage();
        return EncodeV2(bytes, OrderedSlots(VersionedMessage.DeserializeV2(bytes)));
    }

    private static byte[] EncodeV2(byte[] bytes, IEnumerable<SignaturePubKeyPair> slots)
    {
        using MemoryStream buffer = new();
        buffer.Write(bytes);
        foreach (var pair in slots)
        {
            buffer.WriteByte((byte)pair.Scheme);
            if (pair.Scheme == SignatureScheme.MlDsa44)
            {
                buffer.WriteByte(pair.Bump);
                buffer.Write(pair.SigningKey);
            }
            buffer.Write(pair.Signature);
        }
        return buffer.ToArray();
    }

    /// <inheritdoc/>
    public override bool VerifySignatures() => VerifySignatures(MlDsa44Provider.Automatic);

    /// <summary>Verify the transaction using the specified provider for ML-DSA slots.</summary>
    public bool VerifySignatures(MlDsa44Provider provider)
    {
        if (Version != 2) return base.VerifySignatures();
        try
        {
            byte[] bytes = CompileMessage();
            var message = VersionedMessage.DeserializeV2(bytes);
            var ordered = OrderedSlots(message);
            for (int i = 0; i < ordered.Length; i++)
                if (!VerifySlot(ordered[i], message.AccountKeys[i], bytes, provider)) return false;
            return true;
        }
        catch (FormatException) { return false; }
    }

    private static bool VerifySlot(SignaturePubKeyPair slot, PublicKey address, byte[] bytes,
        MlDsa44Provider provider = MlDsa44Provider.Automatic) =>
        slot.Scheme == SignatureScheme.Ed25519
            ? address.Verify(bytes, slot.Signature)
            : MlDsa44Account.Verify(address, slot.SigningKey, slot.Bump, bytes, slot.Signature, provider);

    /// <summary>Add a detached V2 signature, or reserve a slot using a zero signature for partial signing.</summary>
    public void AddTypedSignature(SignaturePubKeyPair slot)
    {
        if (Version != 2) throw new InvalidOperationException("Typed signatures require V2.");
        ArgumentNullException.ThrowIfNull(slot);
        var message = VersionedMessage.DeserializeV2(CompileMessage());
        var address = message.AccountKeys.Take(message.Header.RequiredSignatures)
            .FirstOrDefault(k => k.Key == slot.PublicKey?.Key)
            ?? throw new ArgumentException("Not a required signer.", nameof(slot));
        var copy = Snapshot(slot, address);
        ValidateSlot(copy);
        ValidateIdentity(copy);
        Signatures ??= new();
        int index = Signatures.FindIndex(p => p.PublicKey.Key == address.Key);
        if (index < 0) Signatures.Add(copy);
        else Signatures[index] = copy;
    }

    private static SignaturePubKeyPair Snapshot(SignaturePubKeyPair slot, PublicKey address) => new()
    {
        PublicKey = address,
        Scheme = slot.Scheme,
        Bump = slot.Bump,
        SigningKey = slot.SigningKey?.ToArray(),
        Signature = slot.Signature?.ToArray()
    };

    private static int ValidateSlot(SignaturePubKeyPair pair)
    {
        int size = ValidateMetadata(pair);
        ValidateSignatureLength(pair);
        return size;
    }

    private static void ValidateSignatureLength(SignaturePubKeyPair pair)
    {
        if (pair.Signature?.Length != (pair.Scheme == SignatureScheme.Ed25519 ? 64 : MlDsa44Account.SignatureLength))
            throw new FormatException("Missing or malformed typed signature.");
    }

    private static int ValidateMetadata(SignaturePubKeyPair pair)
    {
        if (pair == null || (pair.Scheme == SignatureScheme.MlDsa44 && pair.SigningKey?.Length != MlDsa44Account.KeyLength)
            || (pair.Scheme == SignatureScheme.Ed25519 && (pair.SigningKey != null || pair.Bump != 0)))
            throw new FormatException("Missing or malformed typed signature.");
        return SlotSize(pair.Scheme);
    }

    private static void ValidateIdentity(SignaturePubKeyPair slot)
    {
        if (slot.Scheme == SignatureScheme.Ed25519)
        {
            if (!slot.PublicKey.IsOnCurve())
                throw new FormatException("Invalid Ed25519 signer address or bump.");
        }
        else if (!MlDsa44Account.TryDeriveAddress(slot.SigningKey, slot.Bump, out var address)
                 || address.Key != slot.PublicKey.Key)
            throw new FormatException("ML-DSA verification key and bump do not match the required address.");
    }

    /// <summary>Sign selected V2 slots. Other slots must have valid signatures or zero placeholders.</summary>
    public void PartialSignV2(params ITransactionSigner[] signers) => SignV2(signers, allowPlaceholders: true);

    private byte[] SignV2(ITransactionSigner[] signers, bool allowPlaceholders)
    {
        if (Version != 2) throw new InvalidOperationException("Typed signatures require V2.");
        ArgumentNullException.ThrowIfNull(signers);
        byte[] bytes = CompileMessage();
        var message = VersionedMessage.DeserializeV2(bytes);
        var required = message.AccountKeys.Take(message.Header.RequiredSignatures).ToArray();
        var pending = new Dictionary<string, ITransactionSigner>();
        foreach (var signer in signers)
        {
            var key = signer?.PublicKey?.Key;
            if (key == null || !required.Any(k => k.Key == key) || !pending.TryAdd(key, signer))
                throw new ArgumentException("Each signer must match a distinct required V2 address.", nameof(signers));
        }
        if (pending.Count == 0) throw new ArgumentException("Expected at least one signer.", nameof(signers));

        // Check every slot before invoking any wallet, including hardware and remote signers.
        var slots = new List<SignaturePubKeyPair>();
        int size = bytes.Length;
        foreach (var address in required)
        {
            SignaturePubKeyPair slot;
            if (pending.TryGetValue(address.Key, out var signer))
            {
                var scheme = signer.Scheme;
                if (scheme == SignatureScheme.Ed25519 && !address.KeyBytes.AsSpan().SequenceEqual(signer.SigningKey))
                    throw new FormatException("Ed25519 verification key does not match the required address.");
                slot = new SignaturePubKeyPair
                {
                    PublicKey = address,
                    Scheme = scheme,
                    Bump = signer.Bump,
                    SigningKey = scheme == SignatureScheme.MlDsa44 ? signer.SigningKey?.ToArray() : null
                };
                size += ValidateMetadata(slot);
                ValidateIdentity(slot);
            }
            else
            {
                var existing = Signatures?.Find(p => p?.PublicKey?.Key == address.Key)
                    ?? throw new ArgumentException("Missing signer or existing signature slot.", nameof(signers));
                slot = Snapshot(existing, address);
                size += ValidateSlot(slot);
                bool placeholder = allowPlaceholders && slot.Signature.All(b => b == 0);
                // ML-DSA verification already binds the key and bump to this address.
                if (placeholder || slot.Scheme == SignatureScheme.Ed25519)
                    ValidateIdentity(slot);
                if (!placeholder && !VerifySlot(slot, address, bytes))
                    throw new InvalidOperationException("Invalid existing V2 signature.");
            }
            slots.Add(slot);
        }
        CheckSize(size, MaxV2TransactionSize);
        foreach (var slot in slots)
        {
            if (!pending.TryGetValue(slot.PublicKey.Key, out var signer)) continue;
            slot.Signature = signer.Sign((byte[])bytes.Clone())?.ToArray();
            ValidateSignatureLength(slot);
            if (!VerifySlot(slot, slot.PublicKey, bytes))
                throw new InvalidOperationException("Signer returned an invalid V2 signature.");
        }
        if (Version != 2 || !bytes.AsSpan().SequenceEqual(CompileMessage()))
            throw new InvalidOperationException("The transaction changed while signing.");
        // Serialize the exact approved bytes before publishing any new slots.
        var wire = allowPlaceholders ? null : EncodeV2(bytes, slots);
        Signatures = slots;
        return wire;
    }

    /// <summary>Sign and serialize a V2 transaction, checking all signatures before returning.</summary>
    public byte[] BuildV2(params ITransactionSigner[] signers) => SignV2(signers, allowPlaceholders: false);
}
