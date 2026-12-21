using System.Text.Json;

namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
// Uses bundled offline priors derived from 177k+ public Spire Codex runs (no local .run scanning).
internal sealed record DuplicateInsight(int DuplicateRuns, int DuplicateWins, int SingleRuns, int SingleWins)
{
    public decimal DuplicateWinRate => DuplicateRuns == 0 ? 0 : (decimal)DuplicateWins / DuplicateRuns;
    public decimal SingleWinRate => SingleRuns == 0 ? 0 : (decimal)SingleWins / SingleRuns;
}

internal sealed record DuplicatePreference(decimal Adjustment, int Offers);
internal sealed record ChoicePreference(decimal Rate, int Offers);
internal sealed record SkipDecisionModel(decimal Bias, IReadOnlyDictionary<string, decimal> Weights, decimal Threshold);

internal static class RunHistoryInsights
{
    internal const string FileName = "build-advisor-run-priors.data";

    private sealed record Model(
        IReadOnlyDictionary<string, DuplicateInsight> Duplicates,
        IReadOnlyDictionary<string, DuplicatePreference> DuplicatePreferences,
        IReadOnlyDictionary<string, ChoicePreference> ChoicePreferences,
        IReadOnlyDictionary<string, IReadOnlyDictionary<int, int>> ExpectedDeck,
        SkipDecisionModel? SkipModel,
        int PriorRuns);

    private static readonly Lazy<Model> Priors = new(LoadPriors, LazyThreadSafetyMode.ExecutionAndPublication);

    public static int ExpectedDeckSize(string character, int floor)
    {
        floor = Math.Max(1, floor);
        var key = AdvisorIds.NormalizeCharacter(character);
        if (Priors.Value.ExpectedDeck.TryGetValue(key, out var priorCurve) && priorCurve.Count > 0)
        {
            return priorCurve.OrderBy(x => Math.Abs(x.Key - floor)).First().Value;
        }
        return Math.Clamp(12 + floor / 3, 15, 28);
    }

    public static decimal DeckSizeAdjustment(AdvisorRunContext context, int afterSize)
    {
        var expected = ExpectedDeckSize(context.Character, context.Floor);
        var allowance = context.Act switch { 1 => 2, 2 => 1, _ => 0 };
        var excess = afterSize - expected - allowance;
        var rate = context.Act switch { 1 => 1.5m, 2 => 2.5m, _ => 3.75m };
        return excess <= 0 ? 0m : -Math.Min(36m, excess * rate);
    }

    public static decimal DuplicateAdjustment(string character, string cardId, int copiesAfter, bool repeatable, bool fillsNeed, int act = 1)
    {
        if (copiesAfter <= 1) return 0m;
        var structural = repeatable
            ? copiesAfter switch { 2 => -1.5m, 3 => -4m, _ => -Math.Min(14m, 4m + (copiesAfter - 3) * 2.5m) }
            : copiesAfter switch { 2 => -4m, 3 => -10m, _ => -Math.Min(28m, 10m + (copiesAfter - 3) * 5m) };
        if (act >= 3) structural *= 1.7m;
        else if (act == 2) structural *= 1.3m;
        if (fillsNeed) structural *= .8m;

        var key = AdvisorIds.NormalizeCharacter(character) + "|" + NormalizeCardId(cardId);
        var learned = 0m;
        var preferenceKey = key + "|" + Math.Clamp(act, 1, 3) + "|" + Math.Clamp(copiesAfter - 1, 1, 3);
        if (Priors.Value.DuplicatePreferences.TryGetValue(preferenceKey, out var preference))
        {
            var preferenceReliability = Math.Min(1m, preference.Offers / 150m);
            learned = Math.Clamp(preference.Adjustment * preferenceReliability, -12m, 6m);
        }

        if (!Priors.Value.Duplicates.TryGetValue(key, out var evidence) || evidence.DuplicateRuns < 10 || evidence.SingleRuns < 10)
        {
            return Math.Min(-.5m, structural + learned);
        }

        var delta = evidence.DuplicateWinRate - evidence.SingleWinRate;
        var reliability = Math.Min(1m, Math.Min(evidence.DuplicateRuns, evidence.SingleRuns) / 100m);
        return Math.Min(-.5m, structural + learned + Math.Clamp(delta * 4m * reliability, -4m, 1m));
    }

