using System.Text.Json;

namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
// Community lift for campfire Rest is survivor-biased (65% of rests happen at low HP); this
// compares effective heal weighted by next-3-node risk against the best upgrade on the shared
// action point scale.
internal static class CampfireAdvisor
{
    internal const string Heal = "HEAL";
    internal const string Smith = "SMITH";
    internal const string Dig = "DIG";
    internal const string Lift = "LIFT";
    internal const string Cook = "COOK";
    internal const string Clone = "CLONE";
    internal const string Hatch = "HATCH";
    internal const string Kindle = "KINDLE";
    internal const string Mend = "MEND";

    internal sealed record CampfireExtras(
        int? GiryaLifts = null,
        int CloneCards = 0,
        int? KindleLeft = null,
        int RemovalTargets = 0,
        decimal? WeakestTeammateHp = null)
    {
        public static readonly CampfireExtras None = new();
    }

    internal sealed record RankedOption(string OptionId, decimal Value, string Reason);

    internal sealed record Advice(
        string? Recommended,
        decimal RestValue,
        decimal UpgradeValue,
        string? UpgradeTargetId,
        string? UpgradeTargetName,
        IReadOnlyList<RankedOption> Ranked,
        bool HasMiniatureTent);

    private const decimal HealPoints = 30m;

    public static decimal RestValue(AdvisorRunContext context, decimal healAmount, decimal segmentRisk)
    {
        if (context.MaxHp <= 0) return 0m;
        var missing = Math.Max(0, context.MaxHp - context.Hp);
        var effective = Math.Min(healAmount, missing) / context.MaxHp;
        var bossNext = context.Route.Options.Any(x => x.Next == "boss") || context.Route.Current == "boss";
        var weight = .6m + 1.6m * Math.Clamp(segmentRisk, 0m, 1m) + (bossNext ? .6m : 0m);
        var value = effective * HealPoints * weight;
        if (context.Hp * 3 <= context.MaxHp && effective > 0) value += 15m;
        return decimal.Round(value, 1);
    }

    internal static bool HasRelic(AdvisorRunContext context, string compactId) =>
        context.Relics.Any(id => AdvisorIds.CompactUpper(id) == compactId);

    internal static (decimal Points, string Note) RestBonus(AdvisorRunContext context)
    {
        var points = 0m;
        var notes = new List<string>();
        if (HasRelic(context, "DREAMCATCHER")) { points += 4m; notes.Add("Dream Catcher: card reward"); }
        if (HasRelic(context, "TINYMAILBOX")) { points += 3m; notes.Add("Tiny Mailbox: 2 potions"); }
        if (HasRelic(context, "STONEHUMIDIFIER")) { points += 3m; notes.Add("Stone Humidifier: +5 max HP"); }
        return (points, string.Join(", ", notes));
    }

    internal static (decimal Value, string Why) OptionValue(string id, AdvisorRunContext context, CampfireExtras extras)
    {
        var late = context.Act >= 3 ? -3m : context.Act <= 1 ? 3m : 0m;
        switch (id)
        {
            case Dig:
                return (12m + late, "random relic is usually stronger than an average upgrade, especially early");
            case Lift:
            {
                var left = extras.GiryaLifts is { } done ? Math.Max(0, 3 - done) : 3;
                var attacks = Math.Min(6m, context.AttackCards / 2m);
                return left <= 0
                    ? (0m, "Girya already lifted 3 times")
                    : (8m + attacks + late * 2m / 3m, $"+1 Strength every combat ({left} lifts left)");
            }
            case Cook:
            {
                var targets = Math.Min(2, extras.RemovalTargets);
                var value = targets * 9m + 5m / 3m - (2 - targets) * 6m;
                return (decimal.Round(value, 1), targets == 2
                    ? "removes 2 weak cards and grants +5 max HP"
                    : targets == 1
                        ? "removes 1 weak card and 1 good card; +5 max HP"
                        : "no weak removal targets; would lose good cards");
            }
            case Clone:
                return extras.CloneCards <= 0
                    ? (0m, "no Clone-enchanted cards in deck")
                    : (Math.Min(24m, extras.CloneCards * 7m), $"clones {extras.CloneCards} Clone-enchanted card(s)");
            case Hatch:
                return (14m + late, "grants pet relic for the rest of the run");
            case Kindle:
            {
                if (extras.KindleLeft is not { } left) return (0m, "candle charges unknown");
                return (Math.Max(0m, (5 - left) * 3.5m),
                    left <= 0 ? "candle is out: +1 energy for 5 combats" : $"rekindles candle (+{5 - left} combats of +1 energy)");
            }
            case Mend:
            {
                if (extras.WeakestTeammateHp is not { } share) return (0m, "teammate HP unknown");
                var value = share <= 1m / 3m ? 20m : Math.Max(0m, (1m - share) * 12m);
                return (decimal.Round(value, 1), $"weakest teammate at {share * 100m:0}% HP");
            }
            default:
                return (0m, "special option; evaluate from description");
        }
    }

