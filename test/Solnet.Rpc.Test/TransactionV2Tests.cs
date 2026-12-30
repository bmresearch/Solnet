using Microsoft.VisualStudio.TestTools.UnitTesting;
using Solnet.Programs;
using Solnet.Rpc.Builders;
using Solnet.Rpc.Models;
using Solnet.Rpc.Types;
using Solnet.Wallet;
using System;
using System.IO;
using System.Linq;

namespace Solnet.Rpc.Test;

[TestClass]
public class TransactionV2Tests
{
    private const string Hash = "11111111111111111111111111111111";

    // Public Edgenet receipt https://solpq.xyz/payment.json, wire SHA-256
    // bf1bc21f778b8da3f55553fb773d5105514c3e1124988564cb5d65bef9bc2800.
    private static byte[] Payment() => Convert.FromBase64String(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Resources", "TxV2Payment.base64")));

    private static TransactionBuilder Transfer(PublicKey payer, PublicKey source) =>
        new TransactionBuilder(TransactionVersion.V2).SetFeePayer(payer).SetRecentBlockHash(Hash)
            .AddInstruction(SystemProgram.Transfer(source, new Account().PublicKey, 1));

    // vardekxyz/solana-pq-readiness at c2724b0164418bfb1b5e7f719fa12c0b1a269bce
    // compat/wires.json (V2) + compat/pq-vectors.json, raw wires converted to base64.
    private static string[][] Vectors() => File.ReadAllLines(
        Path.Combine(AppContext.BaseDirectory, "Resources", "TxV2Vectors.txt"))
        .Select(line => line.Split(' ')).ToArray();

    [TestMethod]
    public void RoundTripFourPublishedEdgenetWires()
    {
        var wires = Vectors().Where(v => v[0].StartsWith("edgenet-")).ToArray();
        Assert.AreEqual(4, wires.Length);
        foreach (var v in wires)
        {
            var bytes = Convert.FromBase64String(v[2]);
            CollectionAssert.AreEqual(bytes, Transaction.Deserialize(bytes).Serialize(), v[0]);
        }
    }

    [TestMethod]
    public void VerifyPublishedWiresAndRejectForgeries()
    {
        var vectors = Vectors();
        Assert.AreEqual(10, vectors.Length);
        foreach (var v in vectors)
        {
            var tx = Transaction.Deserialize(v[2]);
            Assert.AreEqual(v[1] == "verify", tx.VerifySignatures(), v[0]);
        }
    }

    [TestMethod]
    public void DerivePublishedSeedAddress()
    {
        var seed = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        using var wallet = new MlDsa44Account(seed);
        Assert.AreEqual("BAwFLLhTTUFeGyrAGQmE9BFvyT3yRrabvfLXA8hZk3Kh", wallet.PublicKey.Key);
        using var signer = MlDsa44Account.FromPrivateSeed(seed);
        Assert.AreEqual("3G1wNTbUFHuGi1RXM2JahtkLNyrXmVBC6z6CzviXpUMM", signer.PublicKey.Key);
        Assert.AreEqual((byte)254, signer.Bump);
    }

    [TestMethod]
    public void RpcJsonKeepsLegacyStringsAndTypedSignatureObjects()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var json = """{"version":2,"transaction":{"signatures":[{"scheme":"ed25519","signature":"aa"},{"scheme":"mlDsa44","publicKey":"bb","signature":"cc","bump":255}],"message":{"transactionConfig":{"computeUnitLimit":123}}}}""";
        var data = System.Text.Json.JsonSerializer.Deserialize<TransactionMetaInfo>(json, options);
        var tx = (TransactionInfo)data.Transaction;
        Assert.AreEqual("mlDsa44", tx.TypedSignatures[1].Scheme);
        Assert.AreEqual((byte)255, tx.TypedSignatures[1].Bump);
        Assert.AreEqual("bb", tx.TypedSignatures[1].PublicKey);
        Assert.AreEqual(123u, tx.Message.TransactionConfig.ComputeUnitLimit);
        var legacy = System.Text.Json.JsonSerializer.Deserialize<TransactionInfo>("""{"signatures":["sig"]}""", options);
        Assert.AreEqual("sig", legacy.Signatures.Single());
    }

