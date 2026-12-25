namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
// Value of an Ancient relic at the moment it is chosen (act-specific win-rate delta vs average
// Ancient pick of the same character at the same act start, fitted on 174k v0.111.x runs).
internal static partial class AncientRelicValues
{
    internal const int MinimumCharacterRuns = 150;

    internal static string Key(string relicId) => AdvisorIds.CompactUpper(relicId);

    internal static readonly IReadOnlySet<string> ChangedSinceTable = new HashSet<string>(StringComparer.Ordinal);

    internal static (decimal Pp, int Runs, bool ForCharacter)? Value(string? character, int act, string relicId)
    {
        var relic = Key(relicId);
        if (ChangedSinceTable.Contains(relic)) return null;
        var stage = Math.Clamp(act, 1, 3);
        if (character is { Length: > 0 } && Table.TryGetValue($"{AdvisorIds.NormalizeCharacter(character)}:{stage}:{relic}", out var own) && own.Runs >= MinimumCharacterRuns)
        {
            return (own.Pp, own.Runs, true);
        }
        return Table.TryGetValue($"all:{stage}:{relic}", out var all) ? (all.Pp, all.Runs, false) : null;
    }
}

// Held-out verified relic x card synergies (DiD per character x act on 134k v0.111.x runs).
internal static class RelicSynergies
{
    internal sealed record Synergy(string Relic, string Feature, decimal Pp, string Text);

    internal static readonly IReadOnlyList<Synergy> Verified =
    [
        new("MUMMIFIEDHAND", "type:power", 2.34m, "Mummified Hand: playing a Power makes a card in hand free"),
        new("REDMASK", "power:WEAK", -2.77m, "Red Mask already applies Weak to all enemies"),
    ];

    internal static bool HasFeature(CardDefinition card, string feature) => feature switch
    {
        "type:power" => card.Type.Contains("power", StringComparison.OrdinalIgnoreCase),
        "type:attack" => card.Type.Contains("attack", StringComparison.OrdinalIgnoreCase),
        "type:skill" => card.Type.Contains("skill", StringComparison.OrdinalIgnoreCase),
        _ when feature.StartsWith("power:", StringComparison.Ordinal) =>
            card.Signals.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(feature["power:".Length..], StringComparer.OrdinalIgnoreCase),
        _ => false
    };

    internal static IEnumerable<(decimal Points, string Text)> For(CardDefinition card, IEnumerable<string> relics)
    {
        var held = relics.Select(AncientRelicValues.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var synergy in Verified)
        {
            if (held.Contains(synergy.Relic) && HasFeature(card, synergy.Feature))
            {
                yield return (decimal.Round(synergy.Pp / TakeSkipModel.PointsPerScore, 1), synergy.Text);
            }
        }
    }
}
