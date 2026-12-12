using System;
using System.Collections.Generic;

using Xrpl.BinaryCodec.Numbers;
using Xrpl.Sugar;

using static Xrpl.Models.Common.Common;

namespace Xrpl.Amounts
{
    /// <summary>
    /// rippled's <c>BookStep</c>: one order book walked the way the payment engine walks it - the
    /// AMM pool first, then the order book's offers of one quality per pass, each funded,
    /// fee-adjusted and cut to what the strand still needs, and the stale ones on the way removed.
    /// Offer crossing (<c>BookOfferCrossingStep</c>) has the owner pay the transfer fee on what it
    /// gives and prunes by the taker's price; a payment (<c>BookPaymentStep</c>) leaves the fee to
    /// the next step and takes any quality. A book in a permissioned domain holds the domain's
    /// offers, hybrid ones included, and no AMM pool.
    /// </summary>
    internal sealed class BookCrossingStep : FlowStep
    {
        private const int MaxOffersToConsume = 1000;

        private readonly IssuedCurrency _in;
        private readonly IssuedCurrency _out;
        private readonly string _domain;
        private readonly string _strandSource;
        private readonly string _strandDestination;
        private readonly IssuedCurrency _strandDeliver;
        private readonly FlowStep _previous;
        private readonly bool _defaultPath;
        private readonly bool _offerCrossing;
        private readonly XrplQuality _qualityThreshold;
        private readonly AmmBookLiquidity _amm;
        private readonly AmmFlowContext _ammContext;
        private (XrplAmount In, XrplAmount Out)? _cache;
        private bool _inactive;
        private int _offersUsed;

        internal BookCrossingStep(StrandContext context, IssuedCurrency @in, IssuedCurrency @out)
        {
            _in = @in;
            _out = @out;
            _domain = BookKey.DomainKey(context.DomainId);
            _strandSource = context.StrandSource;
            _strandDestination = context.StrandDestination;
            _strandDeliver = context.StrandDeliver;
            _previous = context.PreviousStep;
            _defaultPath = context.IsDefaultPath;
            _offerCrossing = context.OfferCrossing;
            if (_offerCrossing)
                _qualityThreshold = context.LimitQuality ?? throw new FlowFailedException("tefINTERNAL", "Offer requires quality.");

            _ammContext = context.AmmContext;
            DexAmmPool pool = context.View.World.Pool(@in, @out);
            if (pool != null)
                _amm = new AmmBookLiquidity(context.View, pool, @in, @out, context.AmmContext);
        }

        internal override XrplAmount? CachedIn => _cache is { } cache ? StepMath.Typed(cache.In) : null;

        internal override XrplAmount? CachedOut => _cache is { } cache ? StepMath.Typed(cache.Out) : null;

        internal override (IssuedCurrency In, IssuedCurrency Out)? BookStepBook => (_in, _out);

        internal override int OffersUsed => _offersUsed;

        internal override bool Inactive => _inactive;

        /// <summary>The offer owner pays the transfer fee when offer crossing, so the step issues; a payment's step redeems.</summary>
        internal override DebtDirection DebtDirection(DexView sb, StrandDirection direction) =>
            _offerCrossing ? Amounts.DebtDirection.Issues : Amounts.DebtDirection.Redeems;

        // ---- quality estimates ----

        internal override (XrplQuality? Quality, DebtDirection Direction) QualityUpperBound(DexView view, DebtDirection previous)
        {
            DebtDirection direction = DebtDirection(view, StrandDirection.Forward);
            object tip = Tip(view);
            if (tip == null)
                return (null, direction);

            return tip is AmmBookOffer amm
                ? (AdjustedTipQuality(view, amm.Quality, previous, isAmm: true), direction)
                : (AdjustedTipQuality(view, (XrplQuality)tip, previous, isAmm: false), direction);
        }

        internal override (QualityFunction Function, DebtDirection Direction) GetQualityFunc(DexView view, DebtDirection previous)
        {
            DebtDirection direction = DebtDirection(view, StrandDirection.Forward);
            object tip = Tip(view);
            if (tip == null)
                return (null, direction);

            NumberContext c = view.Rules.Context;
            if (tip is AmmBookOffer amm)
            {
                QualityFunction curve = amm.QualityFunction(view.Rules);
                if (curve.IsConst)
                    return (ClobLike(AdjustedTipQuality(view, curve.Quality.Value, previous, isAmm: false), c), direction);

                XrplQuality one = new XrplQuality(QualityOneEncoded);
                if (AdjustedTipQuality(view, one, previous, isAmm: true) is not { } fees)
                    return (null, direction);
                if (fees == one)
                    return (curve, direction);

                QualityFunction combined = QualityFunction.ClobLike(fees, c);
                combined.Combine(curve, c);
                return (combined, direction);
            }

            return (ClobLike(AdjustedTipQuality(view, (XrplQuality)tip, previous, isAmm: false), c), direction);
        }

        private static QualityFunction ClobLike(XrplQuality? quality, NumberContext c) =>
            quality is { } q ? QualityFunction.ClobLike(q, c) : null;

        /// <summary>
        /// <c>adjustedTipQuality</c>: the tip's quality with the transfer fees, or <see langword="null"/>
        /// under <c>fixCleanup3_5_0</c> when that is not representable - an offer priced at the edge
        /// of the range on a book whose input issuer charges a fee - so the strand is not ranked on
        /// it. Before the amendment the overflow fails the transaction with <c>tecINTERNAL</c>.
        /// </summary>
        private XrplQuality? AdjustedTipQuality(DexView view, XrplQuality offerQuality, DebtDirection previous, bool isAmm)
        {
            try
            {
                return AdjustQualityWithFees(view, offerQuality, previous, isAmm);
            }
            catch (OverflowException) when (view.Rules.FixCleanup3_5_0)
            {
                return null;
            }
        }

