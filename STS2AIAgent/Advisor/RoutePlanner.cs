using System.Text.Json;

namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
// Walks every path from selectable map nodes to the boss with expected encounter damage,
// simulated rests, reward values, danger penalties, and remaining HP at boss.
internal sealed record RouteNode(string Id, string Type, IReadOnlyList<string> Children);
internal sealed record RouteGraph(IReadOnlyList<string> Starts, IReadOnlyDictionary<string, RouteNode> Nodes);
internal sealed record RouteDamage(decimal Monster, decimal Elite, decimal Boss, decimal Fatal = 0m);
internal sealed record NodeForecast(string Id, string Type, decimal Damage, decimal Heal, decimal HpBefore, decimal HpAfter, decimal Danger, bool Rest, bool OnBest);
internal sealed record RoutePath(IReadOnlyList<NodeForecast> Nodes, decimal Score, decimal Rewards, decimal Penalty, decimal HpAtBoss, bool Lethal);
internal sealed record RoutePlan(RoutePath? Best, IReadOnlyList<RoutePath> Top, IReadOnlyDictionary<string, NodeForecast> ByNode, int PathCount);

internal static class RoutePlanner
{
    internal const int PathLimit = 40_000;
    private const decimal DangerFree = .15m;
    private const decimal DangerWeight = 30m;

    // A10 encounter-stats averages for offline/fallback use.
    internal static readonly IReadOnlyDictionary<int, RouteDamage> DefaultDamage = new Dictionary<int, RouteDamage>
    {
        [1] = new(9.7m, 27.9m, 46.0m),
        [2] = new(17.4m, 35.3m, 54.5m),
        [3] = new(14.3m, 28.5m, 62.5m),
    };

    public static decimal Reward(string type, int gold) => type switch
    {
        "monster" => 5m,
        "elite" => 16m,
        "unknown" => 4m,
        "treasure" => 10m,
        "shop" => Math.Min(gold, 250) / 25m,
        _ => 0m
    };

    public static decimal Damage(string type, RouteDamage damage) => type switch
    {
        "monster" => damage.Monster,
        "elite" => damage.Elite,
        "boss" => damage.Boss,
        "unknown" => decimal.Round(damage.Monster * .35m, 1),
        _ => 0m
    };

    public static RoutePlan Plan(AdvisorRunContext context, RouteGraph graph, RouteDamage damage)
    {
        var paths = new List<IReadOnlyList<string>>();
        var perStartLimit = Math.Max(2_000, PathLimit / Math.Max(1, graph.Starts.Count));
        void Walk(string id, List<string> trail, ref int startCount)
        {
            if (startCount >= perStartLimit || !graph.Nodes.TryGetValue(id, out var node) || trail.Contains(id)) return;
            trail.Add(id);
            var children = node.Children.Where(x => graph.Nodes.ContainsKey(x) && !trail.Contains(x)).ToArray();
            if (children.Length == 0 || node.Type == "boss")
            {
                paths.Add(trail.ToArray());
                startCount++;
            }
            else foreach (var child in children) Walk(child, trail, ref startCount);
            trail.RemoveAt(trail.Count - 1);
        }
        foreach (var start in graph.Starts)
        {
            var startCount = 0;
            Walk(start, [], ref startCount);
        }
        var evaluated = paths
            .Select(path => Evaluate(context, path.Select(id => graph.Nodes[id]).ToArray(), damage))
            .OrderByDescending(x => x.Score)
            .ToList();
        var best = evaluated.FirstOrDefault();
        var byNode = new Dictionary<string, NodeForecast>(StringComparer.Ordinal);
        foreach (var path in evaluated)
        {
            foreach (var node in path.Nodes)
            {
                if (!byNode.ContainsKey(node.Id))
                {
                    byNode[node.Id] = node with { OnBest = best is not null && best.Nodes.Any(x => x.Id == node.Id) };
                }
            }
        }
        if (best is not null) best = best with { Nodes = best.Nodes.Select(x => x with { OnBest = true }).ToArray() };
        var top = evaluated.GroupBy(x => x.Nodes.FirstOrDefault()?.Id).Select(g => g.First()).ToArray();
        return new RoutePlan(best, top, byNode, paths.Count);
    }

