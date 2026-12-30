using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Solnet.Wallet.ManagedMlDsa;

namespace Solnet.Wallet.Test;

[TestClass]
[DoNotParallelize]
public class ManagedMlDsa44Tests
{
    private const string Switch = "Solnet.Wallet.UseManagedMlDsa";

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
        AppContext.TryGetSwitch(Switch, out bool previous);
        try
        {
            AppContext.SetSwitch(Switch, true);
            byte[] seed = RandomNumberGenerator.GetBytes(32);
            using var managed = MlDsa44Account.FromPrivateSeed(seed);
            Assert.IsTrue(managed.IsManaged);
            var key = managed.SigningKey;
            var address = managed.PublicKey;
            var message = RandomNumberGenerator.GetBytes(256);
            var signature = managed.Sign(message);
            Assert.IsTrue(MlDsa44Account.Verify(address, key, managed.Bump, message, signature));
            Assert.IsFalse(MlDsa44Account.Verify(address, key, managed.Bump, [], signature));
            Assert.IsFalse(MlDsa44Account.Verify(address, key, managed.Bump, message, signature[..^1]));

            if (MLDsa.IsSupported)
            {
                AppContext.SetSwitch(Switch, false);
                using var native = MlDsa44Account.FromPrivateSeed(seed);
                Assert.IsFalse(native.IsManaged);
                CollectionAssert.AreEqual(key, native.SigningKey);
                Assert.AreEqual(address.Key, native.PublicKey.Key);
                Assert.IsTrue(MlDsa44Account.Verify(address, key, native.Bump, message, signature));
                var other = native.Sign(message);
                AppContext.SetSwitch(Switch, true);
                Assert.IsTrue(MlDsa44Account.Verify(address, key, managed.Bump, message, other));
            }

            managed.Dispose();
            Assert.Throws<ObjectDisposedException>(() => managed.Sign(message));
            Assert.Throws<ObjectDisposedException>(() => _ = managed.SigningKey);
        }
        finally { AppContext.SetSwitch(Switch, previous); }
    }
}