        /// <summary>
        /// <c>tip</c>: the order book's best quality, or the pool's offer when it is strictly
        /// better. Unfunded and expired offers count here; only the walk removes them.
        /// </summary>
        private object Tip(DexView view)
        {
            XrplQuality? book = null;
            foreach (DexOffer offer in Offers(view.World))
            {
                if (!view.Offer(offer.Index).Deleted)
                {
                    book = offer.Quality;
                    break;
                }
            }

            if (book == null && IsPartial(view.World))
                view.World.ReachedPartialBook = true;

            XrplQuality? threshold = view.Rules.FixAMMv1_1 && book is { } lob ? QualityThresholdForAmm(lob) : null;
            AmmBookOffer amm = AmmOffer(view, threshold);
            if (amm != null && (book == null || amm.Quality > book.Value))
                return amm;

            return book;
        }

        private IReadOnlyList<DexOffer> Offers(DexWorld world) => world.Book(_in, _out, _domain);

        private bool IsPartial(DexWorld world) => world.PartialBooks.Contains(BookKey.Of(_in, _out, _domain));

        /// <summary><c>getAMMOffer</c>: none for a domain book, which the pool does not serve, under <c>fixCleanup3_3_0</c>.</summary>
        private AmmBookOffer AmmOffer(DexView view, XrplQuality? threshold)
        {
            if (_domain.Length != 0 && view.Rules.FixCleanup3_3_0)
                return null;

            return _amm?.GetOffer(view, threshold);
        }

        /// <summary>
        /// <c>adjustQualityWithFees</c>. A payment composes the input's transfer fee, charged when
        /// the previous step redeems, with the offer's quality. Offer crossing leaves the quality
        /// alone, except for a single-path AMM offer under <c>fixAMMv1_1</c>.
        /// </summary>
        private XrplQuality AdjustQualityWithFees(DexView view, XrplQuality offerQuality, DebtDirection previous, bool isAmm)
        {
            if (_offerCrossing && (!view.Rules.FixAMMv1_1 || !isAmm || (_amm != null && _amm.MultiPath)))
                return offerQuality;

            uint rateIn = previous == Amounts.DebtDirection.Redeems ? Rate(view, _in) : OfferCrossing.QualityOne;

            // A payment's offer owner does not pay the fee on what it gives, and a pool never does.
            return Composed(QualityOfRates(rateIn, OfferCrossing.QualityOne, view.Rules), offerQuality, view.Rules);
        }

        /// <summary>
        /// <c>BookStep::rate</c>: an issued currency's transfer rate, none for XRP or when its issuer
        /// is the strand's destination; an MPT's, none only when it is what the strand delivers to
        /// its own issuer.
        /// </summary>
        private uint Rate(DexView view, IssuedCurrency asset)
        {
            if (!DexAssets.IsMpt(asset))
                return view.Rate(asset, _strandDestination);

            if (XrplAmount.SameAsset(asset, _strandDeliver) &&
                string.Equals(DexAssets.MptIssuer(asset.MptIssuanceId), _strandDestination, StringComparison.Ordinal))
            {
                return OfferCrossing.QualityOne;
            }

            return view.World.MptTransferRate(asset);
        }

        /// <summary>
        /// <c>checkMPTDEX</c>: both sides may trade, and an MPT the owner receives from a holder,
        /// or gives to anyone but its issuer, may be transferred.
        /// </summary>
        private bool CheckMptDex(DexView view, string owner)
        {
            if (view.CanTrade(_in) != null || view.CanTrade(_out) != null)
                return false;

            if (DexAssets.IsMpt(_in) && _previous != null &&
                !string.Equals(DexAssets.MptIssuer(_in.MptIssuanceId), owner, StringComparison.Ordinal) &&
                !_previous.IsBookStep && view.CanTransfer(_in, owner, owner) != null)
            {
                return false;
            }

            if (DexAssets.IsMpt(_out))
            {
                string issuer = DexAssets.MptIssuer(_out.MptIssuanceId);
                if (XrplAmount.SameAsset(_strandDeliver, _out) && string.Equals(_strandDestination, issuer, StringComparison.Ordinal))
                    return true;
                if (string.Equals(issuer, owner, StringComparison.Ordinal))
                    return true;

                return view.CanTransfer(_out, owner, owner) == null;
            }

            return true;
        }

        /// <summary><c>composedQuality</c>: the product of two rates, rounded up.</summary>
        internal static XrplQuality Composed(XrplQuality left, XrplQuality right, LedgerRules rules)
        {
            XrplAmount rate = XrplAmountMath.MulRound(left.RateAmount, right.RateAmount, null, roundUp: true, rules);
            ulong exponent = (ulong)(rate.StExponent + 100);
            return new XrplQuality((exponent << 56) | rate.StMantissa);
        }

        /// <summary>
        /// <c>qualityThreshold</c>: on a single path, an order book worse than the taker's limit
        /// does not size the pool's offer - the offer is sized to the limit instead.
        /// </summary>
        private XrplQuality? QualityThresholdForAmm(XrplQuality lobQuality)
        {
            if (_offerCrossing && _amm != null && !_amm.MultiPath && _qualityThreshold > lobQuality)
                return null;

            return lobQuality;
        }

