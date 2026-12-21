namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
internal static class RegentColorlessArchetype
{
    private static readonly HashSet<string> Payoffs = new(StringComparer.OrdinalIgnoreCase)
        { "ARSENAL", "PILLAR_OF_CREATION", "SUPERMASSIVE" };
    private static readonly HashSet<string> Generators = new(StringComparer.OrdinalIgnoreCase)
        { "MANIFEST_AUTHORITY", "BUNDLE_OF_JOY", "QUASAR", "SPECTRUM_SHIFT", "JACK_OF_ALL_TRADES", "HEIRLOOM_HAMMER" };
    private static readonly HashSet<string> Supports = new(StringComparer.OrdinalIgnoreCase)
        { "BEGONE", "TYRANNY", "CHARGE", "GUARDS", "HEIRLOOM_HAMMER" };

    private static string Key(CardDefinition card) => AdvisorIds.NormalizeId(card.Id);
    public static bool IsPayoff(CardDefinition card) => Payoffs.Contains(Key(card));
    public static bool IsGenerator(CardDefinition card)
    {
        if (Generators.Contains(Key(card))) return true;
        var text = (card.Id + " " + card.Description).ToUpperInvariant();
        return text.Contains("RANDOM COLORLESS", StringComparison.Ordinal) &&
               (text.Contains("ADD", StringComparison.Ordinal) || text.Contains("CREATE", StringComparison.Ordinal));
    }
    public static bool IsSupport(CardDefinition card) => Supports.Contains(Key(card));
    public static bool IsMatch(CardDefinition card) => IsPayoff(card) || IsGenerator(card) || IsSupport(card);

    public static decimal Bonus(CardDefinition card, IReadOnlyList<CardDefinition> deck)
    {
        var payoffCount = deck.Count(IsPayoff);
        var generatorCount = deck.Count(IsGenerator);
        if (IsPayoff(card)) return generatorCount > 0 ? 18m : 10m;
        if (IsGenerator(card)) return payoffCount > 0 ? 16m : 5m;
        if (IsSupport(card)) return generatorCount > 0 ? 9m : 3m;
        return 0m;
    }
}

// Relic roles verified against sts2.dll (v0.111+).
internal static class RelicKnowledge
{
    private static readonly HashSet<string> MaxEnergy = new(StringComparer.Ordinal)
    {
        "BLESSEDANTLER", "BLOODSOAKEDROSE", "BREAD", "ECTOPLASM", "PAELSFLESH", "PHILOSOPHERSSTONE",
        "PRISMATICGEM", "PUMPKINCANDLE", "SOZU", "SPIKEDGAUNTLETS", "VELVETCHOKER", "WHISPERINGEARRING"
    };
    private static readonly HashSet<string> Survival = new(StringComparer.Ordinal)
    {
        "TUNGSTENROD", "ORICHALCUM", "FAKEORICHALCUM", "BEATINGREMNANT", "THEBOOT"
    };
    private static readonly HashSet<string> Economy = new(StringComparer.Ordinal) { "MEMBERSHIPCARD", "THECOURIER" };

    public static bool GivesEnergy(string id) => MaxEnergy.Contains(AdvisorIds.CompactUpper(id));
    public static bool HelpsSurvival(string id) => Survival.Contains(AdvisorIds.CompactUpper(id));
    public static bool HelpsEconomy(string id) => Economy.Contains(AdvisorIds.CompactUpper(id));
}

