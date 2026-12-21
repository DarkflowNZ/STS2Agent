using System.Text.Json;

namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
internal sealed record RouteRisk(string NextNode, decimal Probability);

internal sealed record SegmentRisk(decimal Probability, decimal Low, decimal High, string Confidence, IReadOnlyList<RouteRisk> Routes)
{
    public bool IsAvailable => Routes.Count > 0;
}

// Predicts calibrated P(death or >= 25% max-HP damage in the next 3 map points).
internal static class SegmentRiskModel
{
    internal const string FileName = "segment-risk-v1.data";
    private sealed record Model(decimal Bias, IReadOnlyDictionary<string, decimal> Weights, decimal Slope, decimal Intercept, int TrainEvents, decimal TestEce);
    private static readonly Lazy<Model?> Data = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    public static SegmentRisk Assess(AdvisorRunContext context)
    {
        var model = Data.Value;
        if (model is null) return new(0m, 0m, 0m, "unavailable", []);
        var routes = context.Route.Options.Count > 0
            ? context.Route.Options.Select(x => x.Next).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : ["unknown"];
        var predictions = routes.Select(next => new RouteRisk(next, Predict(model, context, next))).OrderBy(x => x.Probability).ToArray();
        var center = predictions.Average(x => x.Probability);
        var calibrationMargin = Math.Clamp(model.TestEce * 2m + (context.Route.IsKnown ? .03m : .08m), .04m, .18m);
        var low = Math.Max(0m, predictions.Min(x => x.Probability) - calibrationMargin);
        var high = Math.Min(1m, predictions.Max(x => x.Probability) + calibrationMargin);
        var confidence = !context.Route.IsKnown ? "route_unknown"
            : model.TrainEvents >= 500_000 && high - low <= .20m ? "calibrated"
            : "limited";
        return new(center, low, high, confidence, predictions);
    }

    public static string Summary(SegmentRisk risk)
    {
        if (!risk.IsAvailable) return "Next 3-node risk: model unavailable.";
        var routes = risk.Routes.Count <= 1 ? "" : " Options: " + string.Join(", ", risk.Routes.Select(x => $"{x.NextNode} {(x.Probability * 100m):F0}%")) + ".";
        return $"Next 3-node danger risk: {(risk.Probability * 100m):F0}% (range {(risk.Low * 100m):F0}-{(risk.High * 100m):F0}%, {risk.Confidence}).{routes}";
    }

    private static decimal Predict(Model model, AdvisorRunContext context, string next)
    {
        var hpRatio = context.MaxHp <= 0 ? 1m : (decimal)context.Hp / context.MaxHp;
        var character = AdvisorIds.NormalizeCharacter(context.Character);
        var act = Math.Clamp(context.Act, 1, 3);
        var hp = Bucket(hpRatio, .20m, .35m, .50m, .70m, .90m);
        var current = NormalizeNode(context.Route.Current);
        next = NormalizeNode(next);
        var features = new[]
        {
            $"character={character}", $"act={act}", $"act_floor={Math.Min(5, Math.Max(0, (context.Floor - 1) % 18 / 3))}",
            $"hp={hp}", $"deck={Bucket(context.Cards.Count, 12m, 18m, 24m, 30m, 36m)}",
            $"gold={Bucket(context.Gold, 49m, 99m, 149m, 249m)}", $"relics={Bucket(context.Relics.Count, 2m, 5m, 8m, 12m)}",
            $"ascension={Bucket(context.Ascension, 0m, 4m, 9m)}", $"current={current}", $"next={next}",
            $"character_act={character}:{act}", $"act_hp={act}:{hp}", $"next_hp={next}:{hp}", $"next_act={next}:{act}"
        };
        var raw = model.Bias + features.Sum(x => model.Weights.GetValueOrDefault(x));
        var calibrated = model.Slope * raw + model.Intercept;
        return (decimal)(1d / (1d + Math.Exp(-(double)Math.Clamp(calibrated, -40m, 40m))));
    }

    private static Model? Load()
    {
        try
        {
            var json = AdvisorResources.ReadText(FileName);
            if (json is null) return null;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("feature_contract").GetString() != "segment-danger-v1") return null;
            var weights = root.GetProperty("weights").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetDecimal(), StringComparer.Ordinal);
            var calibration = root.GetProperty("calibration");
            var test = root.GetProperty("test");
            return new(
                root.GetProperty("bias").GetDecimal(),
                weights,
                calibration.GetProperty("slope").GetDecimal(),
                calibration.GetProperty("intercept").GetDecimal(),
                root.GetProperty("train_events").GetInt32(),
                test.GetProperty("ece").GetDecimal());
        }
        catch (Exception ex)
        {
            AdvisorHost.Current.Log("SegmentRiskModel load failed: " + ex.Message);
            return null;
        }
    }

    private static int Bucket(decimal value, params decimal[] boundaries) => boundaries.Count(x => value > x);
    private static string NormalizeNode(string value) => string.IsNullOrWhiteSpace(value) ? "unknown" : value.Trim().ToLowerInvariant();
}
