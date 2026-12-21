using System.Text.Json;

namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
internal static class ArchetypeOptions
{
    public static IReadOnlyList<string> For(string character) => AdvisorIds.NormalizeCharacter(character) switch
    {
        "ironclad" => ["Strength", "Exhaust", "Block", "Self-Damage", "Vulnerable"],
        "silent" => ["Poison", "Shiv", "Discard"],
        "defect" => ["Lightning", "Frost", "Focus", "Zero-Cost"],
        "regent" => ["Stars", "Forge", "Colorless"],
        "necrobinder" => ["Souls", "Doom", "Summon"],
        _ => []
    };
}

internal static class ArchetypeAdvisor
{
    internal const decimal Developed = 20m;
    internal const decimal HybridMinimum = 60m;
    internal const decimal HybridGap = 6m;
    internal const decimal KeyCardBonus = 6m;

    public static ArchetypeDirection? Choose(AdvisorRunContext context, IReadOnlyList<ArchetypeCluster> candidates, bool community)
    {
        var ranked = candidates.Where(x => x.Similarity > 0).OrderByDescending(x => x.Similarity).ToArray();
        if (ranked.Length == 0) return null;
        var top = ranked[0];
        var primary = ranked.FirstOrDefault(x => x.WinRate >= Developed && x.Similarity >= top.Similarity - 10m) ?? top;
        var secondary = ranked.FirstOrDefault(x => !ReferenceEquals(x, primary) && x.WinRate >= Developed && primary.WinRate >= Developed &&
            x.Similarity >= HybridMinimum && x.Similarity >= primary.Similarity - HybridGap);
        var target = primary.WinRate >= Developed ? primary
            : ranked.Where(x => x.WinRate >= Developed && x.Similarity >= 50m).OrderByDescending(x => x.Similarity).FirstOrDefault();
        var owned = context.Cards.Select(AdvisorIds.NormalizeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var aim = target is null ? [] : target.Cards.Concat(secondary?.Cards ?? []).ToArray();
        var keys = aim.Select(x => AdvisorIds.NormalizeId(x.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = aim.Where(x => !owned.Contains(AdvisorIds.NormalizeId(x.Id)))
            .DistinctBy(x => AdvisorIds.NormalizeId(x.Id)).ToArray();
        return new ArchetypeDirection(primary, secondary, missing, keys, community) { Target = target };
    }

    public static (ArchetypeDirection? Direction, IReadOnlyList<ArchetypeCluster> Candidates) Current(
        AdvisorRunContext context,
        CoachAdvice? coach,
        IReadOnlyList<ArchetypeCluster> catalog)
    {
        if (coach is { Candidates.Count: > 0 }) return (Choose(context, coach.Candidates, true), coach.Candidates);
        var local = LocalCandidates(context, catalog);
        return (Choose(context, local, false), local);
    }

    public static IReadOnlyList<ArchetypeCluster> LocalCandidates(AdvisorRunContext context, IReadOnlyList<ArchetypeCluster> catalog)
    {
        var cards = context.Cards.Select(AdvisorIds.NormalizeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var relics = context.Relics.Select(AdvisorIds.NormalizeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static decimal Share(IReadOnlyList<ArchetypeEntity> items, HashSet<string> have) =>
            items.Count == 0 ? 0m : (decimal)items.Count(x => have.Contains(AdvisorIds.NormalizeId(x.Id))) / items.Count;
        return catalog
            .Select(x => x with { Similarity = decimal.Round(100m * (.8m * Share(x.Cards, cards) + .2m * Share(x.Relics, relics)), 1) })
            .Where(x => x.Similarity > 0)
            .OrderByDescending(x => x.Similarity)
            .Take(5)
            .ToArray();
    }

    public static decimal Bonus(ArchetypeDirection? direction, string id, IEnumerable<string> deck)
    {
        if (direction?.Target is not { } target || target.WinRate < Developed || target.Similarity < 50m) return 0m;
        var key = AdvisorIds.NormalizeId(id);
        if (!direction.KeyCards.Contains(key)) return 0m;
        return deck.Any(x => AdvisorIds.NormalizeId(x) == key) ? 0m : KeyCardBonus;
    }

    internal static IReadOnlyList<ArchetypeCluster> ParseClusters(JsonElement rows)
    {
        if (rows.ValueKind != JsonValueKind.Array) return [];
        static IReadOnlyList<ArchetypeEntity> Entities(JsonElement row, string name) =>
            row.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                    .Select(x => new ArchetypeEntity(
                        x.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                        x.TryGetProperty("name", out var n) ? n.GetString() ?? "" : ""))
                    .Where(x => x.Id.Length > 0)
                    .ToArray()
                : [];
        static decimal Number(JsonElement row, string name) =>
            row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m;
        return rows.EnumerateArray().Select(row =>
        {
            var cards = Entities(row, "defining_cards");
            var key = row.TryGetProperty("key", out var k) && k.GetString() is { } text ? text : string.Join("+", cards.Select(x => x.Id));
            var name = row.TryGetProperty("name", out var n) && n.GetString() is { } label ? label : key;
            return new ArchetypeCluster(key, name, Number(row, "similarity"), Number(row, "share"), Number(row, "win_rate"), cards, Entities(row, "defining_relics"));
        }).Where(x => x.Cards.Count > 0).ToArray();
    }

    internal static IReadOnlyList<ArchetypeCluster> ParseCatalog(string json, string character)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("characters", out var characters)) return [];
        var normalized = AdvisorIds.NormalizeCharacter(character);
        foreach (var entry in characters.EnumerateObject())
        {
            if (string.Equals(entry.Name, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return ParseClusters(entry.Value);
            }
        }
        return [];
    }
}