internal static class DeckBuildScoring
{
    public static BuildAssessment Evaluate(
        AdvisorRunContext context,
        IEnumerable<string> offerIds,
        IReadOnlyDictionary<string, CardDefinition> cards,
        IReadOnlyDictionary<string, EntityMetric> metrics,
        IReadOnlyDictionary<string, CoachOffer>? coach = null,
        IReadOnlySet<string>? upgradedOffers = null,
        ArchetypeDirection? direction = null)
    {
        CardDefinition? Find(string id) => cards.TryGetValue(AdvisorIds.NormalizeId(id), out var card) ? card : null;
        var upgradedDeck = context.CardStates.Count == context.Cards.Count;
        var deck = context.Cards.Select((id, index) =>
                Find(id) is { } card && upgradedDeck && context.CardStates[index].UpgradeLevel > 0 ? CardUpgrades.Upgraded(card) : Find(id))
            .Where(x => x is not null).Cast<CardDefinition>().ToArray();
        var averageCost = deck.Where(x => x.Cost >= 0).Select(x => x.Cost).DefaultIfEmpty(0).Average();
        var defense = deck.Count(x => x.Block > 0);
        var attacks = deck.Count(x => x.Type.Contains("attack", StringComparison.OrdinalIgnoreCase));
        var powers = deck.Count(x => x.Type.Contains("power", StringComparison.OrdinalIgnoreCase));
        var draw = deck.Sum(x => Math.Max(0, x.Draw));
        var energy = deck.Sum(x => Math.Max(0, x.Energy));
        var archetypes = DetectArchetypes(context.Character, deck, context.Floor);
        var threat = EncounterThreatModel.Assess(context);
        var team = context.Teammates.Select(mate => TeamAdvisor.Profile(mate, cards, context.Act, context.Floor)).ToArray();

        // Starter Strikes/Defends do not satisfy coverage needs.
        var core = deck.Where(x => !CardTaxonomy.IsStarterStrikeOrDefend(x)).ToArray();
        var coreDefense = core.Count(x => x.Block > 0);
        var coreAttacks = core.Count(x => x.Damage > 0 && x.Type.Contains("attack", StringComparison.OrdinalIgnoreCase));
        var defenseTarget = context.Act switch { <= 1 => context.Floor >= 8 ? 1 : 0, 2 => 2, _ => 3 };
        var needs = new List<string>();
        if (context.Hp > 0 && context.Hp * 3 < context.MaxHp || coreDefense < defenseTarget) needs.Add("defense");
        if (context.Act == 1 && coreAttacks < 2) needs.Add("frontloaded_damage");
        if (context.Act >= 2 && powers < 2) needs.Add("scaling");
        // No draw need in Act 1 (verified on 174k v0.111.x runs).
        if (context.Act >= 2 && deck.Length >= 14 && draw < 2) needs.Add("draw");
        if (averageCost >= 1.7 && energy == 0 && !context.Relics.Any(RelicKnowledge.GivesEnergy)) needs.Add("energy");
        if (needs.Count == 0) needs.Add("synergy_or_quality");

        var offered = offerIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var choiceSignals = offered.Select(id =>
        {
            var key = AdvisorIds.NormalizeId(id);
            var copies = deck.Count(x => AdvisorIds.NormalizeId(x.Id) == key);
            return RunHistoryInsights.ChoiceSignal(context.Character, id, context.Act, deck.Length, copies);
        }).ToArray();
        var choiceAdjustments = CenteredChoiceAdjustments(choiceSignals);
        var coachCentre = CoachCentre(offered, coach);
        var offers = offered.Select((id, index) => Score(
                id, Find(id), context, deck, metrics, coach, needs, archetypes, threat, averageCost,
                choiceAdjustments[index],
                upgradedOffers?.Contains(AdvisorIds.NormalizeId(id)) == true,
                direction, team, coachCentre))
            .OrderByDescending(x => x.Final)
            .ToArray();

        var best = offers.FirstOrDefault()?.Final ?? 0;
        var onlyQuality = needs.Count == 1 && needs[0] == "synergy_or_quality";
        var missesCurrentNeed = !onlyQuality && offers.All(x => x.Context <= 0);
        var heuristicSkip = Math.Clamp(20
            + Math.Clamp((deck.Length - 12) * 3, 0, 30)
            + (onlyQuality ? 15 : 0)
            + (missesCurrentNeed ? 25 : 0)
            + (best < 55 ? 20 : best < 65 ? 10 : 0)
            - (best >= 80 ? 25 : best >= 70 ? 12 : 0), 0, 100);
        var learnedSkip = RunHistoryInsights.SkipProbability(context, offered, choiceSignals);
        var skip = learnedSkip is { } probability
            ? Math.Clamp((int)Math.Round(probability * 100m, MidpointRounding.AwayFromZero), 0, 100)
            : heuristicSkip;

        var archetypeText = archetypes.Count == 0 ? "undetermined" : string.Join(" + ", archetypes);
        var segmentRisk = SegmentRiskModel.Assess(context);
        var summary = $"Deck: {deck.Length} cards, avg cost {averageCost:0.0}, {attacks} atk/{defense} blk/{draw} draw/{energy} nrg. Archetype: {archetypeText}. Needs: {string.Join(", ", needs)}. {EncounterThreatModel.Summary(threat)}";
        if (segmentRisk.IsAvailable) summary += " " + SegmentRiskModel.Summary(segmentRisk);
        if (team.Length > 0) summary += " " + TeamAdvisor.Summary(team);

        var frame = TakeSkipCalibration.Frame(context, deck.Length, skip, metrics, cards);
        offers = offers.Select(x => x with { Frame = frame }).ToArray();
        return new BuildAssessment(summary, needs, archetypes, (decimal)averageCost, skip, offers);
    }

