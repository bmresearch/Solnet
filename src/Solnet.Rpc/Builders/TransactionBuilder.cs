using Solnet.Rpc.Models;
using Solnet.Rpc.Types;
using Solnet.Rpc.Utilities;
using Solnet.Wallet;
using Solnet.Wallet.Utilities;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static Solnet.Rpc.Models.Message;

namespace Solnet.Rpc.Builders
{
    /// <summary>
    /// Implements a builder for transactions.
    /// </summary>
    public class TransactionBuilder
    {
        /// <summary>
        /// The length of a signature.
        /// </summary>
        public const int SignatureLength = 64;

        /// <summary>
        /// The builder of the message contained within the transaction.
        /// </summary>
        private readonly MessageBuilder _messageBuilder;

        /// <summary>
        /// The signatures present in the message.
        /// </summary>
        private readonly List<string> _signatures;

        /// <summary>
        /// The message after being serialized.
        /// </summary>
        private byte[] _serializedMessage;
        
        /// <summary>
        /// The version of the transaction.
        /// </summary>
        private TransactionVersion _version;
        private int _v2Limit = 4096;
        private VersionedTransaction _signedV2;

        /// <summary>Set the target cluster's V2 transaction byte limit (4096 by default).</summary>
        public TransactionBuilder SetMaxV2TransactionSize(int bytes)
        {
            if (bytes is < 1 or > VersionedTransaction.MaxSupportedV2Size) throw new ArgumentOutOfRangeException(nameof(bytes));
            _v2Limit = bytes;
            return this;
        }

        /// <summary>Sign with Ed25519 and/or ML-DSA-44 accounts in any order.</summary>
        public byte[] BuildV2(params ITransactionSigner[] signers)
        {
            if (_version != TransactionVersion.V2) throw new InvalidOperationException("Select TransactionVersion.V2.");
            if (_signatures.Count != 0) throw new InvalidOperationException("Use Serialize for pre-signed slots.");
            var tx = VersionedTransaction.Populate(VersionedMessage.DeserializeV2(CompileMessage()));
            tx.MaxV2TransactionSize = _v2Limit;
            byte[] result = tx.BuildV2(signers);
            _signedV2 = tx;
            return result;
        }

        /// <summary>
        /// Default constructor that initializes the transaction builder.
        /// </summary>
        /// <param name="txVersion">The version of the transaction.</param>
        public TransactionBuilder(TransactionVersion txVersion = TransactionVersion.Legacy)
        {
            _version = txVersion;
            if (txVersion is TransactionVersion.V0 or TransactionVersion.V1 or TransactionVersion.V2)
                _messageBuilder = new VersionedMessageBuilder { Version=(byte)_version};
            else
                _messageBuilder = new MessageBuilder();
            _signatures = new List<string>();
        }
        /// <summary>
        /// Serializes the transaction into a byte array.
        /// </summary>
        /// <returns>A byte array representing the serialized transaction.</returns>
        public byte[] Serialize()
        {
            if (_version == TransactionVersion.V2)
            {
                var tx = VersionedTransaction.Populate(VersionedMessage.DeserializeV2(CompileMessage()),
                    _signatures.Select(s => Encoders.Base58.DecodeData(s)).ToList());
                tx.MaxV2TransactionSize = _v2Limit;
                if (_signedV2 != null)
                {
                    if (!_signedV2.CompileMessage().SequenceEqual(tx.CompileMessage()))
                        throw new InvalidOperationException("Transaction changed. Sign again before serializing.");
                    tx.Signatures = _signedV2.Signatures;
                }
                return tx.Serialize();
            }
            if (_version == TransactionVersion.V1)
                return SerializeV1Transaction();

            return SerializeLegacyOrV0();
        }