        // ---- the walk ----

        private delegate bool OfferCallback(
            FlowOffer offer,
            (XrplAmount In, XrplAmount Out) offerAmount,
            (XrplAmount In, XrplAmount Out) stepAmount,
            XrplAmount ownerGives,
            uint rateIn,
            uint rateOut);

        /// <summary><c>forEachOffer</c>: the pool, then the order book's offers, one quality at most.</summary>
        private (OfferRemovals ToRemove, int Count) ForEachOffer(DexView sb, DexView afView, DebtDirection previous, OfferCallback callback)
        {
            LedgerRules rules = sb.Rules;
            uint rateIn = previous == Amounts.DebtDirection.Redeems ? Rate(sb, _in) : OfferCrossing.QualityOne;
            uint rateOut = _offerCrossing ? Rate(sb, _out) : OfferCrossing.QualityOne;

            OfferStream offers = new OfferStream(sb, afView, Offers(sb.World), MaxOffersToConsume, _domain, IsPartial(sb.World))
            {
                LpTokenIn = rules.FixCleanup3_5_0 ? sb.World.LpTokenPoolAssets(_in) : null,
                LpTokenOut = rules.FixCleanup3_5_0 ? sb.World.LpTokenPoolAssets(_out) : null,
            };

            // With more than one strand the strands were ranked by the raw book tip, which the
            // stream reads too. Under fixCleanup3_5_0, when the offers at that tip are unusable the
            // step fills nothing in a worse directory: the flow removes them and ranks the strands
            // again, so each pass fills at the quality its ranking saw. A single strand is not ranked.
            bool strandsRanked = _ammContext?.MultiPath == true && rules.FixCleanup3_5_0;
            bool offerAttempted = false;
            XrplQuality? offerQuality = null;

            // The quality of the first offer seen, which the strand was ranked by; offerQuality
            // moves past it only after a removal.
            XrplQuality? rankedQuality = null;

            bool ExecOffer(FlowOffer offer)
            {
                if (offerQuality == null)
                {
                    offerQuality = offer.Quality;
                    rankedQuality ??= offerQuality;
                }
                else if (offerQuality.Value != offer.Quality)
                {
                    return false;
                }

                // An offer of the taker's own at or better than its price is deleted, not crossed.
                if (_offerCrossing && _defaultPath && offer.Quality >= _qualityThreshold &&
                    string.Equals(_strandSource, offer.Owner, StringComparison.Ordinal) &&
                    string.Equals(_strandDestination, offer.Owner, StringComparison.Ordinal))
                {
                    if (offer.Key != null)
                        offers.PermanentlyRemove(offer.Key, OfferRemovalReason.SelfCrossed);
                    if (!offerAttempted)
                        offerQuality = null;
                    return true;
                }

                void RemoveOffer(OfferRemovalReason reason)
                {
                    if (offer.Key != null)
                        offers.PermanentlyRemove(offer.Key, reason);
                    if (!offerAttempted)
                        offerQuality = null;
                }

                // An owner the issuer has not authorized to hold what it buys loses the offer, as
                // does one whose MPT may not trade or move. A missing MPToken is created later.
                DexView authView = rules.MPTokensV2 ? sb : afView;
                if (authView.RequireAuth(offer.Owner, _in, MptAuth.Weak) != null || !CheckMptDex(sb, offer.Owner))
                {
                    RemoveOffer(OfferRemovalReason.Unauthorized);
                    return true;
                }

                if (_offerCrossing && _defaultPath && !(offer.Quality >= _qualityThreshold))
                    return false;

                // Offer crossing does not charge the taker a fee to pay itself.
                string sourceAccount = _previous?.DirectStepSourceAccount;
                uint offerRateIn = _offerCrossing && string.Equals(offer.Owner, sourceAccount, StringComparison.Ordinal)
                    ? OfferCrossing.QualityOne
                    : rateIn;
                uint offerRateOut = _offerCrossing && _previous != null && _previous.IsBookStep &&
                                    string.Equals(offer.Owner, _strandDestination, StringComparison.Ordinal)
                    ? OfferCrossing.QualityOne
                    : rateOut;
                (offerRateIn, offerRateOut) = offer.AdjustRates(offerRateIn, offerRateOut);

                // Once the callback runs, an overflow may leave its totals changed, so the offer
                // is no longer removed for it under fixCleanup3_5_0 and the overflow goes on.
                bool callbackEntered = false;
                try
                {
                    (XrplAmount In, XrplAmount Out) offerAmount = (offer.In, offer.Out);
                    XrplAmount stepIn = OfferCrossing.MulRatio(offerAmount.In, offerRateIn, OfferCrossing.QualityOne, roundUp: true, rules);
                    XrplAmount stepOut = offerAmount.Out;
                    XrplAmount ownerGives = OfferCrossing.MulRatio(offerAmount.Out, offerRateOut, OfferCrossing.QualityOne, roundUp: offerAmount.Out.Kind == AmountKind.Mpt, rules);

                    XrplAmount funds = offer.IsFunded ? ownerGives : offers.OwnerFunds.Value;
                    if (funds < ownerGives)
                    {
                        ownerGives = funds;
                        stepOut = OfferCrossing.MulRatio(ownerGives, OfferCrossing.QualityOne, offerRateOut, roundUp: false, rules);

                        // Rounded down, strictly, so what is left of the offer is no worse than its page.
                        offerAmount = offer.LimitOut(offerAmount, stepOut, roundUp: false, rules);
                        stepIn = OfferCrossing.MulRatio(offerAmount.In, offerRateIn, OfferCrossing.QualityOne, roundUp: true, rules);
                    }

                    // An issuer paying in its own MPT at the start of the strand issues it: no more
                    // than it may still issue, or OutstandingAmount would overflow.
                    (XrplAmount In, XrplAmount Out) stepAmount = (stepIn, stepOut);
                    if (DexAssets.IsMpt(_in) && _previous == null &&
                        !string.Equals(offer.Owner, DexAssets.MptIssuer(_in.MptIssuanceId), StringComparison.Ordinal))
                    {
                        XrplAmount available = sb.AccountHoldsMpt(
                            DexAssets.MptIssuer(_in.MptIssuanceId), _in, zeroIfFrozen: false, zeroIfUnauthorized: false, fullBalance: true);
                        if (stepAmount.In > available)
                            LimitStepIn(offer, ref offerAmount, ref stepAmount, ref ownerGives, offerRateIn, offerRateOut, available, rules);
                    }

                    // A ranked strand fills only at the quality it was ranked by: this offer is usable
                    // but behind removed ones in a worse directory, so it waits for the next pass. With
                    // nothing removed a new pass would change nothing, so the fill goes ahead.
                    if (strandsRanked && offerQuality.Value != rankedQuality.Value && offers.ToRemove.Count > 0)
                        return false;

                    offerAttempted = true;
                    callbackEntered = true;
                    return callback(offer, offerAmount, stepAmount, ownerGives, offerRateIn, offerRateOut);
                }
                catch (OverflowException) when (rules.MPTokensV2 || (!callbackEntered && rules.FixCleanup3_5_0))
                {
                    // A crafted offer overflows with the transfer fees or the crossing limits: an
                    // MPT one near the 63-bit limit, or an issued-currency one priced at the edge of
                    // the range on a book whose input issuer charges a fee. It is removed rather
                    // than left to fail every crossing with tecINTERNAL.
                    RemoveOffer(OfferRemovalReason.Overflow);
                    return true;
                }
            }

            bool TryAmm(XrplQuality? lobQuality)
            {
                // The pool does not serve a domain book.
                if (_domain.Length != 0)
                    return true;

                XrplQuality? threshold = rules.FixAMMv1_1 && lobQuality is { } lob ? QualityThresholdForAmm(lob) : lobQuality;
                AmmBookOffer amm = AmmOffer(sb, threshold);
                return amm == null || ExecOffer(amm);
            }

            if (offers.Step())
            {
                // The stream removed the tip offers it stepped over and the first usable one is in a
                // worse directory than the raw tip the strand was ranked by: only the pool fills, at
                // the ranked quality, and the book waits for the next pass. An entry stepped over
                // without removal would be at the tip again, so that case fills as before.
                XrplQuality? rawTip = offers.RawTipQuality;
                bool staleTip = strandsRanked && offers.ToRemove.Count > 0 && rawTip is { } raw && raw != offers.Tip.Quality;
                if (staleTip)
                {
                    TryAmm(rawTip);
                }
                else if (TryAmm(offers.Tip.Quality))
                {
                    do
                    {
                        if (!ExecOffer(offers.Tip))
                            break;
                    }
                    while (offers.Step());
                }
            }
            else
            {
                // The pool may fill with no offer left; if the stream removed every offer it stepped
                // over, the strand was ranked by the raw tip and the pool fills at that quality.
                bool rankedTipRemoved = strandsRanked && offers.ToRemove.Count > 0;
                TryAmm(rankedTipRemoved ? offers.RawTipQuality : null);
            }

            return (offers.ToRemove, offers.Count);
        }

