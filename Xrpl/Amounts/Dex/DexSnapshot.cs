using System;
using System.Collections.Generic;
using System.Linq;

using static Xrpl.Models.Common.Common;

namespace Xrpl.Amounts
{
    /// <summary>
    /// The ledger state an <c>OfferCreate</c> crosses against: the offers in the books it can
    /// reach, the AMM pools on those books, and what the accounts involved hold. A crossing
    /// computed by <see cref="OfferCreateCrossing"/> is exact against this state; it is only as
    /// current as the state is.
    /// </summary>
    /// <remarks>
    /// <c>FromNodeAsync</c> reads everything from a node. A snapshot built by hand must list
    /// every offer of each book it covers, in book order - as <c>book_offers</c> returns them -
    /// and every account whose balance the crossing reads: the taker, each offer's owner, and
    /// each issuer with a transfer rate or tick size. An MPT the transaction trades or moves needs
    /// its issuance in <see cref="MptIssuances"/>, and those accounts' MPTokens of it in
    /// <see cref="MptHoldings"/>. A book read only in part goes in <see cref="PartialBooks"/>. For a transaction in a permissioned domain, the domain and the
    /// credentials that decide its members go in <see cref="Domains"/> and
    /// <see cref="Credentials"/>; where a hybrid offer shares a quality with domain offers, the
    /// offers are listed in the order they were placed.
    /// <para>
    /// A snapshot keeps its own copy of each list it is given, so changing a list afterwards does
    /// not change the snapshot. The engine indexes a snapshot on its first evaluation and reuses
    /// that index for every later one against the same instance.
    /// </para>
    /// </remarks>
    public sealed partial class DexSnapshot
    {
        /// <summary>
        /// The close time of the ledger before the one the transaction lands in, in seconds since
        /// the Ripple epoch. An offer whose <c>Expiration</c> is not after it is removed, not crossed.
        /// </summary>
        public uint ParentCloseTime { get; init; }

        /// <summary>
        /// The sequence of the ledger the snapshot was read at; 0 for one built by hand. A
        /// deeper read of the same books can be made at it with <see cref="DexSnapshotOptions.Ledger"/>.
        /// </summary>
        public uint LedgerSequence { get; init; }

        /// <summary>The account reserve, in drops.</summary>
        public ulong ReserveBase { get; init; }

        /// <summary>The reserve per owned object, in drops.</summary>
        public ulong ReserveIncrement { get; init; }

        /// <summary>The accounts the crossing reads.</summary>
        public IReadOnlyList<DexAccount> Accounts { get => _accounts; init => _accounts = Own(value); }

        private readonly IReadOnlyList<DexAccount> _accounts = Array.Empty<DexAccount>();

        /// <summary>
        /// The trust lines the transaction reads, each listed once from one of its two accounts,
        /// with the other account's settings in the <c>Peer</c> properties.
        /// </summary>
        public IReadOnlyList<DexTrustLine> TrustLines { get => _trustLines; init => _trustLines = Own(value); }

        private readonly IReadOnlyList<DexTrustLine> _trustLines = Array.Empty<DexTrustLine>();

        /// <summary>The offers of the books the crossing can reach, each book in book order.</summary>
        public IReadOnlyList<DexOffer> Offers { get => _offers; init => _offers = Own(value); }

        private readonly IReadOnlyList<DexOffer> _offers = Array.Empty<DexOffer>();

        /// <summary>The AMM pools on those books.</summary>
        public IReadOnlyList<DexAmmPool> Pools { get => _pools; init => _pools = Own(value); }

        private readonly IReadOnlyList<DexAmmPool> _pools = Array.Empty<DexAmmPool>();

        /// <summary>
        /// The MPT issuances the transaction trades or moves (<c>MPTokenIssuance</c>): how much is
        /// outstanding, the most there may be, the transfer fee, and the flags that let it trade.
        /// </summary>
        public IReadOnlyList<DexMptIssuance> MptIssuances { get => _mptIssuances; init => _mptIssuances = Own(value); }

