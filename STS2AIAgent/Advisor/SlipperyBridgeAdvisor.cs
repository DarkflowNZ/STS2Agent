namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
// Slippery Bridge is decided by the card at stake and HP price, never survivor-biased HOLD_ON lift.
internal sealed record BridgeCard(string Id, bool Upgraded);

internal sealed record BridgeState(BridgeCard Shown, int HpCost, IReadOnlyList<BridgeCard> NextPool);

internal sealed record BridgeAdvice(bool? HoldOn, string OvercomeReason, string HoldReason);

internal static class SlipperyBridgeAdvisor
{
    internal const string EventId = "SLIPPERY_BRIDGE";
    internal const decimal SafeHpShare = .5m;
    internal const int OrdinaryCostLimit = 5;
    internal const int KeyCostLimit = 8;
    internal const decimal KeyCard = 2m;
    internal const decimal MinimumSaving = 1m;

    internal sealed record CardValue(BridgeCard Card, string Name, bool Free, decimal Delta)
    {
        public decimal Loss => Free ? 0m : Math.Max(0m, Delta);
    }

    public static BridgeAdvice Advise(
        AdvisorRunContext context,
        BridgeState state,
        IReadOnlyDictionary<string, CardDefinition> catalog,
        IReadOnlyDictionary<string, EntityMetric> metrics)
    {
        var cache = new Dictionary<BridgeCard, CardValue>();
        CardValue Value(BridgeCard card) => cache.TryGetValue(card, out var known) ? known : cache[card] = Measure(context, card, catalog, metrics);
        var shown = Value(state.Shown);
        var pool = state.NextPool.Select(Value).ToArray();
        var weakShare = pool.Length == 0 ? 0m : (decimal)pool.Count(x => x.Loss == 0m) / pool.Length;
        var expectedLoss = pool.Length == 0 ? shown.Loss : pool.Average(x => x.Loss);
        var hpAfter = context.Hp - state.HpCost;
        var safe = hpAfter > 0 && hpAfter >= context.MaxHp * SafeHpShare;
        var key = shown.Delta >= KeyCard;
        var saving = shown.Loss - expectedLoss;
        var odds = $"next roll from {pool.Length} cards ({weakShare * 100m:0}% weak/free)";
        var price = $"-{state.HpCost} HP ({Math.Max(0, hpAfter)}/{context.MaxHp} left)";

        if (shown.Free)
            return new(false, $"free removal of starter/curse '{shown.Name}'", $"{price}; do not pay HP to keep '{shown.Name}'");
        if (shown.Loss == 0m)
            return new(false, $"'{shown.Name}' is below take threshold ({TakeSkipModel.Format(shown.Delta)} pp)", $"{price}; do not pay HP for a weak card");
        var label = $"'{shown.Name}' ({TakeSkipModel.Format(shown.Delta)} pp{(key ? ", key card" : "")})";
        if (!safe)
            return new(false, $"lose {label}; HP matters more below 50%", $"{price}; drops below half max HP");
        if (state.HpCost > (key ? KeyCostLimit : OrdinaryCostLimit))
            return new(false, $"lose {label}; hold cost too high", $"{price}; exceeds HP cost cap");
        if (saving < MinimumSaving)
            return new(false, $"lose {label}; next random card is similar on average", $"{price}; {odds}");
        return new(true, $"would lose {label}", $"{price}; {odds}");
    }

    internal static CardValue Measure(
        AdvisorRunContext context,
        BridgeCard card,
        IReadOnlyDictionary<string, CardDefinition> catalog,
        IReadOnlyDictionary<string, EntityMetric> metrics)
    {
        var key = AdvisorIds.NormalizeId(card.Id);
        catalog.TryGetValue(key, out var definition);
        var name = (definition?.Name ?? card.Id) + (card.Upgraded ? "+" : "");
        if (definition is not null && (CardTaxonomy.IsRemovableCurse(definition) || CardTaxonomy.IsStarterStrikeOrDefend(definition)))
        {
            return new(card, name, true, 0m);
        }
        var deck = context.Cards.ToList();
        var index = deck.FindIndex(x => AdvisorIds.NormalizeId(x) == key);
        if (index >= 0) deck.RemoveAt(index);
        var without = context with { Cards = deck };
        var upgraded = card.Upgraded ? new HashSet<string>([key], StringComparer.OrdinalIgnoreCase) : null;
        var offer = DeckBuildScoring.Evaluate(without, [card.Id], catalog, metrics, upgradedOffers: upgraded).Offers.FirstOrDefault();
        return new(card, name, false, offer is null ? 0m : TakeSkipModel.WinDelta(offer));
    }
}
