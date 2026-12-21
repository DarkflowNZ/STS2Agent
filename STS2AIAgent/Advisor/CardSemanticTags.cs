namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License). English-only mechanic tagging.
internal static class CardSemanticTags
{
    public static IReadOnlyList<string> Describe(CardDefinition card, AdvisorRunContext context, decimal final, decimal contextScore,
        IReadOnlyList<CardDefinition> deck, IReadOnlyList<string> archetypes) =>
        Detect(card, context, final, contextScore, deck, archetypes).Take(8).ToArray();

    internal static bool IsNaturallyRepeatable(CardDefinition card)
    {
        var text = (card.Id + " " + card.Description + " " + string.Join(' ', card.Tags)).ToUpperInvariant();
        return Has(text, "STACKABLE", "PERFECTED_STRIKE", "CLAW", "PRESSURE_POINTS", "SEARING_BLOW", "RAMPAGE", "FOR EACH COPY", "EACH STRIKE") ||
               card.Tags.Any(x => Normalize(x) is "STACKABLE" or "DUPLICATE_OK");
    }

    internal static IReadOnlyList<string> Detect(CardDefinition card, AdvisorRunContext context, decimal final, decimal contextScore,
        IReadOnlyList<CardDefinition> deck, IReadOnlyList<string> archetypes)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = (card.Id + " " + card.Description + " " + card.Signals + " " + string.Join(' ', card.Tags)).ToUpperInvariant();
        void Add(string key, params string[] tokens) { if (tokens.Length == 0 || tokens.Any(t => text.Contains(t, StringComparison.Ordinal))) result.Add(key); }
        void Mechanic(string key, params string[] tokens)
        {
            if (!tokens.Any(t => text.Contains(t, StringComparison.Ordinal))) return;
            result.Add(key);
            if (Has(text, "GAIN", "APPLY", "ADD", "CHANNEL", "SUMMON", "CREATE")) result.Add(key + "_PRODUCER");
            if (Has(text, "FOR EACH", "WHENEVER", "CONSUM", "REMOVE")) result.Add(key + "_CONSUMER");
            if (Has(text, "DOUBLE", "INCREASE", "MORE")) result.Add(key + "_AMPLIFIER");
        }

        if (card.Type.Contains("attack", StringComparison.OrdinalIgnoreCase)) result.Add("ATTACK");
        else if (card.Type.Contains("power", StringComparison.OrdinalIgnoreCase)) result.Add("POWER");
        else if (card.Type.Contains("skill", StringComparison.OrdinalIgnoreCase)) result.Add("SKILL");
        if (card.Block > 0) result.Add("BLOCK");
        if (card.Draw > 0) result.Add("DRAW");
        if (card.Energy > 0) result.Add("ENERGY_PRODUCER");
        if (card.Cost == 0) result.Add("ZERO_COST");
        if (card.Cost >= 3) result.Add("HEAVY");
        if (CardTaxonomy.RarityName(card.Rarity) == "Rare") result.Add("RARE");