        private readonly IReadOnlyList<DexMptIssuance> _mptIssuances = Array.Empty<DexMptIssuance>();

        /// <summary>
        /// The MPT holdings (<c>MPToken</c>) the transaction reads: the taker's or sender's, the
        /// destination's, each offer owner's of what its offer gives and asks for, and each pool's.
        /// An account with no holding listed holds none, and gets one when an offer pays it the MPT.
        /// </summary>
        public IReadOnlyList<DexMptHolding> MptHoldings { get => _mptHoldings; init => _mptHoldings = Own(value); }

        private readonly IReadOnlyList<DexMptHolding> _mptHoldings = Array.Empty<DexMptHolding>();

        /// <summary>The permissioned domains whose books the transaction walks, or whose membership it checks.</summary>
        public IReadOnlyList<DexDomain> Domains { get => _domains; init => _domains = Own(value); }

        private readonly IReadOnlyList<DexDomain> _domains = Array.Empty<DexDomain>();

        /// <summary>
        /// The credentials the transaction reads: those a domain accepts, held by the accounts
        /// whose membership is checked, and those a payment names in <c>CredentialIDs</c>.
        /// </summary>
        public IReadOnlyList<DexCredential> Credentials { get => _credentials; init => _credentials = Own(value); }

        private readonly IReadOnlyList<DexCredential> _credentials = Array.Empty<DexCredential>();

        /// <summary>
        /// The books whose offers the snapshot holds only in part: their first offers, the rest
        /// left unread. A result that walked past the last of them says so in its
        /// <c>NeedsDeeperBooks</c>.
        /// </summary>
        public IReadOnlyList<DexBook> PartialBooks { get => _partialBooks; init => _partialBooks = Own(value); }

        private readonly IReadOnlyList<DexBook> _partialBooks = Array.Empty<DexBook>();

        /// <summary>
        /// The offer owners whose account and trust lines were not read but built from what
        /// <c>book_offers</c> reports of their funds (<see cref="DexSnapshotOptions.OwnerFundsFromBook"/>).
        /// A result that crosses their offers is exact as far as their funds go; see the option
        /// for what it leaves out.
        /// </summary>
        public IReadOnlyList<string> ApproximatedOwners { get => _approximatedOwners; init => _approximatedOwners = Own(value); }

        private readonly IReadOnlyList<string> _approximatedOwners = Array.Empty<string>();

        /// <summary>
        /// An address to quote with before a wallet is connected: as the account of an
        /// <c>OfferCreate</c> or the source of a <c>Payment</c>, <c>FromNodeAsync</c> reads nothing
        /// for it and gives it unlimited funds of what it pays and room for what it receives.
        /// It is <c>ACCOUNT_ONE</c>, which no key controls, so no real account ever has it.
        /// </summary>
        public const string UnlimitedTaker = "rrrrrrrrrrrrrrrrrrrrBZbvji";

        /// <summary>
        /// The snapshot without the offer <paramref name="offerIndex"/>: the same entries with
        /// that offer left out of <see cref="Offers"/>, as building the snapshot by hand without
        /// it would give. Use it for an <c>OfferCancel</c>, which the engine does not evaluate, or
        /// to take out the offer an <c>OfferCreate</c> placed (its index is
        /// <c>Hashes.HashOfferId</c> of the account and the sequence or ticket it used).
        /// </summary>
        /// <param name="offerIndex">The offer's ledger index, in either case.</param>
        /// <returns>
        /// A new snapshot whose index is derived from this one's, so evaluating against it costs
        /// no index build; this snapshot itself when it holds no such offer.
        /// </returns>
        /// <remarks>
        /// Only the offer is removed, whoever owns it. Nothing else changes: not the owner's
        /// <c>OwnerCount</c>, which deleting the offer on the ledger lowers by one (see the
        /// overload with <c>releaseOwnerReserve</c>), not the <c>Sequence</c> of the account that
        /// cancels it, and no fee is charged.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="offerIndex"/> is null.</exception>
        /// <exception cref="ArgumentException">This snapshot lists a trust line or an MPT holding twice, or a hybrid offer names no domain.</exception>
        public DexSnapshot WithoutOffer(string offerIndex) => WithoutOffer(offerIndex, false);

