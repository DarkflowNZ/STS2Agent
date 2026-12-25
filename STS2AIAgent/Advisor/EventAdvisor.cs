using System.Text.Json;

namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
internal static class EventKeys
{
    public static (string? Event, string? Option) Parse(string? textKey)
    {
        if (string.IsNullOrWhiteSpace(textKey)) return (null, null);
        var eventId = textKey.Split('.')[0];
        var marker = textKey.LastIndexOf(".options.", StringComparison.Ordinal);
        var option = marker < 0 ? null : textKey[(marker + ".options.".Length)..].Split('.')[0];
        return (AdvisorIds.NormalizeId(eventId), option is null ? null : AdvisorIds.NormalizeId(option));
    }
}

internal static class EventAdvisor
{
    internal const int MinimumSamples = 100;

    internal sealed record Rated(EventChoice Choice, decimal? Lift, int Samples, string Source, string Note, bool Preferred = false);

    public static string Key(string eventId, string optionId) =>
        AdvisorIds.NormalizeId(eventId) + "|" + AdvisorIds.NormalizeId(optionId);

    public static IReadOnlyList<Rated> Rate(
        IReadOnlyList<EventChoice> choices,
        IReadOnlyDictionary<string, EventOptionMetric> events,
        IReadOnlyDictionary<string, EntityMetric> relics,
        IReadOnlyDictionary<string, string>? relicNames,
        AdvisorRunContext? context = null,
        decimal? segmentRisk = null,
        BridgeAdvice? bridge = null)
    {
        return choices.Select(choice =>
        {
            if (choice.EventId == SlipperyBridgeAdvisor.EventId)
            {
                var hold = choice.OptionId?.StartsWith("HOLD_ON", StringComparison.Ordinal) == true;
                if (bridge is null)
                {
                    return new Rated(choice, null, 0, "bridge", "Slippery Bridge stats are survivor-biased and withheld; evaluate card at stake vs HP cost");
                }
                return hold
                    ? new Rated(choice, null, 0, "bridge", bridge.HoldReason, bridge.HoldOn == true)
                    : new Rated(choice, null, 0, "bridge", bridge.OvercomeReason, bridge.HoldOn == false);
            }

            var candidateRelic = RelicOf(choice, relics, relicNames);
            if (candidateRelic is null && choice.RelicId is { Length: > 0 } directRelic) candidateRelic = directRelic;
            if (candidateRelic is null && context is not null && choice.OptionId is { Length: > 0 } optId
                && AncientRelicValues.Value(context.Character, context.Act, optId) is not null)
            {
                candidateRelic = optId;
            }
            if (candidateRelic is { } relicId)
            {
                var normRelic = AdvisorIds.NormalizeId(relicId);
                var hasOnline = relics.TryGetValue(normRelic, out var relic) && relic.Lift is { };
                var name = relicNames is not null && relicNames.TryGetValue(normRelic, out var localized)
                    ? localized
                    : (hasOnline ? relic!.Name : relicId);
                if (context is not null)
                {
                    if (AncientRelicValues.Value(context.Character, context.Act, relicId) is { } ancient)
                    {
                        decimal deckShift = 0m;
                        if (hasOnline)
                        {
                            var scored = RelicAdvisor.Score(context, relicId, relics, relicNames, segmentRisk);
                            deckShift = (scored.Final - scored.Community) * TakeSkipModel.PointsPerScore;
                        }
                        var value = decimal.Round(ancient.Pp + deckShift, 1);
                        var scope = ancient.ForCharacter ? "character" : "all";
                        return new Rated(choice, value, ancient.Runs, "ancient",
                            $"relic {name}: {TakeSkipModel.Format(value)} pp vs act {Math.Clamp(context.Act, 1, 3)} avg Ancient pick ({ancient.Runs} {scope} runs)");
                    }
                    if (hasOnline)
                    {
                        var scored = RelicAdvisor.Score(context, relicId, relics, relicNames, segmentRisk);
                        var delta = TakeSkipModel.WinDelta(scored);
                        return new Rated(choice, delta, relic!.LiftSamples, "relic",
                            $"relic {name}: {TakeSkipModel.Format(delta)} pp ({scored.Reason})");
                    }
                }
                else if (hasOnline)
                {
                    return new Rated(choice, relic!.Lift, relic.LiftSamples, "relic",
                        $"relic {name}: {TakeSkipModel.Format(relic.Lift!.Value)} pp");
                }
            }

            if (choice.EventId is { } eventId && choice.OptionId is { } optionId &&
                events.TryGetValue(Key(eventId, optionId), out var metric) &&
                metric.Lift is { } lift && metric.LiftSamples >= MinimumSamples)
            {
                return new Rated(choice, lift, metric.LiftSamples, "event",
                    $"{TakeSkipModel.Format(lift)} pp lift, {metric.WinRate:0.#}% wr, {metric.Share:0.#}% pick ({TakeSkipModel.EvidenceLabel(metric.LiftSamples)})");
            }

            return new Rated(choice, null, 0, "local", "no community stats; weigh exact HP/gold/curse cost against deck needs");
        }).ToArray();
    }

    internal static string? RelicOf(EventChoice choice, IReadOnlyDictionary<string, EntityMetric> relics, IReadOnlyDictionary<string, string>? names)
    {
        if (choice.RelicId is { Length: > 0 } direct) return direct;
        if (choice.OptionId is { } option && relics.ContainsKey(AdvisorIds.NormalizeId(option))) return option;
        if (names is null) return null;
        var text = choice.Text.TrimStart();
        return names.Where(x => x.Value.Length >= 3 && relics.ContainsKey(AdvisorIds.NormalizeId(x.Key)) &&
                                text.StartsWith(x.Value, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Value.Length)
            .Select(x => x.Key)
            .FirstOrDefault();
    }

    public static Rated? Best(IReadOnlyList<Rated> rated) =>
        rated.Any(x => x.Source == "bridge")
            ? rated.FirstOrDefault(x => x.Source == "bridge" && x.Preferred && !x.Choice.Lethal)
            : rated.Where(x => x.Lift is not null && !x.Choice.Lethal && TakeSkipModel.EvidenceLabel(x.Samples) != "low")
                .OrderByDescending(x => x.Lift)
                .FirstOrDefault();

    internal static IReadOnlyDictionary<string, EventOptionMetric> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var rows = root.ValueKind == JsonValueKind.Array ? root
            : root.TryGetProperty("rows", out var r) ? r
            : root.TryGetProperty("data", out var d) ? d
            : default;
        var result = new Dictionary<string, EventOptionMetric>(StringComparer.OrdinalIgnoreCase);
        if (rows.ValueKind != JsonValueKind.Array) return result;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            if (!row.TryGetProperty("event", out var e) || e.ValueKind != JsonValueKind.String
                || !row.TryGetProperty("option", out var o) || o.ValueKind != JsonValueKind.String
                || e.GetString() is not { } eventId || o.GetString() is not { } optionId) continue;
            decimal Num(string name) => row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : 0m;
            decimal? lift = row.TryGetProperty("lift", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetDecimal(out var lv) ? lv : null;
            result[Key(eventId, optionId)] = new EventOptionMetric(eventId, optionId, Num("share"), Num("win_rate"), lift, (int)Num("lift_n"));
        }
        return result;
    }
}
