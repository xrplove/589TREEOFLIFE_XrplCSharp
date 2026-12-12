using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Xrpl.Amounts;
using Xrpl.Client;
using Xrpl.Models.Common;
using Xrpl.Models.Transactions;
using Xrpl.Wallet;

using static Xrpl.Models.Common.Common;
using static XrplTests.Xrpl.ClientLib.Integration.BookCrossingHarness;

namespace XrplTests.Xrpl.ClientLib.Integration;

/// <summary>
/// The payment-engine fixes rippled 3.5.0 gates on <c>fixCleanup3_5_0</c>, each predicted by
/// <see cref="PaymentFlow"/> or <see cref="OfferCreateCrossing"/> and compared with what the node
/// does: strands ranked again after an unusable tip, an offer a failed crossing drained kept, an
/// overflowing step total, an offer whose fee-adjusted price overflows, <c>OfferCreate</c>'s
/// threshold past the range, and LP tokens held only by accounts authorized for the pool's assets.
/// </summary>
[TestClass]
public class TestIFixCleanup3_5_0Engine
{
    private const string UsdMax = "9999999999999999e80";

    private static IXrplClient client;
    private static BookCrossingHarness dex;
    private static readonly TestNodeType nodeType = IntegrationTestConfig.CurrentNodeType;

    [ClassInitialize]
    public static async Task ClassInitializeAsync(TestContext testContext)
    {
        client = await IntegrationTestConfig.CreateClientAsync(nodeType);
        // A standalone stand runs MPTokensV2 as a [features] preset that `feature` reports as
        // disabled; the passive offer's remainder is not placed under it.
        dex = new BookCrossingHarness(client, nodeType) { AdjustRules = rules => IntegrationTestConfig.IsStandalone(nodeType) ? rules.WithMPTokensV2() : rules };
    }

    [ClassCleanup]
    public static void ClassCleanup() => client?.Dispose();

    private static OfferCreate Offer(XrplWallet taker, XrplAmount takerPays, XrplAmount takerGets, OfferCreateFlags flags = 0) => new OfferCreate
    {
        Account = taker.ClassicAddress,
        TakerPays = takerPays.ToCurrency(),
        TakerGets = takerGets.ToCurrency(),
        Flags = flags == 0 ? null : flags,
    };

    private static Payment Pay(XrplWallet from, XrplWallet to, XrplAmount amount, XrplAmount sendMax, PaymentFlags flags = 0, bool throughXrp = false) => new Payment
    {
        Account = from.ClassicAddress,
        Destination = to.ClassicAddress,
        Amount = amount.ToCurrency(),
        SendMax = sendMax.ToCurrency(),
        Flags = flags == 0 ? null : flags,
        Paths = throughXrp ? new List<List<PathStep>> { new List<PathStep> { new PathStep { CurrencyCode = "XRP" } } } : null,
    };

    [TestMethod]
    public async Task StrandRankedByUnusableTip_IsRankedAgain()
    {
        // The direct book's tip is carol's offer at 1 USD per EUR, unfunded once she pays her EUR
        // back; dan's at 2 is behind it, and the path through XRP gives 1.5.
        XrplWallet[] w = await dex.Wallets(8);
        XrplWallet gw = w[0], gw2 = w[1], alice = w[2], bob = w[3], carol = w[4], dan = w[5], erin = w[6], frank = w[7];
        IssuedCurrency usd = Iou("USD", gw), eur = Iou("EUR", gw2);
        await Task.WhenAll(dex.Issuer(gw), dex.Issuer(gw2));
        await dex.Trusts((alice, usd), (bob, eur), (carol, eur), (carol, usd), (dan, eur), (dan, usd), (erin, usd), (frank, eur));
        await dex.Pays((gw, alice, Amount(usd, "100")), (gw2, carol, Amount(eur, "1")), (gw2, dan, Amount(eur, "10")), (gw2, frank, Amount(eur, "10")));
        await Task.WhenAll(
            dex.Offer(carol, Amount(eur, "1"), Amount(usd, "1")),
            dex.Offer(dan, Amount(eur, "1"), Amount(usd, "2")),
            dex.Offer(erin, Drops(10_000_000), Amount(usd, "15")),
            dex.Offer(frank, Amount(eur, "10"), Drops(10_000_000)));
        await dex.Pay(carol, gw2.ClassicAddress, Amount(eur, "1"));

        PaymentFlowResult paid = await dex.PayAndCompare(alice, Pay(alice, bob, Amount(eur, "1"), Amount(usd, "10"), throughXrp: true));
        Assert.AreEqual("tesSUCCESS", paid.EngineResult);
        Assert.IsTrue(paid.Passes.Any(p => p.Outcome == FlowPassOutcome.Reranked), "the strands were ranked again");
    }