        /// <summary>
        /// The snapshot without the offer <paramref name="offerIndex"/>, as
        /// <see cref="WithoutOffer(string)"/>, and with the offer's reserve released when
        /// <paramref name="releaseOwnerReserve"/> is set: the owner's <c>OwnerCount</c> one lower,
        /// as <c>offerDelete</c> leaves it. Set it for an <c>OfferCancel</c>, and for the remainder
        /// a <c>SnapshotAfter</c> counted in the owner's <c>OwnerCount</c> when it placed it.
        /// </summary>
        /// <param name="offerIndex">The offer's ledger index, in either case.</param>
        /// <param name="releaseOwnerReserve">
        /// Whether the owner's <c>OwnerCount</c> drops by one. It never goes below zero, and
        /// nothing else of the owner changes; an owner the snapshot does not list is left out.
        /// </param>
        /// <returns>
        /// A new snapshot whose index is derived from this one's, the owner's account included;
        /// this snapshot itself when it holds no such offer.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="offerIndex"/> is null.</exception>
        /// <exception cref="ArgumentException">This snapshot lists a trust line or an MPT holding twice, or a hybrid offer names no domain.</exception>
        public DexSnapshot WithoutOffer(string offerIndex, bool releaseOwnerReserve) =>
            SnapshotRoll.WithoutOffer(this, offerIndex ?? throw new ArgumentNullException(nameof(offerIndex)), releaseOwnerReserve);

        /// <summary>A copy of <paramref name="list"/> no one else holds, so the snapshot cannot change after it is built; empty for null.</summary>
        private static IReadOnlyList<T> Own<T>(IReadOnlyList<T> list) =>
            list == null ? Array.Empty<T>() : Array.AsReadOnly(list.ToArray());
    }

    /// <summary>An account as the crossing reads it: its XRP, its reserve and, for an issuer, its settings.</summary>
    public sealed class DexAccount
    {
        /// <summary>The account's address.</summary>
        public string Address { get; init; }

        /// <summary>The account's XRP balance, in drops, before the transaction's fee.</summary>
        public ulong Balance { get; init; }

        /// <summary>The objects the account owns (<c>OwnerCount</c>).</summary>
        public uint OwnerCount { get; init; }

        /// <summary>The account's next sequence number, which an <c>OfferSequence</c> must be below.</summary>
        public uint Sequence { get; init; }

        /// <summary>Whether the account set <c>lsfDefaultRipple</c>: its new trust lines ripple, and NoRipple is its non-default setting.</summary>
        public bool DefaultRipple { get; init; }

        /// <summary>Whether the issuer refuses trust lines it did not ask for (<c>lsfDisallowIncomingTrustline</c>).</summary>
        public bool DisallowIncomingTrustline { get; init; }

        /// <summary>The issuer's <c>TransferRate</c> in billionths; 0 or 1,000,000,000 for none.</summary>
        public uint TransferRate { get; init; }

        /// <summary>The issuer's <c>TickSize</c>; 0 for none.</summary>
        public byte TickSize { get; init; }

        /// <summary>Whether the issuer has frozen every trust line it issues on (<c>lsfGlobalFreeze</c>).</summary>
        public bool GlobalFreeze { get; init; }

        /// <summary>Whether the account's issued currencies need its authorization to be held (<c>lsfRequireAuth</c>).</summary>
        public bool RequireAuth { get; init; }