        /// <summary><c>limitStepIn</c>: the step cut to take at most <paramref name="limit"/>.</summary>
        private static void LimitStepIn(
            FlowOffer offer,
            ref (XrplAmount In, XrplAmount Out) offerAmount,
            ref (XrplAmount In, XrplAmount Out) stepAmount,
            ref XrplAmount ownerGives,
            uint rateIn,
            uint rateOut,
            XrplAmount limit,
            LedgerRules rules)
        {
            if (!(limit < stepAmount.In))
                return;

            stepAmount.In = limit;
            XrplAmount inLimit = OfferCrossing.MulRatio(stepAmount.In, OfferCrossing.QualityOne, rateIn, roundUp: false, rules);
            offerAmount = offer.LimitIn(offerAmount, inLimit, roundUp: false, rules);
            stepAmount.Out = offerAmount.Out;
            ownerGives = OfferCrossing.MulRatio(offerAmount.Out, rateOut, OfferCrossing.QualityOne, roundUp: offerAmount.Out.Kind == AmountKind.Mpt, rules);
        }

        /// <summary><c>limitStepOut</c>: the step cut to give at most <paramref name="limit"/>.</summary>
        private static void LimitStepOut(
            FlowOffer offer,
            ref (XrplAmount In, XrplAmount Out) offerAmount,
            ref (XrplAmount In, XrplAmount Out) stepAmount,
            ref XrplAmount ownerGives,
            uint rateIn,
            uint rateOut,
            XrplAmount limit,
            LedgerRules rules)
        {
            if (!(limit < stepAmount.Out))
                return;

            stepAmount.Out = limit;
            ownerGives = OfferCrossing.MulRatio(stepAmount.Out, rateOut, OfferCrossing.QualityOne, roundUp: limit.Kind == AmountKind.Mpt, rules);
            offerAmount = offer.LimitOut(offerAmount, stepAmount.Out, roundUp: true, rules);
            stepAmount.In = OfferCrossing.MulRatio(offerAmount.In, rateIn, OfferCrossing.QualityOne, roundUp: true, rules);
        }

