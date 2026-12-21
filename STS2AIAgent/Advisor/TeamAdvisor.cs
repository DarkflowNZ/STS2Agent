namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License). Co-op teammate profiling and adjustments.
internal sealed record TeammateProfile(
    string Character,
    int Cards,
    int HpPercent,
    bool Fragile,
    bool Attacker,
    bool Supporter,
    IReadOnlyList<string> Archetypes)
{
    public string Role => Attacker && !Fragile ? "damage" : Fragile ? "needs_defense" : Supporter ? "support" : "flex";
}

internal static class TeamAdvisor
{
    internal const decimal ProtectBonus = 10m;
    internal const decimal EmpowerBonus = 7m;
    internal const decimal ComboBonus = 6m;
    internal const decimal OverlapPenalty = -6m;

    private static readonly string[] OtherPlayer = ["ANOTHER PLAYER", "OTHER PLAYER", "ALL PLAYERS"];
    private static readonly string[] Protection = ["BLOCK", "HALF", "REDIRECT"];
    private static readonly string[] TeammateAttacks = ["OTHER PLAYERS' ATTACKS", "ANOTHER PLAYER'S", "ANOTHER PLAYER ATTACKS"];

    private static string Text(CardDefinition card) => (card.Id + " " + card.Description).ToUpperInvariant();

    internal static bool TargetsTeam(CardDefinition card) =>
        card.Target is "AnyAlly" or "AllAllies" || OtherPlayer.Any(t => Text(card).Contains(t, StringComparison.Ordinal));

    internal static bool ProtectsTeam(CardDefinition card) =>
        TargetsTeam(card) && Protection.Any(t => Text(card).Contains(t, StringComparison.Ordinal));

    internal static bool RewardsTeammateAttacks(CardDefinition card) =>
        TeammateAttacks.Any(t => Text(card).Contains(t, StringComparison.Ordinal));

    internal static TeammateProfile Profile(TeammateDeck mate, IReadOnlyDictionary<string, CardDefinition> catalog, int act, int floor)
    {
        var deck = mate.Cards.Select(id => catalog.TryGetValue(AdvisorIds.NormalizeId(id), out var card) ? card : null)
            .Where(x => x is not null).Cast<CardDefinition>().ToArray();
        var core = deck.Where(x => !CardTaxonomy.IsStarterStrikeOrDefend(x)).ToArray();
        var coreDefense = core.Count(x => x.Block > 0);
        var coreAttacks = core.Count(x => x.Damage > 0 && x.Type.Contains("attack", StringComparison.OrdinalIgnoreCase));
        var defenseTarget = act switch { <= 1 => floor >= 8 ? 1 : 0, 2 => 2, _ => 3 };
        var hpPercent = mate.MaxHp <= 0 ? 100 : (int)Math.Round(100m * mate.Hp / mate.MaxHp);
        var fragile = hpPercent < 50 || coreDefense < defenseTarget;
        var attacker = coreAttacks >= 2 && coreAttacks >= coreDefense;
        var supporter = core.Count(TargetsTeam) >= 2;
        var archetypes = DeckBuildScoring.DetectArchetypes(mate.Character, deck, floor);
        return new TeammateProfile(mate.Character, mate.Cards.Count, hpPercent, fragile, attacker, supporter, archetypes);
    }

    internal static IReadOnlyList<(decimal Value, string Label)> Adjust(CardDefinition card, string character,
        IReadOnlyList<string> ownArchetypes, IReadOnlyList<TeammateProfile> team, Func<string, bool> matchesArchetype)
    {
        var result = new List<(decimal, string)>();
        if (team.Count == 0) return result;
        if (ProtectsTeam(card) && team.Any(x => x.Fragile)) result.Add((ProtectBonus, "protect_teammate"));
        else if (TargetsTeam(card) && !ProtectsTeam(card) && !RewardsTeammateAttacks(card) && team.Any(x => x.Attacker)) result.Add((EmpowerBonus, "empower_teammate"));
        if (RewardsTeammateAttacks(card) && team.Any(x => x.Attacker)) result.Add((ComboBonus, "teammate_attack_combo"));
        var normalized = AdvisorIds.NormalizeCharacter(character);
        var taken = team.Where(x => AdvisorIds.NormalizeCharacter(x.Character) == normalized)
            .SelectMany(x => x.Archetypes)
            .Where(x => !ownArchetypes.Contains(x))
            .Distinct()
            .ToArray();
        if (!TargetsTeam(card) && taken.Any(matchesArchetype)) result.Add((OverlapPenalty, "teammate_archetype_overlap"));
        return result;
    }

    internal static string Summary(IReadOnlyList<TeammateProfile> team)
    {
        if (team.Count == 0) return "";
        var lines = team.Select(x =>
            $"{x.Character}: {x.Cards} cards, {x.HpPercent}% HP, role={x.Role}" +
            (x.Archetypes.Count > 0 ? $" ({string.Join("+", x.Archetypes)})" : ""));
        return "Team: " + string.Join("; ", lines) + ".";
    }
}
