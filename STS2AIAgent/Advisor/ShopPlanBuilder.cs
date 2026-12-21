namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
internal static class ShopPlanBuilder
{
    internal sealed record ShopPlan(
        int Gold,
        int ReservedForRemoval,
        DeckActionPlanner.RemovalAdvice Removal,
        IReadOnlyList<string> BasketIds,
        int BasketCost,
        IReadOnlyList<OfferScore> ScoredCards,
        IReadOnlyList<OfferScore> ScoredRelics,
        IReadOnlyList<PotionAdvisor.Rated> ScoredPotions);

    internal static ShopPlan Build(
        AdvisorRunContext context,
        IReadOnlyList<ShopItem> cards,
        IReadOnlyList<ShopItem> relics,
        IReadOnlyDictionary<string, CardDefinition> catalog,
        IReadOnlyDictionary<string, EntityMetric> cardMetrics,
        IReadOnlyDictionary<string, EntityMetric> relicMetrics,
        IReadOnlyDictionary<string, string>? relicNames = null,
        IReadOnlyList<ShopItem>? potions = null,
        IReadOnlyDictionary<string, EntityMetric>? potionMetrics = null,
        IReadOnlyDictionary<string, string>? potionNames = null,
        int removalPrice = 0)
    {
        var cardAssessment = cards.Count > 0
            ? DeckBuildScoring.Evaluate(context, cards.Select(x => x.Id), catalog, cardMetrics)
            : new BuildAssessment("", [], [], context.AverageCost, 0, []);
        var risk = SegmentRiskModel.Assess(context);
        decimal? segRisk = risk.IsAvailable ? risk.Probability : null;
        var scoredRelics = relics.Select(item => RelicAdvisor.Score(context, item.Id, relicMetrics, relicNames, segRisk)).ToArray();
        var scoredPotions = potions is { Count: > 0 }
            ? PotionAdvisor.Rate(context, potions.Select(x => (x.Id, x.Price)).ToArray(),
                potionMetrics ?? new Dictionary<string, EntityMetric>(), potionNames, segRisk)
            : [];

        var removal = DeckActionPlanner.Removal(context, catalog);
        var spendable = BasketBudget(context.Gold, removal, removalPrice);
        var reserved = Math.Max(0, context.Gold - spendable);

        var combined = cardAssessment.Offers
            .Select(score =>
            {
                var item = cards.First(x => AdvisorIds.NormalizeId(x.Id) == AdvisorIds.NormalizeId(score.Id));
                return (score.Id, score.Name, Score: score.Final, item.Price);
            })
            .Concat(scoredRelics.Select((score, idx) => (score.Id, score.Name, Score: score.Final, relics[idx].Price)))
            .ToArray();

        var indices = BasketIndices(spendable, combined.Select(x => (x.Name, x.Score, x.Price)).ToArray());
        var basketIds = indices.Select(i => combined[i].Id).ToArray();
        var basketCost = indices.Sum(i => combined[i].Price);

        return new ShopPlan(context.Gold, reserved, removal, basketIds, basketCost,
            cardAssessment.Offers, scoredRelics, scoredPotions);
    }

    internal static IReadOnlyList<int> BasketIndices(int gold, IReadOnlyList<(string Name, decimal Score, int Price)> source)
    {
        var candidates = source.Select((x, i) => (Item: x, Index: i))
            .Where(x => x.Item.Price > 0 && x.Item.Price <= gold && x.Item.Score >= 55m)
            .OrderByDescending(x => x.Item.Score)
            .Take(12)
            .ToArray();
        if (gold <= 0 || candidates.Length == 0) return [];
        decimal bestUtility = 0;
        var bestCost = 0;
        var bestMask = 0;
        for (var mask = 1; mask < 1 << candidates.Length; mask++)
        {
            var cost = 0;
            var utility = 0m;
            for (var i = 0; i < candidates.Length; i++)
            {
                if ((mask & (1 << i)) == 0) continue;
                cost += candidates[i].Item.Price;
                utility += candidates[i].Item.Score - 50m;
            }
            if (cost <= gold && (utility > bestUtility || utility == bestUtility && cost < bestCost))
            {
                bestUtility = utility;
                bestCost = cost;
                bestMask = mask;
            }
        }
        return Enumerable.Range(0, candidates.Length)
            .Where(i => (bestMask & (1 << i)) != 0)
            .Select(i => candidates[i])
            .OrderByDescending(x => x.Item.Score)
            .Select(x => x.Index)
            .ToArray();
    }

    internal static int BasketBudget(int gold, DeckActionPlanner.RemovalAdvice? removal, int removalPrice) =>
        removal is { Tier: "S" or "A" } && removalPrice > 0 && removalPrice <= gold ? gold - removalPrice : gold;
}
