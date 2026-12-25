using System.Text.Json;

namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License, https://github.com/Tkachov0Vitalii/Build_advisor).

internal sealed record AdvisorRunContext(
    string Character,
    IReadOnlyList<string> Cards,
    IReadOnlyList<string> Relics,
    int Ascension,
    int Act,
    int Floor,
    int Hp,
    int MaxHp,
    int Gold,
    string? Boss,
    decimal AverageCost,
    int AttackCards,
    int SkillCards,
    int PowerCards,
    IReadOnlyList<string> History)
{
    // Spire Codex accepts only "all", "a10", and the A10 win-rate cohorts; "a0".."a9" return 400.
    public string Bracket => Ascension >= 10 ? "a10" : "all";
    public IReadOnlyList<DeckCardState> CardStates { get; init; } = [];
    public RouteSnapshot Route { get; init; } = RouteSnapshot.Empty;
    public int PlayerCount { get; init; } = 1;
    public string? RunSeed { get; init; }
    public IReadOnlyList<string> Potions { get; init; } = [];
    public int PotionSlots { get; init; }
    public bool HasOpenPotionSlot => PotionSlots <= 0 || Potions.Count < PotionSlots;
    public bool IsMultiplayer => PlayerCount > 1;
    public IReadOnlyList<TeammateDeck> Teammates { get; init; } = [];
}

internal sealed record TeammateDeck(string Character, IReadOnlyList<string> Cards, int Hp, int MaxHp);

internal sealed record DeckCardState(string Id, int UpgradeLevel, int MaxUpgradeLevel)
{
    public bool CanUpgrade => UpgradeLevel < MaxUpgradeLevel;
}

internal sealed record RouteOption(IReadOnlyList<string> Nodes)
{
    public string Next => Nodes.FirstOrDefault() ?? "unknown";
    public int Pressure => Nodes.Sum(RouteSnapshot.NodePressure);
}

internal sealed record RouteSnapshot(string Current, IReadOnlyList<RouteOption> Options)
{
    public static readonly RouteSnapshot Empty = new("unknown", []);
    public bool IsKnown => Options.Count > 0;
    public static int NodePressure(string node) => node.ToLowerInvariant() switch
    {
        "boss" => 6,
        "elite" => 4,
        "monster" => 2,
        "unknown" => 1,
        "rest_site" => -2,
        "shop" => -1,
        _ => 0
    };
}

internal sealed record EntityMetric(
    string Id,
    string Name,
    decimal? PickRate,
    decimal WinRate,
    int Samples,
    decimal? CodexScore = null,
    string? Tier = null,
    decimal? Elo = null,
    int Offered = 0,
    int Picked = 0,
    IReadOnlyList<decimal?>? PickRateByAct = null,
    decimal? Lift = null,
    int LiftSamples = 0,
    decimal? UseRate = null);

internal sealed record CardUpgrade(
    int? Cost,
    int Damage,
    int Block,
    int Draw,
    int Energy,
    bool RemovesExhaust,
    bool AddsInnate,
    bool AddsRetain,
    int OtherEffects,
    int Scaling = 0);

internal sealed record CardDefinition(
    string Id,
    string Name,
    string Character,
    string Type,
    int Cost,
    int Damage,
    int Block,
    int Draw,
    int Energy,
    string Rarity,
    string Description,
    IReadOnlySet<string> Tags,
    CardUpgrade? Upgrade = null,
    string Target = "",
    bool MultiplayerOnly = false,
    string Signals = "");

internal sealed record ScoreAdjustment(decimal Value, string Label);

internal sealed record OfferScore(
    string Id,
    string Name,
    decimal Final,
    decimal Community,
    decimal Context,
    string Role,
    string Reason,
    decimal Confidence = 0m,
    string Impact = "",
    string TagText = "",
    IReadOnlyList<ScoreAdjustment>? Adjustments = null,
    decimal? CommunityLift = null,
    int LiftSamples = 0,
    IReadOnlyList<ScoreAdjustment>? RawAdjustments = null)
{
    public TakeSkipFrame? Frame { get; init; }
}

internal readonly record struct TakeSkipFrame(decimal Center, decimal Spread, decimal Bar);

internal sealed record BuildAssessment(
    string Summary,
    IReadOnlyList<string> Needs,
    IReadOnlyList<string> Archetypes,
    decimal AverageCost,
    int SkipScore,
    IReadOnlyList<OfferScore> Offers);

internal sealed record CoachOffer(string Id, string Name, decimal Score, decimal Support);

internal sealed record CoachAdvice(string Archetype, decimal WinRate, IReadOnlyList<CoachOffer> Offers)
{
    public IReadOnlyList<ArchetypeCluster> Candidates { get; init; } = [];
}

internal sealed record ArchetypeEntity(string Id, string Name);

internal sealed record ArchetypeCluster(
    string Key,
    string Name,
    decimal Similarity,
    decimal Share,
    decimal WinRate,
    IReadOnlyList<ArchetypeEntity> Cards,
    IReadOnlyList<ArchetypeEntity> Relics);

internal sealed record ArchetypeDirection(
    ArchetypeCluster Primary,
    ArchetypeCluster? Secondary,
    IReadOnlyList<ArchetypeEntity> Missing,
    IReadOnlySet<string> KeyCards,
    bool Community)
{
    public ArchetypeCluster? Target { get; init; }
    public string Name => Secondary is null ? (Target ?? Primary).Name : Primary.Name + " x " + Secondary.Name;
}

