namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
internal static class PotionAdvisor
{
    internal sealed record Rated(string Id, string Name, decimal? Lift, int Samples, decimal? UseRate, int Price, string Verdict);

    private static decimal LiftOf(IReadOnlyDictionary<string, EntityMetric> metrics, string id) =>
        metrics.TryGetValue(AdvisorIds.NormalizeId(id), out var metric) && metric.Lift is { } lift ? lift : 0m;

    public static IReadOnlyList<Rated> Rate(AdvisorRunContext context, IReadOnlyList<(string Id, int Price)> offered,
        IReadOnlyDictionary<string, EntityMetric> metrics, IReadOnlyDictionary<string, string>? names, decimal? segmentRisk = null)
    {
        string Name(string id) => names is not null && names.TryGetValue(AdvisorIds.NormalizeId(id), out var name) ? name
            : metrics.TryGetValue(AdvisorIds.NormalizeId(id), out var metric) ? metric.Name : id;
        var weakest = context.Potions.OrderBy(id => LiftOf(metrics, id)).FirstOrDefault();
        var risky = segmentRisk is >= .35m;
        return offered.Select(item =>
        {
            metrics.TryGetValue(AdvisorIds.NormalizeId(item.Id), out var metric);
            var lift = LiftOf(metrics, item.Id);
            string verdict;
            if (context.HasOpenPotionSlot)
            {
                verdict = lift >= 0m || risky
                    ? (risky ? "take: dangerous segment ahead" : "take: open potion slot")
                    : "optional: weak potion";
            }
            else if (weakest is not null && lift > LiftOf(metrics, weakest) + 1m)
            {
                verdict = $"replace {Name(weakest)} ({TakeSkipModel.Format(LiftOf(metrics, weakest))} pp)";
            }
            else
            {
                verdict = "slots full: not stronger than held potions";
            }

            return new Rated(item.Id, Name(item.Id), metric?.Lift, metric?.LiftSamples ?? 0, metric?.UseRate, item.Price, verdict);
        }).OrderByDescending(x => x.Lift ?? 0m).ToArray();
    }
}