    // Center Pick Coach scores across the offered cards so the always-positive similarity bonus
    // does not inflate every card above the calibrated take/skip threshold.
    internal static decimal CoachCentre(IEnumerable<string> offered, IReadOnlyDictionary<string, CoachOffer>? coach)
    {
        if (coach is null) return 0m;
        var scores = offered.Select(id => coach.TryGetValue(AdvisorIds.NormalizeId(id), out var offer) ? Math.Clamp(offer.Score, -12m, 12m) : 0m).ToArray();
        return scores.Length == 0 ? 0m : scores.Average();
    }

    private static OfferScore Score(
        string id,
        CardDefinition? card,
        AdvisorRunContext context,
        IReadOnlyList<CardDefinition> deck,
        IReadOnlyDictionary<string, EntityMetric> metrics,
        IReadOnlyDictionary<string, CoachOffer>? coach,
        IReadOnlyList<string> needs,
        IReadOnlyList<string> archetypes,
        ThreatAssessment threat,
        double averageCost,
        decimal learnedChoiceAdjustment,
        bool upgraded = false,
        ArchetypeDirection? direction = null,
        IReadOnlyList<TeammateProfile>? team = null,
        decimal coachCentre = 0m)
    {
        var key = AdvisorIds.NormalizeId(id);
        var name = (card?.Name ?? (metrics.TryGetValue(key, out var itemName) ? itemName.Name : id)) + (upgraded ? "+" : "");
        var upgradeValue = upgraded && card is not null ? CardUpgrades.Value(card) : 0m;
        if (upgraded && card is not null) card = CardUpgrades.Upgraded(card);
        var hasMetric = metrics.TryGetValue(key, out var metric);
        var confidence = hasMetric ? Math.Clamp((decimal)Math.Sqrt(Math.Clamp(metric!.Samples, 0, 1000) / 1000d), 0m, 1m) : 0m;
        var fallback = hasMetric ? Math.Clamp(50m + (metric!.WinRate - .5m) * 100m, 0m, 100m) : 50m;
        var community = metric?.CodexScore is not null
            ? CalibratedCommunity(metric, metrics)
            : 50m + (fallback - 50m) * confidence;

        var contextScore = 0m;
        var notes = new List<string>();
        var adjustments = new List<ScoreAdjustment>();
        var raw = new List<ScoreAdjustment>();
        void Adjust(decimal value, string label, string? detail = null)
        {
            raw.Add(new ScoreAdjustment(value, label));
            value *= ScoreWeights.For(label);
            if (value == 0m) return;
            contextScore += value;
            adjustments.Add(new ScoreAdjustment(value, label));
            notes.Add($"{value:+#.#;-#.#;0} {detail ?? label}");
        }

        if (card is null)
        {
            notes.Add("card definition unavailable");
            return new OfferScore(id, name, community, community, 0, "unknown", string.Join("; ", notes), confidence,
                CommunityLift: metric?.Lift, LiftSamples: metric?.LiftSamples ?? 0);
        }

        var role = Role(card);
        if (upgradeValue > 0) Adjust(upgradeValue, "upgraded_offer");
        foreach (var (points, text) in RelicSynergies.For(card, context.Relics)) Adjust(points, "relic_synergy", text);
        if (needs.Contains("defense") && card.Block > 0) Adjust(25, "needs_block", $"covers block need ({card.Block})");
        if (needs.Contains("frontloaded_damage") && card.Damage > 0 && card.Cost <= 2) Adjust(15, "frontloaded_damage");
        var scalingCandidate = card.Type.Contains("power", StringComparison.OrdinalIgnoreCase) || Has(card, "strength", "dexterity", "focus");
        if (needs.Contains("scaling") && scalingCandidate) Adjust(18, "late_game_scaling");
        if (needs.Contains("draw") && card.Draw > 0) Adjust(16, "needs_draw", $"draw ({card.Draw})");
        if (needs.Contains("energy") && card.Energy > 0) Adjust(28, "gives_energy", $"energy ({card.Energy})");
        if (needs.Contains("energy") && card.Cost >= 2 && card.Energy == 0) Adjust(-16, "expensive_without_energy");
        if (card.Cost >= 3 && averageCost >= 1.7 && card.Energy == 0) Adjust(-8, "hard_to_play");

        var threatBonus = EncounterThreatModel.Adjustment(card, threat);
        if (threatBonus != 0) Adjust(threatBonus, "boss_prep");
        var archetypeBonus = ArchetypeBonus(card, archetypes, deck);
        if (archetypeBonus != 0) Adjust(archetypeBonus, "archetype_synergy");
        if (team is { Count: > 0 })
        {
            var cardText = (card.Id + " " + card.Description).ToUpperInvariant();
            foreach (var (value, label) in TeamAdvisor.Adjust(card, context.Character, archetypes, team, archetype => MatchesArchetype(cardText, card, archetype)))
            {
                Adjust(value, label);
            }
        }

        if (coach is not null)
        {
            var suggested = coach.TryGetValue(key, out var offer) ? Math.Clamp(offer.Score, -12m, 12m) : 0m;
            var coachBonus = suggested - coachCentre;
            if (coachBonus != 0m) Adjust(coachBonus, "pick_coach");
        }

        var keyCard = ArchetypeAdvisor.Bonus(direction, id, context.Cards);
        if (keyCard != 0) Adjust(keyCard, "archetype_key_card", $"key card for {direction!.Name}");

        var copies = deck.Count(x => AdvisorIds.NormalizeId(x.Id) == key);
        var fillsNeed = needs.Any(need => Addresses(card, need));
        var repeatable = CardSemanticTags.IsNaturallyRepeatable(card);
        var duplicateAdjustment = RunHistoryInsights.DuplicateAdjustment(context.Character, id, copies + 1, repeatable, fillsNeed, context.Act);
        if (duplicateAdjustment != 0)
        {
            var evidence = RunHistoryInsights.ForCard(context.Character, id);
            var source = RunHistoryInsights.HasReliableDuplicateEvidence(evidence) ? "history" : "structural";
            Adjust(duplicateAdjustment, $"duplicate {copies + 1}", $"copy #{copies + 1} ({source})");
        }

        var sizeAdjustment = RunHistoryInsights.DeckSizeAdjustment(context, deck.Count + 1);
        if (fillsNeed) sizeAdjustment *= .65m;
        if (sizeAdjustment != 0)
        {
            Adjust(sizeAdjustment, "deck_size", $"deck_size (target ~{RunHistoryInsights.ExpectedDeckSize(context.Character, context.Floor)})");
        }

        var stageAdjustment = StageAdjustment(card, context, fillsNeed, archetypeBonus > 0, deck.Count);
        if (stageAdjustment != 0) Adjust(stageAdjustment, $"act_value {context.Act}");

        var structuralPenalties = new[] { duplicateAdjustment, sizeAdjustment, stageAdjustment }.Where(x => x < 0m).ToArray();
        if (structuralPenalties.Length >= 2)
        {
            var multiplier = context.Act switch { 1 => .25m, 2 => .40m, _ => .60m };
            var compoundPenalty = -Math.Min(18m, Math.Abs(structuralPenalties.Sum()) * multiplier);
            Adjust(compoundPenalty, "compound_structural_penalty");
        }

        if (notes.Count == 0) notes.Add("neutral");
        var contextual = contextScore > 0m ? contextScore * Math.Max(0m, 100m - community) / 70m : contextScore;
        var finalBeforeLimits = Math.Clamp(community + contextual, 0m, 100m);
        var final = finalBeforeLimits;
        var appliedFactor = contextScore > 0m && contextScore != 0m ? contextual / contextScore : 1m;
        var appliedAdjustments = adjustments.Select(x => new ScoreAdjustment(x.Value * appliedFactor, x.Label)).ToList();
        var clampDifference = finalBeforeLimits - (community + contextual);
        if (Math.Abs(clampDifference) >= .05m) appliedAdjustments.Add(new ScoreAdjustment(clampDifference, "scale_clamp"));

        if (learnedChoiceAdjustment != 0m)
        {
            raw.Add(new ScoreAdjustment(learnedChoiceAdjustment, "similar_situations"));
            var beforeLearned = final;
            final = Math.Clamp(final + learnedChoiceAdjustment * ScoreWeights.For("similar_situations"), 0m, 100m);
            var applied = final - beforeLearned;
            if (Math.Abs(applied) >= .05m)
            {
                appliedAdjustments.Add(new ScoreAdjustment(applied, "similar_situations"));
                notes.Add($"{applied:+#.#;-#.#;0} similar_situations");
            }
        }

        var impact = Impact(card, deck, needs, averageCost);
        var tagText = string.Join(", ", CardSemanticTags.Describe(card, context, final, contextScore, deck, archetypes));
        return new OfferScore(id, name, final, community, contextScore, role, string.Join("; ", notes), confidence, impact, tagText,
            appliedAdjustments, metric?.Lift, metric?.LiftSamples ?? 0, raw);
    }

