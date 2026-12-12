using System;
using System.Collections.Generic;

using Xrpl.BinaryCodec.Numbers;
using Xrpl.Sugar;

using static Xrpl.Models.Common.Common;

namespace Xrpl.Amounts
{
    /// <summary>rippled's <c>OfferCrossing</c>: a payment (<c>No</c>), offer crossing, or offer crossing with <c>tfSell</c>.</summary>
    internal enum CrossingMode
    {
        No,
        Yes,
        Sell,
    }

    /// <summary>What running one strand gave (<c>StrandResult</c>).</summary>
    internal sealed class StrandResult
    {
        internal bool Success { get; init; }

        internal XrplAmount In { get; init; }

        internal XrplAmount Out { get; init; }

        internal DexView Sandbox { get; init; }

        internal OfferRemovals OffersToRemove { get; init; }

        internal int OffersUsed { get; init; }

        internal bool Inactive { get; init; }
    }

    /// <summary>What the engine's loop over the strands gave (<c>FlowResult</c>).</summary>
    internal sealed class FlowResult
    {
        internal string Result { get; init; }

        internal XrplAmount In { get; init; }

        internal XrplAmount Out { get; init; }

        /// <summary>The state after the flow, when it succeeded.</summary>
        internal DexView Sandbox { get; init; }

        internal OfferRemovals RemovableOffers { get; init; }

        internal bool Succeeded => Result == "tesSUCCESS";
    }

    /// <summary>
    /// rippled's <c>StrandFlow.h</c>: each strand run backwards from the output and forwards from
    /// the limiting step, and the loop that takes the best strand's liquidity iteration by
    /// iteration until the request, the funds or the price is exhausted.
    /// </summary>
    internal static class StrandFlow
    {
        private const int MaxTries = 1000;
        private const int MaxOffersToConsider = 1500;

        /// <summary>The single-strand <c>flow</c>.</summary>
        internal static StrandResult Run(DexView baseView, List<FlowStep> strand, XrplAmount? maxIn, XrplAmount @out)
        {
            OfferRemovals offersToRemove = new OfferRemovals();

            // A failed strand still reports its inactive steps, so a strand that hit a step's offer
            // limit without filling is not run again.
            StrandResult Failed() => new StrandResult { OffersToRemove = offersToRemove, OffersUsed = OffersUsed(strand), Inactive = IsInactive(strand) };

            // isDirectXrpToXrp: the engine does not move XRP straight from one account to another.
            if (strand.Count == 2 && @out.Kind == AmountKind.Xrp && strand[0] is XrpEndpointStep)
                return Failed();

            try
            {
                int count = strand.Count;
                int limitingStep = count;
                DexView sb = new DexView(baseView);
                DexView afView = new DexView(baseView);
                XrplAmount limitStepOut = default;

                XrplAmount stepOut = @out;
                for (int i = count - 1; i >= 0; i--)
                {
                    (XrplAmount In, XrplAmount Out) r = strand[i].Rev(sb, afView, offersToRemove, stepOut);
                    if (r.Out.IsZero)
                        return Failed();

                    if (i == 0 && maxIn is { } max && max < r.In)
                    {
                        // The input is limited: throw the reverse pass away and run this step forward.
                        sb = new DexView(baseView);
                        limitingStep = i;
                        r = strand[i].Fwd(sb, afView, offersToRemove, max);
                        limitStepOut = r.Out;
                        if (r.Out.IsZero || r.In != max)
                            return Failed();
                    }
                    else if (r.Out != stepOut)
                    {
                        // This step limits the strand: start again from what it can give.
                        sb = new DexView(baseView);
                        afView = new DexView(baseView);
                        limitingStep = i;
                        stepOut = r.Out;
                        r = strand[i].Rev(sb, afView, offersToRemove, stepOut);
                        limitStepOut = r.Out;
                        if (r.Out.IsZero || r.Out != stepOut)
                            return Failed();
                    }

                    stepOut = r.In;
                }

                XrplAmount stepIn = limitStepOut;
                for (int i = limitingStep + 1; i < count; i++)
                {
                    (XrplAmount In, XrplAmount Out) r = strand[i].Fwd(sb, afView, offersToRemove, stepIn);
                    if (r.Out.IsZero || r.In != stepIn)
                        return Failed();

                    stepIn = r.Out;
                }

                return new StrandResult
                {
                    Success = true,
                    In = strand[0].CachedIn.Value,
                    Out = strand[count - 1].CachedOut.Value,
                    Sandbox = sb,
                    OffersToRemove = offersToRemove,
                    OffersUsed = OffersUsed(strand),
                    Inactive = IsInactive(strand),
                };
            }
            catch (FlowFailedException)
            {
                return Failed();
            }
        }

