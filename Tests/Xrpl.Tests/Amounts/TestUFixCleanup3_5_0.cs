using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Xrpl.Amounts;
using Xrpl.Models.Common;
using Xrpl.Models.Transactions;
using Xrpl.Sugar;
using Xrpl.Utils;

using static Xrpl.Models.Common.Common;

namespace XrplTests.Xrpl.Amounts;

/// <summary>
/// The payment-engine fixes rippled 3.5.0 gates on <c>fixCleanup3_5_0</c>, each run with the
/// amendment and without it: an issued-currency <c>BookStep</c> total past the range fails the
/// strand, an offer whose fee-adjusted price is not representable leaves its strand out of the
/// ranking and is removed when walked into, <c>OfferCreate</c>'s threshold survives an input the
/// transfer fee pushes past the range, a strand ranked by unusable tip offers fills nothing until
/// the strands are ranked again, and an offer a crossing drained of funds survives the crossing's
/// failure.
/// </summary>
[TestClass]
public class TestUFixCleanup3_5_0
{
    private const string Gw = "gw";
    private const string Gw2 = "gw2";
    private const string Alice = "alice";
    private const string Bob = "bob";
    private const string Carol = "carol";
    private const string Dan = "dan";
    private const string Erin = "erin";
    private const string Frank = "frank";

    private static readonly IssuedCurrency Xrp = new IssuedCurrency { Currency = "XRP" };
    private static readonly IssuedCurrency Usd = new IssuedCurrency { Currency = "USD", Issuer = Gw };
    private static readonly IssuedCurrency Eur = new IssuedCurrency { Currency = "EUR", Issuer = Gw2 };

    private static readonly LedgerRules Fixed = new LedgerRules { FixCleanup3_5_0 = true, MPTokensV2 = false };
    private static readonly LedgerRules Legacy = new LedgerRules { FixCleanup3_5_0 = false, MPTokensV2 = false };

    private static XrplAmount Iou(IssuedCurrency asset, string value) => XrplAmount.Parse(asset, value);