internal sealed record EventOptionMetric(string Event, string Option, decimal Share, decimal WinRate, decimal? Lift, int LiftSamples);

internal sealed record EventChoice(string Text, string? EventId, string? OptionId, string? RelicId, bool Lethal, int Index = -1);

internal sealed record CampfireMetric(string Choice, string Name, decimal Share, decimal WinRate, decimal? Lift, int LiftSamples, decimal LowHpShare);

internal sealed record ShopItem(string Id, int Price);

internal static class CardUpgrades
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
        { "cost", "damage", "block", "cards", "energy", "remove_exhaust", "add_innate", "add_retain", "description_changed" };

    private static readonly HashSet<string> ScalingKeys = new(StringComparer.OrdinalIgnoreCase)
        { "strength", "strengthpower", "dexterity", "dexteritypower", "focus", "focuspower" };

    public static CardUpgrade? Parse(JsonElement row)
    {
        if (!row.TryGetProperty("upgrade", out var upgrade) || upgrade.ValueKind != JsonValueKind.Object) return null;
        int Delta(string name) => upgrade.TryGetProperty(name, out var value) ? ToInt(value) ?? 0 : 0;
        bool Flag(string name) => upgrade.TryGetProperty(name, out var value) && (ToInt(value) ?? 0) != 0;
        int? cost = upgrade.TryGetProperty("cost", out var costValue) ? ToInt(costValue) : null;
        var other = upgrade.EnumerateObject().Count(property => !Known.Contains(property.Name) && !ScalingKeys.Contains(property.Name));
        var scaling = upgrade.EnumerateObject().Where(property => ScalingKeys.Contains(property.Name)).Sum(property => Math.Max(0, ToInt(property.Value) ?? 1));
        return new CardUpgrade(cost, Delta("damage"), Delta("block"), Delta("cards"), Delta("energy"),
            Flag("remove_exhaust"), Flag("add_innate"), Flag("add_retain"), other, scaling);
    }

    private static int? ToInt(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt32(out var number) => number,
        JsonValueKind.String when int.TryParse(value.GetString()?.Trim().TrimStart('+'), out var parsed) => parsed,
        JsonValueKind.True => 1,
        _ => null
    };

    public static CardDefinition Upgraded(CardDefinition card)
    {
        if (card.Upgrade is not { } upgrade) return card;
        return card with
        {
            Cost = upgrade.Cost is { } cost && card.Cost >= 0 ? cost : card.Cost,
            Damage = card.Damage + Math.Max(0, upgrade.Damage),
            Block = card.Block + Math.Max(0, upgrade.Block),
            Draw = card.Draw + Math.Max(0, upgrade.Draw),
            Energy = card.Energy + Math.Max(0, upgrade.Energy)
        };
    }

    public static decimal Value(CardDefinition card)
    {
        if (card.Upgrade is not { } upgrade) return 3m;
        var costCut = upgrade.Cost is { } cost && card.Cost > 0 ? Math.Max(0, card.Cost - cost) : 0;
        var value = costCut * 7m +
                    Math.Min(8m, upgrade.Damage * .6m) + Math.Min(8m, upgrade.Block * .7m) +
                    upgrade.Draw * 5m + upgrade.Energy * 6m +
                    (upgrade.RemovesExhaust ? 5m : 0m) + (upgrade.AddsInnate ? 3m : 0m) + (upgrade.AddsRetain ? 2m : 0m) +
                    Math.Min(6m, upgrade.OtherEffects * 3m) + Math.Min(10m, upgrade.Scaling * 5m);
        return Math.Clamp(value, 2m, 15m);
    }
}

internal static class CardTaxonomy
{
    public static string RarityName(string? value)
    {
        var rarity = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (rarity.Contains("uncommon")) return "Uncommon";
        if (rarity.Contains("rare")) return "Rare";
        if (rarity.Contains("common")) return "Common";
        if (rarity.Contains("basic")) return "Basic";
        if (rarity.Contains("special")) return "Special";
        return string.IsNullOrWhiteSpace(rarity) ? "Unknown" : value!.Trim();
    }

    public static bool IsBasic(CardDefinition card) => RarityName(card.Rarity) == "Basic";

    public static bool IsStarterCopy(CardDefinition card, string token)
    {
        var id = AdvisorIds.NormalizeId(card.Id);
        var exact = id == token || id.StartsWith(token + "_", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(card.Rarity)) return exact;
        return IsBasic(card) && (exact || id.Contains(token, StringComparison.Ordinal));
    }

    public static bool IsEternal(CardDefinition card) =>
        card.Signals.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("ETERNAL", StringComparer.OrdinalIgnoreCase);

    public static bool IsRemovableCurse(CardDefinition card) => !IsEternal(card) &&
        (card.Type.Contains("curse", StringComparison.OrdinalIgnoreCase) || card.Type.Contains("status", StringComparison.OrdinalIgnoreCase));

    public static bool IsStarterStrikeOrDefend(CardDefinition card) =>
        IsStarterCopy(card, "STRIKE") || IsStarterCopy(card, "DEFEND");
}