        /// <summary>Whether a payment to the account must carry a destination tag (<c>lsfRequireDestTag</c>).</summary>
        public bool RequireDestinationTag { get; init; }

        /// <summary>Whether the account accepts payments only from accounts it preauthorized (<c>lsfDepositAuth</c>).</summary>
        public bool DepositAuth { get; init; }

        /// <summary>The accounts the account preauthorized to pay it (<c>DepositPreauth</c>).</summary>
        public IReadOnlyList<string> DepositPreauthorized { get; init; } = Array.Empty<string>();

        /// <summary>
        /// The sets of credentials the account preauthorized: a payment that presents exactly one
        /// of these sets in its <c>CredentialIDs</c> is let through.
        /// </summary>
        public IReadOnlyList<IReadOnlyList<DexCredentialType>> DepositPreauthorizedCredentials { get; init; } =
            Array.Empty<IReadOnlyList<DexCredentialType>>();
    }

    /// <summary>
    /// A trust line, described from one of its two accounts: <see cref="Account"/> and the peer
    /// named by the currency's issuer in <see cref="Balance"/>. Each side's settings are given
    /// for that side; the <c>Peer</c> properties belong to the other account.
    /// </summary>
    public sealed class DexTrustLine
    {
        /// <summary>The account the line is described from.</summary>
        public string Account { get; init; }

        /// <summary>
        /// The balance from <see cref="Account"/>'s side: the currency, with the peer as its issuer,
        /// positive when the peer owes the account.
        /// </summary>
        public XrplAmount Balance { get; init; }

        /// <summary>How much of the peer's currency the account trusts it for; null for zero.</summary>
        public XrplAmount? Limit { get; init; }

        /// <summary>How much of the account's currency the peer trusts it for; null for zero.</summary>
        public XrplAmount? PeerLimit { get; init; }

        /// <summary>The account's <c>QualityIn</c> in billionths; 0 for none.</summary>
        public uint QualityIn { get; init; }

        /// <summary>The account's <c>QualityOut</c> in billionths; 0 for none.</summary>
        public uint QualityOut { get; init; }

        /// <summary>The peer's <c>QualityIn</c> in billionths; 0 for none.</summary>
        public uint PeerQualityIn { get; init; }

        /// <summary>The peer's <c>QualityOut</c> in billionths; 0 for none.</summary>
        public uint PeerQualityOut { get; init; }

        /// <summary>Whether the account set <c>NoRipple</c> on the line.</summary>
        public bool NoRipple { get; init; }

        /// <summary>Whether the peer set <c>NoRipple</c> on the line.</summary>
        public bool PeerNoRipple { get; init; }

        /// <summary>Whether the peer has frozen the line on its side.</summary>
        public bool Frozen { get; init; }

        /// <summary>Whether the account has frozen the line on its side.</summary>
        public bool FrozenByAccount { get; init; }

        /// <summary>Whether the line is deep-frozen by either side, which removes the holder's offers that buy the currency.</summary>
        public bool DeepFrozen { get; init; }

        /// <summary>Whether the account authorized the peer to hold its currency (its <c>Auth</c> flag).</summary>
        public bool Authorized { get; init; }

        /// <summary>Whether the peer authorized the account to hold its currency.</summary>
        public bool PeerAuthorized { get; init; }

        /// <summary>
        /// Whether the line counts toward the account's owner count (its <c>Reserve</c> flag). A
        /// line whose balance returns to zero with the account's side at its defaults stops
        /// counting, and is deleted when neither side counts it.
        /// </summary>
        public bool Reserve { get; init; }

        /// <summary>Whether the line counts toward the peer's owner count.</summary>
        public bool PeerReserve { get; init; }
    }

    /// <summary>An MPT issuance (<c>MPTokenIssuance</c>) as the engine reads it.</summary>
    public sealed class DexMptIssuance
    {
        /// <summary>The issuance's <c>MPTokenIssuanceID</c>, 48 hex digits.</summary>
        public string MptIssuanceId { get; init; }

