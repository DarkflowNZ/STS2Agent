namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
internal static class RelicAdvisor
{
    public static OfferScore Score(AdvisorRunContext context, string id, IReadOnlyDictionary<string, EntityMetric> metrics,
        IReadOnlyDictionary<string, string>? names = null, decimal? segmentRisk = null)
    {
        var key = AdvisorIds.NormalizeId(id);
        var metric = metrics.TryGetValue(key, out var found) ? found : null;
        var community = metric?.CodexScore
            ?? (metric?.Lift is { } lift ? Math.Clamp(TakeSkipModel.ZeroLiftScore + lift / TakeSkipModel.PointsPerScore, 0m, 100m) : 50m);
        var adjustments = new List<ScoreAdjustment>();
        var notes = new List<string>();
        void Adjust(decimal value, string label, string note) { adjustments.Add(new(value, label)); notes.Add(note); }

        if (RelicKnowledge.GivesEnergy(id) && context.AverageCost >= 1.7m)
            Adjust(24m, "gives_energy", "solves energy bottleneck for expensive deck");
        if (RelicKnowledge.HelpsSurvival(id))
        {
            if (context.Hp > 0 && context.Hp * 3 < context.MaxHp) Adjust(16m, "survival", "supports survival at low HP");
            else if (segmentRisk is >= .35m) Adjust(8m, "survival", "buffers upcoming dangerous segment");
        }
        if (RelicKnowledge.HelpsEconomy(id))
        {
            if (context.Act >= 3) Adjust(-8m, "economy", "few shops remain in final act");
            else if (context.Gold < 100) Adjust(10m, "economy", "boosts upcoming shop economy");
        }

        var raw = community + adjustments.Sum(x => x.Value);
        var final = Math.Clamp(raw, 0m, 100m);
        if (final != raw) adjustments.Add(new(final - raw, "scale_clamp"));
        var name = names is not null && names.TryGetValue(key, out var localized) ? localized : metric?.Name ?? id;
        var reason = notes.Count > 0 ? string.Join("; ", notes) : "community baseline";
        var confidence = metric is null ? .2m : Math.Min(1m, (decimal)Math.Sqrt(Math.Max(0, metric.LiftSamples > 0 ? metric.LiftSamples : metric.Samples) / 1000d));
        return new OfferScore(id, name, final, community, final - community, "Relic", reason, confidence,
            Adjustments: adjustments, CommunityLift: metric?.Lift, LiftSamples: metric?.LiftSamples ?? 0);
    }

    public static IReadOnlyList<OfferScore> Rank(AdvisorRunContext context, IEnumerable<string> ids,
        IReadOnlyDictionary<string, EntityMetric> metrics, IReadOnlyDictionary<string, string>? names = null, decimal? segmentRisk = null) =>
        ids.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(id => Score(context, id, metrics, names, segmentRisk))
            .OrderByDescending(TakeSkipModel.WinDelta)
            .ToArray();
}
