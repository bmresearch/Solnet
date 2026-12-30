using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Solnet.Wallet.ManagedMlDsa;

namespace Solnet.Wallet.Test;

[TestClass]
public class ManagedMlDsa44Tests
{
    // NIST ACVP-Server 3adf0837732eab0f801b387692b2db2166687208
    // gen-val/json-files/ML-DSA-{keyGen,sigGen,sigVer}-FIPS204/internalProjection.json
    // Public test material only. Pure external interface, no prehash.
    [TestMethod]
    public void NistKnownAnswers()
    {
        var p = MLDsaParams.MLDsa44;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "Resources", "MlDsa44Nist.json")));
        int keys = 0, signed = 0, verified = 0;
        foreach (var test in doc.RootElement.EnumerateArray())
        {
            byte[] Read(string name) => Convert.FromHexString(test.GetProperty(name).GetString());
            string op = test.GetProperty("op").GetString();
            string label = $"{op} group {test.GetProperty("group")} case {test.GetProperty("id")}";
            if (op == "keyGen")
            {
                var pk = new byte[p.PublicKeyBytes];
                var sk = new byte[p.SecretKeyBytes];
                MLDsaCore.KeyGen(p, Read("seed"), pk, sk, pairwiseConsistencyTest: false);
                CollectionAssert.AreEqual(Read("pk"), pk, label);
                CollectionAssert.AreEqual(Read("sk"), sk, label);
                keys++;
                continue;
            }

            byte[] context = Read("context");
            byte[] prefix = new byte[context.Length + 2];
            MLDsaCore.BuildExternalPrefix(context, prefix);
            if (op == "sigGen")
            {
                byte[] rnd = test.TryGetProperty("rnd", out _) ? Read("rnd") : new byte[32];
                byte[] signature = new byte[p.SignatureBytes];
                MLDsaCore.Sign(p, Read("sk"), prefix, Read("message"), rnd, signature);
                CollectionAssert.AreEqual(Read("signature"), signature, label);
                signed++;
            }
            bool valid = MLDsaCore.Verify(p, Read("pk"), prefix, Read("message"), Read("signature"));
            Assert.AreEqual(op == "sigGen" || test.GetProperty("testPassed").GetBoolean(), valid, label);
            verified++;
        }
        Assert.AreEqual(25, keys);
        Assert.AreEqual(30, signed);
        Assert.AreEqual(45, verified);
    }

    [TestMethod]
    public void ManagedAndNativeKeysAndContextsAgree()
    {
        byte[] seed = RandomNumberGenerator.GetBytes(32);
        using var managed = MlDsa44Account.FromPrivateSeed(MlDsa44Provider.Managed, seed);
        using var automatic = MlDsa44Account.FromPrivateSeed(seed);
        Assert.IsTrue(managed.IsManaged);
        Assert.AreEqual(!MLDsa.IsSupported, automatic.IsManaged);
        var key = managed.SigningKey;
        var address = managed.PublicKey;
        var message = RandomNumberGenerator.GetBytes(256);
        var signature = managed.Sign(message);
        Assert.IsTrue(MlDsa44Account.Verify(address, key, managed.Bump, message, signature, MlDsa44Provider.Managed));
        Assert.IsFalse(MlDsa44Account.Verify(address, key, managed.Bump, [], signature, MlDsa44Provider.Managed));
        Assert.IsFalse(MlDsa44Account.Verify(address, key, managed.Bump, message, signature[..^1]));

        if (MLDsa.IsSupported)
        {
            using var native = MlDsa44Account.FromPrivateSeed(MlDsa44Provider.NativeOnly, seed);
            Assert.IsFalse(native.IsManaged);
            CollectionAssert.AreEqual(key, native.SigningKey);
            Assert.AreEqual(address.Key, native.PublicKey.Key);
            Assert.IsTrue(MlDsa44Account.Verify(address, key, native.Bump, message, signature, MlDsa44Provider.NativeOnly));
            Assert.IsTrue(MlDsa44Account.Verify(address, key, managed.Bump, message, native.Sign(message), MlDsa44Provider.Managed));
        }
        else
        {
            Assert.Throws<PlatformNotSupportedException>(() => new MlDsa44Account(MlDsa44Provider.NativeOnly, seed));
            Assert.Throws<PlatformNotSupportedException>(() =>
                MlDsa44Account.Verify(address, key, managed.Bump, message, signature, MlDsa44Provider.NativeOnly));
        }

        managed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => managed.Sign(message));
        Assert.Throws<ObjectDisposedException>(() => _ = managed.SigningKey);
    }

    [TestMethod]
    public void ManagedAccountKeepsItsOwnPublicKeyAndAddress()
    {
        byte[] seed = RandomNumberGenerator.GetBytes(32);
        Assert.Throws<ArgumentOutOfRangeException>(() => new MlDsa44Account((MlDsa44Provider)99, seed));
        using var signer = new MlDsa44Account(MlDsa44Provider.Managed, seed);
        byte[] key = signer.SigningKey;
        var address = signer.PublicKey;
        signer.SigningKey[0] ^= 1;
        signer.PublicKey.KeyBytes[0] ^= 1;
        CollectionAssert.AreEqual(key, signer.SigningKey);
        Assert.AreEqual(address.Key, signer.PublicKey.Key);
        Assert.Throws<ArgumentNullException>(() => signer.Sign(null));
    }
}