        /// <summary>The issuer, which the issuance ID names too.</summary>
        public string Issuer { get; init; }

        /// <summary>What the holders hold between them (<c>OutstandingAmount</c>).</summary>
        public ulong OutstandingAmount { get; init; }

        /// <summary>The most there may be outstanding (<c>MaximumAmount</c>); null for the protocol's maximum, 2^63 - 1.</summary>
        public ulong? MaximumAmount { get; init; }

        /// <summary>The fee on a transfer between holders, in 1/100,000 (<c>TransferFee</c>): 0 to 50,000.</summary>
        public ushort TransferFee { get; init; }

        /// <summary>Whether the MPT may be traded on the DEX (<c>lsfMPTCanTrade</c>).</summary>
        public bool CanTrade { get; init; }

        /// <summary>Whether holders may transfer the MPT to one another (<c>lsfMPTCanTransfer</c>).</summary>
        public bool CanTransfer { get; init; }

        /// <summary>Whether every holding is locked (<c>lsfMPTLocked</c> on the issuance).</summary>
        public bool Locked { get; init; }

        /// <summary>Whether a holder needs the issuer's authorization (<c>lsfMPTRequireAuth</c>).</summary>
        public bool RequireAuth { get; init; }

        /// <summary>The permissioned domain whose members are authorized to hold it (<c>DomainID</c>); null for none.</summary>
        public string DomainId { get; init; }
    }

    /// <summary>An account's holding of an MPT (<c>MPToken</c>).</summary>
    public sealed class DexMptHolding
    {
        /// <summary>The holder.</summary>
        public string Account { get; init; }

        /// <summary>The issuance held.</summary>
        public string MptIssuanceId { get; init; }

        /// <summary>How much the account holds (<c>MPTAmount</c>).</summary>
        public ulong Amount { get; init; }

        /// <summary>Whether the issuer locked this holding (<c>lsfMPTLocked</c>).</summary>
        public bool Locked { get; init; }

        /// <summary>Whether the issuer authorized the holder (<c>lsfMPTAuthorized</c>), which an issuance requiring authorization needs.</summary>
        public bool Authorized { get; init; }
    }

    /// <summary>An offer in a book.</summary>
    public sealed class DexOffer
    {
        /// <summary>The offer's ledger index.</summary>
        public string Index { get; init; }

        /// <summary>The offer's owner.</summary>
        public string Account { get; init; }

        /// <summary>What the owner still asks for.</summary>
        public XrplAmount TakerPays { get; init; }

        /// <summary>What the owner still gives.</summary>
        public XrplAmount TakerGets { get; init; }

        /// <summary>The quality of the offer's book directory, which it is crossed at (<see cref="XrplQuality.FromBookDirectory"/>).</summary>
        public XrplQuality Quality { get; init; }

        /// <summary>The offer's <c>Expiration</c>, in seconds since the Ripple epoch; null for none.</summary>
        public uint? Expiration { get; init; }

        /// <summary>
        /// The permissioned domain the offer was placed in; null for an offer of the open book.
        /// A domain offer sits in the domain's book, and a hybrid one in the open book as well.
        /// </summary>
        public string DomainId { get; init; }

        /// <summary>Whether the domain offer is also in the open book (<c>lsfHybrid</c>).</summary>
        public bool Hybrid { get; init; }
    }

    /// <summary>A book: the asset its offers ask for and the asset they give, in a domain or the open book.</summary>
    public sealed class DexBook
    {
        /// <summary>What the book's offers ask for.</summary>
        public IssuedCurrency TakerPays { get; init; }

        /// <summary>What the book's offers give.</summary>
        public IssuedCurrency TakerGets { get; init; }

        /// <summary>The permissioned domain of the book; null for the open book.</summary>
        public string DomainId { get; init; }
    }