    public static DuplicateInsight? ForCard(string character, string id) =>
        Priors.Value.Duplicates.GetValueOrDefault(AdvisorIds.NormalizeCharacter(character) + "|" + NormalizeCardId(id));

    public static bool HasReliableDuplicateEvidence(DuplicateInsight? evidence) =>
        evidence is { DuplicateRuns: >= 8, SingleRuns: >= 8 };

    public static decimal? ChoiceSignal(string character, string cardId, int act, int deckSize, int copiesBefore)
    {
        var key = $"{AdvisorIds.NormalizeCharacter(character)}|{NormalizeCardId(cardId)}|{Math.Clamp(act, 1, 3)}|{Math.Min(5, Math.Max(0, deckSize) / 8)}|{Math.Clamp(copiesBefore, 0, 3)}";
        return Priors.Value.ChoicePreferences.TryGetValue(key, out var preference) && preference.Offers >= 20 ? preference.Rate : null;
    }

    public static decimal SkipThreshold => Priors.Value.SkipModel?.Threshold ?? .45m;
    public static int PriorRunCount => Priors.Value.PriorRuns;

    public static decimal? SkipProbability(AdvisorRunContext context, IReadOnlyList<string> offeredIds, IReadOnlyList<decimal?> signals)
    {
        var model = Priors.Value.SkipModel;
        if (model is null || offeredIds.Count < 2) return null;
        const decimal neutral = .24m;
        var values = signals.Select(x => x ?? neutral).ToArray();
        var best = values.Length == 0 ? neutral : values.Max();
        var mean = values.Length == 0 ? neutral : values.Average();
        var expected = ExpectedDeckSize(context.Character, context.Floor);
        var excessBucket = Bucket(context.Cards.Count - expected, -4m, -1m, 2m, 5m, 9m);
        var bestBucket = Bucket(best, .10m, .20m, .30m, .40m, .50m);
        var counts = context.Cards.GroupBy(NormalizeCardId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.Count(), StringComparer.OrdinalIgnoreCase);
        var maxCopies = offeredIds.Select(x => counts.GetValueOrDefault(NormalizeCardId(x))).DefaultIfEmpty(0).Max();
        var character = AdvisorIds.NormalizeCharacter(context.Character);
        var act = Math.Max(1, context.Act);
        var features = new[]
        {
            $"character={character}", $"act={act}",
            $"deck={Bucket(context.Cards.Count, 12m, 18m, 24m, 30m, 36m)}", $"excess={excessBucket}",
            $"best={bestBucket}", $"mean={Bucket(mean, .10m, .20m, .30m, .40m)}", $"copies={Math.Min(3, maxCopies)}",
            $"hp={Bucket(context.MaxHp <= 0 ? 1m : (decimal)context.Hp / context.MaxHp, .25m, .50m, .75m)}",
            $"ascension={Bucket(context.Ascension, 0m, 4m, 9m)}", $"offers={Math.Min(4, offeredIds.Count)}",
            $"act_excess={act}:{excessBucket}", $"best_excess={bestBucket}:{excessBucket}", $"character_act={character}:{act}"
        };
        var logit = model.Bias + features.Sum(x => model.Weights.GetValueOrDefault(x));
        var bounded = Math.Clamp((double)logit, -40d, 40d);
        return (decimal)(1d / (1d + Math.Exp(-bounded)));
    }

