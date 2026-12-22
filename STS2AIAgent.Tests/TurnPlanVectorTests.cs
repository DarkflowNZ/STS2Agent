using System.Text.Json;
using STS2AIAgent.Agent;

namespace STS2AIAgent.Tests;

/// <summary>
/// Runs the whole-turn plan vectors shared with the Python MCP server
/// (<c>mcp_server/tests/fixtures/turn_plan_vectors.json</c>), so the two implementations of
/// <see cref="TurnPlanPolicy"/> cannot disagree about a plan (W3/W10).
/// </summary>
internal static class TurnPlanVectorTests
{
    private const string VectorsPath = "mcp_server/tests/fixtures/turn_plan_vectors.json";

    private static JsonElement Vectors() => JsonDocument.Parse(AgentSourceFixture.Read(VectorsPath)).RootElement.Clone();

    private static string Raw(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText();

    public static void ParseVectors()
    {
        foreach (var vector in Vectors().GetProperty("parse").EnumerateArray())
        {
            var name = vector.GetProperty("name").GetString();
            var plan = TurnPlanPolicy.Parse(Raw(vector.GetProperty("args")));
            var first = vector.GetProperty("first");
            if (first.ValueKind == JsonValueKind.Null)
            {
                Assert.Null(plan.First);
            }
            else
            {
                AssertStep(first, plan.First, name + " (first)");
            }

            if (vector.TryGetProperty("then_count", out var count))
            {
                Assert.Equal(count.GetInt32(), plan.Then.Count, name + ": then count");
            }
            else
            {
                var expected = vector.GetProperty("then").EnumerateArray().ToList();
                Assert.Equal(expected.Count, plan.Then.Count, name + ": then count");
                for (var i = 0; i < expected.Count; i++)
                {
                    AssertStep(expected[i], plan.Then[i], $"{name} (then[{i}])");
                }
            }

            var warnings = vector.GetProperty("warnings").EnumerateArray().Select(item => item.GetString()!).ToList();
            Assert.Equal(string.Join(" | ", warnings), string.Join(" | ", plan.Warnings), name + ": warnings");
        }
    }

    public static void ResolveVectors()
    {
        var vectors = Vectors();
        var state = vectors.GetProperty("resolve_state").GetRawText();
        foreach (var vector in vectors.GetProperty("resolve").EnumerateArray())
        {
            var name = vector.GetProperty("name").GetString();
            var step = TurnPlanPolicy.Parse(vector.GetProperty("step").GetRawText()).First
                ?? throw new Exception(name + ": the step did not parse");
            var resolution = TurnPlanPolicy.Resolve(step, state, vector.GetProperty("require_cid").GetBoolean());
            var expect = vector.GetProperty("expect");
            Assert.Equal(NullableString(expect, "stop_reason"), resolution.StopReason, name + ": stop_reason");
            if (resolution.Ok)
            {
                Assert.Equal(NullableInt(expect, "card_index"), resolution.CardIndex, name + ": card_index");
                Assert.Equal(NullableInt(expect, "target_index"), resolution.TargetIndex, name + ": target_index");
                Assert.Equal(NullableInt(expect, "option_index"), resolution.OptionIndex, name + ": option_index");
            }
        }
    }

    public static void DivergedVectors()
    {
        foreach (var vector in Vectors().GetProperty("diverged").EnumerateArray())
        {
            var name = vector.GetProperty("name").GetString();
            var actual = TurnPlanPolicy.Diverged(Raw(vector.GetProperty("plan_time")), Raw(vector.GetProperty("current")));
            Assert.Equal(NullableString(vector, "expect"), actual, name!);
        }
    }

    public static void TurnPlan_OutOfRangeCidAndIndexRejected()
    {
        const string json = """
            {
              "action": "play_card",
              "card_cid": "4294967296",
              "card_index": "2147483648",
              "target_index": "-2147483649",
              "option_index": "99999999999"
            }
            """;
        var plan = TurnPlanPolicy.Parse(json);
        Assert.NotNull(plan.First);
        Assert.Null(plan.First!.CardCid);
        Assert.Null(plan.First.CardIndex);
        Assert.Null(plan.First.TargetIndex);
        Assert.Null(plan.First.OptionIndex);
        Assert.True(plan.Warnings.Count >= 4, "Expected out-of-range warnings for card_cid and indices.");

        const string validBigCid = """{"action":"play_card","card_cid":"4294967295","card_index":"1"}""";
        var okPlan = TurnPlanPolicy.Parse(validBigCid);
        Assert.Equal((uint?)uint.MaxValue, okPlan.First!.CardCid);
        Assert.Equal(1, okPlan.First.CardIndex);
    }

    public static void TurnPlan_ExpectedSelfHpLossAllowsDeclaredCostOnly()
    {
        const string planJson = """
            {
              "screen": "COMBAT",
              "turn": 1,
              "combat": {
                "player": { "hp": "79/87" },
                "hand": [
                  {
                    "cid": 11,
                    "i": 0,
                    "card_id": "BREAKTHROUGH",
                    "playable": true,
                    "values": [
                      { "name": "Damage", "base_value": 9, "preview": 13 },
                      { "name": "HpLoss", "base_value": 1, "preview": 1 }
                    ]
                  }
                ],
                "enemies": [{ "i": 0, "alive": true, "hittable": true }]
              }
            }
            """;
        const string afterSelfLossJson = """
            {
              "screen": "COMBAT",
              "turn": 1,
              "combat": {
                "player": { "hp": "78/87" },
                "hand": [],
                "enemies": [{ "i": 0, "alive": true, "hittable": true }]
              }
            }
            """;
        const string afterExtraLossJson = """
            {
              "screen": "COMBAT",
              "turn": 1,
              "combat": {
                "player": { "hp": "76/87" },
                "hand": [],
                "enemies": [{ "i": 0, "alive": true, "hittable": true }]
              }
            }
            """;

        using var planDoc = JsonDocument.Parse(planJson);
        using var selfLossDoc = JsonDocument.Parse(afterSelfLossJson);
        using var extraLossDoc = JsonDocument.Parse(afterExtraLossJson);
        var step = new PlanStep("play_card", 11, 0, null, null, "Breakthrough");
        var expected = TurnPlanPolicy.ExpectedSelfHpLoss(planDoc.RootElement, step);

        Assert.Equal(1, expected);
        Assert.Null(TurnPlanPolicy.Diverged(planDoc.RootElement, selfLossDoc.RootElement, expected));
        Assert.Equal(TurnPlanStopReasons.TookDamage, TurnPlanPolicy.Diverged(planDoc.RootElement, selfLossDoc.RootElement));
        Assert.Equal(TurnPlanStopReasons.TookDamage, TurnPlanPolicy.Diverged(planDoc.RootElement, extraLossDoc.RootElement, expected));
    }

    private static void AssertStep(JsonElement expected, PlanStep? actual, string? label)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.GetProperty("action").GetString(), actual!.Action, label + ": action");
        Assert.Equal(expected.GetProperty("card_cid").ValueKind == JsonValueKind.Null ? null : (uint?)expected.GetProperty("card_cid").GetUInt32(), actual.CardCid, label + ": card_cid");
        Assert.Equal(NullableInt(expected, "card_index"), actual.CardIndex, label + ": card_index");
        Assert.Equal(NullableInt(expected, "target_index"), actual.TargetIndex, label + ": target_index");
        Assert.Equal(NullableInt(expected, "option_index"), actual.OptionIndex, label + ": option_index");
        Assert.Equal(NullableString(expected, "reason"), actual.Reason, label + ": reason");
    }

    private static int? NullableInt(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    private static string? NullableString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
