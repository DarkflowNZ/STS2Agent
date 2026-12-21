using System.Text.Json;

namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
// Hand-set deck adjustments are multiplied by weights fitted on the 177k-run Spire Codex corpus.
// Keys are translated from the upstream file to English during import so no Cyrillic remains.
internal static class ScoreWeights
{
    internal const string FileName = "score-weights-v1.data";
    internal const string Contract = "score-weights-v1";
    internal const decimal Minimum = 0m;
    internal const decimal Maximum = 3m;

    internal static readonly string[] Keys =
    [
        "needs_block",
        "frontloaded_damage",
        "late_game_scaling",
        "needs_draw",
        "gives_energy",
        "expensive_without_energy",
        "hard_to_play",
        "boss_prep",
        "archetype_synergy",
        "upgraded_offer",
        "duplicate",
        "deck_size",
        "act_value",
        "compound_structural_penalty",
        "similar_situations"
    ];

    private static readonly Lazy<IReadOnlyDictionary<string, decimal>> Bundled = new(LoadBundled);
    private static IReadOnlyDictionary<string, decimal>? _overrideWeights;

    internal static IReadOnlyDictionary<string, decimal>? Override
    {
        get => _overrideWeights;
        set => _overrideWeights = value;
    }

    internal static IReadOnlyDictionary<string, decimal> Current => _overrideWeights ?? Bundled.Value;
    internal static IReadOnlyDictionary<string, decimal> BundledWeights => Bundled.Value;

    // Labels may carry suffixes like "duplicate 2" or "act_value 3".
    internal static string? KeyOf(string label) => Keys.FirstOrDefault(key => label.StartsWith(key, StringComparison.Ordinal));

    internal static decimal For(string label) =>
        KeyOf(label) is { } key && Current.TryGetValue(key, out var weight) ? weight : 1m;

    internal static IReadOnlyDictionary<string, decimal> Parse(string json)
    {
        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("contract", out var contract) || contract.GetString() != Contract) return result;
        if (!root.TryGetProperty("weights", out var weights) || weights.ValueKind != JsonValueKind.Object) return result;
        foreach (var row in weights.EnumerateObject())
        {
            if (!Keys.Contains(row.Name, StringComparer.Ordinal) || row.Value.ValueKind != JsonValueKind.Number) continue;
            var value = row.Value.GetDecimal();
            if (value >= Minimum && value <= Maximum) result[row.Name] = value;
        }
        return result;
    }

    private static IReadOnlyDictionary<string, decimal> LoadBundled()
    {
        try
        {
            var json = AdvisorResources.ReadText(FileName);
            return json is null ? new Dictionary<string, decimal>() : Parse(json);
        }
        catch (Exception ex)
        {
            AdvisorHost.Current.Log("ScoreWeights load failed: " + ex.Message);
            return new Dictionary<string, decimal>();
        }
    }
}