    internal static decimal[] CenteredChoiceAdjustments(IReadOnlyList<decimal?> signals)
    {
        if (signals.Count == 0 || signals.All(x => x is null)) return new decimal[signals.Count];
        const decimal neutral = .24m;
        var values = signals.Select(x => x ?? neutral).ToArray();
        var average = values.Average();
        return values.Select(x => Math.Clamp((x - average) * 100m, -10m, 10m)).ToArray();
    }

    private static decimal EloAdjustment(EntityMetric metric)
    {
        if (metric.Elo is not { } elo || metric.Offered < 20) return 0m;
        return Math.Clamp((elo - 1850m) / 50m, -6m, 6m);
    }

    private static decimal CalibratedCommunity(EntityMetric metric, IReadOnlyDictionary<string, EntityMetric> metrics)
    {
        var official = metric.CodexScore ?? 50m;
        var population = metrics.Values.Where(x => x.CodexScore is not null).Select(x => x.CodexScore!.Value).ToArray();
        if (population.Length < 20) return Math.Clamp(50m + (official - 50m) * .75m + EloAdjustment(metric), 0m, 100m);
        var lower = population.Count(x => x < official);
        var equal = population.Count(x => x == official);
        var percentile = (lower + equal * .5m) / population.Length;
        var percentileScore = 35m + percentile * 55m;
        return Math.Clamp(official * .20m + percentileScore * .80m + EloAdjustment(metric), 0m, 100m);
    }