        /// <summary>
        /// Serializes the message into a byte array.
        /// </summary>
        public byte[] SerializeLegacyOrV0()
        {
            byte[] signaturesLength = ShortVectorEncoding.EncodeLength(_signatures.Count);
            if (_serializedMessage == null)
                _serializedMessage = _messageBuilder.Build();
            MemoryStream buffer = new(signaturesLength.Length + _signatures.Count * SignatureLength + _serializedMessage.Length);

            buffer.Write(signaturesLength);
            foreach (string signature in _signatures)
            {
                buffer.Write(Encoders.Base58.DecodeData(signature));
            }
            buffer.Write(_serializedMessage);

            return buffer.ToArray();
        }

        /// <summary>
        /// Serializes the transaction into a byte array for V1 transactions.
        /// </summary>
        /// <returns>A byte array representing the serialized V1 transaction.</returns>
        public byte[] SerializeV1Transaction()
        {
            if (_serializedMessage == null)
                _serializedMessage = _messageBuilder.Build();

            int size = _serializedMessage.Length + (_signatures.Count * SignatureLength);

            MemoryStream buffer = new(size);

            buffer.Write(_serializedMessage);

            foreach (string signature in _signatures)
            {
                buffer.Write(Encoders.Base58.DecodeData(signature));
            }

            return buffer.ToArray();
        }