        /// <summary><c>consumeOffer</c>: the owner is paid, pays, and the offer shrinks.</summary>
        private void ConsumeOffer(
            DexView sb,
            FlowOffer offer,
            (XrplAmount In, XrplAmount Out) offerAmount,
            XrplAmount ownerGives)
        {
            if (!offer.CheckInvariant(offerAmount.In, offerAmount.Out, sb.Rules))
                throw new FlowFailedException("tecINVARIANT_FAILED", "AMM pool product invariant failed.");

            // An owner paid in an MPT needs an MPToken to receive it.
            if (DexAssets.IsMpt(_in))
                sb.CreateMpToken(offer.Owner, _in);

            sb.Send(DexAssets.Issuer(_in), offer.Owner, offerAmount.In);
            string outIssuer = DexAssets.Issuer(_out);
            sb.Send(offer.Owner, outIssuer, ownerGives);

            // An issuer's own offer gives MPT it issues: what it may still give shrinks by as much.
            if (DexAssets.IsMpt(_out) && string.Equals(offer.Owner, outIssuer, StringComparison.Ordinal) && !offerAmount.Out.IsZero)
                sb.IssuerSelfDebit(_out, offerAmount.Out);

            offer.Consume(sb, offerAmount.In, offerAmount.Out);
            sb.RecordFill(new FillRecord
            {
                Step = Position,
                OfferIndex = offer.Key,
                Owner = offer.Owner,
                IsPool = offer.IsAmm,
                In = offerAmount.In.WithAsset(_in),
                Out = offerAmount.Out.WithAsset(_out),
                Quality = offer.Quality,
            });
        }

        private static string IssuerOf(IssuedCurrency asset) =>
            XrplAmount.KindOf(asset) == AmountKind.Xrp ? string.Empty : asset.Issuer;

        internal override (XrplAmount In, XrplAmount Out) Rev(DexView sb, DexView afView, OfferRemovals offersToRemove, XrplAmount @out)
        {
            @out = @out.WithAsset(_out);
            _cache = null;
            LedgerRules rules = sb.Rules;
            XrplAmount resultIn = XrplAmount.Zero(_in);
            XrplAmount resultOut = XrplAmount.Zero(_out);
            XrplAmount remainingOut = @out;
            List<XrplAmount> savedIns = new List<XrplAmount>();
            List<XrplAmount> savedOuts = new List<XrplAmount>();

            bool EachOffer(
                FlowOffer offer,
                (XrplAmount In, XrplAmount Out) offerAmount,
                (XrplAmount In, XrplAmount Out) stepAmount,
                XrplAmount ownerGives,
                uint rateIn,
                uint rateOut)
            {
                if (StepMath.IsNotPositive(remainingOut))
                    return false;

                if (stepAmount.Out <= remainingOut)
                {
                    savedIns.Add(stepAmount.In);
                    savedOuts.Add(stepAmount.Out);
                    resultIn = StepMath.Sum(savedIns, _in, rules);
                    resultOut = StepMath.Sum(savedOuts, _out, rules);
                    remainingOut = StepMath.Subtract(@out, resultOut, rules);
                    ConsumeOffer(sb, offer, offerAmount, ownerGives);

                    // Even when the request is met, the offer is consumed.
                    return true;
                }

                (XrplAmount In, XrplAmount Out) offerAdjusted = offerAmount;
                (XrplAmount In, XrplAmount Out) stepAdjusted = stepAmount;
                XrplAmount ownerGivesAdjusted = ownerGives;
                LimitStepOut(offer, ref offerAdjusted, ref stepAdjusted, ref ownerGivesAdjusted, rateIn, rateOut, remainingOut, rules);
                remainingOut = XrplAmount.Zero(_out);
                savedIns.Add(stepAdjusted.In);
                savedOuts.Add(remainingOut);
                resultIn = StepMath.Sum(savedIns, _in, rules);
                resultOut = @out;
                ConsumeOffer(sb, offer, offerAdjusted, ownerGivesAdjusted);

                // Two issued-currency amounts whose mantissas differ by less than ten subtract to
                // zero, so the offer may be used up even though it gave more than was left.
                return offer.FullyConsumed;
            }

            DebtDirection previous = _previous?.DebtDirection(sb, StrandDirection.Reverse) ?? Amounts.DebtDirection.Issues;
            (OfferRemovals toRemove, int consumed) = ForEachOffer(sb, afView, previous, EachOffer);
            _offersUsed = consumed;
            offersToRemove.Merge(toRemove);
            if (consumed >= MaxOffersToConsume)
                _inactive = true;

            if (remainingOut.IsNegative)
            {
                _cache = (XrplAmount.Zero(_in), XrplAmount.Zero(_out));
                return (StepMath.Typed(_cache.Value.In), StepMath.Typed(_cache.Value.Out));
            }

            if (remainingOut.IsZero)
                resultOut = @out;

            _cache = (resultIn, resultOut);
            return (StepMath.Typed(resultIn), StepMath.Typed(resultOut));
        }