    private static decimal StageAdjustment(CardDefinition card, AdvisorRunContext context, bool fillsNeed, bool archetypeFit, int deckSize)
    {
        if (context.Act <= 1) return 0m;
        var text = (card.Id + " " + card.Description).ToUpperInvariant();
        var scaling = archetypeFit || Has(text, "EACH TURN", "FOR EACH", "WHENEVER", "PERMANENT", "FOCUS");
        if (scaling) return context.Act == 3 ? 2m : 1m;
        var marginal = !fillsNeed && (card.Damage > 0 || card.Block > 0 || card.Draw <= 0);
        if (!marginal) return 0m;
        var basePenalty = context.Act == 2 ? -3m : -8m;
        if (deckSize >= 30) basePenalty -= context.Act == 3 ? 5m : 2m;
        return basePenalty;
    }

    private static bool Addresses(CardDefinition card, string need) => need switch
    {
        "defense" => card.Block > 0,
        "frontloaded_damage" => card.Damage > 0 && card.Cost <= 2,
        "scaling" => card.Type.Contains("power", StringComparison.OrdinalIgnoreCase) || Has(card, "strength", "dexterity", "focus"),
        "draw" => card.Draw > 0,
        "energy" => card.Energy > 0,
        _ => false
    };

    private static string Impact(CardDefinition card, IReadOnlyList<CardDefinition> deck, IReadOnlyList<string> needs, double averageCost)
    {
        var newAverage = deck.Count == 0 ? card.Cost : (averageCost * deck.Count + Math.Max(0, card.Cost)) / (deck.Count + 1);
        var changes = new List<string> { $"avg_cost {averageCost:0.0}->{newAverage:0.0}" };
        if (card.Damage > 0) changes.Add($"dmg+{card.Damage}");
        if (card.Block > 0) changes.Add($"blk+{card.Block}");
        if (card.Draw > 0) changes.Add($"draw+{card.Draw}");
        if (card.Energy > 0) changes.Add($"nrg+{card.Energy}");
        var covered = needs.Where(need => Addresses(card, need)).ToArray();
        if (covered.Length > 0) changes.Add("fills:" + string.Join(",", covered));
        return string.Join(" | ", changes);
    }