    private static XrplAmount XrpOf(long xrp) => XrplAmount.Parse(Xrp, (xrp * 1_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>A ledger set up as a jtx test sets one up: funded accounts, lines with balances, offers in book order.</summary>
    private sealed class Ledger
    {
        private readonly List<DexAccount> _accounts = new List<DexAccount>();
        private readonly List<DexTrustLine> _lines = new List<DexTrustLine>();
        private readonly List<DexOffer> _offers = new List<DexOffer>();

        internal Ledger(params string[] accounts)
        {
            foreach (string account in accounts)
                _accounts.Add(new DexAccount { Address = account, Balance = 10_000_000_000, OwnerCount = 5 });
        }

        internal Ledger Rate(string issuer, uint rate)
        {
            DexAccount existing = _accounts.Single(a => a.Address == issuer);
            _accounts[_accounts.IndexOf(existing)] = new DexAccount
            {
                Address = issuer,
                Balance = existing.Balance,
                OwnerCount = existing.OwnerCount,
                TransferRate = rate,
            };
            return this;
        }

        private readonly List<DexAmmPool> _pools = new List<DexAmmPool>();

        internal Ledger RequireAuth(string issuer)
        {
            DexAccount existing = _accounts.Single(a => a.Address == issuer);
            _accounts[_accounts.IndexOf(existing)] = new DexAccount
            {
                Address = issuer,
                Balance = existing.Balance,
                OwnerCount = existing.OwnerCount,
                RequireAuth = true,
            };
            return this;
        }

        /// <summary>
        /// A line of <paramref name="holder"/> to the asset's issuer, holding <paramref name="balance"/>,
        /// with the largest limit, and authorized by the issuer unless <paramref name="authorized"/> is false.
        /// </summary>
        internal Ledger Holds(string holder, IssuedCurrency asset, string balance, bool authorized = true)
        {
            _lines.Add(new DexTrustLine
            {
                Account = holder,
                Balance = Iou(asset, balance),
                Limit = Iou(asset, "9999999999999999e80"),
                PeerAuthorized = authorized,
            });
            return this;
        }

        internal Ledger Pool(string account, XrplAmount balance, XrplAmount balance2, string lpTokenCurrency)
        {
            _accounts.Add(new DexAccount { Address = account, Balance = 10_000_000_000, OwnerCount = 1 });
            _pools.Add(new DexAmmPool { Account = account, Balance = balance, Balance2 = balance2, LpTokenCurrency = lpTokenCurrency });
            return this;
        }

        internal Ledger Offer(string index, string owner, XrplAmount takerPays, XrplAmount takerGets)
        {
            _offers.Add(new DexOffer
            {
                Index = index,
                Account = owner,
                TakerPays = takerPays,
                TakerGets = takerGets,
                Quality = XrplQuality.FromAmounts(takerPays, takerGets),
            });
            return this;
        }

        internal DexSnapshot Snapshot() => new DexSnapshot
        {
            ParentCloseTime = 800_000_000,
            ReserveBase = 10_000_000,
            ReserveIncrement = 2_000_000,
            Accounts = _accounts.ToList(),
            TrustLines = _lines.ToList(),
            Offers = _offers.ToList(),
            Pools = _pools.ToList(),
        };
    }

    private static Payment Pay(XrplAmount amount, XrplAmount sendMax, PaymentFlags flags = 0, bool throughXrp = false) =>
        new Payment
        {
            Account = Alice,
            Destination = Bob,
            Amount = amount.ToCurrency(),
            SendMax = sendMax.ToCurrency(),
            Flags = flags,
            Fee = new Currency { Value = "10" },
            Paths = throughXrp ? new List<List<PathStep>> { new List<PathStep> { new PathStep { CurrencyCode = "XRP" } } } : null,
        };

    private static XrplAmount Change(IReadOnlyList<BalanceChange> changes, string account, IssuedCurrency asset) =>
        changes
            .Where(c => c.Account == account && XrplAmount.SameAsset(c.Change.Asset, asset))
            .Select(c => c.Change)
            .DefaultIfEmpty(XrplAmount.Zero(asset))
            .Single();

    private static OfferChange OfferAfter(IReadOnlyList<OfferChange> offers, string index) => offers.SingleOrDefault(o => o.Index == index);

    /// <summary>
    /// rippled 5bdfe63, <c>FlowMPT_test::testStepInputSumOverflow</c>: the offers' USD inputs of one
    /// book step each fit, but their sum does not. Under the amendment the strand fails and the
    /// payment is <c>tecPATH_DRY</c>; before it the overflow escapes as <c>tecINTERNAL</c>.
    /// </summary>
    [TestMethod]
    public void BookStepInputSumOverflow_FailsTheStrand()
    {
        const string usdMax = "9999999999999999e80";

        // Same quality throughout; the small offers sort first, and the two large ones overflow.
        string[] small = Enumerable.Range(0, 8).Select(i => "small" + i).ToArray();
        Ledger ledger = new Ledger(new[] { Gw, Gw2, Alice, Bob, Carol, Dan }.Concat(small).ToArray())
            .Holds(Alice, Usd, usdMax)
            .Holds(Bob, Eur, "0")
            .Holds(Carol, Eur, "100")
            .Holds(Dan, Eur, "100")
            .Offer("A1", Carol, Iou(Usd, "6e95"), Iou(Eur, "100"))
            .Offer("A2", Dan, Iou(Usd, "6e95"), Iou(Eur, "100"));
        for (int i = 0; i < small.Length; i++)
            ledger = ledger.Holds(small[i], Eur, "5").Offer("S" + i, small[i], Iou(Usd, "3e94"), Iou(Eur, "5"));

        DexSnapshot snapshot = ledger.Snapshot();

        Payment payment = Pay(Iou(Eur, "1000"), Iou(Usd, usdMax), PaymentFlags.tfPartialPayment);

        PaymentFlowResult fixedResult = PaymentFlow.Evaluate(snapshot, payment, Fixed);
        Assert.AreEqual("tecPATH_DRY", fixedResult.EngineResult);
        Assert.IsFalse(fixedResult.Offers.Any(o => o.Deleted), "no offer is removed");

        Assert.AreEqual("tecINTERNAL", PaymentFlow.Evaluate(snapshot, payment, Legacy).EngineResult);
    }

    /// <summary>
    /// rippled 2e915e0: an offer priced at the edge of the range on a book whose input issuer charges
    /// a fee has a fee-adjusted quality that is not representable. Under the amendment its strand is
    /// left out of the ranking and the payment fills through the other path; before it the overflow
    /// fails the payment with <c>tecINTERNAL</c>.
    /// </summary>
    [TestMethod]
    public void OverflowingFeeAdjustedTip_IsLeftOutOfTheRanking()
    {
        DexSnapshot snapshot = OverflowWorld();
        Payment payment = Pay(Iou(Eur, "1"), Iou(Usd, "100"), throughXrp: true);

        PaymentFlowResult fixedResult = PaymentFlow.Evaluate(snapshot, payment, Fixed);
        Assert.AreEqual("tesSUCCESS", fixedResult.EngineResult);
        Assert.AreEqual(Iou(Eur, "1"), fixedResult.DeliveredAmount);
        Assert.IsNull(OfferAfter(fixedResult.Offers, "HUGE"), "the strand holding the offer is not run");

        Assert.AreEqual("tecINTERNAL", PaymentFlow.Evaluate(snapshot, payment, Legacy).EngineResult);
    }

    /// <summary>
    /// rippled 2e915e0: on the only strand, the step walks into the same offer. Under the amendment
    /// the fee gross-up's overflow removes it and the payment is <c>tecPATH_DRY</c>.
    /// </summary>
    [TestMethod]
    public void OverflowingFeeAdjustedOffer_IsRemovedWhenWalkedInto()
    {
        DexSnapshot snapshot = OverflowWorld();
        Payment payment = Pay(Iou(Eur, "1"), Iou(Usd, "100"), PaymentFlags.tfPartialPayment);

        PaymentFlowResult fixedResult = PaymentFlow.Evaluate(snapshot, payment, Fixed);
        Assert.AreEqual("tecPATH_DRY", fixedResult.EngineResult);

        Assert.AreEqual("tecINTERNAL", PaymentFlow.Evaluate(snapshot, payment, Legacy).EngineResult);
    }

    /// <summary>
    /// A USD/EUR book holding one offer asking 9e95 USD for 1 EUR, with gw's USD at a 25% fee, and
    /// a path through XRP at a sane price.
    /// </summary>
    private static DexSnapshot OverflowWorld() =>
        new Ledger(Gw, Gw2, Alice, Bob, Carol, Dan, Erin)
            .Rate(Gw, 1_250_000_000)
            .Holds(Alice, Usd, "1000")
            .Holds(Bob, Eur, "0")
            .Holds(Carol, Eur, "10")
            .Holds(Dan, Usd, "0")
            .Holds(Erin, Eur, "100")
            .Offer("HUGE", Carol, Iou(Usd, "9e95"), Iou(Eur, "1"))
            .Offer("USDXRP", Dan, Iou(Usd, "10"), XrpOf(10))
            .Offer("XRPEUR", Erin, XrpOf(10), Iou(Eur, "10"))
            .Snapshot();

    /// <summary>
    /// rippled 2e915e0, <c>OfferCreate::flowCross</c>: the taker gives 9e95 USD of an issuer
    /// charging 25%, which grossed up is not representable. Under the amendment the threshold is the
    /// taker's own price and the offer crosses; before it the overflow is <c>tecINTERNAL</c>.
    /// </summary>
    [TestMethod]
    public void OfferCreate_GrossedUpInputOverflow_KeepsTheThreshold()
    {
        DexSnapshot snapshot = new Ledger(Gw, Gw2, Alice, Dan)
            .Rate(Gw, 1_250_000_000)
            .Holds(Alice, Usd, "100")
            .Holds(Alice, Eur, "0")
            .Holds(Dan, Usd, "0")
            .Holds(Dan, Eur, "10")
            .Offer("DAN", Dan, Iou(Usd, "2"), Iou(Eur, "1"))
            .Snapshot();

        OfferCrossingResult fixedResult = OfferCreateCrossing.Cross(snapshot, Alice, Iou(Eur, "1"), Iou(Usd, "9e95"), 10, rules: Fixed);
        Assert.AreEqual("tesSUCCESS", fixedResult.EngineResult);
        Assert.AreEqual(Iou(Eur, "1"), Change(fixedResult.BalanceChanges, Alice, Eur));
        Assert.AreEqual(Iou(Usd, "-2.5"), Change(fixedResult.BalanceChanges, Alice, Usd));

        Assert.AreEqual("tecINTERNAL", OfferCreateCrossing.Cross(snapshot, Alice, Iou(Eur, "1"), Iou(Usd, "9e95"), 10, rules: Legacy).EngineResult);
    }

    /// <summary>
    /// rippled 2e915e0: a passive offer whose own price is not representable has a zero threshold,
    /// which crosses nothing. Before the amendment the passive step past it wrapped around to the
    /// worst quality, which crosses every offer.
    /// </summary>
    [TestMethod]
    public void OfferCreate_PassiveWithUnrepresentablePrice_CrossesNothing()
    {
        DexSnapshot snapshot = new Ledger(Gw, Gw2, Alice, Dan)
            .Holds(Alice, Usd, "100")
            .Holds(Alice, Eur, "0")
            .Holds(Dan, Usd, "0")
            .Holds(Dan, Eur, "10")
            .Offer("DAN", Dan, Iou(Usd, "1e-70"), Iou(Eur, "1e-75"))
            .Snapshot();

        OfferCrossingResult fixedResult = OfferCreateCrossing.Cross(
            snapshot, Alice, Iou(Eur, "9e90"), Iou(Usd, "1e-15"), 10, OfferCreateFlags.tfPassive, Fixed);
        Assert.AreEqual(0, fixedResult.Fills.Count, "nothing is crossed");
        Assert.IsNull(OfferAfter(fixedResult.Offers, "DAN"));

        OfferCrossingResult legacy = OfferCreateCrossing.Cross(
            snapshot, Alice, Iou(Eur, "9e90"), Iou(Usd, "1e-15"), 10, OfferCreateFlags.tfPassive, Legacy);
        Assert.AreNotEqual(0, legacy.Fills.Count, "the wrapped threshold crosses dan's offer");
    }

    /// <summary>
    /// rippled 7307ec8: the direct USD/EUR book's tip is an unfunded offer at 1 USD per EUR, behind
    /// it a funded one at 2; the path through XRP gives 1.5. The direct strand is ranked first by its
    /// raw tip. Under the amendment it fills nothing once the tip is removed, the strands are ranked
    /// again, and the payment fills at 1.5; before it the strand filled at 2.
    /// </summary>
    [TestMethod]
    public void StrandRankedByUnusableTip_IsRankedAgain()
    {
        DexSnapshot snapshot = new Ledger(Gw, Gw2, Alice, Bob, Carol, Dan, Erin, Frank)
            .Holds(Alice, Usd, "100")
            .Holds(Bob, Eur, "0")
            .Holds(Carol, Eur, "0")
            .Holds(Carol, Usd, "0")
            .Holds(Dan, Eur, "10")
            .Holds(Dan, Usd, "0")
            .Holds(Erin, Usd, "0")
            .Holds(Frank, Eur, "10")
            .Offer("CAROL", Carol, Iou(Usd, "1"), Iou(Eur, "1"))
            .Offer("DAN", Dan, Iou(Usd, "2"), Iou(Eur, "1"))
            .Offer("ERIN", Erin, Iou(Usd, "15"), XrpOf(10))
            .Offer("FRANK", Frank, XrpOf(10), Iou(Eur, "10"))
            .Snapshot();

        Payment payment = Pay(Iou(Eur, "1"), Iou(Usd, "10"), throughXrp: true);

        PaymentFlowResult fixedResult = PaymentFlow.Evaluate(snapshot, payment, Fixed);
        Assert.AreEqual("tesSUCCESS", fixedResult.EngineResult);
        Assert.AreEqual(Iou(Usd, "-1.5"), Change(fixedResult.BalanceChanges, Alice, Usd));
        Assert.AreEqual(OfferRemovalReason.Unfunded, OfferAfter(fixedResult.Offers, "CAROL")?.Reason);
        Assert.IsNull(OfferAfter(fixedResult.Offers, "DAN"), "the worse directory waits for the next pass");
        Assert.IsTrue(fixedResult.Passes.Any(p => p.Outcome == FlowPassOutcome.Reranked));

        PaymentFlowResult legacy = PaymentFlow.Evaluate(snapshot, payment, Legacy);
        Assert.AreEqual("tesSUCCESS", legacy.EngineResult);
        Assert.AreEqual(Iou(Usd, "-2"), Change(legacy.BalanceChanges, Alice, Usd));
        Assert.IsFalse(legacy.Passes.Any(p => p.Outcome == FlowPassOutcome.Reranked));
    }

    /// <summary>
    /// rippled 4f1af63: a fill-or-kill offer first takes carol's USD/EUR offer, which spends all her
    /// EUR; the next pass, through XRP, finds her XRP/EUR offer unfunded. The crossing falls short
    /// and is killed. Under the amendment her second offer stays, as a failed crossing rolls back
    /// what drained it; before it the offer was removed.
    /// </summary>
    [TestMethod]
    public void OfferDrainedByAPriorPass_SurvivesAFailedCrossing()
    {
        DexSnapshot snapshot = new Ledger(Gw, Gw2, Alice, Carol, Dan)
            .Holds(Alice, Usd, "100")
            .Holds(Alice, Eur, "0")
            .Holds(Carol, Usd, "0")
            .Holds(Carol, Eur, "10")
            .Holds(Dan, Usd, "0")
            .Offer("FIRST", Carol, Iou(Usd, "10"), Iou(Eur, "10"))
            .Offer("DAN", Dan, Iou(Usd, "20"), XrpOf(10))
            .Offer("SECOND", Carol, XrpOf(10), Iou(Eur, "10"))
            .Snapshot();

        OfferCrossingResult fixedResult = OfferCreateCrossing.Cross(
            snapshot, Alice, Iou(Eur, "15"), Iou(Usd, "100"), 10, OfferCreateFlags.tfFillOrKill, Fixed);
        Assert.AreEqual("tecKILLED", fixedResult.EngineResult);
        Assert.IsNull(OfferAfter(fixedResult.Offers, "SECOND"), "the offer is kept");

        OfferCrossingResult legacy = OfferCreateCrossing.Cross(
            snapshot, Alice, Iou(Eur, "15"), Iou(Usd, "100"), 10, OfferCreateFlags.tfFillOrKill, Legacy);
        Assert.AreEqual("tecKILLED", legacy.EngineResult);
        Assert.AreEqual(OfferRemovalReason.Unfunded, OfferAfter(legacy.Offers, "SECOND")?.Reason);
    }

    private const string Amm = "amm";
    private const string LpCode = "0300000000000000000000000000000000000001";
    private static readonly IssuedCurrency Lpt = new IssuedCurrency { Currency = LpCode, Issuer = Amm };

    /// <summary>
    /// A USD/EUR pool whose LP token carol offers for XRP; gw2 requires authorization of its EUR,
    /// and only alice holds an authorized EUR line - carol's is not authorized.
    /// </summary>
    private static Ledger LpTokenWorld(bool aliceAuthorized = true) =>
        new Ledger(Gw, Gw2, Alice, Bob, Carol)
            .RequireAuth(Gw2)
            .Pool(Amm, Iou(Usd, "1000"), Iou(Eur, "1000"), LpCode)
            .Holds(Alice, Eur, "0", authorized: aliceAuthorized)
            .Holds(Bob, Eur, "0", authorized: false)
            .Holds(Bob, Lpt, "0")
            .Holds(Carol, Eur, "0", authorized: false)
            .Holds(Carol, Lpt, "10")
            .Offer("CAROL", Carol, XrpOf(10), Iou(Lpt, "10"));

    /// <summary>
    /// rippled 9660c60 and 0641a66: carol's LP token offer is removed under the amendment, as she is
    /// not authorized for the pool's EUR; before it alice crosses it.
    /// </summary>
    [TestMethod]
    public void LpTokenOffer_OfUnauthorizedOwner_IsRemoved()
    {
        DexSnapshot snapshot = LpTokenWorld().Holds(Alice, Lpt, "0").Snapshot();

        OfferCrossingResult fixedResult = OfferCreateCrossing.Cross(snapshot, Alice, Iou(Lpt, "5"), XrpOf(5), 10, rules: Fixed);
        Assert.AreEqual("tesSUCCESS", fixedResult.EngineResult);
        Assert.AreEqual(0, fixedResult.Fills.Count);
        Assert.AreEqual(OfferRemovalReason.Unauthorized, OfferAfter(fixedResult.Offers, "CAROL")?.Reason);

        OfferCrossingResult legacy = OfferCreateCrossing.Cross(snapshot, Alice, Iou(Lpt, "5"), XrpOf(5), 10, rules: Legacy);
        Assert.AreEqual("tesSUCCESS", legacy.EngineResult);
        Assert.AreEqual(1, legacy.Fills.Count, "alice crosses carol's offer");
        Assert.AreEqual(Iou(Lpt, "5"), OfferAfter(legacy.Offers, "CAROL")?.TakerGets);
    }

    /// <summary>
    /// rippled 9660c60, <c>OfferCreate::checkAcceptAsset</c>: under the amendment an account not
    /// authorized for both pool assets may not ask for the LP token.
    /// </summary>
    [TestMethod]
    public void OfferCreate_AskingForAnLpTokenWithoutAuthorization_IsRefused()
    {
        DexSnapshot snapshot = LpTokenWorld(aliceAuthorized: false).Holds(Alice, Lpt, "0").Snapshot();

        Assert.AreEqual("tecNO_AUTH", OfferCreateCrossing.Cross(snapshot, Alice, Iou(Lpt, "5"), XrpOf(5), 10, rules: Fixed).EngineResult);
        Assert.AreEqual("tesSUCCESS", OfferCreateCrossing.Cross(snapshot, Alice, Iou(Lpt, "5"), XrpOf(5), 10, rules: Legacy).EngineResult);
    }

    /// <summary>
    /// rippled 9660c60, <c>DirectStepI::check</c>: under the amendment the LP token does not move
    /// from its AMM to bob, who is not authorized for the pool's EUR.
    /// </summary>
    [TestMethod]
    public void LpTokenPayment_ToUnauthorizedHolder_IsRefused()
    {
        DexSnapshot snapshot = LpTokenWorld().Holds(Alice, Lpt, "10").Snapshot();
        Payment payment = new Payment
        {
            Account = Alice,
            Destination = Bob,
            Amount = Iou(Lpt, "1").ToCurrency(),
            Fee = new Currency { Value = "10" },
        };

        Assert.AreEqual("tecNO_AUTH", PaymentFlow.Evaluate(snapshot, payment, Fixed).EngineResult);
        Assert.AreEqual("tesSUCCESS", PaymentFlow.Evaluate(snapshot, payment, Legacy).EngineResult);
    }

    /// <summary>
    /// rippled #8453: XRP and MPT sums and differences past <c>int64</c> throw under the amendment
    /// instead of wrapping. The engine's integral arithmetic is checked whatever the rules, which is
    /// the amended behaviour; an engine overflow fails the transaction with <c>tecINTERNAL</c>.
    /// </summary>
    [TestMethod]
    public void IntegralAmountOverflow_Throws()
    {
        IssuedCurrency mpt = new IssuedCurrency { MptIssuanceId = ParseMPTID.GenerateMPTokenIssuanceID(1, "rHb9CJAWyB4rj91VRWn96DkukG4bwdtyTh") };
        XrplAmount max = XrplAmount.FromUnits(mpt, AmountKind.Mpt, long.MaxValue);
        XrplAmount one = XrplAmount.FromUnits(mpt, AmountKind.Mpt, 1);
        Assert.ThrowsExactly<OverflowException>(() => StepMath.Add(max, one, Fixed));
        Assert.ThrowsExactly<OverflowException>(() => StepMath.Subtract(-max, XrplAmount.FromUnits(mpt, AmountKind.Mpt, 2), Fixed));
        Assert.ThrowsExactly<OverflowException>(() => XrplAmountMath.Add(max, one, Fixed));
        Assert.IsNull(StepMath.CheckedAdd(max, one, Fixed));
    }

    /// <summary>
    /// The snapshot loader reads an LP token's pool and its holders' pool-asset lines for every
    /// route - the payment from each source asset, not only the first - and for the accounts of a
    /// direct step that moves the LP token through its AMM, which no route names.
    /// </summary>
    [TestMethod]
    public void SnapshotLoader_LpTokenReads_CoverEveryRouteAndDirectStep()
    {
        DexSnapshot.LpTokenReads reads = new DexSnapshot.LpTokenReads();
        reads.AddRoute(new StrandBuilder.Request { Source = Alice, Destination = Bob, Deliver = Eur, SendMax = Usd });
        reads.AddRoute(new StrandBuilder.Request { Source = Dan, Destination = Bob, Deliver = Eur, SendMax = Lpt });
        reads.AddDirect(Carol, Amm, LpCode);

        Assert.IsTrue(reads.Tokens.Any(t => XrplAmount.SameAsset(t, Lpt)), "the extra route's source asset");
        IReadOnlyCollection<string> holders = reads.HoldersOf(Lpt);
        CollectionAssert.IsSubsetOf(new[] { Alice, Bob, Dan, Carol }, holders.ToList());
        CollectionAssert.DoesNotContain(holders.ToList(), Amm, "the AMM holds no authorization");
    }

    /// <summary>
    /// The unlimited taker of a quote is built, not read: it gets authorized lines to the
    /// issued-currency assets of the pools whose LP token it moves, as to everything else it
    /// trades, so <c>fixCleanup3_5_0</c>'s authorization check passes for it. Without them gw2's
    /// required authorization fails it with <c>tecNO_LINE</c>.
    /// </summary>
    [TestMethod]
    public void UnlimitedTaker_IsAuthorizedForTheLpTokenPoolAssets()
    {
        StrandBuilder.Request request = new StrandBuilder.Request { Source = DexSnapshot.UnlimitedTaker, Destination = Bob, Deliver = Lpt, SendMax = Lpt };

        string Authorization(IEnumerable<IssuedCurrency> poolAssets)
        {
            List<DexAccount> accounts = new List<DexAccount>();
            List<DexTrustLine> lines = new List<DexTrustLine>();
            DexSnapshot.AddUnlimitedTaker(request, new List<(string, string, string)>(), poolAssets, accounts, lines);

            DexSnapshot snapshot = LpTokenWorld().Snapshot();
            snapshot = new DexSnapshot
            {
                ParentCloseTime = snapshot.ParentCloseTime,
                ReserveBase = snapshot.ReserveBase,
                ReserveIncrement = snapshot.ReserveIncrement,
                Accounts = snapshot.Accounts.Concat(accounts).ToList(),
                TrustLines = snapshot.TrustLines.Concat(lines).ToList(),
                Offers = snapshot.Offers,
                Pools = snapshot.Pools,
            };
            DexWorld world = new DexWorld(snapshot);
            return world.CheckLpTokenAuthorization(new DexView(world, Fixed), DexSnapshot.UnlimitedTaker, Lpt);
        }

        Assert.IsNull(Authorization(new[] { Usd, Eur }));
        Assert.AreEqual("tecNO_LINE", Authorization(Array.Empty<IssuedCurrency>()), "no line to the pool's EUR");
    }

    /// <summary>
    /// A direct step names its LP token's candidate issuer at both ends; one of them may not exist,
    /// and <c>amm_info</c> by <c>amm_account</c> answers <c>actMalformed</c> for it, which would end
    /// the whole load. The loader reads the account first and asks <c>amm_info</c> only of an AMM.
    /// </summary>
    [TestMethod]
    public async System.Threading.Tasks.Task LpTokenPool_OfMissingOrPlainAccount_IsNotAskedOfAmmInfo()
    {
        AmmInfoNode node = AmmInfoNode.Create(out global::Xrpl.Client.IXrplClient client);

        Assert.IsNull(await DexSnapshot.LpTokenPoolAsync(client, "rMissing", null, default));
        Assert.IsNull(await DexSnapshot.LpTokenPoolAsync(client, Carol, null, default));
        Assert.AreEqual(0, node.AmmInfoCalls, "amm_info is not asked");
    }

    /// <summary>A node knowing one plain account, answering amm_info by amm_account the way rippled 3.5.0 does for a missing one.</summary>
    public class AmmInfoNode : System.Reflection.DispatchProxy
    {
        public int AmmInfoCalls { get; private set; }

        public static AmmInfoNode Create(out global::Xrpl.Client.IXrplClient client)
        {
            client = Create<global::Xrpl.Client.IXrplClient, AmmInfoNode>();
            return (AmmInfoNode)(object)client;
        }

        private static global::Xrpl.Client.Exceptions.RippledException Error(string code) =>
            new global::Xrpl.Client.Exceptions.RippledException(code, new global::Xrpl.Models.Subscriptions.ErrorResponse { Error = code });

        protected override object Invoke(System.Reflection.MethodInfo targetMethod, object[] args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(global::Xrpl.Client.IXrplClient.AccountInfo):
                    global::Xrpl.Models.Methods.AccountInfoRequest request = (global::Xrpl.Models.Methods.AccountInfoRequest)args[0];
                    if (request.Account != Carol)
                        return System.Threading.Tasks.Task.FromException<global::Xrpl.Client.XrplResponse<global::Xrpl.Models.Methods.AccountInfo>>(Error("actNotFound"));

                    global::Xrpl.Models.Methods.AccountInfo info = new global::Xrpl.Models.Methods.AccountInfo
                    {
                        AccountData = new global::Xrpl.Models.Ledger.LOAccountRoot { Account = Carol },
                    };
                    return System.Threading.Tasks.Task.FromResult(new global::Xrpl.Client.XrplResponse<global::Xrpl.Models.Methods.AccountInfo>(info, default, null, null, null, null, false));
                case nameof(global::Xrpl.Client.IXrplClient.AmmInfo):
                    AmmInfoCalls++;
                    return System.Threading.Tasks.Task.FromException<global::Xrpl.Client.XrplResponse<global::Xrpl.Models.Methods.AMMInfoResponse>>(Error("actMalformed"));
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }
}
