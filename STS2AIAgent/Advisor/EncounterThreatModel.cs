namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
internal sealed record ThreatAssessment(string Name, IReadOnlyList<string> Priorities, string Explanation)
{
    public int RoutePressure { get; init; }
    public string NextNode { get; init; } = "unknown";
    public IReadOnlyList<string> RouteChoices { get; init; } = [];
}

internal static class EncounterThreatModel
{
    public static ThreatAssessment Assess(AdvisorRunContext context)
    {
        var route = context.Route;
        var choices = route.Options.Select(option => string.Join(" -> ", option.Nodes)).ToArray();
        var next = route.Options.OrderByDescending(x => x.Pressure).FirstOrDefault()?.Next ?? "unknown";
        var pressure = route.Options.Select(x => x.Pressure).DefaultIfEmpty(0).Max();
        if (string.IsNullOrWhiteSpace(context.Boss))
        {
            var priorities = next is "elite" or "boss" ? new[] { "frontloaded_damage", "defense" } : Array.Empty<string>();
            return new("unknown boss", priorities, route.IsKnown ? "route known; boss profile unknown" : "route and upcoming threat unknown")
            { RoutePressure = pressure, NextNode = next, RouteChoices = choices };
        }

        var boss = context.Boss.ToUpperInvariant();
        if (Has(boss, "KIN", "KAISER_CRAB", "QUEEN"))
        {
            return WithRoute(new(context.Boss, ["aoe_damage", "frontloaded_damage", "defense"], "multi-target fight rewards tempo and sustained block"), route, pressure, next, choices);
        }
        if (Has(boss, "WATERFALL_GIANT", "LAGAVULIN_MATRIARCH", "INSATIABLE", "AEONGLASS"))
        {
            return WithRoute(new(context.Boss, ["scaling", "defense", "draw"], "long fight tests scaling and deck consistency"), route, pressure, next, choices);
        }
        if (Has(boss, "VANTOM", "KNOWLEDGE_DEMON", "TEST_SUBJECT", "SOUL_FYSH"))
        {
            return WithRoute(new(context.Boss, ["draw", "defense", "frontloaded_damage"], "disruption and pressure reward consistent hands"), route, pressure, next, choices);
        }
        return WithRoute(new(context.Boss, ["defense", "frontloaded_damage"], "balanced preparation for boss fight"), route, pressure, next, choices);
    }

    public static decimal Adjustment(CardDefinition card, ThreatAssessment threat)
    {
        if (threat.Priorities.Count == 0) return 0m;
        var text = (card.Id + " " + card.Description).ToUpperInvariant();
        var matches = 0;
        if (threat.Priorities.Contains("aoe_damage") && text.Contains("ALL ENEM", StringComparison.Ordinal)) matches++;
        if (threat.Priorities.Contains("frontloaded_damage") && card.Damage > 0 && card.Cost <= 2) matches++;
        if (threat.Priorities.Contains("defense") && card.Block > 0) matches++;
        if (threat.Priorities.Contains("draw") && card.Draw > 0) matches++;
        if (threat.Priorities.Contains("scaling") &&
            (card.Type.Contains("power", StringComparison.OrdinalIgnoreCase) || Has(text, "EACH TURN", "WHENEVER", "FOCUS", "STRENGTH"))) matches++;
        return Math.Min(6m, matches * 3m);
    }

    public static string Summary(ThreatAssessment threat)
    {
        var route = threat.RouteChoices.Count == 0 ? "" : $" Route: {string.Join(" | ", threat.RouteChoices)}.";
        return threat.Priorities.Count == 0
            ? $"Threat: {threat.Explanation}.{route}"
            : $"Boss: {threat.Name}. Next: {threat.NextNode}. Priorities: {string.Join(", ", threat.Priorities)} ({threat.Explanation}).{route}";
    }

    private static ThreatAssessment WithRoute(ThreatAssessment threat, RouteSnapshot route, int pressure, string next, IReadOnlyList<string> choices) =>
        threat with { RoutePressure = pressure, NextNode = next, RouteChoices = choices };

    private static bool Has(string text, params string[] tokens) => tokens.Any(x => text.Contains(x, StringComparison.Ordinal));
}
