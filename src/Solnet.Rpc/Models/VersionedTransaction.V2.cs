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
        for (int i = 0; i < count; i++)
        {
            var pair = Signatures.Find(p => p?.PublicKey?.Key == message.AccountKeys[i].Key);
            ValidateSlot(pair);
            ordered[i] = pair;
        }
        CheckSize(message.SerializedLength + ordered.Sum(p => SlotSize(p.Scheme)), MaxV2TransactionSize);
        return ordered;
    }

    private byte[] SerializeV2()
    {
        byte[] bytes = CompileMessage();
        var slots = OrderedSlots(VersionedMessage.DeserializeV2(bytes));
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
    public override bool VerifySignatures()
    {
        if (Version != 2) return base.VerifySignatures();
        try
        {
            byte[] bytes = CompileMessage();
            var message = VersionedMessage.DeserializeV2(bytes);
            var ordered = OrderedSlots(message);
            for (int i = 0; i < ordered.Length; i++)
            {
                var pair = ordered[i];
                var address = message.AccountKeys[i];
                bool valid = pair.Scheme == SignatureScheme.Ed25519
                    ? address.Verify(bytes, pair.Signature)
                    : MlDsa44Account.Verify(address, pair.SigningKey, pair.Bump, bytes, pair.Signature);
                if (!valid) return false;
            }
            return true;
        }
        catch (FormatException) { return false; }
    }

    /// <summary>Add a detached V2 signature, or reserve a slot using a zero signature for partial signing.</summary>
    public void AddTypedSignature(SignaturePubKeyPair slot)
    {
        if (Version != 2) throw new InvalidOperationException("Typed signatures require V2.");
        ArgumentNullException.ThrowIfNull(slot);
        var message = VersionedMessage.DeserializeV2(CompileMessage());
        if (!message.AccountKeys.Take(message.Header.RequiredSignatures).Any(k => k.Key == slot.PublicKey?.Key))
            throw new ArgumentException("Not a required signer.", nameof(slot));
        ValidateSlot(slot);
        Signatures ??= new();
        int index = Signatures.FindIndex(p => p.PublicKey.Key == slot.PublicKey.Key);
        if (index < 0) Signatures.Add(slot);
        else Signatures[index] = slot;
    }

    private static void ValidateSlot(SignaturePubKeyPair pair)
    {
        if (pair == null || pair.Signature?.Length != (pair.Scheme == SignatureScheme.Ed25519 ? 64 : MlDsa44Account.SignatureLength)
            || (pair.Scheme == SignatureScheme.MlDsa44 && pair.SigningKey?.Length != MlDsa44Account.KeyLength)
            || (pair.Scheme == SignatureScheme.Ed25519 && (pair.SigningKey != null || pair.Bump != 0)))
            throw new FormatException("Missing or malformed typed signature.");
        _ = SlotSize(pair.Scheme);
    }

    /// <summary>Sign selected V2 slots, retaining signatures from other participants.</summary>
    public void PartialSignV2(params ITransactionSigner[] signers)
    {
        if (Version != 2) throw new InvalidOperationException("Typed signatures require V2.");
        ArgumentNullException.ThrowIfNull(signers);
        byte[] bytes = CompileMessage();
        var message = VersionedMessage.DeserializeV2(bytes);
        var required = message.AccountKeys.Take(message.Header.RequiredSignatures).ToArray();
        var pending = signers.ToDictionary(s => s.PublicKey.Key);
        if (pending.Count == 0 || pending.Keys.Except(required.Select(k => k.Key)).Any())
            throw new ArgumentException("Expected required V2 signers.", nameof(signers));

        var slots = new List<SignaturePubKeyPair>();
        foreach (var address in required)
        {
            if (pending.TryGetValue(address.Key, out var signer))
            {
                slots.Add(new SignaturePubKeyPair
                {
                    PublicKey = address,
                    Scheme = signer.Scheme,
                    Bump = signer.Bump,
                    SigningKey = signer.Scheme == SignatureScheme.MlDsa44 ? signer.SigningKey : null
                });
            }
            else
            {
                slots.Add(Signatures?.Find(p => p.PublicKey.Key == address.Key)
                    ?? throw new ArgumentException("Missing signer or existing signature slot.", nameof(signers)));
            }
        }
        CheckSize(bytes.Length + slots.Sum(p => SlotSize(p.Scheme)), MaxV2TransactionSize);
        foreach (var slot in slots)
        {
            if (pending.TryGetValue(slot.PublicKey.Key, out var signer))
                slot.Signature = signer.Sign((byte[])bytes.Clone());
            ValidateSlot(slot);
        }
        Signatures = slots;
    }

    /// <summary>Sign and serialize a V2 transaction, checking all signatures before returning.</summary>
    public byte[] BuildV2(params ITransactionSigner[] signers)
    {
        PartialSignV2(signers);
        if (!VerifySignatures()) throw new InvalidOperationException("Invalid V2 signature.");
        return SerializeV2();
    }
}
