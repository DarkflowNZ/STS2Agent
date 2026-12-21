using System.Globalization;

namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
internal sealed record TakeSkipVerdict(OfferScore? Best, decimal WinDelta, bool Take, string Evidence, string Text);

// Take-or-skip in percentage points of win rate: >= 0 favors taking, < 0 favors skipping.
internal static class TakeSkipModel
{
    // Least-squares fit of Spire Codex lift on Codex Score over 491 cards (A10):
    // lift ~= 0.19 * (score - 27), residual SD 1.9 pp.
    internal const decimal PointsPerScore = 0.19m;
    internal const decimal ZeroLiftScore = 27m;
    internal const int HighEvidence = 1000;
    internal const int MediumEvidence = 300;

    public static decimal WinDelta(OfferScore offer)
    {
        if (offer.Frame is not { } frame) return RawWinDelta(offer);
        var lift = offer.CommunityLift is { } value
            ? (value - frame.Center) * TakeSkipCalibration.ReferenceSpread / frame.Spread
            : (offer.Community - ZeroLiftScore) * PointsPerScore - TakeSkipCalibration.FallbackCenter;
        var deckShift = (offer.Final - offer.Community) * PointsPerScore;
        return decimal.Round(lift + deckShift - frame.Bar, 1);
    }

    internal readonly record struct LiftScale(decimal Center, decimal Spread);

    internal static LiftScale? Scale(IReadOnlyDictionary<string, EntityMetric> metrics,
        IReadOnlyDictionary<string, CardDefinition>? catalog = null, string? character = null)
    {
        var rows = metrics.Values.Where(x => x.Lift is not null && x.LiftSamples >= 200).ToArray();
        if (catalog is not null && character is not null)
        {
            var normalized = AdvisorIds.NormalizeCharacter(character);
            var own = rows.Where(x =>
                catalog.TryGetValue(AdvisorIds.NormalizeId(x.Id), out var card) &&
                string.Equals(AdvisorIds.NormalizeCharacter(card.Character), normalized, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (own.Length >= 20) rows = own;
        }
        var lifts = rows.Select(x => x.Lift!.Value).OrderBy(x => x).ToArray();
        if (lifts.Length < 20) return null;
        return new(lifts[lifts.Length / 2], Math.Max(1m, lifts[lifts.Length * 3 / 4] - lifts[lifts.Length / 4]));
    }

    public static decimal RawWinDelta(OfferScore offer)
    {
        var baseline = offer.CommunityLift ?? (offer.Community - ZeroLiftScore) * PointsPerScore;
        var deckShift = (offer.Final - offer.Community) * PointsPerScore;
        return decimal.Round(baseline + deckShift, 1);
    }

    public static string Evidence(OfferScore offer) => offer.CommunityLift is not null
        ? EvidenceLabel(offer.LiftSamples)
        : offer.Confidence >= .95m ? "high" : offer.Confidence >= .55m ? "medium" : "low";

    public static string EvidenceLabel(int samples) =>
        samples >= HighEvidence ? "high" : samples >= MediumEvidence ? "medium" : "low";

    public static string TierOf(decimal finalScore) => finalScore switch
    {
        >= 85m => "S",
        >= 72m => "A",
        >= 58m => "B",
        >= 45m => "C",
        _ => "D"
    };

    public static TakeSkipVerdict Evaluate(BuildAssessment assessment)
    {
        var best = assessment.Offers.OrderByDescending(WinDelta).FirstOrDefault();
        if (best is null) return new(null, 0m, false, "none", "no reward cards read");
        var delta = WinDelta(best);
        var evidence = Evidence(best);
        var take = delta >= 0m;
        var text = take
            ? $"take {best.Name} ({Format(delta)} pp vs skip threshold, {evidence} evidence)"
            : $"skip (best card {best.Name}: {Format(delta)} pp vs take threshold)";
        return new(best, delta, take, evidence, text);
    }

    public static string Format(decimal points) => points.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture);
}

// Calibrated on 177,251 runs / 1.6M v0.111.x card rewards so advised skip rates match winners
// (~24% Act 1, ~41% Act 2, ~55% Act 3).
internal static class TakeSkipCalibration
{
    internal const decimal ReferenceSpread = 6.0m;
    internal const decimal SkipWeight = 6.0m;
    internal const decimal FallbackCenter = 7.2m;
    private static readonly decimal[] ExcessEdges = [-4m, -1m, 2m, 5m, 9m];
    private static readonly decimal[,] Bars =
    {
        { 0.79m, 0.54m, 0.35m, 0.14m, 0.19m, 0.40m },
        { 1.40m, 1.32m, 1.07m, 0.20m, -0.80m, -2.20m },
        { -0.46m, 0.60m, -0.59m, -1.80m, -2.80m, -3.20m }
    };

    internal static decimal Bar(int act, int deckSize, int expectedDeckSize, int skipPercent)
    {
        var row = Math.Clamp(act, 1, 3) - 1;
        var bucket = ExcessEdges.Count(edge => deckSize - expectedDeckSize > edge);
        return Bars[row, bucket] + SkipWeight * Math.Max(0m, skipPercent / 100m - .5m) * 10m;
    }

    internal static TakeSkipFrame Frame(AdvisorRunContext context, int deckSize, int skipPercent,
        IReadOnlyDictionary<string, EntityMetric> metrics, IReadOnlyDictionary<string, CardDefinition>? catalog = null)
    {
        var scale = TakeSkipModel.Scale(metrics, catalog, context.Character)
            ?? new TakeSkipModel.LiftScale(FallbackCenter, ReferenceSpread);
        return new(scale.Center, scale.Spread,
            Bar(context.Act, deckSize, RunHistoryInsights.ExpectedDeckSize(context.Character, context.Floor), skipPercent));
    }
}