        private static bool IsInactive(List<FlowStep> strand)
        {
            foreach (FlowStep step in strand)
            {
                if (step.Inactive)
                    return true;
            }

            return false;
        }

        private static int OffersUsed(List<FlowStep> strand)
        {
            int used = 0;
            foreach (FlowStep step in strand)
                used += step.OffersUsed;
            return used;
        }

        /// <summary><c>qualityUpperBound</c>: the best quality a strand can give now.</summary>
        internal static XrplQuality? QualityUpperBound(DexView view, List<FlowStep> strand)
        {
            XrplQuality quality = new XrplQuality(FlowStep.QualityOneEncoded);
            DebtDirection direction = DebtDirection.Issues;
            foreach (FlowStep step in strand)
            {
                (XrplQuality? stepQuality, DebtDirection next) = step.QualityUpperBound(view, direction);
                direction = next;
                if (stepQuality == null)
                    return null;

                quality = BookCrossingStep.Composed(quality, stepQuality.Value, view.Rules);
            }

            return quality;
        }

        /// <summary>
        /// <c>limitOut</c>: on a single strand whose quality depends on its size - an AMM pool -
        /// the output that gives exactly the limit quality on average.
        /// </summary>
        private static XrplAmount LimitOut(DexView view, List<FlowStep> strand, XrplAmount remainingOut, XrplQuality limitQuality)
        {
            NumberContext c = view.Rules.Context;
            QualityFunction combined = null;
            DebtDirection direction = DebtDirection.Issues;
            foreach (FlowStep step in strand)
            {
                (QualityFunction function, DebtDirection next) = step.GetQualityFunc(view, direction);
                direction = next;
                if (function == null)
                    return remainingOut;

                if (combined == null)
                    combined = function;
                else
                    combined.Combine(function, c);
            }

            if (combined == null || combined.IsConst)
                return remainingOut;

            XrplNumber? target = combined.OutFromAvgQ(limitQuality, c);
            XrplAmount limited;
            if (target == null)
            {
                limited = remainingOut;
            }
            else if (remainingOut.IsIntegral)
            {
                limited = StepMath.ToAmount(remainingOut.Asset, target.Value, c.Rounding, c.Rounding);
                if (view.Rules.MPTokensV2 && limited.Value > target.Value && !combined.SatisfiesAvgQ(limitQuality, limited.Value, c))
                    limited = StepMath.ToAmount(remainingOut.Asset, target.Value, NumberRounding.Downward, NumberRounding.Downward);
            }
            else
            {
                limited = XrplAmount.FromNumber(remainingOut.Asset, target.Value, c.Rounding);
            }

            // A tiny difference is round-off.
            if (WithinRelativeDistance(limited, remainingOut, new XrplNumber(1, -9), view.Rules))
                return remainingOut;

            return StepMath.Min(limited, remainingOut);
        }

        private static bool WithinRelativeDistance(XrplAmount calculated, XrplAmount requested, XrplNumber distance, LedgerRules rules)
        {
            if (calculated == requested)
                return true;

            XrplAmount min = calculated < requested ? calculated : requested;
            XrplAmount max = calculated < requested ? requested : calculated;
            XrplAmount difference = StepMath.Subtract(max, min, rules);
            return XrplNumber.Divide(difference.Value, max.Value, rules.Context) < distance;
        }

