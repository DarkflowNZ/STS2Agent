using MegaCrit.Sts2.Core.Models;
using STS2AIAgent.Advisor;
using STS2AIAgent.Agent;

namespace STS2AIAgent.Game;

/// <summary>
/// Maps STS2Agent's already-read payloads onto the headless <see cref="AdvisorService"/> (ported
/// from STS2BuildAdvisor) and returns compact structured guidance for the LLM and MCP clients on
/// non-combat decision screens. Never runs during combat, keeping prefix caches warm and combat
/// frames untouched.
/// </summary>
internal static partial class GameStateService
{
    private static object? BuildAgentAdvisorPayload(
        string screen,
        bool inCombat,
        RunPayload? run,
        CardModel[] liveDeck,
        MapPayload? map,
        RewardPayload? reward,
        ShopPayload? shop,
        RestPayload? rest,
        EventPayload? eventPayload,
        ChestPayload? chest)
    {
        if (inCombat || run == null || string.IsNullOrWhiteSpace(run.character_id))
        {
            return null;
        }

        try
        {
            var context = BuildAdvisorRunContext(run, liveDeck, map);
            return screen switch
            {
                "REWARD" when reward is { pending_card_choice: true, card_options.Length: > 0 } =>
                    AdvisorService.Instance.EvaluateReward(
                        context,
                        reward.card_options.Select(c => c.card_id).Where(id => !string.IsNullOrWhiteSpace(id)).ToArray(),
                        new HashSet<string>(
                            reward.card_options.Where(c => c.upgraded).Select(c => AdvisorIds.NormalizeId(c.card_id)),
                            StringComparer.OrdinalIgnoreCase)),

                "SHOP" or "FAKE_MERCHANT" when shop is { is_open: true, is_blitz: false } =>
                    AdvisorService.Instance.EvaluateShop(
                        context,
                        shop.cards.Where(c => c.is_stocked).Select(c => new ShopItem(c.card_id, c.price)).ToArray(),
                        shop.relics.Where(r => r.is_stocked).Select(r => new ShopItem(r.relic_id, r.price)).ToArray(),
                        shop.potions.Where(p => p.is_stocked && !string.IsNullOrWhiteSpace(p.potion_id))
                            .Select(p => new ShopItem(p.potion_id!, p.price)).ToArray(),
                        shop.card_removal is { available: true, used: false } ? shop.card_removal.price : 0),

                "REST" when rest is { options.Length: > 0 } =>
                    AdvisorService.Instance.EvaluateRest(
                        context,
                        rest.options.Where(o => o.is_enabled).Select(o => o.option_id).ToArray()),

                "EVENT" when eventPayload is { is_finished: false, options.Length: > 0 } =>
                    AdvisorService.Instance.EvaluateEvent(
                        context,
                        eventPayload.options
                            .Where(o => !o.is_locked)
                            .Select(o =>
                            {
                                var (evtId, optId) = EventKeys.Parse(o.text_key);
                                return new EventChoice(
                                    string.IsNullOrWhiteSpace(o.title) ? o.description : o.title,
                                    evtId ?? (string.IsNullOrWhiteSpace(eventPayload.event_id) ? null : AdvisorIds.NormalizeId(eventPayload.event_id)),
                                    optId,
                                    null,
                                    o.will_kill_player,
                                    o.index);
                            })
                            .ToArray()),

                "CHEST" or "TREASURE" when chest is { has_relic_been_claimed: false, relic_options.Length: > 1 } =>
                    AdvisorService.Instance.EvaluateRelicChoice(
                        context,
                        chest.relic_options.Select(r => r.relic_id).Where(id => !string.IsNullOrWhiteSpace(id)).ToArray()),

                _ => null
            };
        }
        catch (Exception ex)
        {
            if (SectionFaults.RecordFault($"advisor:{screen}", ex, DateTimeOffset.UtcNow))
            {
                MegaCrit.Sts2.Core.Logging.Log.Warn($"[STS2AIAgent] Advisor section 'advisor:{screen}' failed ({ex.GetType().Name}): {ex.Message}");
            }
            return null;
        }
    }

    private sealed record CachedRouteAdvice(string Key, object Value);
    private static readonly object RouteAdviceCacheGate = new();
    private static readonly LinkedList<CachedRouteAdvice> RouteAdviceCache = new();
    private const int MaxRouteAdviceCacheEntries = 4;

    private static object? BuildAdvisorRouteAdvice(MapPayload map, RunPayload? run, CardModel[] liveDeck)
    {
        if (run == null || map.available_nodes.Length < 2 || map.nodes.Length == 0)
        {
            return null;
        }