    [TestMethod]
    public void DetachedSignaturesPreserveOrderAndRejectDuplicateSlots()
    {
        Account ed = new();
        Account payer = new();
        var message = Transfer(payer.PublicKey, ed.PublicKey).CompileMessage();
        var tx = VersionedTransaction.Populate(Message.VersionedMessage.Deserialize(message));
        tx.AddTypedSignature(new SignaturePubKeyPair { PublicKey = ed.PublicKey, Signature = new byte[64] });
        tx.PartialSignV2(payer);
        Assert.IsFalse(tx.VerifySignatures());
        tx.AddTypedSignature(new SignaturePubKeyPair { PublicKey = ed.PublicKey, Signature = ed.Sign(message) });
        Assert.IsTrue(Transaction.Deserialize(tx.Serialize()).VerifySignatures());
        tx.Signatures[1] = tx.Signatures[0];
        Assert.IsFalse(tx.VerifySignatures());
        Assert.Throws<FormatException>(() => tx.Serialize());
    }

    private sealed class CountingSigner : ITransactionSigner
    {
        private readonly Account _account = new();
        public PublicKey PublicKey => _account.PublicKey;
        public SignatureScheme Scheme { get; init; } = SignatureScheme.Ed25519;
        public Func<byte[], byte[]> Callback { get; init; }
        public Action BeforeSign { get; init; }
        public byte Bump => 0;
        public byte[] SigningKey => PublicKey.KeyBytes;
        public int Calls { get; private set; }
        public byte[] Sign(byte[] message)
        {
            Calls++;
            BeforeSign?.Invoke();
            return Callback == null ? _account.Sign(message) : Callback(message);
        }
    }

    [TestMethod]
    public void InvalidSecondSignerCannotPromptTheFirst()
    {
        var payer = new CountingSigner();
        var invalid = new CountingSigner { Scheme = SignatureScheme.MlDsa44 };
        var builder = Transfer(payer.PublicKey, invalid.PublicKey);
        Assert.Throws<FormatException>(() => builder.BuildV2(payer, invalid));
        Assert.AreEqual(0, payer.Calls);
        Assert.AreEqual(0, invalid.Calls);
    }

    [TestMethod]
    public void RejectedSignatureDoesNotReplaceExistingSlots()
    {
        var payer = new CountingSigner { Callback = _ => new byte[64] };
        var message = Transfer(payer.PublicKey, payer.PublicKey).CompileMessage();
        var tx = VersionedTransaction.Populate(Message.VersionedMessage.Deserialize(message));
        var original = new byte[64];
        tx.AddTypedSignature(new SignaturePubKeyPair { PublicKey = payer.PublicKey, Signature = original });
        original[0] = 1;
        var before = tx.Signatures;
        Assert.Throws<InvalidOperationException>(() => tx.PartialSignV2(payer));
        Assert.AreSame(before, tx.Signatures);
        Assert.AreEqual((byte)0, tx.Signatures[0].Signature[0]);
    }