    internal static RoutePath Evaluate(AdvisorRunContext context, IReadOnlyList<RouteNode> path, RouteDamage damage)
    {
        var maxHp = Math.Max(1, context.MaxHp);
        decimal hp = Math.Max(0, context.Hp);
        var gold = context.Gold;
        decimal rewards = 0m, penalty = 0m;
        var lethal = false;
        var forecasts = new List<NodeForecast>();
        for (var index = 0; index < path.Count; index++)
        {
            var node = path[index];
            var before = hp;
            decimal heal = 0m, danger = 0m;
            var rest = false;
            if (node.Type == "rest_site")
            {
                var nextOptions = index + 1 < path.Count ? [new RouteOption([path[index + 1].Type])] : Array.Empty<RouteOption>();
                var simulated = context with { Hp = (int)Math.Round(hp), Route = new RouteSnapshot("rest_site", nextOptions) };
                var restValue = CampfireAdvisor.RestValue(simulated, Math.Round(maxHp * .3m), .3m);
                rest = restValue > 8m;
                if (rest) { heal = Math.Min(maxHp - hp, Math.Round(maxHp * .3m)); hp += heal; }
                else rewards += 8m;
            }
            else
            {
                rewards += Reward(node.Type, gold);
                if (node.Type == "shop") gold = Math.Max(0, gold - 150);
                gold += node.Type switch { "monster" => 15, "elite" => 30, "unknown" => 10, _ => 0 };
                var dmg = Damage(node.Type, damage);
                if (dmg > 0)
                {
                    danger = before <= 0 ? 1.5m : Math.Min(1.5m, dmg / before);
                    var excess = Math.Max(0m, danger - DangerFree);
                    penalty += DangerWeight * excess * excess * (node.Type == "boss" ? 2m : 1m);
                    hp -= dmg;
                    if (hp <= 0) { lethal = true; hp = 0; }
                }
            }
            forecasts.Add(new NodeForecast(node.Id, node.Type, Damage(node.Type, damage), heal, before, hp, danger, rest, false));
            if (lethal) break;
        }
        var bossIndex = forecasts.FindIndex(x => x.Type == "boss");
        var hpAtBoss = bossIndex >= 0 ? forecasts[bossIndex].HpBefore : hp;
        var score = rewards - penalty + 20m * hpAtBoss / maxHp - (lethal ? 1000m : 0m);
        return new RoutePath(forecasts, decimal.Round(score, 1), rewards, decimal.Round(penalty, 1), decimal.Round(hpAtBoss), lethal);
    }

    internal static RouteDamage ParseDamage(string json, string character)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("encounters", out var rows) || rows.ValueKind != JsonValueKind.Array) return new(0, 0, 0);
        var key = AdvisorIds.NormalizeCharacter(character).ToUpperInvariant();
        var totals = new Dictionary<string, (decimal Weight, decimal Damage, decimal Fatal)>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var room = row.TryGetProperty("room_type", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
            var total = row.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetDecimal(out var tv) ? tv : 0m;
            var avg = row.TryGetProperty("avg_damage", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetDecimal(out var av) ? av : 0m;
            var fatal = row.TryGetProperty("fatal", out var f) && f.ValueKind == JsonValueKind.Number && f.TryGetDecimal(out var fv) ? fv : 0m;
            if (row.TryGetProperty("characters", out var characters) && characters.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in characters.EnumerateArray())
                {
                    if (c.ValueKind != JsonValueKind.Object) continue;
                    var charName = c.TryGetProperty("character", out var cn) && cn.ValueKind == JsonValueKind.String ? cn.GetString() : null;
                    var charTotal = c.TryGetProperty("total", out var ct) && ct.ValueKind == JsonValueKind.Number && ct.TryGetDecimal(out var ctv) ? ctv : 0m;
                    if (string.Equals(charName, key, StringComparison.OrdinalIgnoreCase) && charTotal >= 500m)
                    {
                        total = charTotal;
                        avg = c.TryGetProperty("avg_damage", out var ca) && ca.ValueKind == JsonValueKind.Number && ca.TryGetDecimal(out var cav) ? cav : avg;
                        fatal = c.TryGetProperty("fatal", out var cf) && cf.ValueKind == JsonValueKind.Number && cf.TryGetDecimal(out var cfv) ? cfv : fatal;
                    }
                }
            }
            if (total <= 0) continue;
            var old = totals.GetValueOrDefault(room);
            totals[room] = (old.Weight + total, old.Damage + avg * total, old.Fatal + fatal);
        }
        decimal Avg(string room) => totals.TryGetValue(room, out var v) && v.Weight > 0 ? decimal.Round(v.Damage / v.Weight, 1) : 0m;
        var fights = totals.Values.Sum(x => x.Weight);
        return new RouteDamage(Avg("monster"), Avg("elite"), Avg("boss"), fights > 0 ? totals.Values.Sum(x => x.Fatal) / fights : 0m);
    }
}