        try
        {
            var context = BuildAdvisorRunContext(run, liveDeck, map);
            var damage = EncounterDamageClient.Immediate(Math.Clamp(context.Act, 1, 3), context.Character);
            var curCoord = map.current_node is { } cn ? $"{cn.row},{cn.col}" : "none";
            var availCoords = string.Join(";", map.available_nodes.OrderBy(n => n.index).Select(n => $"{n.index}:{n.row},{n.col}"));
            var cacheKey = $"{context.Character}|{context.Ascension}|{map.map_generation_count}|{context.Act}|{context.Floor}|{context.Hp}|{context.MaxHp}|{context.Gold}|{curCoord}|{availCoords}|{damage.Monster}|{damage.Elite}|{damage.Boss}";
            lock (RouteAdviceCacheGate)
            {
                foreach (var entry in RouteAdviceCache)
                {
                    if (string.Equals(entry.Key, cacheKey, StringComparison.Ordinal))
                    {
                        return entry.Value;
                    }
                }
            }

            var nodes = new Dictionary<string, RouteNode>(StringComparer.Ordinal);
            foreach (var node in map.nodes)
            {
                var id = $"{node.row},{node.col}";
                if (nodes.ContainsKey(id)) continue;
                nodes[id] = new RouteNode(
                    id,
                    NormalizeAdvisorNodeType(node.node_type),
                    node.children.Select(c => $"{c.row},{c.col}").ToArray());
            }

            var starts = map.available_nodes
                .OrderBy(n => n.index)
                .Select(n => (n.index, Coord: $"{n.row},{n.col}"))
                .Where(s => nodes.ContainsKey(s.Coord))
                .ToArray();
            if (starts.Length < 2)
            {
                return null;
            }

            var graph = new RouteGraph(starts.Select(s => s.Coord).ToArray(), nodes);
            var plan = AdvisorService.Instance.PlanRoute(context, graph);
            if (plan.Best == null)
            {
                return null;
            }

            var bestStartCoord = plan.Best.Nodes.FirstOrDefault()?.Id;
            int? recommendedIndex = null;
            var options = new List<object>();
            foreach (var start in starts)
            {
                var bestThrough = plan.Top.FirstOrDefault(p => p.Nodes.FirstOrDefault()?.Id == start.Coord);
                if (bestThrough == null) continue;
                if (string.Equals(start.Coord, bestStartCoord, StringComparison.Ordinal))
                {
                    recommendedIndex = start.index;
                }

                var counts = bestThrough.Nodes.GroupBy(n => n.Type).ToDictionary(g => g.Key, g => g.Count());
                options.Add(new
                {
                    i = start.index,
                    score = bestThrough.Score,
                    rewards = bestThrough.Rewards,
                    danger_penalty = bestThrough.Penalty,
                    expected_hp_at_boss = bestThrough.HpAtBoss,
                    lethal = bestThrough.Lethal,
                    elites = counts.GetValueOrDefault("elite"),
                    rests = counts.GetValueOrDefault("rest_site"),
                    shops = counts.GetValueOrDefault("shop"),
                    unknowns = counts.GetValueOrDefault("unknown"),
                    combats = counts.GetValueOrDefault("monster"),
                    treasures = counts.GetValueOrDefault("treasure"),
                    path = bestThrough.Nodes.Select(n => n.Type).ToArray()
                });
            }

            var advice = new
            {
                source = "build_advisor",
                paths_evaluated = plan.PathCount,
                recommended_i = recommendedIndex,
                options,
                note = "advisory_hp_simulation"
            };
            lock (RouteAdviceCacheGate)
            {
                RouteAdviceCache.AddFirst(new CachedRouteAdvice(cacheKey, advice));
                while (RouteAdviceCache.Count > MaxRouteAdviceCacheEntries)
                {
                    RouteAdviceCache.RemoveLast();
                }
            }
            return advice;
        }
        catch (Exception ex)
        {
            if (SectionFaults.RecordFault("advisor:route_advice", ex, DateTimeOffset.UtcNow))
            {
                MegaCrit.Sts2.Core.Logging.Log.Warn($"[STS2AIAgent] Advisor section 'advisor:route_advice' failed ({ex.GetType().Name}): {ex.Message}");
            }
            return null;
        }
    }

    private static AdvisorRunContext BuildAdvisorRunContext(RunPayload run, CardModel[] liveDeck, MapPayload? map)
    {
        var cards = liveDeck.Length > 0
            ? liveDeck.Select(c => c.Id.Entry).ToArray()
            : run.deck.Select(c => c.card_id).ToArray();
        var cardStates = liveDeck.Length > 0
            ? liveDeck.Select(c => new DeckCardState(c.Id.Entry, c.CurrentUpgradeLevel, c.MaxUpgradeLevel)).ToArray()
            : run.deck.Select(c => new DeckCardState(c.card_id, c.upgraded ? 1 : 0, 1)).ToArray();

        var attacks = 0;
        var skills = 0;
        var powers = 0;
        decimal costSum = 0;
        var costCount = 0;
        if (liveDeck.Length > 0)
        {
            foreach (var c in liveDeck)
            {
                var t = c.Type.ToString();
                if (t.Contains("Attack", StringComparison.OrdinalIgnoreCase)) attacks++;
                else if (t.Contains("Skill", StringComparison.OrdinalIgnoreCase)) skills++;
                else if (t.Contains("Power", StringComparison.OrdinalIgnoreCase)) powers++;
                if (!c.EnergyCost.CostsX)
                {
                    costSum += Math.Max(0, c.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All));
                    costCount++;
                }
            }
        }
        else
        {
            foreach (var c in run.deck)
            {
                if (c.card_type.Contains("Attack", StringComparison.OrdinalIgnoreCase)) attacks++;
                else if (c.card_type.Contains("Skill", StringComparison.OrdinalIgnoreCase)) skills++;
                else if (c.card_type.Contains("Power", StringComparison.OrdinalIgnoreCase)) powers++;
                if (!c.costs_x)
                {
                    costSum += Math.Max(0, c.energy_cost);
                    costCount++;
                }
            }
        }