    /// <summary>A permissioned domain: its owner, and the credentials that make an account a member.</summary>
    public sealed class DexDomain
    {
        /// <summary>The domain's ledger index (<c>DomainID</c>).</summary>
        public string DomainId { get; init; }

        /// <summary>The domain's owner, a member without a credential.</summary>
        public string Owner { get; init; }

        /// <summary>The credentials the domain accepts; an account holding any of them, accepted and unexpired, is a member.</summary>
        public IReadOnlyList<DexCredentialType> AcceptedCredentials { get; init; } = Array.Empty<DexCredentialType>();
    }

    /// <summary>A kind of credential: who issues it and its type.</summary>
    public sealed class DexCredentialType
    {
        /// <summary>The credential's issuer.</summary>
        public string Issuer { get; init; }

        /// <summary>The credential's type, hex-encoded.</summary>
        public string CredentialType { get; init; }
    }

    /// <summary>A credential an account holds.</summary>
    public sealed class DexCredential
    {
        /// <summary>The account the credential is about.</summary>
        public string Subject { get; init; }

        /// <summary>The credential's issuer.</summary>
        public string Issuer { get; init; }

        /// <summary>The credential's type, hex-encoded.</summary>
        public string CredentialType { get; init; }

        /// <summary>Whether the subject accepted the credential (<c>lsfAccepted</c>).</summary>
        public bool Accepted { get; init; }

        /// <summary>When the credential expires, in seconds since the Ripple epoch; null for never.</summary>
        public uint? Expiration { get; init; }
    }

    /// <summary>An AMM pool as the payment engine reads it.</summary>
    public sealed class DexAmmPool
    {
        /// <summary>The AMM's account.</summary>
        public string Account { get; init; }

        /// <summary>The pool's balance of its first asset.</summary>
        public XrplAmount Balance { get; init; }

        /// <summary>The pool's balance of its second asset.</summary>
        public XrplAmount Balance2 { get; init; }

        /// <summary>Whether the first asset is frozen for the AMM, which leaves the pool out of the book.</summary>
        public bool AssetFrozen { get; init; }

        /// <summary>Whether the second asset is frozen for the AMM.</summary>
        public bool Asset2Frozen { get; init; }

        /// <summary>The pool's trading fee, in 1/100,000.</summary>
        public ushort TradingFee { get; init; }

        /// <summary>The auction slot's discounted fee, in 1/100,000.</summary>
        public ushort DiscountedFee { get; init; }

        /// <summary>The auction slot's holder; null when the slot is empty.</summary>
        public string SlotAccount { get; init; }

        /// <summary>The accounts the slot holder authorized to trade at its fee.</summary>
        public IReadOnlyList<string> SlotAuthAccounts { get; init; } = Array.Empty<string>();

        /// <summary>When the slot expires, in seconds since the Ripple epoch; null when there is no slot.</summary>
        public uint? SlotExpiration { get; init; }

        /// <summary>
        /// The currency code of the pool's LP token, as <c>amm_info</c> reports its
        /// <c>lp_token</c>. Null takes any issued currency of <see cref="Account"/> for the LP token.
        /// Under <c>fixCleanup3_5_0</c> an account must be authorized for both pool assets to hold it.
        /// </summary>
        public string LpTokenCurrency { get; init; }

        /// <summary>
        /// <c>getTradingFee</c>: the discounted fee while the slot has not expired, for its holder
        /// and the accounts it authorized; the trading fee otherwise.
        /// </summary>
        public ushort FeeFor(string account, uint parentCloseTime)
        {
            if (SlotExpiration is not { } expiration || parentCloseTime >= expiration)
                return TradingFee;

            if (SlotAccount != null && string.Equals(SlotAccount, account, StringComparison.Ordinal))
                return DiscountedFee;

            foreach (string authorized in SlotAuthAccounts)
            {
                if (string.Equals(authorized, account, StringComparison.Ordinal))
                    return DiscountedFee;
            }

            return TradingFee;
        }
    }
}