    public static Advice Advise(
        AdvisorRunContext context,
        IReadOnlyList<string> options,
        decimal? healAmount,
        decimal? segmentRisk,
        (string Id, string Name, decimal Value)? upgrade,
        CampfireExtras? extras = null)
    {
        extras ??= CampfireExtras.None;
        var ids = options.Select(x => x.ToUpperInvariant()).Distinct().ToArray();
        var risk = segmentRisk ?? .2m;
        var heal = healAmount ?? Math.Round(context.MaxHp * .3m);
        var restBonus = RestBonus(context);
        var rest = ids.Contains(Heal) ? RestValue(context, heal, risk) + restBonus.Points : 0m;
        var smith = ids.Contains(Smith) && upgrade is { } best ? best.Value : 0m;

        var values = new Dictionary<string, (decimal Value, string Why)>(StringComparer.Ordinal);
        if (ids.Contains(Heal))
        {
            var effectiveHeal = Math.Min(heal, Math.Max(0, context.MaxHp - context.Hp));
            var why = $"heals {effectiveHeal:0} HP at {risk * 100m:0}% 3-node risk";
            if (restBonus.Note.Length > 0) why += $"; {restBonus.Note}";
            if (context.Hp * 3 <= context.MaxHp) why += "; low HP danger";
            values[Heal] = (rest, why);
        }
        if (ids.Contains(Smith))
        {
            values[Smith] = (smith, upgrade is { } u ? $"upgrade {u.Name}" : "no upgradable card");
        }
        foreach (var id in ids.Where(x => x is not Heal and not Smith))
        {
            values[id] = OptionValue(id, context, extras);
        }

        var ranked = values
            .OrderByDescending(x => x.Value.Value)
            .ThenBy(x => x.Key == Smith ? 0 : x.Key == Heal ? 1 : 2)
            .Select(x => new RankedOption(x.Key, x.Value.Value, x.Value.Why))
            .ToArray();

        string? recommended = null;
        if (ranked.Length > 0 && ranked[0].Value > 0 && !(ranked[0].OptionId == Smith && upgrade is null))
        {
            recommended = ranked[0].OptionId;
        }
        else if (ids.Contains(Heal))
        {
            recommended = Heal;
        }
        else if (ids.Contains(Smith) && upgrade is not null)
        {
            recommended = Smith;
        }

        return new Advice(recommended, rest, smith, upgrade?.Id, upgrade?.Name, ranked, HasRelic(context, "MINIATURETENT"));
    }

    internal static IReadOnlyDictionary<string, CampfireMetric> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var rows = root.ValueKind == JsonValueKind.Array ? root : root.TryGetProperty("rows", out var r) ? r : default;
        var result = new Dictionary<string, CampfireMetric>(StringComparer.OrdinalIgnoreCase);
        if (rows.ValueKind != JsonValueKind.Array) return result;
        foreach (var row in rows.EnumerateArray())
        {
            if (!row.TryGetProperty("choice", out var c) || c.GetString() is not { } choice) continue;
            decimal Num(string name) => row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m;
            decimal? lift = row.TryGetProperty("lift", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetDecimal() : null;
            var name = row.TryGetProperty("name", out var n) && n.GetString() is { } text ? text : choice;
            result[choice.ToUpperInvariant()] = new CampfireMetric(choice, name, Num("share"), Num("win_rate"), lift, (int)Num("lift_n"), Num("low_hp_share"));
        }
        return result;
    }
}