    [TestMethod]
    public async Task OfferDrainedByAPriorPass_SurvivesAFailedCrossing()
    {
        // carol's USD/EUR offer spends all her EUR; the pass through XRP then finds her XRP/EUR
        // offer unfunded, and the fill-or-kill offer falls short. The node keeps that offer.
        XrplWallet[] w = await dex.Wallets(5);
        XrplWallet gw = w[0], gw2 = w[1], alice = w[2], carol = w[3], dan = w[4];
        IssuedCurrency usd = Iou("USD", gw), eur = Iou("EUR", gw2);
        await Task.WhenAll(dex.Issuer(gw), dex.Issuer(gw2));
        await dex.Trusts((alice, usd), (alice, eur), (carol, eur), (carol, usd), (dan, usd));
        await dex.Pays((gw, alice, Amount(usd, "100")), (gw2, carol, Amount(eur, "10")));
        await dex.Offer(carol, Amount(eur, "10"), Amount(usd, "10"));
        await dex.Offer(carol, Amount(eur, "10"), Drops(10_000_000));
        await dex.Offer(dan, Drops(10_000_000), Amount(usd, "20"));

        OfferCrossingResult killed = await dex.CrossAndCompare(alice, Offer(alice, Amount(eur, "15"), Amount(usd, "100"), OfferCreateFlags.tfFillOrKill));
        Assert.AreEqual("tecKILLED", killed.EngineResult);
        Assert.IsFalse(killed.Offers.Any(o => o.Reason == OfferRemovalReason.Unfunded), "the drained offer stays");
    }

    [TestMethod]
    public async Task BookStepInputSumOverflow_FailsTheStrand()
    {
        // FlowMPT_test::testStepInputSumOverflow: two offers at 6e95 USD each fit, their sum does not.
        XrplWallet[] w = await dex.Wallets(8);
        XrplWallet gw = w[0], gw2 = w[1], alice = w[2], bob = w[3], carol = w[4], dan = w[5], small1 = w[6], small2 = w[7];
        IssuedCurrency usd = Iou("USD", gw), eur = Iou("EUR", gw2);
        await Task.WhenAll(dex.Issuer(gw), dex.Issuer(gw2));
        await Task.WhenAll(
            dex.Trust(alice, usd, UsdMax),
            dex.Trust(bob, eur),
            dex.Trust(carol, eur),
            dex.Trust(dan, eur),
            dex.Trust(small1, eur),
            dex.Trust(small2, eur));
        await dex.Pays(
            (gw, alice, Amount(usd, UsdMax)),
            (gw2, carol, Amount(eur, "100")),
            (gw2, dan, Amount(eur, "100")),
            (gw2, small1, Amount(eur, "5")),
            (gw2, small2, Amount(eur, "5")));
        await Task.WhenAll(
            dex.Offer(carol, Amount(eur, "100"), Amount(usd, "6e95")),
            dex.Offer(dan, Amount(eur, "100"), Amount(usd, "6e95")),
            dex.Offer(small1, Amount(eur, "5"), Amount(usd, "3e94")),
            dex.Offer(small2, Amount(eur, "5"), Amount(usd, "3e94")));

        PaymentFlowResult paid = await dex.PayAndCompare(
            alice, Pay(alice, bob, Amount(eur, "1000"), Amount(usd, UsdMax), PaymentFlags.tfPartialPayment));
        Assert.AreEqual("tecPATH_DRY", paid.EngineResult);
    }