        /// <summary>
        /// Sign the transaction message with each of the signer's keys.
        /// </summary>
        /// <param name="signers">The list of signers.</param>
        /// <exception cref="Exception">Throws exception when the list of signers is null or empty or when the fee payer hasn't been set.</exception>
        private void Sign(IList<Account> signers)
        {
            if (signers == null || signers.Count == 0) throw new Exception("no signers for the transaction");

            if (_messageBuilder.FeePayer == null)
                throw new Exception("fee payer is required");

            _serializedMessage = _messageBuilder.Build();

            string[] orderedKeys = _messageBuilder.GetAccountMetaPublicKeys();

            // Map: pubkey -> all provided signer accounts (preserve duplicates & input order).
            var signersByKey = signers
                .Where(a => a != null)
                .GroupBy(a => a.PublicKey.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            // Per-key cursor: which signer instance to attribute next (purely bookkeeping).
            var nextSignerIndexByKey = new Dictionary<string, int>(StringComparer.Ordinal);

            // Per-key signature cache: we compute once per pubkey and reuse for later occurrences.
            var signatureCacheByKey = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (string pubkey in orderedKeys)
            {
                // If no signer was provided for this key, skip.
                if (!signersByKey.TryGetValue(pubkey, out var signerList) || signerList.Count == 0)
                    continue;

                // If we already signed this (same key, same message), just reuse the cached signature since Ed25519 is deterministic.
                if (signatureCacheByKey.TryGetValue(pubkey, out var cachedSig))
                {
                    _signatures.Add(cachedSig);
                    // Still advance the attribution cursor so duplicates in `signers` are "consumed" in order.
                    nextSignerIndexByKey[pubkey] = (nextSignerIndexByKey.TryGetValue(pubkey, out var used) ? used : 0) + 1;
                    continue;
                }

                // First time we encounter this key: pick the next signer (or the first if exhausted) and sign ONCE.
                int idx = nextSignerIndexByKey.TryGetValue(pubkey, out var usedOnce) ? usedOnce : 0;
                var signerToUse = (idx < signerList.Count) ? signerList[idx] : signerList[0];
                nextSignerIndexByKey[pubkey] = idx + 1;

                byte[] sigBytes = signerToUse.Sign(_serializedMessage);
                string sigBase58 = Encoders.Base58.EncodeData(sigBytes);

                signatureCacheByKey[pubkey] = sigBase58; // cache for subsequent occurrences
                _signatures.Add(sigBase58);
            }
        }

        /// <summary>
        /// Adds a signature to the current transaction.
        /// </summary>
        /// <param name="signature">The signature.</param>
        public TransactionBuilder AddSignature(byte[] signature)
            => AddSignature(Encoders.Base58.EncodeData(signature));

        /// <summary>
        /// Adds a signature to the current transaction.
        /// </summary>
        /// <param name="signature">The signature.</param>
        public TransactionBuilder AddSignature(string signature)
        {
            if (_signedV2 != null) throw new InvalidOperationException("Use AddTypedSignature on the V2 transaction.");
            _signatures.Add(signature);
            return this;
        }

        /// <summary>
        /// Sets the recent block hash for the transaction.
        /// </summary>
        /// <param name="recentBlockHash">The recent block hash as a base58 encoded string.</param>
        /// <returns>The transaction builder, so instruction addition can be chained.</returns>
        public TransactionBuilder SetRecentBlockHash(string recentBlockHash)
        {
            _messageBuilder.RecentBlockHash = recentBlockHash;
            return this;
        }

        /// <summary>
        /// Sets the nonce information for the transaction.
        /// <remarks>Whenever this is set, it is used instead of the blockhash.</remarks>
        /// </summary>
        /// <param name="nonceInfo">The nonce information object to use.</param>
        /// <returns>The transaction builder, so instruction addition can be chained.</returns>
        public TransactionBuilder SetNonceInformation(NonceInformation nonceInfo)
        {
            _messageBuilder.NonceInformation = nonceInfo;
            return this;
        }

        /// <summary>
        /// Sets the fee payer for the transaction.
        /// </summary>
        /// <param name="account">The public key of the account that will pay the transaction fee</param>
        /// <returns>The transaction builder, so instruction addition can be chained.</returns>
        public TransactionBuilder SetFeePayer(PublicKey account)
        {
            _messageBuilder.FeePayer = account;
            return this;
        }

        /// <summary>
        /// Sets the transaction configuration for the transaction.
        /// </summary>
        /// <param name="config">The transaction configuration to set.</param>
        /// <returns>The transaction builder, so instruction addition can be chained.</returns>
        public TransactionBuilder SetTransactionConfig(TransactionConfig config)
        {
            _messageBuilder.TransactionConfig = config;
            return this;
        }

        /// <summary>
        /// Sets the address lookup table for the transaction.
        /// </summary>
        /// <param name="addressLookupTable">The address lookup table to set.</param>
        /// <returns>The transaction builder, so instruction addition can be chained.</returns>
        public TransactionBuilder SetAddressLookupTable(List<MessageAddressLookupTable> addressLookupTable)
        {
            _messageBuilder.AddressLookupTable = addressLookupTable;
            return this;
        }
        /// <summary>
        /// Adds a new instruction to the transaction.
        /// </summary>
        /// <param name="instruction">The instruction to add.</param>
        /// <returns>The transaction builder, so instruction addition can be chained.</returns>
        public TransactionBuilder AddInstruction(TransactionInstruction instruction)
        {
            _messageBuilder.AddInstruction(instruction);
            return this;
        }

        /// <summary>
        /// Compiles the transaction's message into wire format, ready to be signed.
        /// </summary>
        /// <returns>The serialized message.</returns>
        public byte[] CompileMessage()
        {
            return _messageBuilder.Build();
        }

        /// <summary>
        /// Signs the transaction's message with the passed signer and add it to the transaction, serializing it.
        /// </summary>
        /// <param name="signer">The signer.</param>
        /// <returns>The serialized transaction.</returns>
        public byte[] Build(Account signer)
        {
            return Build(new List<Account> { signer });
        }

        /// <summary>
        /// Signs the transaction's message with the passed list of signers and adds them to the transaction, serializing it.
        /// </summary>
        /// <param name="signers">The list of signers.</param>
        /// <returns>The serialized transaction.</returns>
        public byte[] Build(IList<Account> signers)
        {
            if (_version == TransactionVersion.V2) return BuildV2(signers.Cast<ITransactionSigner>().ToArray());
            Sign(signers);

            return Serialize();
        }
    }
}