namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
internal enum AdvisorActionKind { Take, Skip, Remove, Upgrade, Rest, SaveGold }

internal sealed record PlannedAction(AdvisorActionKind Kind, string Target, decimal Delta, string Reason);

internal static class DeckActionPlanner
{
    internal sealed record RemovalAdvice(string? Target, string Tier, string Reason);

    internal static IReadOnlyList<PlannedAction> Evaluate(AdvisorRunContext context, BuildAssessment assessment,
        IReadOnlyDictionary<string, CardDefinition> catalog)
    {
        var result = new List<PlannedAction>();
        var verdict = TakeSkipModel.Evaluate(assessment);
        result.Add(new(AdvisorActionKind.Skip, "", 0m, "keeps deck unchanged"));
        if (verdict.Best is not null)
        {
            result.Add(new(AdvisorActionKind.Take, verdict.Best.Name,
                decimal.Round(verdict.WinDelta / TakeSkipModel.PointsPerScore, 0),
                "card value vs skip threshold"));
        }

        var remove = RemovalCandidate(context.Cards, catalog);
        if (remove is not null)
        {
            var excess = Math.Max(0, context.Cards.Count - RunHistoryInsights.ExpectedDeckSize(context.Character, context.Floor));
            result.Add(new(AdvisorActionKind.Remove, remove, 10m + Math.Min(18m, excess * 2m), "improves draw quality"));
        }

        var upgrade = UpgradeCard(context, catalog);
        if (upgrade is not null)
        {
            result.Add(new(AdvisorActionKind.Upgrade, upgrade.Name, UpgradeValue(upgrade), "strengthens deck without adding bloat"));
        }

        var segmentRisk = SegmentRiskModel.Assess(context);
        result.Add(new(AdvisorActionKind.Rest, "",
            decimal.Round(CampfireAdvisor.RestValue(context, Math.Round(context.MaxHp * .3m), segmentRisk.IsAvailable ? segmentRisk.Probability : .2m), 0),
            "reduces near-term lethal risk"));
        result.Add(new(AdvisorActionKind.SaveGold, "", context.Gold < 150 ? 7m : 3m, "preserves flexibility for future shops"));
        return result;
    }

    internal static RemovalAdvice Removal(AdvisorRunContext context, IReadOnlyDictionary<string, CardDefinition> catalog)
    {
        var target = RemovalCandidate(context.Cards, catalog);
        if (target is null) return new(null, "D", "no clear removal target; save gold for purchases");
        var cards = context.Cards
            .Select(id => catalog.TryGetValue(AdvisorIds.NormalizeId(id), out var card) ? card : null)
            .Where(x => x is not null).Cast<CardDefinition>();
        if (cards.Any(x => x.Name == target && CardTaxonomy.IsRemovableCurse(x)))
        {
            return new(target, "S", "removable curse or status; removing it is almost always top value");
        }
        var expected = RunHistoryInsights.ExpectedDeckSize(context.Character, context.Floor);
        return context.Cards.Count >= expected
            ? new(target, "A", $"deck is at or above target size ({context.Cards.Count}/{expected}); starter card dilutes draws")
            : new(target, "B", "starter card is weaker than rewards, though deck is still lean");
    }

    internal static int RemovalTargets(IEnumerable<string> ids, IReadOnlyDictionary<string, CardDefinition> catalog)
    {
        var cards = ids.Select(id => catalog.TryGetValue(AdvisorIds.NormalizeId(id), out var card) ? card : null)
            .Where(x => x is not null).Cast<CardDefinition>().ToArray();
        return Math.Min(2, cards.Count(CardTaxonomy.IsRemovableCurse) + cards.Count(CardTaxonomy.IsStarterStrikeOrDefend));
    }

    private static string? RemovalCandidate(IEnumerable<string> ids, IReadOnlyDictionary<string, CardDefinition> catalog)
    {
        var cards = ids.Select(id => catalog.TryGetValue(AdvisorIds.NormalizeId(id), out var card) ? card : null)
            .Where(x => x is not null).Cast<CardDefinition>().ToArray();
        var curse = cards.FirstOrDefault(CardTaxonomy.IsRemovableCurse);
        if (curse is not null) return curse.Name;
        var strikes = cards.Where(x => CardTaxonomy.IsStarterCopy(x, "STRIKE")).ToArray();
        var defends = cards.Where(x => CardTaxonomy.IsStarterCopy(x, "DEFEND")).ToArray();
        if (strikes.Length > 0 && cards.Count(x => x.Damage > 0) >= 5) return strikes[0].Name;
        if (defends.Length > 0 && cards.Count(x => x.Block > 0) >= 5) return defends[0].Name;
        return null;
    }

    internal static decimal UpgradeValue(CardDefinition card) => Math.Clamp(UpgradePriority(card) * 2m, 4m, 24m);

    internal static (string Id, string Name, decimal Value)? BestUpgrade(AdvisorRunContext context, IReadOnlyDictionary<string, CardDefinition> catalog) =>
        UpgradeCard(context, catalog) is { } card ? (card.Id, card.Name, UpgradeValue(card)) : null;

    private static CardDefinition? UpgradeCard(AdvisorRunContext context, IReadOnlyDictionary<string, CardDefinition> catalog)
    {
        var ids = context.CardStates.Count > 0
            ? context.CardStates.Where(x => x.CanUpgrade).Select(x => x.Id)
            : context.Cards;
        return ids
            .Select(id => catalog.TryGetValue(AdvisorIds.NormalizeId(id), out var card) ? card : null)
            .Where(x => x is not null && !CardTaxonomy.IsStarterStrikeOrDefend(x) &&
                        !x.Type.Contains("curse", StringComparison.OrdinalIgnoreCase) &&
                        !x.Type.Contains("status", StringComparison.OrdinalIgnoreCase))
            .Cast<CardDefinition>()
            .OrderByDescending(UpgradePriority)
            .FirstOrDefault();
    }

    private static int UpgradePriority(CardDefinition card) =>
        (int)Math.Round(CardUpgrades.Value(card)) +
        (card.Type.Contains("power", StringComparison.OrdinalIgnoreCase) ? 3 : 0) +
        (CardTaxonomy.RarityName(card.Rarity) == "Rare" ? 2 : 0);
}