    [TestMethod]
    public async Task OverflowingFeeAdjustedTip_IsLeftOutOfTheRanking()
    {
        // carol asks 9e95 USD for 1 EUR on a USD charging 25%: the fee-adjusted price overflows,
        // and the payment goes through XRP.
        XrplWallet[] w = await dex.Wallets(7);
        XrplWallet gw = w[0], gw2 = w[1], alice = w[2], bob = w[3], carol = w[4], dan = w[5], erin = w[6];
        IssuedCurrency usd = Iou("USD", gw), eur = Iou("EUR", gw2);
        await Task.WhenAll(dex.Issuer(gw, transferRate: 1_250_000_000), dex.Issuer(gw2));
        await dex.Trusts((alice, usd), (bob, eur), (carol, eur), (dan, usd), (erin, eur));
        await dex.Pays((gw, alice, Amount(usd, "1000")), (gw2, carol, Amount(eur, "10")), (gw2, erin, Amount(eur, "100")));
        await Task.WhenAll(
            dex.Offer(carol, Amount(eur, "1"), Amount(usd, "9e95")),
            dex.Offer(dan, Drops(10_000_000), Amount(usd, "10")),
            dex.Offer(erin, Amount(eur, "10"), Drops(10_000_000)));

        PaymentFlowResult paid = await dex.PayAndCompare(alice, Pay(alice, bob, Amount(eur, "1"), Amount(usd, "100"), throughXrp: true));
        Assert.AreEqual("tesSUCCESS", paid.EngineResult);
    }

    [TestMethod]
    public async Task OfferCreate_GrossedUpInputOverflow_KeepsTheThreshold()
    {
        // alice gives 9e95 USD of an issuer charging 25%: grossed up, not representable.
        XrplWallet[] w = await dex.Wallets(4);
        XrplWallet gw = w[0], gw2 = w[1], alice = w[2], dan = w[3];
        IssuedCurrency usd = Iou("USD", gw), eur = Iou("EUR", gw2);
        await Task.WhenAll(dex.Issuer(gw, transferRate: 1_250_000_000), dex.Issuer(gw2));
        await dex.Trusts((alice, usd), (alice, eur), (dan, usd), (dan, eur));
        await dex.Pays((gw, alice, Amount(usd, "100")), (gw2, dan, Amount(eur, "10")));
        await dex.Offer(dan, Amount(eur, "1"), Amount(usd, "2"));

        OfferCrossingResult crossed = await dex.CrossAndCompare(alice, Offer(alice, Amount(eur, "1"), Amount(usd, "9e95")));
        Assert.AreEqual("tesSUCCESS", crossed.EngineResult);
        Assert.AreNotEqual(0, crossed.Fills.Count);
    }

    [TestMethod]
    public async Task OfferCreate_PassiveWithUnrepresentablePrice_CrossesNothing()
    {
        // alice's price is too small to represent, so her threshold is zero; passive, it stays zero.
        XrplWallet[] w = await dex.Wallets(4);
        XrplWallet gw = w[0], gw2 = w[1], alice = w[2], dan = w[3];
        IssuedCurrency usd = Iou("USD", gw), eur = Iou("EUR", gw2);
        await Task.WhenAll(dex.Issuer(gw), dex.Issuer(gw2));
        await dex.Trusts((alice, usd), (alice, eur), (dan, usd), (dan, eur));
        await dex.Pays((gw, alice, Amount(usd, "100")), (gw2, dan, Amount(eur, "10")));
        await dex.Offer(dan, Amount(eur, "1e-75"), Amount(usd, "1e-70"));

        // Nothing is crossed, and under MPTokensV2 a remainder whose quality is not representable
        // is not placed: tecKILLED.
        OfferCrossingResult placed = await dex.CrossAndCompare(alice, Offer(alice, Amount(eur, "9e90"), Amount(usd, "1e-15"), OfferCreateFlags.tfPassive));
        Assert.AreEqual("tecKILLED", placed.EngineResult);
        Assert.AreEqual(0, placed.Fills.Count, "nothing is crossed");
    }