        var avgCost = costCount == 0 ? 0m : costSum / costCount;
        var act = int.TryParse(run.act_id, out var actIndex) ? actIndex + 1 : 1;
        var routeSnapshot = BuildAdvisorRouteSnapshot(map);

        var teammates = run.players
            .Where(p => !p.is_local && p.is_alive && p.deck != null)
            .Select(p => new TeammateDeck(
                AdvisorIds.NormalizeCharacter(p.character_id),
                p.deck!.Select(d => d.card_id).ToArray(),
                p.current_hp,
                p.max_hp))
            .ToArray();

        return new AdvisorRunContext(
            AdvisorIds.NormalizeCharacter(run.character_id),
            cards,
            run.relics.Select(r => r.relic_id).Where(id => !string.IsNullOrWhiteSpace(id)).ToArray(),
            run.ascension,
            Math.Clamp(act, 1, 3),
            Math.Max(1, run.floor),
            run.current_hp,
            run.max_hp,
            run.gold,
            run.boss_id,
            avgCost,
            attacks,
            skills,
            powers,
            [])
        {
            CardStates = cardStates,
            Route = routeSnapshot,
            PlayerCount = Math.Max(1, run.players.Length),
            Potions = run.potions.Where(p => p.occupied && !string.IsNullOrWhiteSpace(p.potion_id)).Select(p => p.potion_id!).ToArray(),
            PotionSlots = run.potions.Length,
            Teammates = teammates
        };
    }

    private static RouteSnapshot BuildAdvisorRouteSnapshot(MapPayload? map)
    {
        if (map == null)
        {
            return RouteSnapshot.Empty;
        }

        if (map.available_nodes.Length > 0)
        {
            return new RouteSnapshot(
                map.current_node is { } cur
                    ? NormalizeAdvisorNodeType(map.nodes.FirstOrDefault(n => n.row == cur.row && n.col == cur.col)?.node_type)
                    : "unknown",
                map.available_nodes.Select(n => new RouteOption([NormalizeAdvisorNodeType(n.node_type)])).ToArray());
        }

        if (map.current_node is not { } current || map.nodes.Length == 0)
        {
            return RouteSnapshot.Empty;
        }

        var byCoord = new Dictionary<(int Row, int Col), MapGraphNodePayload>();
        foreach (var node in map.nodes)
        {
            byCoord.TryAdd((node.row, node.col), node);
        }

        if (!byCoord.TryGetValue((current.row, current.col), out var curNode) || curNode.children.Length == 0)
        {
            return RouteSnapshot.Empty;
        }

        var options = new List<RouteOption>();
        void CollectPaths(MapGraphNodePayload node, List<string> trail, int depth)
        {
            if (trail.Count >= 3 || depth >= 3 || node.children.Length == 0 || options.Count >= 16)
            {
                if (trail.Count > 0) options.Add(new RouteOption(trail.ToArray()));
                return;
            }
            var expanded = false;
            foreach (var childCoord in node.children)
            {
                if (!byCoord.TryGetValue((childCoord.row, childCoord.col), out var child)) continue;
                expanded = true;
                trail.Add(NormalizeAdvisorNodeType(child.node_type));
                CollectPaths(child, trail, depth + 1);
                trail.RemoveAt(trail.Count - 1);
            }
            if (!expanded && trail.Count > 0) options.Add(new RouteOption(trail.ToArray()));
        }

        CollectPaths(curNode, [], 0);
        return options.Count > 0
            ? new RouteSnapshot(NormalizeAdvisorNodeType(curNode.node_type), options)
            : RouteSnapshot.Empty;
    }

    private static string NormalizeAdvisorNodeType(string? nodeType)
    {
        var t = (nodeType ?? string.Empty).Trim().ToLowerInvariant();
        return t switch
        {
            "rest" or "restsite" or "rest_site" => "rest_site",
            "merchant" or "shop" => "shop",
            "treasure" or "chest" => "treasure",
            "event" or "unknown" or "?" => "unknown",
            "combat" or "monster" or "normal" => "monster",
            "elite" => "elite",
            "boss" => "boss",
            "ancient" => "ancient",
            _ => "unknown"
        };
    }
}
