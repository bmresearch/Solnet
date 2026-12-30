# TxV2 and typed signatures

TxV2 is experimental. Check whether your target cluster and RPC provider enable both V2 and the signature schemes you plan to use. The [Solana transaction overview](https://solana.com/docs/core/transactions) describes the existing formats. The Solana Foundation specifies the V2 changes in [SIMD-0759](https://github.com/solana-foundation/solana-improvement-documents/blob/main/proposals/0759-typed-transaction-signers.md), building on [SIMD-0385](https://github.com/solana-foundation/solana-improvement-documents/blob/main/proposals/0385-transaction-v1.md).

## Edgenet verification

[Solana's PQ Edgenet](https://edgenet.solana.com/) is an experimental test cluster. Check the published genesis hash before using a faucet or submitting a transaction. Devnet and Edgenet have separate feature sets. During this check, Devnet 4.5.2 rejected V2 during deserialization, while Edgenet 5.0.0-alpha.2 finalized a mixed transfer.

The [finalized test transfer](https://explorer.solana.com/tx/906deb3829d863ea5405ef2b1e26884a109d4a1c10d3416e090b3718221b094b?cluster=custom&customUrl=https%3A%2F%2Fedgenet.solana.com) at slot 3,152,557 moved 1,000,000 test lamports from an Ed25519 account to the ML-DSA-44 fee payer. The fee was 10,000 test lamports. The 3,963 bytes returned by the node matched the submitted transaction. Experimental clusters can reset or prune history.

## Platform support

Solnet uses [Microsoft's .NET 10 MLDsa API](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.mldsa?view=net-10.0). Check `MlDsa44Account.IsSupported` at runtime. Provider availability varies by Windows build and by the installed OpenSSL version on Linux (3.5 or later). See [Microsoft's platform matrix](https://learn.microsoft.com/en-us/dotnet/standard/security/cross-platform-cryptography#ml-dsa).

Without a provider you can still read and reserialize V2 transactions, derive addresses from public keys and verify Ed25519-only transactions. Native ML-DSA operations throw `PlatformNotSupportedException` on unsupported systems. No automatic signature scheme substitution occurs.

## Build a mixed transaction

The following method builds a transfer with an ML-DSA-44 payer and a separate Ed25519 source. Supply keys for accounts you control and a recent blockhash from the same cluster. The method returns bytes without submitting them.

```csharp
using System;
using Solnet.Programs;
using Solnet.Rpc.Builders;
using Solnet.Rpc.Models;
using Solnet.Rpc.Types;
using Solnet.Wallet;

static byte[] BuildTransfer(ReadOnlySpan<byte> walletSeed, Account source,
    PublicKey recipient, string recentBlockhash)
{
    if (!MlDsa44Account.IsSupported)
        throw new PlatformNotSupportedException("Native ML-DSA is unavailable.");

    using var payer = new MlDsa44Account(walletSeed);
    return new TransactionBuilder(TransactionVersion.V2)
        .SetFeePayer(payer.PublicKey)
        .SetRecentBlockHash(recentBlockhash)
        .SetTransactionConfig(new TransactionConfig { ComputeUnitLimit = 100_000 })
        .AddInstruction(SystemProgram.Transfer(source.PublicKey, recipient, 1))
        .BuildV2(source, payer);
}
```

The builder orders signatures by required account position, with the payer first. Use `BuildV2(payer)` when the payer is also the transfer source. The existing `Build(Account)` method works for Ed25519-only V2 transactions. For multiple signers, each required address must be represented once. V2 uses inline addresses and does not accept address lookup tables.

## Execution budgets and simulation

For new V2 transactions, the builder fills missing compute and loaded-account limits with 200,000 compute units and 64 MiB respectively. Adjust these limits for the program being invoked. Explicit zeros and fields omitted in previously serialized messages are preserved. On Edgenet, a transfer with no loaded-account limit failed with `MaxLoadedAccountsDataSizeExceeded`. Changing a signed message requires collecting new signatures. Rebuild from instructions if changing the payer or account list of a decoded transaction.

Use a recent blockhash and funded test accounts. Check the simulation result as well as the RPC status before submitting anything.

```csharp
var simulation = await rpc.SimulateTransactionAsync(wire, sigVerify: true,
    commitment: Commitment.Confirmed);
if (!simulation.WasSuccessful)
    throw new InvalidOperationException(simulation.Reason);
if (simulation.Result.Value.Error is { } error)
    throw new InvalidOperationException(error.Type.ToString());
```

## Restore an account

- `new MlDsa44Account(walletSeed)` takes a secret 32-byte wallet seed. It hashes the UTF-8 domain `solana-ml-dsa-44-key-derive-v1` followed by the seed with SHA-256 to obtain the FIPS 204 private seed.
- `MlDsa44Account.FromPrivateSeed(xi)` accepts the already derived 32-byte FIPS 204 seed directly. These two inputs produce different keys for the same bytes. Record which format your backup uses.
- `PublicKey` is the 32-byte Solana address. `SigningKey` is the 1,312-byte public verification key. `Bump` selects an off-curve System Program PDA. The default is the highest valid bump. Supply the original bump explicitly when restoring a noncanonical address.
- Dispose the signer after use. Keep private seeds in secure storage, clear temporary seed buffers when finished and never use the public test seeds for real funds.

## Encoding and size limits

The signed bytes start with `0x82` and contain the V1 message fields. A typed slot follows the message for each required signer. No separate signature count precedes the message.

| Scheme | Tag | Fields after the tag | Total bytes |
| --- | --- | --- | ---: |
| Ed25519 | `0x00` | 64-byte signature | 65 |
| ML-DSA-44 | `0x01` | 1-byte bump, 1,312-byte verification key, 2,420-byte signature | 3,734 |

A mixed pair consumes 3,799 bytes before the message is counted. New transactions default to 4,096 bytes. Use `SetMaxV2TransactionSize(8192)` for a node with [SIMD-0742](https://github.com/solana-foundation/solana-improvement-documents/pull/742) or `SetMaxV2TransactionSize(12288)` for a node supporting the [SIMD-0791 proposal](https://github.com/solana-foundation/solana-improvement-documents/pull/791). The builder checks the budget before signing. Setting a larger client limit cannot enable a cluster feature.

## Read, verify and partially sign

```csharp
var tx = VersionedTransaction.DeserializeV2(wire, maxSize: 8192);
if (!tx.VerifySignatures())
    throw new InvalidOperationException("Incomplete or invalid signatures.");
byte[] roundTrip = tx.Serialize();
```

`Transaction.Deserialize` and `VersionedTransaction.Deserialize` accept wire bytes or a base64 string and detect V2 automatically. The general reader accepts up to 12,288 bytes for interoperability. Use `DeserializeV2` with a specific limit to enforce a smaller profile. Parsing checks framing and preserves invalid or placeholder signatures for inspection. Call `VerifySignatures()` separately and review the message contents before approving a transaction.

For an offline workflow, populate a transaction from `Message.VersionedMessage.Deserialize(builder.CompileMessage())` using `VersionedTransaction.Populate`. Set `MaxV2TransactionSize` if needed. Reserve each absent signer's slot with `AddTypedSignature` using its address and a zero-filled signature of the correct length. ML-DSA slots also require the scheme, public verification key and bump. Then call `PartialSignV2` with the available signers. Each participant can deserialize the result and replace their own slot. Verify all signatures before submission.

External signers can implement `ITransactionSigner`. Sign the entire message including the version byte. ML-DSA-44 uses pure FIPS 204 with the signer's 32-byte Solana address as context. Solnet checks the supplied key and bump against the message address during verification.

## RPC

Request version 2 explicitly. Existing clients default to version 1.

```csharp
var response = await rpc.GetTransactionAsync(transactionId,
    maxSupportedTransactionVersion: 2, encoding: "base64");
if (response.WasSuccessful && response.Result?.Transaction is string[] encoded
    && encoded.Length == 2 && encoded[1] == "base64")
{
    Transaction decoded = Transaction.Deserialize(encoded[0]);
    bool verified = decoded.VerifySignatures();
}
```

For JSON responses, read `TransactionInfo.TypedSignatures` for V2 and `TransactionInfo.Signatures` for legacy string arrays. Solnet normalizes both tagged JSON objects and Edgenet Base58 strings. Original string arrays remain available in `Signatures`. The typed objects contain hexadecimal signature data and, for ML-DSA, a hexadecimal public key and bump. Use the transaction identifier returned by the node for lookups. A V2 first signature is not a reliable transaction identifier.

## Interoperability tests

Run `dotnet test test/Solnet.Rpc.Test -c Release --filter FullyQualifiedName~TransactionV2Tests`. The suite uses a [public Edgenet payment](https://solpq.xyz/payment.json) and offline copies of the four V2 [SolPQ wires](https://github.com/vardekxyz/solana-pq-readiness/blob/c2724b0164418bfb1b5e7f719fa12c0b1a269bce/compat/wires.json) and six [verification vectors](https://github.com/vardekxyz/solana-pq-readiness/blob/c2724b0164418bfb1b5e7f719fa12c0b1a269bce/compat/pq-vectors.json). Native-provider tests report inconclusive when ML-DSA is unavailable. The decoding and byte-for-byte round-trip tests run independently.