    /// <summary>
    /// A USD/EUR pool alice created, where gw2's EUR requires authorization; alice is authorized.
    /// </summary>
    private static async Task<(XrplWallet Gw2, XrplWallet Alice, IssuedCurrency Eur, IssuedCurrency Lpt)> RequireAuthPool(XrplWallet gw, XrplWallet gw2, XrplWallet alice)
    {
        IssuedCurrency usd = Iou("USD", gw), eur = Iou("EUR", gw2);
        await Task.WhenAll(dex.Issuer(gw), dex.Issuer(gw2));
        await dex.SetFlag(gw2, AccountSetAsfFlags.asfRequireAuth);
        await dex.TrustWith(gw2, Iou("EUR", alice), "0", TrustSetFlags.tfSetfAuth);
        await dex.Trusts((alice, usd), (alice, eur));
        await dex.Pays((gw, alice, Amount(usd, "1000")), (gw2, alice, Amount(eur, "1000")));
        await dex.CreateAmm(alice, Amount(usd, "100"), Amount(eur, "100"), 0);
        return (gw2, alice, eur, await dex.LpToken(usd, eur));
    }

    [TestMethod]
    public async Task OfferCreate_AskingForAnLpTokenWithoutAuthorization_IsRefused()
    {
        XrplWallet[] w = await dex.Wallets(4);
        XrplWallet gw = w[0], gw2 = w[1], alice = w[2], bob = w[3];
        (_, _, IssuedCurrency eur, IssuedCurrency lpt) = await RequireAuthPool(gw, gw2, alice);
        await dex.Trust(bob, lpt);

        // bob has no EUR line: he may not acquire the LP token.
        OfferCrossingResult refused = await dex.CrossAndCompare(bob, Offer(bob, Amount(lpt, "1"), Drops(1_000_000)));
        Assert.AreEqual("tecNO_LINE", refused.EngineResult);

        // Authorized for EUR, he may.
        await dex.TrustWith(gw2, Iou("EUR", bob), "0", TrustSetFlags.tfSetfAuth);
        await dex.Trust(bob, eur);
        OfferCrossingResult placed = await dex.CrossAndCompare(bob, Offer(bob, Amount(lpt, "1"), Drops(1_000_000)));
        Assert.AreEqual("tesSUCCESS", placed.EngineResult);
    }

    [TestMethod]
    public async Task LpTokenOffer_OfUnauthorizedOwner_IsRemoved()
    {
        // carol holds LP tokens and offers them, then deletes her empty EUR line: the node removes
        // her offer instead of crossing it.
        XrplWallet[] w = await dex.Wallets(5);
        XrplWallet gw = w[0], gw2 = w[1], alice = w[2], bob = w[3], carol = w[4];
        (_, _, IssuedCurrency eur, IssuedCurrency lpt) = await RequireAuthPool(gw, gw2, alice);
        foreach (XrplWallet holder in new[] { bob, carol })
        {
            await dex.TrustWith(gw2, Iou("EUR", holder), "0", TrustSetFlags.tfSetfAuth);
            await dex.Trusts((holder, eur), (holder, lpt));
        }

        await dex.Pay(alice, carol.ClassicAddress, Amount(lpt, "10"));
        await dex.Offer(carol, Amount(lpt, "10"), Drops(10_000_000));
        await dex.Trust(carol, eur, "0");

        OfferCrossingResult crossed = await dex.CrossAndCompare(bob, Offer(bob, Amount(lpt, "5"), Drops(5_000_000)));
        Assert.AreEqual("tesSUCCESS", crossed.EngineResult);
        Assert.AreEqual(0, crossed.Fills.Count, "carol's offer is removed, not crossed");
        Assert.IsTrue(crossed.Offers.Any(o => o.Reason == OfferRemovalReason.Unauthorized));
    }
}