    [TestMethod]
    public void RejectChangesDuringWalletCallback()
    {
        VersionedTransaction tx = null;
        var payer = new CountingSigner { BeforeSign = () => tx.Instructions[0].Data[0] ^= 1 };
        var bytes = Transfer(payer.PublicKey, payer.PublicKey).CompileMessage();
        tx = VersionedTransaction.Populate(Message.VersionedMessage.Deserialize(bytes));
        Assert.Throws<InvalidOperationException>(() => tx.BuildV2(payer));
        Assert.AreEqual(0, tx.Signatures.Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RejectMismatchedStoredMlDsaKeyBeforeSigning(bool placeholder)
    {
        var payer = new CountingSigner();
        using var source = new MlDsa44Account(new byte[32]);
        var bytes = Transfer(payer.PublicKey, source.PublicKey).CompileMessage();
        var tx = VersionedTransaction.Populate(Message.VersionedMessage.Deserialize(bytes));
        tx.AddTypedSignature(new SignaturePubKeyPair
        {
            PublicKey = source.PublicKey, Scheme = source.Scheme, Bump = source.Bump,
            SigningKey = source.SigningKey,
            Signature = placeholder ? new byte[MlDsa44Account.SignatureLength] : source.Sign(bytes)
        });
        tx.Signatures.Single().SigningKey[0] ^= 1;
        if (placeholder)
            Assert.Throws<FormatException>(() => tx.PartialSignV2(payer));
        else
            Assert.Throws<InvalidOperationException>(() => tx.PartialSignV2(payer));
        Assert.AreEqual(0, payer.Calls);
    }

    [TestMethod]
    public void IncompleteBuildRejectsPlaceholderBeforeSigning()
    {
        var payer = new CountingSigner();
        Account source = new();
        var bytes = Transfer(payer.PublicKey, source.PublicKey).CompileMessage();
        var tx = VersionedTransaction.Populate(Message.VersionedMessage.Deserialize(bytes));
        tx.AddTypedSignature(new SignaturePubKeyPair { PublicKey = source.PublicKey, Signature = new byte[64] });
        Assert.Throws<InvalidOperationException>(() => tx.BuildV2(payer));
        Assert.AreEqual(0, payer.Calls);
        tx.PartialSignV2(payer);
        Assert.AreEqual(1, payer.Calls);
        Assert.IsTrue(Transaction.Deserialize(tx.BuildV2(source)).VerifySignatures());
    }

    [TestMethod]
    public void EnforceExactByteBudgetBeforeCallingSigner()
    {
        var signer = new CountingSigner();
        TransactionBuilder Create(int length) => new TransactionBuilder(TransactionVersion.V2)
            .SetRecentBlockHash(Hash).SetFeePayer(signer.PublicKey)
            .AddInstruction(new TransactionInstruction { ProgramId = new byte[32], Keys = [], Data = new byte[length] })
            .SetMaxV2TransactionSize(8192);
        int overhead = Create(0).CompileMessage().Length + 65;
        Assert.Throws<FormatException>(() => Create(8193 - overhead).BuildV2(signer));
        Assert.AreEqual(0, signer.Calls);
        Assert.AreEqual(8192, Create(8192 - overhead).BuildV2(signer).Length);
        Assert.AreEqual(1, signer.Calls);
    }

    [TestMethod]
    public void RejectConflictingPayerAndInstructionEditsBeforeSigning()
    {
        Account ed = new();
        var bytes = Transfer(ed.PublicKey, ed.PublicKey).Build(ed);
        var tx = VersionedTransaction.Deserialize(bytes);
        tx.FeePayer = new Account().PublicKey;
        Assert.IsFalse(tx.VerifySignatures());
        Assert.Throws<FormatException>(() => tx.BuildV2(ed));

        tx = VersionedTransaction.Deserialize(bytes);
        tx.Instructions[0].Keys[1] = AccountMeta.Writable(new Account().PublicKey, false);
        Assert.IsFalse(tx.VerifySignatures());
        Assert.Throws<FormatException>(() => tx.Serialize());

        tx = VersionedTransaction.Deserialize(bytes);
        ((VersionedTransactionInstruction)tx.Instructions[0]).KeyIndices[1] = 0;
        Assert.Throws<FormatException>(() => tx.BuildV2(ed));
    }

    [TestMethod]
    public void NewV2TransfersIncludeBothResourceLimitsWithoutRewritingDecodedMessages()
    {
        Account payer = new();
        var builder = Transfer(payer.PublicKey, payer.PublicKey);
        var tx = VersionedTransaction.Deserialize(builder.Build(payer));
        Assert.AreEqual(200_000u, tx.TransactionConfig.ComputeUnitLimit);
        Assert.AreEqual(64u * 1024 * 1024, tx.TransactionConfig.LoadedAccountsDataSizeLimit);

        var supplied = new TransactionConfig { ComputeUnitLimit = 100_000 };
        var bytes = builder.SetTransactionConfig(supplied).BuildV2(payer);
        var message = Message.VersionedMessage.Deserialize(bytes);
        Assert.AreEqual(100_000u, message.TransactionConfig.ComputeUnitLimit);
        Assert.IsTrue(message.TransactionConfig.LoadedAccountsDataSizeLimit > 0);
        Assert.IsNull(supplied.LoadedAccountsDataSizeLimit);
        message.TransactionConfig.LoadedAccountsDataSizeLimit = null;
        byte[] original = message.Serialize();
        CollectionAssert.AreEqual(original, VersionedTransaction.Populate(message).CompileMessage());
        supplied.HeapSize = 32 * 1024 + 1;
        Assert.Throws<FormatException>(() => builder.CompileMessage());
    }

    [TestMethod]
    public void SimulationReportsLoadedAccountBudgetError()
    {
        var error = System.Text.Json.JsonSerializer.Deserialize<TransactionError>(
            "\"MaxLoadedAccountsDataSizeExceeded\"");
        Assert.AreEqual(TransactionErrorType.MaxLoadedAccountsDataSizeExceeded, error.Type);
    }

    [TestMethod]
    public void EdgenetJsonNormalizesBase58SlotsWhenVersionFollowsTransaction()
    {
        var slot = Payment()[164..];
        var strings = new[] { Solnet.Wallet.Utilities.Encoders.Base58.EncodeData(slot),
            Solnet.Wallet.Utilities.Encoders.Base58.EncodeData(new byte[64]) };
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        string json = System.Text.Json.JsonSerializer.Serialize(new { transaction = new { signatures = strings }, version = 2 });
        var data = System.Text.Json.JsonSerializer.Deserialize<TransactionMetaSlotInfo>(json, options);
        var tx = (TransactionInfo)data.Transaction;
        CollectionAssert.AreEqual(strings, tx.Signatures);
        Assert.AreEqual("mlDsa44", tx.TypedSignatures[0].Scheme);
        Assert.AreEqual(slot[1], tx.TypedSignatures[0].Bump);
        Assert.AreEqual(Convert.ToHexStringLower(slot[2..1314]), tx.TypedSignatures[0].PublicKey);
        Assert.AreEqual(Convert.ToHexStringLower(slot[1314..]), tx.TypedSignatures[0].Signature);
        Assert.AreEqual("ed25519", tx.TypedSignatures[1].Scheme);
        Assert.AreEqual(strings[0], tx.SignatureData[0].GetString());
    }

    [TestMethod]
    public void ManagedProviderVerifiesPublishedVectorsAndRoundTripsMixedTransfers()
    {
        using var account = new MlDsa44Account(MlDsa44Provider.Managed, new byte[32]);
        Assert.IsTrue(account.IsManaged);
        foreach (var v in Vectors())
            Assert.AreEqual(v[1] == "verify", VersionedTransaction.Deserialize(v[2]).VerifySignatures(MlDsa44Provider.Managed), v[0]);
        var ed = new Account();
        var bytes = Transfer(account.PublicKey, ed.PublicKey).BuildV2(ed, account);
        var tx = VersionedTransaction.Deserialize(bytes);
        Assert.IsTrue(tx.VerifySignatures(MlDsa44Provider.Managed));
        CollectionAssert.AreEqual(bytes, tx.Serialize());
    }

    [TestMethod]
    public void EdgenetPaymentRoundTripsWithoutNativeCrypto()
    {
        byte[] bytes = Payment();
        Transaction tx = Transaction.Deserialize(bytes);
        Assert.AreEqual((byte)2, ((VersionedTransaction)tx).Version);
        var slot = tx.Signatures.Single();
        Assert.AreEqual(SignatureScheme.MlDsa44, slot.Scheme);
        Assert.AreEqual(1312, slot.SigningKey.Length);
        Assert.AreEqual(2420, slot.Signature.Length);
        Assert.IsTrue(MlDsa44Account.TryDeriveAddress(slot.SigningKey, slot.Bump, out var address));
        Assert.AreEqual(tx.FeePayer.Key, address.Key);
        CollectionAssert.AreEqual(bytes, tx.Serialize());
        CollectionAssert.AreEqual(bytes[..164], Message.VersionedMessage.Deserialize(bytes).Serialize());
    }

    [TestMethod]
    public void VerifyIndependentEdgenetPayment()
    {
        Transaction tx = Transaction.Deserialize(Payment());
        Assert.IsTrue(tx.VerifySignatures());
        tx.Signatures[0].Signature[0] ^= 1;
        Assert.IsFalse(tx.VerifySignatures());
    }

    [TestMethod]
    public void Ed25519OnlyUsesSchemeByteAndExistingBuildApi()
    {
        Account payer = new();
        var builder = Transfer(payer.PublicKey, payer.PublicKey);
        var bytes = builder.Build(payer);
        Assert.AreEqual((byte)0x82, bytes[0]);
        Assert.AreEqual((byte)0, bytes[^65]);
        Assert.AreEqual(builder.CompileMessage().Length + 65, bytes.Length);
        CollectionAssert.AreEqual(bytes, builder.Serialize());
        Transaction tx = Transaction.Deserialize(Convert.ToBase64String(bytes));
        Assert.IsTrue(tx.VerifySignatures());
        tx.Instructions[0].Data[0] ^= 1;
        Assert.IsFalse(tx.VerifySignatures());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MixedSignersFollowMessageOrder(bool pqPays)
    {
        using var pq = new MlDsa44Account(new byte[32]);
        Account ed = new();
        ITransactionSigner payer = pqPays ? pq : ed;
        ITransactionSigner source = pqPays ? ed : pq;
        var builder = Transfer(payer.PublicKey, source.PublicKey);
        var bytes = builder.BuildV2(source, payer);
        Assert.AreEqual(builder.CompileMessage().Length + 3799, bytes.Length);
        var tx = VersionedTransaction.Deserialize(bytes);
        Assert.AreEqual(payer.Scheme, tx.Signatures[0].Scheme);
        Assert.AreEqual(source.Scheme, tx.Signatures[1].Scheme);
        Assert.IsTrue(tx.VerifySignatures());
        CollectionAssert.AreEqual(bytes, tx.Serialize());
        tx.Signatures[1].Signature = new byte[tx.Signatures[1].Signature.Length];
        Assert.IsFalse(tx.VerifySignatures());
        tx.PartialSignV2(source);
        Assert.IsTrue(tx.VerifySignatures());
    }

    [TestMethod]
    public void TwoMlDsaSignersRequireLargerClusterLimit()
    {
        using var payer = new MlDsa44Account(new byte[32]);
        using var source = new MlDsa44Account(Enumerable.Repeat((byte)1, 32).ToArray());
        var builder = Transfer(payer.PublicKey, source.PublicKey);
        Assert.Throws<FormatException>(() => builder.BuildV2(payer, source));
        byte[] bytes = builder.SetMaxV2TransactionSize(8192).BuildV2(payer, source);
        Assert.Throws<FormatException>(() => VersionedTransaction.DeserializeV2(bytes, 4096));
        Assert.IsTrue(Transaction.Deserialize(bytes).VerifySignatures());
    }

    [TestMethod]
    public void SeedAndContextBindSignaturesToOneAddress()
    {
        using var a = new MlDsa44Account(new byte[32]);
        byte other = Enumerable.Range(0, a.Bump).Select(x => (byte)x)
            .First(b => MlDsa44Account.TryDeriveAddress(a.SigningKey, b, out _));
        using var b = new MlDsa44Account(new byte[32], other);
        CollectionAssert.AreEqual(a.SigningKey, b.SigningKey);
        byte[] msg = [1, 2, 3];
        var sig = a.Sign(msg);
        Assert.IsTrue(MlDsa44Account.Verify(a.PublicKey, a.SigningKey, a.Bump, msg, sig));
        Assert.IsFalse(MlDsa44Account.Verify(b.PublicKey, b.SigningKey, b.Bump, msg, sig));
        Assert.IsFalse(MlDsa44Account.Verify(b.PublicKey, a.SigningKey, a.Bump, msg, sig));
    }

    [TestMethod]
    public void RejectBadSchemeFramingAndHeader()
    {
        var bytes = Payment();
        Assert.Throws<FormatException>(() => Transaction.Deserialize(bytes[..20]));
        Assert.Throws<FormatException>(() => Transaction.Deserialize(bytes[..^1]));
        Assert.Throws<FormatException>(() => Transaction.Deserialize(bytes.Concat(new byte[1]).ToArray()));
        bytes[164] = 2;
        Assert.Throws<FormatException>(() => Transaction.Deserialize(bytes));
        bytes[164] = 1;
        bytes[1] = 0;
        Assert.Throws<FormatException>(() => Transaction.Deserialize(bytes));
    }
}
