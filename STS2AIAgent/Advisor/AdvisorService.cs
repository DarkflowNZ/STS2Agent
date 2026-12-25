namespace STS2AIAgent.Advisor;

/// <summary>
/// Non-blocking facade that warms Spire Codex caches in the background and computes compact
/// structured guidance for the LLM and MCP clients on non-combat decision screens.
/// Never blocks Godot's main thread.
/// </summary>
internal sealed class AdvisorService
{
    public static AdvisorService Instance { get; } = new();

    private readonly SpireCodexMetricsClient _metrics = new();
    private readonly CardCatalogClient _cards = new();
    private readonly NameCatalogClient _relicNames = new("relics");
    private readonly NameCatalogClient _potionNames = new("potions");
    private readonly EventMetricsClient _events = new();
    private readonly ArchetypeCatalogClient _archetypes = new();
    private readonly EncounterDamageClient _encounters = new();
    private readonly PickCoachClient _pickCoach = new();

    private readonly object _warmGate = new();
    private string? _lastWarmKey;
    private DateTimeOffset _warmRetryAfter = DateTimeOffset.MinValue;
    private readonly HashSet<string> _pendingCoachKeys = new(StringComparer.OrdinalIgnoreCase);

    public void EnsureWarmed(AdvisorRunContext context)
    {
        var online = AdvisorHost.Current.OnlineStatsEnabled;
        var character = AdvisorIds.NormalizeCharacter(context.Character);
        var key = $"{character}|{context.Bracket}|{Math.Clamp(context.Act, 1, 3)}|{AdvisorHost.Current.GameVersion ?? ""}|{(online ? "on" : "off")}";
        lock (_warmGate)
        {
            if (string.Equals(_lastWarmKey, key, StringComparison.Ordinal) && DateTimeOffset.UtcNow >= _warmRetryAfter && _warmRetryAfter == DateTimeOffset.MinValue) return;
            if (string.Equals(_lastWarmKey, key, StringComparison.Ordinal) && DateTimeOffset.UtcNow < _warmRetryAfter) return;
            _lastWarmKey = key;
            _warmRetryAfter = DateTimeOffset.MinValue;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // Pre-warm bundled calibrated models off the game thread so first BuildStatePayload never stalls.
                _ = RunHistoryInsights.ExpectedDeckSize(character, 1);
                _ = SegmentRiskModel.Assess(context);
                _ = ScoreWeights.Current;

                await Task.WhenAll(
                    _cards.GetAsync(),
                    _relicNames.GetAsync(),
                    _potionNames.GetAsync(),
                    _metrics.GetMetricsAsync("cards", context.Bracket, character),
                    _metrics.GetMetricsAsync("relics", context.Bracket, character),
                    _metrics.GetMetricsAsync("potions", context.Bracket, character),
                    _events.GetAsync(context.Bracket),
                    _archetypes.GetAsync(character),
                    _encounters.GetAsync(Math.Clamp(context.Act, 1, 3), character));
            }
            catch (Exception ex)
            {
                AdvisorHost.Current.Log("Advisor cache warm failed: " + ex.Message);
                lock (_warmGate)
                {
                    if (string.Equals(_lastWarmKey, key, StringComparison.Ordinal))
                    {
                        _warmRetryAfter = DateTimeOffset.UtcNow.AddSeconds(60);
                    }
                }
            }
        });
    }

    public object EvaluateReward(AdvisorRunContext context, IReadOnlyList<string> offeredCardIds, IReadOnlySet<string>? upgradedIds = null)
    {
        EnsureWarmed(context);
        var catalog = _cards.TryGetImmediate();
        var cardMetrics = _metrics.TryGetImmediate("cards", context.Bracket, context.Character)
            ?? new Dictionary<string, EntityMetric>(StringComparer.OrdinalIgnoreCase);
        var hasCoachCache = _pickCoach.TryGetImmediate(context, offeredCardIds, out var coach);
        if (!hasCoachCache && AdvisorHost.Current.OnlineStatsEnabled && offeredCardIds.Count > 0)
        {
            TriggerPickCoach(context, offeredCardIds);
        }

        Dictionary<string, CoachOffer>? coachMap = null;
        if (coach != null)
        {
            coachMap = new Dictionary<string, CoachOffer>(StringComparer.OrdinalIgnoreCase);
            foreach (var offer in coach.Offers)
            {
                var norm = AdvisorIds.NormalizeId(offer.Id);
                coachMap.TryAdd(norm, offer);
            }
        }
        var (direction, _) = ArchetypeAdvisor.Current(context, coach, ArchetypeCatalogClient.TryGetCached(context.Character));
        var assessment = DeckBuildScoring.Evaluate(context, offeredCardIds, catalog, cardMetrics, coachMap, upgradedIds, direction);
        var verdict = TakeSkipModel.Evaluate(assessment);
        var risk = SegmentRiskModel.Assess(context);

        return new
        {
            source = StatsVersion.InUse is { } v ? $"{context.Bracket}:{v}" : (cardMetrics.Count > 0 ? context.Bracket : "offline_priors"),
            stats_ready = cardMetrics.Count > 0 && catalog.Count > 0,
            pick_coach = coach is null ? "pending_or_unavailable" : coach.Archetype,
            verdict = verdict.Take ? "take" : "skip",
            best_card = verdict.Best?.Id,
            best_win_delta_pp = verdict.WinDelta,
            evidence = verdict.Evidence,
            skip_probability_pct = assessment.SkipScore,
            deck_needs = assessment.Needs,
            archetypes = assessment.Archetypes,
            target_archetype = direction?.Target?.Name,
            missing_key_cards = direction?.Missing.Select(x => x.Id).Take(3).ToArray() ?? [],
            expected_deck_size = RunHistoryInsights.ExpectedDeckSize(context.Character, context.Floor),
            next_3_node_risk = risk.IsAvailable ? (decimal?)decimal.Round(risk.Probability * 100m, 0) : null,
            offers = assessment.Offers.Select(o => new
            {
                id = o.Id,
                score = decimal.Round(o.Final, 1),
                tier = TakeSkipModel.TierOf(o.Final),
                win_delta_pp = TakeSkipModel.WinDelta(o),
                community_lift_pp = o.CommunityLift,
                lift_samples = o.LiftSamples,
                evidence = TakeSkipModel.Evidence(o),
                role = o.Role,
                reason = o.Reason,
                tags = o.TagText
            }).ToArray()
        };
    }

    public object EvaluateShop(
        AdvisorRunContext context,
        IReadOnlyList<ShopItem> cards,
        IReadOnlyList<ShopItem> relics,
        IReadOnlyList<ShopItem> potions,
        int removalPrice)
    {
        EnsureWarmed(context);
        var catalog = _cards.TryGetImmediate();
        var cardMetrics = _metrics.TryGetImmediate("cards", context.Bracket, context.Character)
            ?? new Dictionary<string, EntityMetric>(StringComparer.OrdinalIgnoreCase);
        var relicMetrics = _metrics.TryGetImmediate("relics", context.Bracket, context.Character)
            ?? new Dictionary<string, EntityMetric>(StringComparer.OrdinalIgnoreCase);
        var potionMetrics = _metrics.TryGetImmediate("potions", context.Bracket, context.Character)
            ?? new Dictionary<string, EntityMetric>(StringComparer.OrdinalIgnoreCase);
        var plan = ShopPlanBuilder.Build(context, cards, relics, catalog, cardMetrics, relicMetrics,
            _relicNames.TryGetImmediate(), potions, potionMetrics, _potionNames.TryGetImmediate(), removalPrice);

        return new
        {
            source = cardMetrics.Count > 0 ? (StatsVersion.InUse is { } v ? $"{context.Bracket}:{v}" : context.Bracket) : "offline_priors",
            gold = plan.Gold,
            reserved_for_removal = plan.ReservedForRemoval,
            basket_ids = plan.BasketIds,
            basket_cost = plan.BasketCost,
            removal = new { target = plan.Removal.Target, tier = plan.Removal.Tier, reason = plan.Removal.Reason },
            cards = plan.ScoredCards.OrderByDescending(x => x.Final).Take(6).Select(o => new
            {
                id = o.Id,
                score = decimal.Round(o.Final, 1),
                tier = TakeSkipModel.TierOf(o.Final),
                win_delta_pp = TakeSkipModel.WinDelta(o),
                reason = o.Reason
            }).ToArray(),
            relics = plan.ScoredRelics.OrderByDescending(TakeSkipModel.WinDelta).Select(o => new
            {
                id = o.Id,
                score = decimal.Round(o.Final, 1),
                win_delta_pp = TakeSkipModel.WinDelta(o),
                reason = o.Reason
            }).ToArray(),
            potions = plan.ScoredPotions.Select(p => new
            {
                id = p.Id,
                lift_pp = p.Lift,
                price = p.Price,
                verdict = p.Verdict
            }).ToArray()
        };
    }

    public object EvaluateRest(AdvisorRunContext context, IReadOnlyList<string> optionIds, decimal? healAmount = null, CampfireAdvisor.CampfireExtras? extras = null)
    {
        EnsureWarmed(context);
        var catalog = _cards.TryGetImmediate();
        var risk = SegmentRiskModel.Assess(context);
        var upgrade = DeckActionPlanner.BestUpgrade(context, catalog);
        decimal? weakestTeammateHp = null;
        if (context.Teammates.Count > 0)
        {
            foreach (var mate in context.Teammates)
            {
                if (mate.MaxHp <= 0) continue;
                var share = Math.Clamp((decimal)mate.Hp / mate.MaxHp, 0m, 1m);
                if (weakestTeammateHp is null || share < weakestTeammateHp.Value) weakestTeammateHp = share;
            }
        }
        var effectiveExtras = extras ?? new CampfireAdvisor.CampfireExtras(
            WeakestTeammateHp: weakestTeammateHp,
            RemovalTargets: DeckActionPlanner.RemovalTargets(context.Cards, catalog));
        var advice = CampfireAdvisor.Advise(context, optionIds, healAmount, risk.IsAvailable ? risk.Probability : null, upgrade, effectiveExtras);

        return new
        {
            recommended = advice.Recommended,
            rest_value = advice.RestValue,
            upgrade_value = advice.UpgradeValue,
            best_upgrade_id = advice.UpgradeTargetId,
            best_upgrade_name = advice.UpgradeTargetName,
            has_miniature_tent = advice.HasMiniatureTent,
            next_3_node_risk_pct = risk.IsAvailable ? (decimal?)decimal.Round(risk.Probability * 100m, 0) : null,
            options = advice.Ranked.Select(o => new { option_id = o.OptionId, value = o.Value, reason = o.Reason }).ToArray()
        };
    }

    public object EvaluateEvent(AdvisorRunContext context, IReadOnlyList<EventChoice> choices, BridgeState? bridgeState = null)
    {
        EnsureWarmed(context);
        var eventMetrics = _events.TryGetImmediate(context.Bracket);
        var relicMetrics = _metrics.TryGetImmediate("relics", context.Bracket, context.Character)
            ?? new Dictionary<string, EntityMetric>(StringComparer.OrdinalIgnoreCase);
        var risk = SegmentRiskModel.Assess(context);
        var bridgeAdvice = bridgeState is null
            ? null
            : SlipperyBridgeAdvisor.Advise(context, bridgeState, _cards.TryGetImmediate(),
                _metrics.TryGetImmediate("cards", context.Bracket, context.Character) ?? new Dictionary<string, EntityMetric>(StringComparer.OrdinalIgnoreCase));
        var rated = EventAdvisor.Rate(choices, eventMetrics, relicMetrics, _relicNames.TryGetImmediate(), context,
            risk.IsAvailable ? risk.Probability : null, bridgeAdvice);
        var best = EventAdvisor.Best(rated);

        var bestPos = best is null ? -1 : Array.IndexOf(rated.ToArray(), best);
        var bestIndex = best is null ? -1 : (best.Choice.Index >= 0 ? best.Choice.Index : bestPos);

        return new
        {
            best_option_index = bestIndex,
            options = rated.Select((r, i) => new
            {
                i = r.Choice.Index >= 0 ? r.Choice.Index : i,
                source = r.Source,
                lift_pp = r.Lift,
                samples = r.Samples,
                preferred = r.Preferred,
                lethal = r.Choice.Lethal,
                note = r.Note
            }).ToArray()
        };
    }

    public object EvaluateRelicChoice(AdvisorRunContext context, IReadOnlyList<string> relicIds)
    {
        EnsureWarmed(context);
        var relicMetrics = _metrics.TryGetImmediate("relics", context.Bracket, context.Character)
            ?? new Dictionary<string, EntityMetric>(StringComparer.OrdinalIgnoreCase);
        var risk = SegmentRiskModel.Assess(context);
        var ranked = RelicAdvisor.Rank(context, relicIds, relicMetrics, _relicNames.TryGetImmediate(), risk.IsAvailable ? risk.Probability : null);
        return new
        {
            best_relic = ranked.FirstOrDefault()?.Id,
            options = ranked.Select(r => new
            {
                id = r.Id,
                score = decimal.Round(r.Final, 1),
                win_delta_pp = TakeSkipModel.WinDelta(r),
                lift_samples = r.LiftSamples,
                reason = r.Reason
            }).ToArray()
        };
    }

    public RoutePlan PlanRoute(AdvisorRunContext context, RouteGraph graph)
    {
        EnsureWarmed(context);
        var damage = EncounterDamageClient.Immediate(Math.Clamp(context.Act, 1, 3), context.Character);
        return RoutePlanner.Plan(context, graph, damage);
    }

    private void TriggerPickCoach(AdvisorRunContext context, IReadOnlyList<string> offer)
    {
        var key = AdvisorIds.NormalizeCharacter(context.Character) + "|" +
                  string.Join(',', context.Cards.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) + "|" +
                  string.Join(',', offer.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        lock (_pendingCoachKeys)
        {
            if (!_pendingCoachKeys.Add(key)) return;
        }
        _ = Task.Run(async () =>
        {
            try { await _pickCoach.GetAsync(context, offer); }
            catch (Exception ex) { AdvisorHost.Current.Log("PickCoach failed: " + ex.Message); }
            finally
            {
                lock (_pendingCoachKeys) _pendingCoachKeys.Remove(key);
            }
        });
    }
}