        internal override (XrplAmount In, XrplAmount Out) Fwd(DexView sb, DexView afView, OfferRemovals offersToRemove, XrplAmount @in)
        {
            @in = @in.WithAsset(_in);
            if (_cache == null)
                throw new InvalidOperationException("BookStep::fwdImp : cache is not set");

            (XrplAmount In, XrplAmount Out) reverse = _cache.Value;
            LedgerRules rules = sb.Rules;
            XrplAmount resultIn = XrplAmount.Zero(_in);
            XrplAmount resultOut = XrplAmount.Zero(_out);
            XrplAmount remainingIn = @in;
            List<XrplAmount> savedIns = new List<XrplAmount>();
            List<XrplAmount> savedOuts = new List<XrplAmount>();

            bool EachOffer(
                FlowOffer offer,
                (XrplAmount In, XrplAmount Out) offerAmount,
                (XrplAmount In, XrplAmount Out) stepAmount,
                XrplAmount ownerGives,
                uint rateIn,
                uint rateOut)
            {
                if (StepMath.IsNotPositive(remainingIn))
                    return false;

                bool processMore;
                (XrplAmount In, XrplAmount Out) offerAdjusted = offerAmount;
                (XrplAmount In, XrplAmount Out) stepAdjusted = stepAmount;
                XrplAmount ownerGivesAdjusted = ownerGives;

                List<XrplAmount> insAdjusted = new List<XrplAmount>(savedIns);
                List<XrplAmount> outsAdjusted = new List<XrplAmount>(savedOuts);
                XrplAmount adjustedIn;
                XrplAmount adjustedOut;
                XrplAmount lastOut;

                if (stepAmount.In <= remainingIn)
                {
                    insAdjusted.Add(stepAmount.In);
                    outsAdjusted.Add(stepAmount.Out);
                    lastOut = stepAmount.Out;
                    adjustedIn = StepMath.Sum(insAdjusted, _in, rules);
                    adjustedOut = StepMath.Sum(outsAdjusted, _out, rules);
                    processMore = true;
                }
                else
                {
                    LimitStepIn(offer, ref offerAdjusted, ref stepAdjusted, ref ownerGivesAdjusted, rateIn, rateOut, remainingIn, rules);
                    insAdjusted.Add(remainingIn);
                    outsAdjusted.Add(stepAdjusted.Out);
                    lastOut = stepAdjusted.Out;
                    adjustedOut = StepMath.Sum(outsAdjusted, _out, rules);
                    adjustedIn = @in;
                    processMore = false;
                }

                if (adjustedOut > reverse.Out && adjustedIn <= reverse.In)
                {
                    // More out than the reverse pass found on no more in: find the input the reverse
                    // pass's output needs, and when it is the input consumed here, settle on that output.
                    outsAdjusted.Remove(lastOut);
                    XrplAmount remainingOut = StepMath.Subtract(reverse.Out, StepMath.Sum(outsAdjusted, _out, rules), rules);
                    (XrplAmount In, XrplAmount Out) offerReverse = offerAmount;
                    (XrplAmount In, XrplAmount Out) stepReverse = stepAmount;
                    XrplAmount ownerGivesReverse = ownerGives;
                    LimitStepOut(offer, ref offerReverse, ref stepReverse, ref ownerGivesReverse, rateIn, rateOut, remainingOut, rules);

                    if (stepReverse.In == remainingIn)
                    {
                        adjustedIn = @in;
                        adjustedOut = reverse.Out;
                        insAdjusted.Clear();
                        insAdjusted.Add(adjustedIn);
                        outsAdjusted.Clear();
                        outsAdjusted.Add(adjustedOut);

                        offerAdjusted = offerReverse;
                        stepAdjusted = (remainingIn, remainingOut);
                        ownerGivesAdjusted = ownerGivesReverse;
                    }
                    else
                    {
                        outsAdjusted.Add(lastOut);
                    }
                }

                savedIns.Clear();
                savedIns.AddRange(insAdjusted);
                savedOuts.Clear();
                savedOuts.AddRange(outsAdjusted);
                resultIn = adjustedIn;
                resultOut = adjustedOut;
                remainingIn = StepMath.Subtract(@in, resultIn, rules);
                ConsumeOffer(sb, offer, offerAdjusted, ownerGivesAdjusted);

                return processMore || offer.FullyConsumed;
            }

            DebtDirection previous = _previous?.DebtDirection(sb, StrandDirection.Forward) ?? Amounts.DebtDirection.Issues;
            (OfferRemovals toRemove, int consumed) = ForEachOffer(sb, afView, previous, EachOffer);
            _offersUsed = consumed;
            offersToRemove.Merge(toRemove);
            if (consumed >= MaxOffersToConsume)
                _inactive = true;

            if (remainingIn.IsNegative)
            {
                _cache = (XrplAmount.Zero(_in), XrplAmount.Zero(_out));
                return (StepMath.Typed(_cache.Value.In), StepMath.Typed(_cache.Value.Out));
            }

            if (remainingIn.IsZero)
                resultIn = @in;

            _cache = (resultIn, resultOut);
            return (StepMath.Typed(resultIn), StepMath.Typed(resultOut));
        }

        /// <summary>
        /// <c>offerOwnerFunds</c> (<c>accountFundsHelper</c>): what the owner of an offer giving
        /// <paramref name="takerGets"/> has to deliver it. An issued currency's issuer has what the
        /// offer gives; an MPT's issuer what it may still issue less what its own offers already gave.
        /// </summary>
        internal static XrplAmount OwnerFunds(DexView view, string owner, XrplAmount takerGets)
        {
            if (takerGets.Kind == AmountKind.Iou && string.Equals(owner, takerGets.Asset.Issuer, StringComparison.Ordinal))
                return takerGets;
            if (takerGets.Kind == AmountKind.Mpt && string.Equals(owner, DexAssets.MptIssuer(takerGets.Asset.MptIssuanceId), StringComparison.Ordinal))
                return view.IssuerFundsToSelfIssue(takerGets.Asset);

            return view.AccountHolds(owner, takerGets.Asset);
        }

