using Solnet.Rpc.Models;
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
    /// A compiled instruction within the message.
    /// </summary>
    public class VersionedMessageBuilder : MessageBuilder
    {
        /// <summary>
        /// The version to encode in the message prefix.
        /// </summary>
        public byte Version { get; set; }

        /// <summary>
        /// The address lookup table for the message. This is used to resolve addresses in the message.
        /// </summary>
        private List<MessageAddressLookupTable> _addressLookupTable = new();

        /// <summary>
        /// Transaction Config
        /// </summary>

        private TransactionConfig _transactionConfig = new();

        /// <summary>
        /// Transaction Config
        /// </summary>
        public override TransactionConfig TransactionConfig
        {
            get => _transactionConfig;
            set => _transactionConfig = value;
        }

        /// <summary>
        /// Address Lookup Table
        /// </summary>
        public override List<MessageAddressLookupTable> AddressLookupTable
        {
            get => _addressLookupTable;
            set => _addressLookupTable = value;
        }

        /// <summary>
        /// Account Keys
        /// </summary>
        public IList<PublicKey> AccountKeys { get; internal set; }

        internal MessageHeader OriginalHeader { get; set; }

        private List<AccountMeta> GetVersionedAccountKeys()
        {
            if (OriginalHeader == null || AccountKeys == null) return GetAccountKeys();

            if (Version == 2 && FeePayer?.Key != AccountKeys[0].Key)
                throw new FormatException("The V2 payer differs from the original signer. Rebuild the message.");

            // Compiled instruction indices and existing signatures refer to this exact order.
            List<AccountMeta> keys = new(AccountKeys.Count);
            for (int i = 0; i < AccountKeys.Count; i++)
            {
                bool signer = i < OriginalHeader.RequiredSignatures;
                bool writable = signer
                    ? i < OriginalHeader.RequiredSignatures - OriginalHeader.ReadOnlySignedAccounts
                    : i < AccountKeys.Count - OriginalHeader.ReadOnlyUnsignedAccounts;
                keys.Add(new AccountMeta(AccountKeys[i], writable, signer));
            }
            return keys;
        }

        /// <summary>
        /// Builds the message into the wire format.
        /// </summary>
        /// <returns>The encoded message.</returns>
        /// <exception cref="Exception"></exception>
        /// <exception cref="NotSupportedException"></exception>
        internal override byte[] Build()
        {
            if (RecentBlockHash == null && NonceInformation == null)
                throw new Exception("recent block hash or nonce information is required");

            if (Instructions == null)
                throw new Exception("no instructions provided in the transaction");

            if (NonceInformation != null)
            {
                RecentBlockHash = NonceInformation.Nonce;

                _accountKeysList.Add(NonceInformation.Instruction.Keys);

                _accountKeysList.Add(
                    AccountMeta.ReadOnly(
                        new PublicKey(NonceInformation.Instruction.ProgramId), false));

                List<TransactionInstruction> newInstructions = new() { NonceInformation.Instruction };

                newInstructions.AddRange(Instructions.Where(ix =>
                    Version != 2 || !ReferenceEquals(ix, NonceInformation.Instruction)));

                Instructions = newInstructions;
            }

            switch (Version)
            {
                case 0:
                    return BuildV0();

                case 1:
                case 2:
                    return BuildV1();

                default:
                    throw new NotSupportedException(
                        $"Unsupported version {Version}");
            }
        }
        private byte[] BuildV0()
        {
            _messageHeader = new MessageHeader();

            List<AccountMeta> keysList = GetVersionedAccountKeys();

            List<CompiledInstruction> compiledInstructions = new();

            foreach (TransactionInstruction instruction in Instructions)
            {
                int keyCount = instruction.Keys.Count;

                byte[] keyIndices = new byte[keyCount];

                if (instruction is VersionedTransactionInstruction vtx)
                {
                    keyIndices = vtx.KeyIndices;
                }
                else
                {
                    for (int i = 0; i < keyCount; i++)
                    {
                        keyIndices[i] = FindAccountIndex(keysList, instruction.Keys[i].PublicKey);
                    }
                }

                compiledInstructions.Add(
                    new CompiledInstruction
                    {
                        ProgramIdIndex = FindAccountIndex(keysList,instruction.ProgramId),

                        KeyIndicesCount = ShortVectorEncoding.EncodeLength(keyIndices.Length),

                        KeyIndices = keyIndices,

                        DataLength = ShortVectorEncoding.EncodeLength(instruction.Data.Length),

                        Data = instruction.Data
                    });
            }

            List<PublicKey> accountKeys = new(keysList.Count);

            foreach (AccountMeta accountMeta in keysList)
            {
                accountKeys.Add(new PublicKey(accountMeta.PublicKey));

                if (accountMeta.IsSigner)
                {
                    _messageHeader.RequiredSignatures++;

                    if (!accountMeta.IsWritable)
                        _messageHeader.ReadOnlySignedAccounts++;
                }
                else
                {
                    if (!accountMeta.IsWritable)
                        _messageHeader.ReadOnlyUnsignedAccounts++;
                }
            }

            VersionedMessage.MessageV0 message =
                new()
                {
                    Version = 0,
                    Header = _messageHeader,
                    RecentBlockhash = RecentBlockHash,
                    AccountKeys = accountKeys,
                    Instructions = compiledInstructions,
                    AddressLookupTable = AddressLookupTable
                };

            return message.SerializeV0();
        }
        private byte[] BuildV1()
        {
            _messageHeader = new MessageHeader();

            List<AccountMeta> keysList = GetVersionedAccountKeys();
            if (Version == 2 && (keysList.Count > 64 || AddressLookupTable?.Count > 0))
                throw new FormatException("V2 supports up to 64 inline accounts and no lookup tables.");

            List<CompiledInstruction> compiledInstructions = new();

            foreach (TransactionInstruction instruction in Instructions)
            {
                int keyCount = instruction.Keys.Count;

                byte[] keyIndices = new byte[keyCount];

                if (instruction is VersionedTransactionInstruction vtx)
                {
                    keyIndices = vtx.KeyIndices;
                    if (Version == 2)
                    {
                        // V2 has no lookup tables. Every displayed key must match its signed index.
                        if (keyIndices == null || keyIndices.Length != keyCount)
                            throw new FormatException("Inconsistent V2 instruction account count.");
                        for (int i = 0; i < keyCount; i++)
                        {
                            var key = instruction.Keys[i];
                            int index = keyIndices[i];
                            if (index >= keysList.Count || keysList[index].PublicKey != key.PublicKey ||
                                (key.IsSigner && !keysList[index].IsSigner) ||
                                (key.IsWritable && !keysList[index].IsWritable))
                                throw new FormatException("V2 instruction accounts changed. Rebuild the message.");
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < keyCount; i++)
                    {
                        keyIndices[i] =
                            FindAccountIndex(
                                keysList,
                                instruction.Keys[i].PublicKey);
                    }
                }

                compiledInstructions.Add(
                    new CompiledInstruction
                    {
                        ProgramIdIndex = FindAccountIndex(keysList, instruction.ProgramId),

                        KeyIndices = keyIndices,
                        KeyIndicesCount = ShortVectorEncoding.EncodeLength(keyIndices.Length),

                        Data = instruction.Data,
                        DataLength = ShortVectorEncoding.EncodeLength(instruction.Data.Length)
                    });
            }

            List<PublicKey> accountKeys = new(keysList.Count);

            foreach (AccountMeta accountMeta in keysList)
            {
                accountKeys.Add(new PublicKey(accountMeta.PublicKey));

                if (accountMeta.IsSigner)
                {
                    _messageHeader.RequiredSignatures++;

                    if (!accountMeta.IsWritable)
                        _messageHeader.ReadOnlySignedAccounts++;
                }
                else
                {
                    if (!accountMeta.IsWritable)
                        _messageHeader.ReadOnlyUnsignedAccounts++;
                }
            }

            // SIMD-0385 treats omitted resource limits as zero. Preserve the exact
            // mask for decoded messages, including explicit zero or missing values.
            var config = TransactionConfig;
            if (Version == 2 && OriginalHeader == null)
            {
                config = new TransactionConfig
                {
                    ComputeUnitLimit = config?.ComputeUnitLimit ?? 200_000,
                    LoadedAccountsDataSizeLimit = config?.LoadedAccountsDataSizeLimit ?? 64 * 1024 * 1024,
                    HeapSize = config?.HeapSize,
                    PriorityFee = config?.PriorityFee
                };
            }

            VersionedMessage message =
            new()
            {
                Version = Version,
                Header = _messageHeader,
                TransactionConfig = config,
                RecentBlockhash = RecentBlockHash,
                AccountKeys = accountKeys,
                Instructions = compiledInstructions
            };

            return message.SerializeV1();
        }
    }
}