        /// <summary>The multi-strand <c>flow</c>.</summary>
        internal static FlowResult Run(
            DexView baseView,
            List<List<FlowStep>> strands,
            IssuedCurrency inAsset,
            XrplAmount outRequested,
            bool partialPayment,
            CrossingMode crossing,
            XrplQuality? limitQuality,
            XrplAmount? sendMax,
            AmmFlowContext ammContext)
        {
            LedgerRules rules = baseView.Rules;
            bool fix350 = rules.FixCleanup3_5_0;
            int currentTry = 0;
            int offersConsidered = 0;

            // Inside the engine amounts are typed: an issued currency carries no issuer.
            IssuedCurrency outAsset = outRequested.Asset;
            outRequested = StepMath.Typed(outRequested);
            IssuedCurrency typedIn = inAsset;
            if (XrplAmount.KindOf(inAsset) == AmountKind.Iou)
                typedIn = StepMath.TypedIou(inAsset.Currency);

            XrplAmount? remainingIn = sendMax is { } max && !max.IsNegative ? StepMath.Typed(max) : null;
            XrplAmount? sendMaxLimit = remainingIn;
            XrplAmount remainingOut = outRequested;
            DexView sb = new DexView(baseView);

            List<List<FlowStep>> current = new List<List<FlowStep>>();
            List<List<FlowStep>> next = new List<List<FlowStep>>(strands);

            List<XrplAmount> savedIns = new List<XrplAmount>();
            List<XrplAmount> savedOuts = new List<XrplAmount>();
            OfferRemovals offersToRemoveOnFail = new OfferRemovals();

            while (StepMath.IsPositive(remainingOut) && (remainingIn == null || StepMath.IsPositive(remainingIn.Value)))
            {
                if (++currentTry >= MaxTries)
                    return new FlowResult { Result = "telFAILED_PROCESSING", RemovableOffers = offersToRemoveOnFail };

                void Tried(List<FlowStep> tried, FlowPassOutcome outcome, XrplAmount? triedIn = null, XrplAmount? triedOut = null)
                {
                    if (sb.World.RecordPasses)
                        sb.World.Passes.Add(new FlowPass(currentTry, strands.IndexOf(tried), outcome, triedIn, triedOut));
                }

                ActivateNext(sb, limitQuality, current, next, Tried);
                ammContext.MultiPath = current.Count > 1;

                XrplAmount limitRemainingOut = current.Count == 1 && limitQuality is { } limitQ
                    ? LimitOut(sb, current[0], remainingOut, limitQ)
                    : remainingOut;
                bool adjustedRemainingOut = limitRemainingOut != remainingOut;

                OfferRemovals offersToRemove = new OfferRemovals();
                StrandResult best = null;
                int bestStrand = -1;

                // A strand ranked by unusable offers at a book tip fills nothing (see
                // BookCrossingStep.ForEachOffer): the pass ends without a fill, those offers are
                // removed, and the next pass ranks the strands again. A pass that starts over the
                // offer budget may still fill but ranks nothing again, so at most one runs over it.
                bool budgetLeft = offersConsidered < MaxOffersToConsider;
                bool retried = false;

                for (int index = 0; index < current.Count; index++)
                {
                    List<FlowStep> strand = current[index];
                    ammContext.Clear();

                    if (crossing != CrossingMode.No && limitQuality is { } threshold)
                    {
                        XrplQuality? upperBound = QualityUpperBound(sb, strand);
                        if (upperBound == null || upperBound.Value < threshold)
                        {
                            // No bound is no liquidity at all; a bound below the limit is out of reach.
                            Tried(strand, upperBound == null ? FlowPassOutcome.Dry : FlowPassOutcome.OutOfReach);
                            continue;
                        }
                    }

                    StrandResult f = Run(sb, strand, remainingIn, limitRemainingOut);
                    offersToRemove.Merge(f.OffersToRemove);
                    offersConsidered += f.OffersUsed;
                    if (!f.Success || f.Out.IsZero)
                    {
                        // With more than one strand, one that removed offers but filled nothing may
                        // have been ranked by a tip it could not fill: rank again before taking it as
                        // dry. Every such pass removes an offer, so this ends.
                        if (fix350 && ammContext.MultiPath && budgetLeft && !f.Inactive && f.OffersToRemove.Count > 0)
                        {
                            Tried(strand, FlowPassOutcome.Reranked);
                            for (int rest = index; rest < current.Count; rest++)
                                next.Add(current[rest]);
                            retried = true;
                            break;
                        }

                        Tried(strand, FlowPassOutcome.Dry);
                        continue;
                    }

                    XrplQuality quality = XrplQuality.FromAmounts(f.In, f.Out, rules);
                    if (limitQuality is { } limit && quality < limit &&
                        (!adjustedRemainingOut || !XrplQuality.WithinRelativeDistance(quality, limit, new XrplNumber(1, -7), rules)))
                    {
                        Tried(strand, FlowPassOutcome.BelowLimitQuality, f.In.WithAsset(inAsset), f.Out.WithAsset(outAsset));
                        continue;
                    }

                    Tried(strand, FlowPassOutcome.Taken, f.In.WithAsset(inAsset), f.Out.WithAsset(outAsset));
                    bestStrand = strands.IndexOf(strand);
                    if (!f.Inactive)
                        next.Add(strand);
                    best = f;
                    for (int rest = index + 1; rest < current.Count; rest++)
                        next.Add(current[rest]);
                    break;
                }

                // A retried pass fills nothing, so neither the dry check nor the offer cap ends the
                // payment on it; the next pass cannot retry once the budget is spent.
                bool shouldBreak = !retried && (best == null || offersConsidered >= MaxOffersToConsider);

                // The strands judged offers found unfunded against sb, which once a pass was taken
                // no longer holds the balances the payment started with.
                bool checkFunds = fix350 && savedOuts.Count > 0;
                if (best != null)
                {
                    savedIns.Add(best.In);
                    savedOuts.Add(best.Out);
                    if (StepMath.TrySum(savedOuts, outRequested.Asset, rules) is not { } sumOut)
                        return new FlowResult { Result = "tecPATH_DRY", RemovableOffers = offersToRemoveOnFail };

                    remainingOut = StepMath.Subtract(outRequested, sumOut, rules);
                    if (sendMaxLimit is { } maxIn)
                    {
                        if (StepMath.TrySum(savedIns, typedIn, rules) is not { } sumIn)
                            return new FlowResult { Result = "tecPATH_DRY", RemovableOffers = offersToRemoveOnFail };

                        remainingIn = StepMath.Subtract(maxIn, sumIn, rules);
                    }

                    foreach (FillRecord fill in best.Sandbox.OwnFills)
                    {
                        fill.Pass = currentTry;
                        fill.Strand = bestStrand;
                    }

                    best.Sandbox.ApplyTo(sb);
                    ammContext.Update();
                }

                if (offersToRemove.Count > 0)
                {
                    foreach ((string index, OfferRemovalReason reason) in offersToRemove)
                    {
                        // An offer whose owner's funds a taken pass changed may be unfunded only
                        // because of that pass, which a failed payment rolls back: it is removed on
                        // success only.
                        if (!checkFunds || !IsRemovalCausedByPriorPasses(baseView, sb, index))
                            offersToRemoveOnFail.Mark(index, reason);
                        if (!sb.Offer(index).Deleted)
                            sb.DeleteOffer(index, reason);
                    }
                }

                if (shouldBreak)
                    break;
            }

            XrplAmount? actualOutSum = StepMath.TrySum(savedOuts, outRequested.Asset, rules);
            XrplAmount? actualInSum = StepMath.TrySum(savedIns, typedIn, rules);
            if (actualOutSum is not { } actualOutTyped || actualInSum is not { } actualInTyped)
                return new FlowResult { Result = "tecPATH_DRY", RemovableOffers = offersToRemoveOnFail };

            XrplAmount actualOut = actualOutTyped.WithAsset(outAsset);
            XrplAmount actualIn = actualInTyped.WithAsset(inAsset);

            if (actualOutTyped != outRequested)
            {
                if (actualOutTyped > outRequested)
                    return new FlowResult { Result = "tefEXCEPTION", RemovableOffers = offersToRemoveOnFail };

                if (!partialPayment)
                {
                    // Offer crossing without partial payment is fill-or-kill; with tfSell it is handled below.
                    if (crossing == CrossingMode.No || (rules.FixFillOrKill && crossing != CrossingMode.Sell))
                        return new FlowResult { Result = "tecPATH_PARTIAL", In = actualIn, Out = actualOut, RemovableOffers = offersToRemoveOnFail };
                }
                else if (actualOutTyped.IsZero)
                {
                    return new FlowResult { Result = "tecPATH_DRY", RemovableOffers = offersToRemoveOnFail };
                }
            }

            if (crossing != CrossingMode.No && !partialPayment && (!rules.FixFillOrKill || crossing == CrossingMode.Sell) &&
                remainingIn is { } left && !left.IsZero)
            {
                return new FlowResult { Result = "tecPATH_PARTIAL", In = actualIn, Out = actualOut, RemovableOffers = offersToRemoveOnFail };
            }

            return new FlowResult
            {
                Result = "tesSUCCESS",
                In = actualIn,
                Out = actualOut,
                Sandbox = sb,
                RemovableOffers = offersToRemoveOnFail,
            };
        }