        /// <summary><c>BookStep::check</c>: a book that changes the asset, outputs it once, has issuers, and is reached through a line that ripples.</summary>
        internal string Check(StrandContext context)
        {
            DexView view = context.View;
            AssetKey inKey = AssetKey.Of(_in);
            AssetKey outKey = AssetKey.Of(_out);
            if (inKey == outKey)
                return "temBAD_PATH";

            // Two books may not output the same asset: offers on one could unfund offers on the other.
            if (!context.SeenBookOuts.Add(outKey) || context.SeenDirectAssets[0].Contains(outKey))
                return "temBAD_PATH_LOOP";
            if (context.SeenDirectAssets[1].Contains(outKey))
                return "temBAD_PATH_LOOP";

            if ((inKey.Issuer.Length != 0 && !view.World.AccountExists(inKey.Issuer)) ||
                (outKey.Issuer.Length != 0 && !view.World.AccountExists(outKey.Issuer)))
            {
                return "tecNO_ISSUER";
            }

            // The line into the book must ripple; an MPT has no line.
            if (context.PreviousStep?.DirectStepSourceAccount is { } previous && inKey.Issuer.Length != 0 && !inKey.IsMpt)
            {
                if (!view.LineExists(previous, inKey.Issuer, inKey.Currency))
                    return "terNO_LINE";
                if (view.LineInfo(previous, inKey.Issuer, inKey.Currency)?.Side(inKey.Issuer).NoRipple == true)
                    return "terNO_RIPPLE";
            }

            return view.CanTrade(_in) ?? view.CanTrade(_out);
        }

        /// <summary>
        /// rippled's <c>FlowOfferStream</c> over <c>BookTip</c>: the book's live offers in order,
        /// each tip deleted as the walk moves past it, and the unusable ones - expired, empty,
        /// deep-frozen, out of their domain, unfunded, or too small to keep their quality -
        /// skipped on the way.
        /// </summary>
        private sealed class OfferStream
        {
            private readonly DexView _view;
            private readonly DexView _cancelView;
            private readonly IReadOnlyList<DexOffer> _book;
            private readonly int _limit;
            private readonly string _domain;
            private readonly bool _partial;
            private int _position;
            private DexOffer _tipEntry;

            internal OfferStream(DexView view, DexView cancelView, IReadOnlyList<DexOffer> book, int limit, string domain, bool partial)
            {
                _view = view;
                _cancelView = cancelView;
                _book = book;
                _limit = limit;
                _domain = domain;
                _partial = partial;
            }

            internal ClobOffer Tip { get; private set; }

            /// <summary>
            /// The pool assets of the book's input when it is an AMM's LP token, read once under
            /// <c>fixCleanup3_5_0</c> so each offer checks only its owner's authorization.
            /// </summary>
            internal (IssuedCurrency Asset, IssuedCurrency Asset2)? LpTokenIn { get; init; }

            /// <summary>The pool assets of the book's output when it is an AMM's LP token.</summary>
            internal (IssuedCurrency Asset, IssuedCurrency Asset2)? LpTokenOut { get; init; }

            /// <summary>
            /// <c>rawTipQuality</c>: the quality of the first directory entry stepped over, a usable
            /// offer or not - the tip strand ranking reads. Null until the stream steps or when the
            /// book is empty.
            /// </summary>
            internal XrplQuality? RawTipQuality { get; private set; }

            internal XrplAmount? OwnerFunds { get; private set; }

            internal OfferRemovals ToRemove { get; } = new OfferRemovals();

            internal int Count { get; private set; }

            internal void PermanentlyRemove(string index, OfferRemovalReason reason) => ToRemove.Mark(index, reason);

            /// <summary>
            /// Why the current tip is left behind when the stream steps past it: the check it
            /// failed, or null for a usable tip, which is either taken in full or left to an owner
            /// out of funds.
            /// </summary>
            private OfferRemovalReason? _tipReason;

            private OfferRemovalReason TipReason(DexOffer entry)
            {
                if (ToRemove.TryGetValue(entry.Index, out OfferRemovalReason marked))
                    return marked;
                if (_tipReason is { } reason)
                    return reason;

                OfferState state = _view.Offer(entry.Index);
                return state.TakerPays.IsZero || state.TakerGets.IsZero ? OfferRemovalReason.Consumed : OfferRemovalReason.Unfunded;
            }