    internal static IReadOnlyList<string> DetectArchetypes(string character, IEnumerable<CardDefinition> deck, int floor)
    {
        var candidates = ArchetypeOptions.For(character);
        if (candidates.Count == 0) return [];
        var scores = candidates.ToDictionary(x => x, _ => 0, StringComparer.OrdinalIgnoreCase);
        foreach (var card in deck)
        {
            var text = (card.Id + " " + card.Description).ToUpperInvariant();
            foreach (var candidate in candidates)
            {
                if (!MatchesArchetype(text, card, candidate)) continue;
                var value = 2;
                if (card.Type.Contains("power", StringComparison.OrdinalIgnoreCase)) value += 2;
                value += CardTaxonomy.RarityName(card.Rarity) switch { "Rare" => 2, "Uncommon" => 1, _ => 0 };
                if (Has(text, "FOR EACH", "WHENEVER", "DOUBLE", "INCREASE")) value += 2;
                scores[candidate] += value;
            }
        }
        var best = scores.Values.DefaultIfEmpty(0).Max();
        var threshold = floor <= 15 ? 3 : 4;
        if (best < threshold) return [];
        return scores.Where(x => x.Value == best || x.Value >= 5 && x.Value >= best - 1)
            .OrderByDescending(x => x.Value).Select(x => x.Key).Take(2).ToArray();
    }

    private static decimal ArchetypeBonus(CardDefinition card, IEnumerable<string> archetypes, IReadOnlyList<CardDefinition> deck)
    {
        var text = (card.Id + " " + card.Description).ToUpperInvariant();
        foreach (var archetype in archetypes)
        {
            if (MatchesArchetype(text, card, archetype))
            {
                return archetype == "Colorless" ? RegentColorlessArchetype.Bonus(card, deck) : 16m;
            }
        }
        return 0m;
    }

    internal static bool CardMatchesArchetype(CardDefinition card, string archetype) =>
        MatchesArchetype((card.Id + " " + card.Description).ToUpperInvariant(), card, archetype);

    private static bool MatchesArchetype(string text, CardDefinition card, string archetype) =>
        MatchesArchetypeText(text + " " + card.Signals, card, archetype);

    private static bool MatchesArchetypeText(string text, CardDefinition card, string archetype) => archetype switch
    {
        "Strength" => Has(text, "STRENGTH"),
        "Exhaust" => Has(text, "EXHAUST"),
        "Block" => card.Block > 0 || Has(text, "BLOCK"),
        "Self-Damage" => Has(text, "BLOOD", "HP_LOSS", "HPLOSS", "LOSE "),
        "Vulnerable" => Has(text, "VULNERABLE", "BASH", "UPPER_CUT", "TRIP"),
        "Poison" => Has(text, "POISON"),
        "Shiv" => Has(text, "SHIV", "BLADE_DANCE", "ACCURACY"),
        "Discard" => Has(text, "DISCARD", "DAGGER_THROW", "REFLEX", "TACTICIAN"),
        "Lightning" => Has(text, "LIGHTNING"),
        "Frost" => Has(text, "FROST"),
        "Focus" => Has(text, "FOCUS"),
        "Zero-Cost" => card.Cost == 0 || Has(text, "ZERO", "0 COST", "ALL_FOR_ONE", "SCRAPE"),
        "Stars" => Has(text, "[STAR:", "STARS", "STARCOST", " STAR "),
        "Forge" => Has(text, "FORGE", "SMITH"),
        "Colorless" => RegentColorlessArchetype.IsMatch(card),
        "Souls" => Has(text, "SOUL"),
        "Doom" => Has(text, "DOOM"),
        "Summon" => Has(text, "SUMMON"),
        _ => false
    };

    private static string Role(CardDefinition card)
    {
        var roles = new List<string>();
        if (card.Type.Contains("attack", StringComparison.OrdinalIgnoreCase)) roles.Add("attack");
        if (card.Block > 0) roles.Add("block");
        if (card.Draw > 0) roles.Add("draw");
        if (card.Energy > 0) roles.Add("energy");
        if (card.Type.Contains("power", StringComparison.OrdinalIgnoreCase)) roles.Add("power");
        return roles.Count == 0 ? "skill" : string.Join("+", roles);
    }

    private static bool Has(CardDefinition card, params string[] tokens) =>
        tokens.Any(x => (card.Id + " " + card.Description).Contains(x, StringComparison.OrdinalIgnoreCase));

    private static bool Has(string text, params string[] tokens) =>
        tokens.Any(x => text.Contains(x, StringComparison.OrdinalIgnoreCase));
}