        /// <summary>
        /// <c>isRemovalCausedByPriorPasses</c>: whether an offer a strand marked for removal may be
        /// removable only because of the passes already taken, which <paramref name="view"/> holds
        /// and <paramref name="baseView"/> does not - its owner's funds for its <c>TakerGets</c>
        /// differ between the two. An expired offer is removable whatever the funds, and one not in
        /// <paramref name="baseView"/> reports false. An offer marked for a reason that does not
        /// depend on funds reports true as well when the funds differ: a failed payment leaves it
        /// for the next transaction that reaches it.
        /// </summary>
        internal static bool IsRemovalCausedByPriorPasses(DexView baseView, DexView view, string offerIndex)
        {
            if (!baseView.Rules.FixCleanup3_5_0 || !baseView.World.Offers.TryGetValue(offerIndex, out DexOffer entry))
                return false;

            OfferState state = baseView.Offer(offerIndex);
            if (state.Deleted)
                return false;
            if (entry.Expiration is { } expiration && expiration <= baseView.ParentCloseTime)
                return false;

            XrplAmount takerGets = state.TakerGets.WithAsset(entry.TakerGets.Asset);
            if (BookCrossingStep.OwnerFunds(baseView, entry.Account, takerGets) != BookCrossingStep.OwnerFunds(view, entry.Account, takerGets))
                return true;

            // Or the owner was authorized for an LP token's pool assets and is no longer.
            bool LpTokenAuthorized(DexView v, IssuedCurrency asset) =>
                XrplAmount.KindOf(asset) != AmountKind.Iou || v.World.CheckLpTokenAuthorization(v, entry.Account, asset) == null;
            bool LostAuthorization(IssuedCurrency asset) => LpTokenAuthorized(baseView, asset) && !LpTokenAuthorized(view, asset);
            return LostAuthorization(entry.TakerGets.Asset) || LostAuthorization(entry.TakerPays.Asset);
        }