            /// <summary><c>TOfferStreamBase::step</c>, its checks in the protocol's order.</summary>
            internal bool Step()
            {
                for (;;)
                {
                    OwnerFunds = null;
                    Tip = null;

                    // BookTip::step deletes the previous tip before moving to the next one.
                    if (_tipEntry != null)
                    {
                        _view.DeleteOffer(_tipEntry.Index, TipReason(_tipEntry));
                        _tipEntry = null;
                    }

                    _tipReason = null;

                    DexOffer entry = NextLive();
                    if (entry == null)
                    {
                        // The walk ran off what the snapshot read of the book, not off the book.
                        if (_partial)
                            _view.World.ReachedPartialBook = true;
                        return false;
                    }

                    _tipEntry = entry;
                    RawTipQuality ??= entry.Quality;
                    if (Count >= _limit)
                        return false;
                    Count++;

                    if (entry.Expiration is { } expiration && expiration <= _view.ParentCloseTime)
                    {
                        PermanentlyRemove(entry.Index, OfferRemovalReason.Expired);
                        continue;
                    }

                    ClobOffer offer = new ClobOffer(entry, _view.Offer(entry.Index));
                    if (StepMath.IsNotPositive(offer.In) || StepMath.IsNotPositive(offer.Out))
                    {
                        PermanentlyRemove(entry.Index, OfferRemovalReason.Empty);
                        continue;
                    }

                    if (_view.IsDeepFrozen(offer.Owner, offer.AssetIn))
                    {
                        PermanentlyRemove(entry.Index, OfferRemovalReason.DeepFrozen);
                        continue;
                    }

                    // An owner not authorized for an LP token's pool assets may neither receive nor
                    // give the LP token, whether the offer predates the amendment or the owner lost
                    // an authorization since. Read where the walk's own changes are not.
                    if (!LpTokenAuthorized(LpTokenIn, offer.Owner) || !LpTokenAuthorized(LpTokenOut, offer.Owner))
                    {
                        PermanentlyRemove(entry.Index, OfferRemovalReason.Unauthorized);
                        continue;
                    }

                    // A domain offer whose owner left the domain is removed where the domain is
                    // walked; before fixCleanup3_3_0, in the open book too.
                    if ((!_view.Rules.FixCleanup3_3_0 || _domain.Length != 0) && !string.IsNullOrEmpty(entry.DomainId) &&
                        !_view.World.AccountInDomain(entry.Account, entry.DomainId))
                    {
                        PermanentlyRemove(entry.Index, OfferRemovalReason.NotInDomain);
                        continue;
                    }

                    XrplAmount funds = FundsOf(_view, offer);
                    OwnerFunds = funds;
                    if (StepMath.IsNotPositive(funds))
                    {
                        // Found unfunded, not made unfunded by this strand: removed for good.
                        _tipReason = OfferRemovalReason.Unfunded;
                        if (FundsOf(_cancelView, offer) == funds)
                            PermanentlyRemove(entry.Index, OfferRemovalReason.Unfunded);
                        continue;
                    }

                    bool tooSmall;
                    try
                    {
                        tooSmall = ShouldRemoveSmallIncreasedQualityOffer(offer, funds);
                    }
                    catch (OverflowException) when (_view.Rules.MPTokensV2)
                    {
                        // A crafted MPT offer whose reduction overflows is removed, not left at the tip.
                        PermanentlyRemove(entry.Index, OfferRemovalReason.Overflow);
                        continue;
                    }

                    if (tooSmall)
                    {
                        _tipReason = OfferRemovalReason.TooSmall;
                        if (FundsOf(_cancelView, offer) == funds)
                            PermanentlyRemove(entry.Index, OfferRemovalReason.TooSmall);
                        continue;
                    }

                    Tip = offer;
                    return true;
                }
            }

            private bool LpTokenAuthorized((IssuedCurrency Asset, IssuedCurrency Asset2)? poolAssets, string owner) =>
                poolAssets is not { } assets || _cancelView.World.CheckLpTokenAuthorization(_cancelView, owner, assets) == null;

            private DexOffer NextLive()
            {
                while (_position < _book.Count)
                {
                    DexOffer candidate = _book[_position];
                    if (!_view.Offer(candidate.Index).Deleted)
                        return candidate;
                    _position++;
                }

                return null;
            }

            private static XrplAmount FundsOf(DexView view, ClobOffer offer) => OwnerFunds(view, offer.Owner, offer.Out.WithAsset(offer.AssetOut));

            /// <summary>
            /// <c>shouldRmSmallIncreasedQOffer</c>: an offer whose funded part is so small that
            /// rounding would make it better than its page is removed rather than left to block
            /// the book.
            /// </summary>
            private bool ShouldRemoveSmallIncreasedQualityOffer(ClobOffer offer, XrplAmount ownerFunds)
            {
                bool inIntegral = offer.In.IsIntegral;
                bool outIntegral = offer.Out.IsIntegral;
                if (!inIntegral && outIntegral)
                    return false;

                if (!inIntegral && !outIntegral && offer.In.Value >= offer.Out.Value)
                    return false;

                LedgerRules rules = _view.Rules;
                bool issuerHasUnlimitedFunds = !outIntegral &&
                                               string.Equals(offer.Owner, offer.AssetOut.Issuer, StringComparison.Ordinal);
                (XrplAmount In, XrplAmount Out) effective = (offer.In, offer.Out);
                if (!issuerHasUnlimitedFunds && ownerFunds < offer.Out)
                    effective = offer.Quality.CeilOutStrict(offer.In, offer.Out, ownerFunds, roundUp: false, rules);

                if (StepMath.IsNotPositive(effective.In) || StepMath.IsNotPositive(effective.Out))
                    return true;

                XrplAmount minPositive = inIntegral
                    ? XrplAmount.FromUnits(offer.AssetIn, offer.In.Kind, 1)
                    : XrplAmount.Canonical(offer.AssetIn, AmountKind.Iou, false, XrplAmount.MinIouMantissa, XrplAmount.MinIouExponent, NumberRounding.ToNearest);
                if (effective.In > minPositive)
                    return false;

                return XrplQuality.FromAmounts(effective.In, effective.Out, rules) < offer.Quality;
            }
        }
    }
}
