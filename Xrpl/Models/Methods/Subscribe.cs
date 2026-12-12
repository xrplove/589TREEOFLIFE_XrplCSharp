using System.Text.Json.Serialization;

using System;
using System.Collections.Generic;
using System.Text.Json;

using Xrpl.Models.Enums;
using Xrpl.Models.Subscriptions;

// https://github.com/XRPLF/xrpl.js/blob/main/packages/xrpl/src/models/methods/subscribe.ts

namespace Xrpl.Models.Methods
{
    /// <summary>
    /// Order book currency
    /// </summary>
    public class BookCurrency : IEquatable<BookCurrency>
    {
        /// <summary>
        /// Currency code
        /// </summary>
        [JsonPropertyName("currency")]
        public string Currency { get; set; }
        /// <summary>
        /// Currency Issuer
        /// </summary>
        [JsonPropertyName("issuer")]
        public string Issuer { get; set; }

        public bool Equals(BookCurrency other)
        {
            if (other == null) return false;

            return string.Equals(Currency, other.Currency, StringComparison.Ordinal)
                   && string.Equals(Issuer, other.Issuer, StringComparison.Ordinal);
        }

        public override bool Equals(object obj) => Equals(obj as BookCurrency);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 23 + (Currency?.GetHashCode() ?? 0);
                hash = hash * 23 + (Issuer?.GetHashCode() ?? 0);
                return hash;
            }
        }
    }

    /// <summary>
    /// Defines the order book for monitoring updates
    /// </summary>
    public class Book : IEquatable<Book>
    {
        /// <summary>
        /// Specification of which currency the account taking the Offer would receive, as a currency object with no amount.
        /// </summary>
        [JsonPropertyName("taker_gets")]
        public BookCurrency TakerGets { get; set; }
        /// <summary>
        /// Specification of which currency the account taking the Offer would pay, as a currency object with no amount.
        /// </summary>
        [JsonPropertyName("taker_pays")]
        public BookCurrency TakerPays { get; set; }
        /// <summary>
        /// Unique account address to use as a perspective for viewing offers, in the XRP Ledger's base58 format.
        /// (This affects the funding status and fees of Offers.)
        /// </summary>
        [JsonPropertyName("taker")]
        public string Taker { get; set; }
        /// <summary>
        /// (Optional) If true, return the current state of the order book once when you subscribe before sending updates.
        /// The default is false.
        /// </summary>
        [JsonPropertyName("snapshot")]
        public bool? Snapshot { get; set; }
        /// <summary>
        /// (Optional) If true, return both sides of the order book. The default is false.
        /// </summary>
        [JsonPropertyName("both")]
        public bool? Both { get; set; }

        public bool Equals(Book other)
        {
            if (other == null) return false;

            return TakerGets.Equals(other.TakerGets)
                   && TakerPays.Equals(other.TakerPays)
                   && string.Equals(Taker, other.Taker, StringComparison.Ordinal);
        }

        public override bool Equals(object obj) => Equals(obj as Book);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 23 + (TakerGets?.GetHashCode() ?? 0);
                hash = hash * 23 + (TakerPays?.GetHashCode() ?? 0);
                hash = hash * 23 + (Taker?.GetHashCode() ?? 0);
                return hash;
            }
        }
    }

    /// <summary>
    /// The subscribe method requests periodic notifications from the server when certain events happen.<br/>
    /// https://xrpl.org/subscribe.html
    /// </summary>
    public class SubscribeRequest : BaseRequest
    {
        public SubscribeRequest()
        {
            Command = "subscribe";
        }
        /// <summary>
        /// Array with the unique addresses of accounts to monitor for validated
        /// transactions.The addresses must be in the XRP Ledger's base58 format.
        /// The server sends a notification for any transaction that affects at least
        /// one of these accounts.
        /// </summary>
        [JsonPropertyName("streams")]
        [JsonConverter(typeof(StreamTypeListConverter))] 
        public List<StreamType> Streams { get; set; }
        /// <summary>
        /// (Optional) Array with the unique addresses of accounts to monitor for validated transactions.
        /// The addresses must be in the XRP Ledger's base58 format.
        /// The server sends a notification for any transaction that affects at least one of these accounts
        /// </summary>
        [JsonPropertyName("accounts")]
        public List<string> Accounts { get; set; }
        /// <summary>
        /// (Optional) Like accounts, but include transactions that are not yet finalized.
        /// </summary>
        [JsonPropertyName("accounts_proposed")]
        public List<string> AccountsProposed { get; set; }
        /// <summary>
        /// (Optional) Array of objects defining order books  to monitor for updates.
        /// </summary>
        [JsonPropertyName("books")]
        public List<Book> Books { get; set; }

        /// <summary>
        /// (Optional) MPT issuance IDs (hex) to monitor: the server sends the same
        /// <c>transaction</c> message as the transactions stream for each validated transaction
        /// whose metadata affects one of them (rippled 3.5.0 on).
        /// </summary>
        /// <remarks>
        /// An empty list or an invalid ID returns <c>invalidParams</c>, so leave it null rather
        /// than empty. The issuances count toward the server's per-connection subscription limit.
        /// </remarks>
        [JsonPropertyName("mpt_issuances")]
        public List<string> MptIssuances { get; set; }

        /// <summary>
        /// (Optional for Websocket; Required otherwise) URL where the server sends a JSON-RPC callbacks for each event.
        /// Admin-only.
        /// </summary>
        [JsonPropertyName("url")]
        public string Url { get; set; }
        /// <summary>
        /// (Optional) Username to provide for basic authentication at the callback URL.
        /// </summary>
        [JsonPropertyName("url_username")]
        public string UrlUsername { get; set; }
        /// <summary>
        /// (Optional) Password to provide for basic authentication at the callback URL.
        /// </summary>
        [JsonPropertyName("url_password")]
        public string UrlPassword { get; set; }

    }

    /// <summary>
    /// The ledger stream only sends ledgerClosed messages when the consensus process declares a new validated ledger.<br/>
    /// The message identifies the ledger and provides some information about its contents.
    /// <see href="https://xrpl.org/subscribe.html#ledger-stream"/>
    /// </summary>
    /// <remarks>
    /// <see cref="BaseStream.Type"/> reads as <see cref="ResponseStreamType.ledgerClosed"/> once
    /// this is deserialized off a real <c>ledgerClosed</c> message, the same way every property
    /// here does - there used to be a constructor that stamped it unconditionally, which meant an
    /// instance built by hand (rather than through the deserializer) reported a type it was never
    /// actually given. Removed once <see cref="BaseStream.Type"/> became nullable, so absence now
    /// reads as absence instead of being papered over.
    /// </remarks>
    public class LedgerStream : BaseStream
    {
        /// <summary>
        /// The reference transaction cost as of this ledger version, in drops of XRP.<br/>
        /// If this ledger version includes a SetFee pseudo-transaction the new transaction cost applies starting with the following ledger version.
        /// </summary>
        [JsonPropertyName("fee_base")]
        public uint FeeBase { get; set; }
        /// <summary>
        /// The reference transaction cost in "fee units".
        /// </summary>
        /// <remarks>
        /// rippled's <c>NetworkOpsImp::pubLedger</c> emits this only when the <c>XRPFees</c>
        /// amendment is NOT enabled. That amendment is active on mainnet, so a current node never
        /// sends the field at all - modelling it as non-nullable fabricated <c>fee_ref: 0</c> into
        /// every round-trip.
        /// </remarks>
        [JsonPropertyName("fee_ref")]
        public uint? FeeRef { get; set; }
        /// <summary>
        /// The identifying hash of the ledger version that was closed.
        /// </summary>
        [JsonPropertyName("ledger_hash")]
        public string LedgerHash { get; set; }
        /// <summary>
        /// The ledger index of the ledger that was closed.
        /// </summary>
        [JsonPropertyName("ledger_index")]
        public ulong LedgerIndex { get; set; }
        /// <summary>
        /// The time this ledger was closed, in seconds since the Ripple Epoch
        /// </summary>
        [JsonPropertyName("ledger_time")]
        public ulong LedgerTime { get; set; }
        /// <summary>
        /// The minimum reserve, in drops of XRP, that is required for an account.<br/>
        /// If this ledger version includes a SetFee pseudo-transaction the new base reserve applies starting with the following ledger version.
        /// </summary>
        [JsonPropertyName("reserve_base")]
        public uint ReserveBase { get; set; }
        /// <summary>
        /// The owner reserve for each object an account owns in the ledger, in drops of XRP.<br/>
        /// If the ledger includes a SetFee pseudo-transaction the new owner reserve applies after this ledger.
        /// </summary>
        [JsonPropertyName("reserve_inc")]
        public uint ReserveInc { get; set; }
        /// <summary>
        /// Number of new transactions included in this ledger version.
        /// </summary>
        [JsonPropertyName("txn_count")]
        public uint TxnCount { get; set; }
        /// <summary>
        /// (May be omitted) Range of ledgers that the server has available.<br/>
        /// This may be a disjoint sequence such as 24900901-24900984,24901116-24901158.<br/>
        /// This field is not returned if the server is not connected to the network, or if it is connected but has not yet obtained a ledger from the network.
        /// </summary>
        [JsonPropertyName("validated_ledgers")]
        public string ValidatedLedgers { get; set; }

    }

    /// <summary>
    /// This response mirrors the LedgerStream, except it does NOT include the 'type' nor 'txn_count' fields.
    /// </summary>
    /// <remarks>
    /// Models the <c>subscribe</c> command's own synchronous reply when the client subscribes to
    /// the <c>ledger</c> stream (rippled <c>NetworkOpsImp::subLedger</c>), a different code path
    /// from the async <c>ledgerClosed</c> push that <see cref="LedgerStream"/> models. There,
    /// <c>ledger_index</c>/<c>reserve_base</c>/<c>reserve_inc</c> (with <c>ledger_hash</c>,
    /// <c>ledger_time</c> and <c>fee_base</c>) are all gated on
    /// <c>ledgerMaster_.getValidatedLedger()</c> returning non-null - if the node has no validated
    /// ledger yet, the initial reply omits every one of them.
    /// </remarks>
    public class LedgerStreamResponse : BaseResponse
    {
        /// <summary>
        /// The reference transaction cost as of this ledger version, in drops of XRP.<br/>
        /// If this ledger version includes a SetFee pseudo-transaction the new transaction cost applies starting with the following ledger version.
        /// </summary>
        /// <remarks>See <see cref="LedgerIndex"/> remarks - same conditional gate.</remarks>
        [JsonPropertyName("fee_base")]
        public uint? FeeBase { get; set; }
        /// <summary>
        /// The reference transaction cost in "fee units".
        /// </summary>
        /// <remarks>
        /// Doubly conditional in <c>NetworkOpsImp::subLedger</c>: inside the
        /// <c>getValidatedLedger()</c> gate AND only when the <c>XRPFees</c> amendment is disabled.
        /// Since that amendment is active on mainnet, a current node never sends this field.
        /// </remarks>
        [JsonPropertyName("fee_ref")]
        public uint? FeeRef { get; set; }
        /// <summary>
        /// The identifying hash of the ledger version that was closed.
        /// </summary>
        [JsonPropertyName("ledger_hash")]
        public string LedgerHash { get; set; }
        /// <summary>
        /// The ledger index of the ledger that was closed.
        /// </summary>
        /// <remarks>
        /// rippled's <c>NetworkOpsImp::subLedger</c> only sets this (with <c>ledger_hash</c>,
        /// <c>reserve_base</c> and <c>reserve_inc</c> below) when
        /// <c>ledgerMaster_.getValidatedLedger()</c> returns a ledger; a node with no validated
        /// ledger yet omits it from the initial subscribe reply.
        /// </remarks>
        [JsonPropertyName("ledger_index")]
        public ulong? LedgerIndex { get; set; }
        /// <summary>
        /// The time this ledger was closed, in seconds since the Ripple Epoch
        /// </summary>
        /// <remarks>See <see cref="LedgerIndex"/> remarks - same conditional gate.</remarks>
        [JsonPropertyName("ledger_time")]
        public ulong? LedgerTime { get; set; }
        /// <summary>
        /// The minimum reserve, in drops of XRP, that is required for an account.<br/>
        /// If this ledger version includes a SetFee pseudo-transaction the new base reserve applies starting with the following ledger version.
        /// </summary>
        /// <remarks>See <see cref="LedgerIndex"/> remarks - same conditional gate.</remarks>
        [JsonPropertyName("reserve_base")]
        public uint? ReserveBase { get; set; }
        /// <summary>
        /// The owner reserve for each object an account owns in the ledger, in drops of XRP.<br/>
        /// If the ledger includes a SetFee pseudo-transaction the new owner reserve applies after this ledger.
        /// </summary>
        /// <remarks>See <see cref="LedgerIndex"/> remarks - same conditional gate.</remarks>
        [JsonPropertyName("reserve_inc")]
        public uint? ReserveInc { get; set; }
        /// <summary>
        /// Number of new transactions included in this ledger version.
        /// </summary>
        /// <remarks>
        /// Never sent on this path at all: <c>NetworkOpsImp::subLedger</c> emits no
        /// <c>txn_count</c>, which is what this type's own summary says. Only the asynchronous
        /// <c>ledgerClosed</c> push (<see cref="LedgerStream"/>) carries it.
        /// </remarks>
        [JsonPropertyName("txn_count")]
        public uint? TxnCount { get; set; }
        /// <summary>
        /// (May be omitted) Range of ledgers that the server has available.<br/>
        /// This may be a disjoint sequence such as 24900901-24900984,24901116-24901158.<br/>
        /// This field is not returned if the server is not connected to the network, or if it is connected but has not yet obtained a ledger from the network.
        /// </summary>
        [JsonPropertyName("validated_ledgers")]
        public string ValidatedLedgers { get; set; }

        /// <summary>
        /// Members of the <c>subscribe</c> reply's <c>result</c> that no declared property claims
        /// - for example <c>network_id</c>, which <c>NetworkOpsImp::subLedger</c> sets unconditionally
        /// (NetworkOPs.cpp) alongside <c>ledger_hash</c>/<c>ledger_index</c>. <see cref="BaseResponse"/>
        /// carries no capture of its own (its <c>id</c>/<c>result</c> members are byte-range slices,
        /// not parsed values), so this class declares one directly rather than inheriting it -
        /// mirroring <see cref="Methods.BaseMethodResult.UnknownFields"/> for the RPC-result family.
        /// </summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement> UnknownFields { get; set; }
    }

    /// <summary>
    /// The validations stream sends messages whenever it receives validation messages,
    /// also called validation votes, regardless of whether or not the validation message is from a trusted validator.
    /// <see href="https://xrpl.org/subscribe.html#validations-stream"/>
    /// </summary>
    public class ValidationStream : BaseStream
    {
        /// <summary>
        /// (May be omitted) The amendments this server wants to be added to the protocol.
        /// </summary>
        [JsonPropertyName("amendments")]
        public List<string> Amendments { get; set; }
        /// <summary>
        /// (May be omitted) The unscaled transaction cost (reference_fee value) this server wants to set by Fee Voting
        /// </summary>
        [JsonPropertyName("base_fee")]
        public uint? BaseFee { get; set; }
        /// <summary>
        /// (May be omitted) An arbitrary value chosen by the server at startup.<br/>
        /// If the same validation key pair signs validations with different cookies concurrently,
        /// that usually indicates that multiple servers are incorrectly configured to use the same validation key pair.
        /// </summary>
        [JsonPropertyName("cookie")]
        public string Cookie { get; set; }
        /// <summary>
        /// Bit-mask of flags added to this validation message.<br/>
        /// The flag 0x80000000 indicates that the validation signature is fully-canonical.<br/>
        /// The flag 0x00000001 indicates that this is a full validation; otherwise it's a partial validation.<br/>
        /// Partial validations are not meant to vote for any particular ledger.<br/>
        /// A partial validation indicates that the validator is still online but not keeping up with consensus.
        /// </summary>
        [JsonPropertyName("flags")]
        public uint Flags { get; set; }
        /// <summary>
        /// If true, this is a full validation. Otherwise, this is a partial validation.<br/>
        /// Partial validations are not meant to vote for any particular ledger.<br/>
        /// A partial validation indicates that the validator is still online but not keeping up with consensus.
        /// </summary>
        [JsonPropertyName("full")]
        public bool Full { get; set; }
        /// <summary>
        /// The identifying hash of the ledger version that was closed.
        /// </summary>
        [JsonPropertyName("ledger_hash")]
        public string LedgerHash { get; set; }
        /// <summary>
        /// The ledger index of the ledger that was closed.
        /// </summary>
        /// <remarks>
        /// rippled's <c>NetworkOpsImp::pubValidation</c> only sets this when the underlying
        /// <c>STValidation</c> carries the optional <c>sfLedgerSequence</c> field.
        /// </remarks>
        [JsonPropertyName("ledger_index")]
        public ulong? LedgerIndex { get; set; }
        /// <summary>
        /// (May be omitted) The local load-scaled transaction cost this validator is currently enforcing, in fee units.
        /// </summary>
        [JsonPropertyName("load_fee")]
        public uint? LoadFee { get; set; }
        /// <summary>
        /// (May be omitted) The validator's master public key, if the validator is using a validator token, in the XRP Ledger's base58 format.
        /// </summary>
        [JsonPropertyName("master_key")]
        public string MasterKey { get; set; }
        /// <summary>
        /// May be omitted) The minimum reserve requirement (account_reserve value) this validator wants to set by Fee Voting.
        /// </summary>
        [JsonPropertyName("reserve_base")]
        public uint? ReserveBase { get; set; }
        /// <summary>
        /// May be omitted) The increment in the reserve requirement (owner_reserve value) this validator wants to set by Fee Voting.
        /// </summary>
        [JsonPropertyName("reserve_inc")]
        public uint? ReserveInc { get; set; }
        /// <summary>
        /// (May be omitted) An 64-bit integer that encodes the version number of the validating server.<br/>
        /// For example, "1745990410175512576".<br/>
        /// Only provided once every 256 ledgers. 
        /// </summary>
        [JsonPropertyName("server_version")]
        public string ServerVersion { get; set; }
        /// <summary>
        /// The signature that the validator used to sign its vote for this ledger.
        /// </summary>
        [JsonPropertyName("signature")]
        public string Signature { get; set; }
        /// <summary>
        /// When this validation vote was signed, in seconds since the Ripple Epoch. 
        /// </summary>
        [JsonPropertyName("signing_time")]
        public ulong SigningTime { get; set; }
        /// <summary>
        /// The unique hash of the proposed ledger this validation applies to.
        /// </summary>
        [JsonPropertyName("validated_hash")]
        public string ValidatedHash { get; set; }
        /// <summary>
        /// The public key from the key-pair that the validator used to sign the message, in the XRP Ledger's base58 format.<br/>
        /// This identifies the validator sending the message and can also be used to verify the signature.<br/>
        /// If the validator is using a token, this is an ephemeral public key.
        /// </summary>
        [JsonPropertyName("validation_public_key")]
        public string ValidationPublicKey { get; set; }

    }
}