    private static Model LoadPriors()
    {
        var evidence = new Dictionary<string, DuplicateInsight>(StringComparer.OrdinalIgnoreCase);
        var preferences = new Dictionary<string, DuplicatePreference>(StringComparer.OrdinalIgnoreCase);
        var choicePreferences = new Dictionary<string, ChoicePreference>(StringComparer.OrdinalIgnoreCase);
        var expectedDeck = new Dictionary<string, IReadOnlyDictionary<int, int>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var json = AdvisorResources.ReadText(FileName);
            if (json is null) return new(evidence, preferences, choicePreferences, expectedDeck, null, 0);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("expected_deck_by_floor", out var curves))
            {
                foreach (var character in curves.EnumerateObject())
                {
                    var curve = new Dictionary<int, int>();
                    foreach (var point in character.Value.EnumerateObject())
                    {
                        if (int.TryParse(point.Name, out var floor) && point.Value.TryGetInt32(out var size))
                        {
                            curve[floor] = size;
                        }
                    }
                    expectedDeck[character.Name.ToLowerInvariant()] = curve;
                }
            }

            if (root.TryGetProperty("duplicates", out var rows))
            {
                foreach (var row in rows.EnumerateArray())
                {
                    var character = row.GetProperty("character").GetString()?.ToLowerInvariant() ?? "";
                    var card = NormalizeCardId(row.GetProperty("card").GetString() ?? "");
                    if (character.Length == 0 || card.Length == 0) continue;
                    evidence[character + "|" + card] = new DuplicateInsight(
                        row.GetProperty("duplicate_runs").GetInt32(),
                        row.GetProperty("duplicate_wins").GetInt32(),
                        row.GetProperty("single_runs").GetInt32(),
                        row.GetProperty("single_wins").GetInt32());
                }
            }

            if (root.TryGetProperty("duplicate_preferences", out var preferenceRows))
            {
                foreach (var row in preferenceRows.EnumerateArray())
                {
                    var character = row.GetProperty("character").GetString()?.ToLowerInvariant() ?? "";
                    var card = NormalizeCardId(row.GetProperty("card").GetString() ?? "");
                    var act = row.GetProperty("act").GetInt32();
                    var copiesBefore = row.GetProperty("copies_before").GetInt32();
                    var offers = row.GetProperty("offers").GetInt32();
                    var adjustment = row.GetProperty("adjustment").GetDecimal();
                    if (character.Length == 0 || card.Length == 0 || offers < 30) continue;
                    preferences[$"{character}|{card}|{act}|{copiesBefore}"] = new DuplicatePreference(adjustment, offers);
                }
            }

            if (root.TryGetProperty("choice_preferences", out var choices))
            {
                foreach (var row in choices.EnumerateObject())
                {
                    if (row.Value.ValueKind != JsonValueKind.Array || row.Value.GetArrayLength() < 2) continue;
                    var rate = row.Value[0].GetDecimal();
                    var offers = row.Value[1].GetInt32();
                    if (offers >= 20) choicePreferences[row.Name] = new ChoicePreference(rate, offers);
                }
            }

            SkipDecisionModel? skipModel = null;
            if (root.TryGetProperty("skip_model", out var skip) &&
                skip.TryGetProperty("feature_contract", out var contract) && contract.GetString() == "skip-v1" &&
                skip.TryGetProperty("bias", out var bias) && skip.TryGetProperty("threshold", out var threshold) &&
                skip.TryGetProperty("weights", out var weightsElement))
            {
                var weights = new Dictionary<string, decimal>(StringComparer.Ordinal);
                foreach (var weight in weightsElement.EnumerateObject()) weights[weight.Name] = weight.Value.GetDecimal();
                skipModel = new SkipDecisionModel(bias.GetDecimal(), weights, threshold.GetDecimal());
            }

            var runs = root.TryGetProperty("runs", out var count) && count.TryGetInt32(out var parsedRuns) ? parsedRuns : 0;
            return new(evidence, preferences, choicePreferences, expectedDeck, skipModel, runs);
        }
        catch (Exception ex)
        {
            AdvisorHost.Current.Log("RunHistoryInsights load failed: " + ex.Message);
            return new(evidence, preferences, choicePreferences, expectedDeck, null, 0);
        }
    }

    private static int Bucket(decimal value, params decimal[] boundaries) => boundaries.Count(boundary => value > boundary);
    private static string NormalizeCardId(string value) => AdvisorIds.NormalizeId(value.Replace("CARD.", "", StringComparison.OrdinalIgnoreCase));
}