        Mechanic("POISON", "POISON");
        Mechanic("SHIV", "SHIV");
        Mechanic("DISCARD", "DISCARD");
        Mechanic("CUNNING", "CUNNING");
        Mechanic("EXHAUST", "EXHAUST");
        Mechanic("VULNERABLE", "VULNERABLE");
        Mechanic("WEAK", "WEAK");
        Mechanic("DOOM", "DOOM");
        Mechanic("SOUL", "SOUL");
        Mechanic("STAR", "STAR:", "STARS", "STARCOST", " STAR ");
        Mechanic("FORGE", "FORGE");
        if (RegentColorlessArchetype.IsMatch(card)) result.Add("COLORLESS_CREATION");
        if (RegentColorlessArchetype.IsGenerator(card)) { result.Add("CARD_GEN"); result.Add("COLORLESS_GENERATOR"); }
        if (RegentColorlessArchetype.IsPayoff(card)) { result.Add("CARD_GEN_PAYOFF"); result.Add("COLORLESS_PAYOFF"); }
        if (RegentColorlessArchetype.IsSupport(card)) result.Add("COLORLESS_CONTROL");
        Mechanic("MINION", "MINION", "SKELETON", "SUMMON");
        Mechanic("ORB", "ORB");
        Mechanic("VOLATILE", "VOLATILE");
        Add("LIGHTNING", "LIGHTNING");
        Add("FROST", "FROST");
        Add("DARK", "DARK_ORB", "DARK");
        Add("PLASMA", "PLASMA");
        Add("GLASS", "GLASS_ORB");
        Mechanic("STRENGTH", "STRENGTH");
        Mechanic("DEXTERITY", "DEXTERITY");
        Add("FOCUS", "FOCUS");
        Add("HP_LOSS", "HP_LOSS", "LOSE HP");
        Add("STATUS", "STATUS");
        Add("RETAIN", "RETAIN");
        Add("ETHEREAL", "ETHEREAL");
        Add("RANDOM", "RANDOM");
        Add("REPLAY", "REPLAY", "AGAIN");
        Add("RETURN", "RETURN");
        Add("INNATE", "INNATE");
        Add("X_COST", "X_COST");
        Add("AOE", "ALL ENEM", "AOE");
        Add("DEBUFF", "DEBUFF");
        Add("FRAIL", "FRAIL");
        Add("THORNS", "THORNS");
        Add("HEAL", "HEAL");
        Add("MULTI_HIT", "TIMES");
        Add("SCALING", "EACH TURN", "PERMANENT");

        if (archetypes.Any(a => DeckBuildScoring.CardMatchesArchetype(card, a))) result.Add("ARCHETYPE_FIT");
        if (archetypes.Count >= 2 && archetypes.Count(a => DeckBuildScoring.CardMatchesArchetype(card, a)) >= 2) result.Add("BRIDGE");
        if (contextScore >= 20) result.Add("SHORE_UP");
        if (contextScore > 0) result.Add("SYNERGY");
        else if (contextScore < 0) result.Add("OFF_SYNERGY");

        if (final >= 90) { result.Add("TOP_PICK"); result.Add("CORE"); }
        else if (final >= 78) result.Add("RECOMMENDED");
        else if (final >= 65) result.Add("SITUATIONAL");
        else result.Add("NOT_RECOMMENDED");

        var cardKey = AdvisorIds.NormalizeId(card.Id);
        var copies = deck.Count(x => AdvisorIds.NormalizeId(x.Id) == cardKey);
        if (copies > 0 && IsNaturallyRepeatable(card)) { result.Add("STACKABLE"); result.Add("DUPLICATE_OK"); }
        else if (copies == 1) result.Add("DUPLICATE");
        else if (copies == 2) result.Add("DUPLICATE_HEAVY");
        else if (copies >= 3) result.Add("DUPLICATE_EXCESS");

        if (deck.Count >= 20 && contextScore <= 0) result.Add("BLOAT");
        if (card.Cost <= 1 && (card.Damage >= 8 || card.Block >= 8 || card.Draw >= 2)) result.Add("EFFICIENT");
        if (context.Act == 1 && card.Damage > 0) result.Add("EARLY_VALUE");
        if (context.Act >= 2 && (result.Contains("SCALING") || card.Type.Contains("power", StringComparison.OrdinalIgnoreCase))) result.Add("LATE_VALUE");
        return result.OrderBy(TagPriority).ThenBy(x => x).ToArray();
    }

    private static int TagPriority(string key) => key switch
    {
        "TOP_PICK" or "CORE" or "SHORE_UP" => 0,
        "ARCHETYPE_FIT" or "BRIDGE" or "SYNERGY" => 1,
        "NOT_RECOMMENDED" or "OFF_SYNERGY" or "BLOAT" or "DUPLICATE_EXCESS" => 2,
        _ => 5
    };

    private static string Normalize(string value) => value.Trim().Replace('-', '_').Replace(' ', '_').ToUpperInvariant();
    private static bool Has(string text, params string[] tokens) => tokens.Any(t => text.Contains(t, StringComparison.Ordinal));
}