        /// <summary>
        /// <c>ActiveStrands::activateNext</c>: the strands still in play, best estimated quality
        /// first; one worse than the limit is dropped for good.
        /// </summary>
        private static void ActivateNext(
            DexView view,
            XrplQuality? limitQuality,
            List<List<FlowStep>> current,
            List<List<FlowStep>> next,
            Action<List<FlowStep>, FlowPassOutcome, XrplAmount?, XrplAmount?> dropped)
        {
            current.Clear();
            if (next.Count > 1)
            {
                List<(XrplQuality Quality, List<FlowStep> Strand)> ranked = new List<(XrplQuality, List<FlowStep>)>();
                foreach (List<FlowStep> strand in next)
                {
                    XrplQuality? upperBound = QualityUpperBound(view, strand);
                    if (upperBound is not { } quality)
                        dropped(strand, FlowPassOutcome.Dry, null, null);
                    else if (limitQuality is { } limit && quality < limit)
                        dropped(strand, FlowPassOutcome.OutOfReach, null, null);
                    else
                        ranked.Add((quality, strand));
                }

                // A stable sort, better quality first.
                for (int i = 1; i < ranked.Count; i++)
                {
                    (XrplQuality Quality, List<FlowStep> Strand) item = ranked[i];
                    int j = i - 1;
                    while (j >= 0 && item.Quality > ranked[j].Quality)
                    {
                        ranked[j + 1] = ranked[j];
                        j--;
                    }

                    ranked[j + 1] = item;
                }

                next.Clear();
                foreach ((XrplQuality _, List<FlowStep> strand) in ranked)
                    next.Add(strand);
            }

            current.AddRange(next);
            next.Clear();
        }
    }
}
