using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.ValueProps;
using STS2AIAgent.Agent;

namespace STS2AIAgent.Game;

/// <summary>
/// Combat arithmetic for the compact view (W3/W4): the stable per-combat card id, the card type, the
/// exact damage each attack deals to each enemy, and the threat summary built on top of them.
/// </summary>
/// <remarks>
/// Every number comes from the game's own preview path -- <c>UpdateDynamicVarPreview</c> with the
/// enemy as the target runs the same damage hooks as the real attack (Strength, Weak, the target's
/// Vulnerable, caps) -- on a cloned variable set, so the cards the player sees are never touched. The
/// existing hand preview passes <c>CurrentTarget</c>, which is usually null, so it under-reports a
/// Vulnerable target; that is the gap this fills.
///
/// Hit counts are only reported when they are known: from the <c>CalculatedHits</c> or <c>Repeat</c>
/// variable, or from the few cards whose code hard-codes two hits (listed below, read from the game's
/// own card classes). A card whose hits are computed at play time gets <c>hits: null</c> and no total
/// -- a wrong number is worse than none. Each preview is wrapped so a failure omits that cell.
///
/// The work is cached per frame-state key (round, energy, hand, enemy HP/block/powers, player powers):
/// a state build happens after every action and on every SSE tick, while the numbers only change when
/// the fight does.
/// </remarks>
internal static partial class GameStateService
{
    /// <summary>
    /// Cards whose class calls <c>WithHitCount(2)</c> with a literal (decompiled sts2.dll, 2026-08-16
    /// build), keyed by class name so a localized id cannot mismatch.
    /// </summary>
    private static readonly HashSet<string> LiteralTwoHitCards = new(StringComparer.Ordinal)
    {
        "AstralPulse", "DaggerSpray", "Maul", "Refract", "RipAndTear", "Thrash", "TwinStrike", "Uproar"
    };

    /// <summary>
    /// Verified single-hit attack cards with no repeat, X-cost, or computed hit count
    /// (from <c>docs/game-knowledge/card-behaviors.md</c> and <c>cards.md</c>), keyed by class name.
    /// Unknown cards still fail closed to <c>null</c>.
    /// </summary>
    private static readonly HashSet<string> LiteralOneHitCards = new(StringComparer.Ordinal)
    {
        "StrikeIronclad", "StrikeSilent", "StrikeDefect", "StrikeRegent", "StrikeNecrobinder", "StrikeFool",
        "Anger", "AshenStrike", "Bash", "Bludgeon", "BodySlam", "Break", "Breakthrough", "Bully",
        "Cinder", "Conflagration", "Feed", "Grapple", "Headbutt", "Hemokinesis", "HowlFromBeyond",
        "IronWave", "Mangle", "MoltenFist", "PactsEnd", "PerfectedStrike", "Pillage", "PommelStrike",
        "Rampage", "SetupStrike", "Stomp", "Thunderclap", "Unrelenting", "Uppercut"
    };

    private static string? _combatMathKey;
    private static CombatMathFrame? _combatMathFrame;
    private static bool _combatMathFailureLogged;

    /// <summary>The compact threat object and each hand card's <c>vs</c> list, for one frame.</summary>
    internal sealed record CombatMathFrame(object Threat, IReadOnlyDictionary<int, object[]> VsByHandIndex);

    internal static uint? TryGetCombatCardId(CardModel card)
    {
        try
        {
            return NetCombatCardDb.Instance.TryGetCardId(card, out var id) ? id : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static string? FormatCardType(CardModel card)
    {
        try
        {
            return card.Type switch
            {
                CardType.Attack => "attack",
                CardType.Skill => "skill",
                CardType.Power => "power",
                CardType.Status => "status",
                CardType.Curse => "curse",
                CardType.Quest => "quest",
                _ => null
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string FormatPowerRuleNote(string? powerId) => powerId switch
    {
        "VULNERABLE_POWER" => " [stacks=turns, always 1.5x]",
        "WEAK_POWER" => " [stacks=turns, always 0.75x]",
        "FRAIL_POWER" => " [stacks=turns, always 0.75x block]",
        _ => string.Empty
    };

    private static string? ResolveCombatRoomType(MegaCrit.Sts2.Core.Runs.RunState? runState) => runState?.CurrentRoom?.RoomType switch
    {
        MegaCrit.Sts2.Core.Rooms.RoomType.Boss => "Boss",
        MegaCrit.Sts2.Core.Rooms.RoomType.Elite => "Elite",
        MegaCrit.Sts2.Core.Rooms.RoomType.Monster => "Normal",
        _ => null
    };

    private static string? BuildCalculatedDamageNote(string? cardId, CardDynamicValuePayload[] dynamicValues)
    {
        if (!dynamicValues.Any(value => string.Equals(value.name, "CalculatedDamage", StringComparison.Ordinal)))
        {
            return null;
        }

        return string.Equals(cardId, "BODY_SLAM", StringComparison.Ordinal)
            ? "Body Slam deals current Block + live Strength/modifiers (ExtraDamage=1 is the per-Block multiplier, NOT flat bonus damage; re-evaluates after Block cards)."
            : "CalculatedDamage = CalculationBase + ExtraDamage * scaling stat + live player modifiers (ExtraDamage is a per-stack multiplier, not flat bonus damage).";
    }

    private static bool CombatMathEnabled()
    {
        try
        {
            return AgentRuntime.Instance?.Settings.CombatMathEnabled != false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// The arithmetic for the frame the compact view is rewriting, or null when it is switched off or
    /// there is no local fight. Game thread only.
    /// </summary>
    private static CombatMathFrame? BuildCombatMath(CombatState? combatState, CombatPayload combat, IReadOnlyList<CardModel> liveHand)
    {
        if (combatState == null || !CombatMathEnabled())
        {
            _combatMathKey = null;
            _combatMathFrame = null;
            return null;
        }

        try
        {
            var enemies = combatState.Enemies.ToList();
            var me = GetLocalPlayer(combatState);
            // Lightweight deterministic fingerprint over combat identity and all state inputs that
            // affect preview math (avoids per-build JsonSerializer.Serialize and frame-counter churn).
            var key = BuildCombatMathKey(combatState, combat);
            if (key == _combatMathKey && _combatMathFrame != null)
            {
                return _combatMathFrame;
            }

            var frame = ComputeCombatMath(combatState, combat, liveHand, enemies, me);
            _combatMathKey = key;
            _combatMathFrame = frame;
            return frame;
        }
        catch (Exception ex)
        {
            if (!_combatMathFailureLogged)
            {
                _combatMathFailureLogged = true;
                Log.Warn($"[STS2AIAgent] Combat math unavailable: {ex.GetType().Name}: {ex.Message}");
            }

            return null;
        }
    }

    private static string BuildCombatMathKey(CombatState combatState, CombatPayload combat)
    {
        var sb = new System.Text.StringBuilder(512);
        sb.Append(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(combatState)).Append('|')
            .Append(combatState.RoundNumber).Append('|')
            .Append(combat.end_turn_will_kill_player ? '1' : '0').Append('|');

        var p = combat.player;
        sb.Append(p.current_hp).Append(',').Append(p.max_hp).Append(',').Append(p.block).Append(',')
            .Append(p.energy).Append(',').Append(p.stars).Append(',').Append(p.focus).Append(',')
            .Append(p.cards_played_this_turn).Append(',').Append(p.attacks_played_this_turn).Append(',')
            .Append(p.skills_played_this_turn).Append(',').Append(p.pet_missing ? '1' : '0').Append('|');
        AppendPowersKey(sb, p.powers);
        sb.Append('|');
        foreach (var orb in p.orbs)
        {
            sb.Append(orb.slot_index).Append(':').Append(orb.orb_id).Append(':')
                .Append(orb.passive_value).Append(':').Append(orb.evoke_value).Append(':')
                .Append(orb.is_front ? '1' : '0').Append(';');
        }
        sb.Append('|');
        foreach (var arrow in p.arrows)
        {
            sb.Append(arrow.index).Append(':').Append(arrow.available ? '1' : '0').Append(':')
                .Append(arrow.status).Append(';');
        }
        sb.Append('|').Append(p.melody.melodies_this_turn).Append(',').Append(p.melody.melody_cards_this_turn).Append("#H:");
        foreach (var card in combat.hand)
        {
            sb.Append(card.index).Append(':').Append(card.combat_card_id).Append(':').Append(card.card_id).Append(':')
                .Append(card.energy_cost).Append(':').Append(card.star_cost).Append(':')
                .Append(card.costs_x ? '1' : '0').Append(card.star_costs_x ? '1' : '0')
                .Append(card.playable ? '1' : '0').Append(card.upgraded ? '1' : '0')
                .Append(card.requires_target ? '1' : '0').Append(':').Append(card.target_type).Append(':');
            foreach (var target in card.valid_target_indices)
            {
                sb.Append(target).Append('.');
            }
            sb.Append(':');
            foreach (var dv in card.dynamic_values)
            {
                sb.Append(dv.name).Append('=').Append(dv.base_value).Append('/')
                    .Append(dv.current_value).Append('/').Append(dv.enchanted_value).Append(',');
            }
            sb.Append(';');
        }
        sb.Append("#E:");
        foreach (var enemy in combat.enemies)
        {
            sb.Append(enemy.index).Append(':').Append(enemy.enemy_id).Append(':')
                .Append(enemy.current_hp).Append('/').Append(enemy.block).Append(':')
                .Append(enemy.is_alive ? '1' : '0').Append(enemy.is_hittable ? '1' : '0').Append(':')
                .Append(enemy.move_id).Append(':');
            foreach (var intent in enemy.intents)
            {
                sb.Append(intent.index).Append('=').Append(intent.intent_type).Append('/')
                    .Append(intent.damage).Append('x').Append(intent.hits).Append('/')
                    .Append(intent.total_damage).Append(',');
            }
            sb.Append(':');
            AppendPowersKey(sb, enemy.powers);
            sb.Append(';');
        }
        return sb.ToString();
    }

    private static void AppendPowersKey(System.Text.StringBuilder sb, CombatPowerPayload[] powers)
    {
        foreach (var power in powers)
        {
            sb.Append(power.power_id).Append('=').Append(power.amount).Append('/')
                .Append(power.display_amount).Append(power.is_debuff ? 'D' : 'B').Append(',');
        }
    }

    private static CombatMathFrame ComputeCombatMath(
        CombatState combatState,
        CombatPayload combat,
        IReadOnlyList<CardModel> liveHand,
        IReadOnlyList<Creature> enemies,
        Player? localPlayer)
    {
        var playerCreature = localPlayer?.Creature;
        var enemyMath = combat.enemies.Select(enemy => new EnemyMath(
            enemy.index,
            enemy.current_hp,
            enemy.block,
            enemy.is_alive,
            enemy.is_hittable,
            enemy.intents
                .Select(intent => new IntentMath(Math.Max(0, intent.total_damage.GetValueOrDefault()), Math.Max(0, intent.hits.GetValueOrDefault()), null))
                .ToArray(),
            enemy.powers.Any(power => string.Equals(power.power_id, "VULNERABLE_POWER", StringComparison.Ordinal)))).ToArray();

        var vsByHand = new Dictionary<int, object[]>();
        var cards = new List<CardMath>();
        foreach (var card in combat.hand)
        {
            var live = card.index >= 0 && card.index < liveHand.Count ? liveHand[card.index] : null;
            var cells = live != null && card.playable ? PreviewCardAgainstEnemies(live, card, enemies) : new List<(int Enemy, int PerHit, int? Hits, bool IgnoresBlock)>();
            var known = new List<CardVsEnemy>();
            var rendered = new List<object>();
            foreach (var cell in cells)
            {
                var enemy = enemyMath.FirstOrDefault(candidate => candidate.Index == cell.Enemy);
                if (enemy == null)
                {
                    continue;
                }

                if (cell.Hits is { } hits)
                {
                    var vs = new CardVsEnemy(cell.Enemy, cell.PerHit * hits, cell.IgnoresBlock);
                    known.Add(vs);
                    var math = CombatMathPolicy.Cell(vs, enemy);
                    rendered.Add(new { enemy = cell.Enemy, per_hit = cell.PerHit, hits, damage = math.Damage, after_block = math.AfterBlock, kills = math.Kills });
                }
                else
                {
                    rendered.Add(new { enemy = cell.Enemy, per_hit = cell.PerHit, hits = (int?)null, damage = (int?)null, after_block = (int?)null, kills = (bool?)null });
                }
            }

            if (rendered.Count > 0)
            {
                vsByHand[card.index] = rendered.ToArray();
            }

            var arrowCost = live != null && GameApiCompatibility.ShootsArrow(live) ? 1 : 0;
            cards.Add(new CardMath(
                card.index,
                card.combat_card_id,
                card.costs_x ? null : card.energy_cost,
                card.costs_x,
                card.playable,
                ReadPreviewBlock(card) * (1 + Math.Max(0, live?.GetEnchantedReplayCount() ?? 0)),
                known,
                card.star_costs_x ? 0 : Math.Max(0, card.star_cost),
                card.star_costs_x,
                arrowCost,
                string.Equals(card.card_id, "COLOSSUS", StringComparison.Ordinal)));
        }

        var (orbBlock, orbDamage) = ReadEndOfTurnOrbEffects(combatState, localPlayer);
        var (unblockableSelfDamage, blockableSelfDamage) = playerCreature == null
            ? (0, 0)
            : ReadEndOfTurnSelfDamage(playerCreature);
        var availableArrows = combat.player.arrows.Count(arrow => arrow.available);
        var canPayExcessEnergyWithStars = localPlayer != null && SafeReadExcessEnergyWithStars(combatState, localPlayer);
        int? maxCardsPlayable = combat.player.powers.Any(power => string.Equals(power.power_id, "RINGING_POWER", StringComparison.Ordinal))
            ? Math.Max(0, 1 - combat.player.cards_played_this_turn)
            : null;
        var input = new CombatMathInput(
            combat.player.current_hp,
            combat.player.block,
            combat.player.energy,
            unblockableSelfDamage,
            enemyMath,
            cards,
            combat.player.stars,
            availableArrows,
            orbBlock,
            orbDamage,
            canPayExcessEnergyWithStars,
            blockableSelfDamage,
            maxCardsPlayable);
        var threat = CombatMathPolicy.Threat(input);
        var kills = CombatMathPolicy.KillOptions(input);
        var block = CombatMathPolicy.MaxBlock(input);
        var damageReduction = CombatMathPolicy.DamageReductionOptions(input);

        return new CombatMathFrame(new
        {
            incoming = threat.Incoming,
            incoming_unblockable = threat.IncomingUnblockable,
            block = threat.Block,
            block_needed = threat.BlockNeeded,
            unblocked = threat.Unblocked,
            hp_after = threat.HpAfter,
            // Never weaker than the flag the strategy text tells the model to trust.
            lethal = threat.Lethal || combat.end_turn_will_kill_player,
            end_of_turn_self_damage = threat.EndOfTurnSelfDamage,
            end_of_turn_orb_block = threat.EndOfTurnOrbBlock,
            end_of_turn_orb_damage = threat.EndOfTurnOrbDamage,
            per_enemy = threat.PerEnemy.Select(enemy => new { i = enemy.Index, incoming = enemy.Incoming, hits = enemy.Hits }).ToArray(),
            max_block = new { block = block.Block, energy = block.Energy, stars = block.Stars, arrows = block.Arrows, cids = block.CardCids, cards = block.CardIndices },
            damage_reduction = damageReduction.Count == 0
                ? null
                : damageReduction.Select(option => new
                {
                    cid = option.CardCid,
                    card = option.CardIndex,
                    block = option.Block,
                    damage_prevented = option.DamagePrevented,
                    incoming_after = option.IncomingAfter,
                    unblocked_after = option.UnblockedAfter,
                    hp_after = option.HpAfter,
                    survives = option.Survives
                }).ToArray(),
            kill_options = kills.Select(option => new
            {
                enemy = option.EnemyIndex,
                killable = option.Killable,
                cids = option.CardCids,
                cards = option.CardIndices,
                energy = option.Energy,
                stars = option.Stars,
                arrows = option.Arrows,
                damage = option.Damage,
                overkill = option.Overkill
            }).ToArray(),
            estimate = true
        }, vsByHand);
    }

    /// <summary>
    /// One (enemy, per-hit damage, hits, ignores-block) cell per enemy this card can hit, from the
    /// game's preview against that enemy. Empty for a card with no damage variable.
    /// </summary>
    private static List<(int Enemy, int PerHit, int? Hits, bool IgnoresBlock)> PreviewCardAgainstEnemies(
        CardModel card,
        CombatHandCardPayload payload,
        IReadOnlyList<Creature> enemies)
    {
        var cells = new List<(int, int, int?, bool)>();
        if (!card.DynamicVars.ContainsKey("Damage") && !card.DynamicVars.ContainsKey("CalculatedDamage"))
        {
            return cells;
        }

        // Untargeted does NOT mean AoE: random-target and self-damage cards have no guaranteed
        // per-enemy total. Omit them rather than advertising phantom lethal damage.
        if (card.TargetType is not (TargetType.AnyEnemy or TargetType.AllEnemies)) return cells;
        IEnumerable<int> candidates = payload.requires_target
            ? payload.valid_target_indices
            : Enumerable.Range(0, enemies.Count);
        foreach (var index in candidates)
        {
            if (index < 0 || index >= enemies.Count)
            {
                continue;
            }

            var enemy = enemies[index];
            if (!enemy.IsAlive || !enemy.IsHittable)
            {
                continue;
            }

            try
            {
                var preview = card.DynamicVars.Clone(card);
                card.UpdateDynamicVarPreview(CardPreviewMode.Normal, enemy, preview);
                decimal perHit;
                ValueProp props;
                if (preview.TryGetValue("CalculatedDamage", out var calculated) && calculated is CalculatedDamageVar calculatedDamage)
                {
                    perHit = calculatedDamage.PreviewValue;
                    props = calculatedDamage.Props;
                }
                else if (preview.TryGetValue("Damage", out var plain) && plain is DamageVar damage)
                {
                    perHit = damage.PreviewValue;
                    props = damage.Props;
                }
                else
                {
                    continue;
                }

                var hits = ReadHitCount(card, preview);
                var replayCount = card.GetEnchantedReplayCount();
                if (hits is { } known && replayCount > 0)
                {
                    if (GameApiCompatibility.ShootsArrow(card))
                    {
                        // Each replay needs a fresh arrow. With more than one arrow, on-play
                        // changes such as spent Aim can make the later damage differ.
                        hits = GameApiCompatibility.AvailableArrows(card.Owner) == 1 ? known : null;
                    }
                    else
                    {
                        hits = known * (1 + replayCount);
                    }
                }

                cells.Add((index, Math.Max(0, (int)perHit), hits, props.HasFlag(ValueProp.Unblockable)));
            }
            catch (Exception)
            {
                // This cell is omitted rather than guessed.
            }
        }

        return cells;
    }

    // v0.114+ migrated multi-hit attacks to HitCountVar; remaining RepeatVars on attacks
    // (e.g. IceLance channeling 3 Frost orbs, HeirloomHammer cloning) are non-hit repeats.
    private static readonly bool GameUsesHitCountVar =
        typeof(DynamicVar).Assembly.GetType("MegaCrit.Sts2.Core.Localization.DynamicVars.HitCountVar") != null;

    private static int? ReadHitCount(CardModel card, DynamicVarSet preview)
    {
        if (preview.TryGetValue("CalculatedHits", out var calculatedHits))
        {
            return Math.Max(0, (int)calculatedHits.PreviewValue);
        }

        // Conditional/computed multi-hit cards (e.g. Dismantle, Spite) may declare a HitCountVar
        // that only applies when their condition holds; fail closed before reading HitCount/Repeat.
        if (card.EnergyCost.CostsX || card.HasStarCostX || ComputedHitCards.Contains(card.GetType().Name)) return null;

        if (card.Type == CardType.Attack && preview.TryGetValue("HitCount", out var hitCount))
        {
            return Math.Max(0, (int)hitCount.PreviewValue);
        }

        if (!GameUsesHitCountVar && card.Type == CardType.Attack && preview.TryGetValue("Repeat", out var repeat))
        {
            return Math.Max(0, (int)repeat.PreviewValue);
        }

        if (LiteralTwoHitCards.Contains(card.GetType().Name))
        {
            return 2;
        }

        // No generic one-hit assumption: card play code may compute repetitions without exposing
        // a variable. Only verified single-hit implementations are allowlisted.
        return LiteralOneHitCards.Contains(card.GetType().Name) ? 1 : null;
    }

    /// <summary>Cards whose hit count is computed or gated in their play code from live conditions.</summary>
    private static readonly HashSet<string> ComputedHitCards = new(StringComparer.Ordinal)
    {
        "Dismantle", "FiendFire", "FlakCannon", "HeavenlyDrill", "MadScience",
        "RepeatShot", "Spite", "WahBlast", "Whirlwind"
    };

    private static (int OrbBlock, int OrbDamage) ReadEndOfTurnOrbEffects(ICombatState? combatState, Player? localPlayer)
    {
        var playerCombatState = localPlayer?.PlayerCombatState;
        if (playerCombatState == null)
        {
            return (0, 0);
        }

        var playerCreature = localPlayer?.Creature;
        var hittableEnemyCount = combatState is CombatState concreteCombat ? Math.Max(1, concreteCombat.HittableEnemies.Count) : 1;
        var block = 0;
        var damage = 0;
        foreach (var orb in playerCombatState.OrbQueue.Orbs)
        {
            var triggers = SafeReadOrbPassiveTriggerCount(combatState, orb);
            if (triggers <= 0)
            {
                continue;
            }

            switch (orb)
            {
                case FrostOrb frost:
                {
                    var perTrigger = SafeReadUnpoweredOrbBlock(combatState, playerCreature, frost.PassiveVal);
                    block += perTrigger * triggers;
                    break;
                }
                case LightningOrb lightning:
                    damage += Math.Max(0, (int)lightning.PassiveVal) * triggers;
                    break;
                case GlassOrb glass:
                {
                    var current = Math.Max(0, (int)glass.PassiveVal);
                    for (var step = 0; step < triggers; step++)
                    {
                        damage += Math.Max(0, current - step) * hittableEnemyCount;
                    }

                    break;
                }
            }
        }

        return (block, damage);
    }

    private static int SafeReadOrbPassiveTriggerCount(ICombatState? combatState, OrbModel orb)
    {
        if (combatState == null)
        {
            return 1;
        }

        try
        {
            return Math.Max(0, Hook.ModifyOrbPassiveTriggerCount(combatState, orb, 1, out _));
        }
        catch (Exception)
        {
            return 1;
        }
    }

    private static int SafeReadUnpoweredOrbBlock(ICombatState? combatState, Creature? target, decimal rawBlock)
    {
        if (rawBlock <= 0m)
        {
            return 0;
        }

        if (combatState == null || target == null)
        {
            return Math.Max(0, (int)rawBlock);
        }

        try
        {
            var modified = Hook.ModifyBlock(combatState, target, rawBlock, ValueProp.Unpowered, null, null, out _);
            return Math.Max(0, (int)modified);
        }
        catch (Exception)
        {
            return Math.Max(0, (int)rawBlock);
        }
    }

    private static bool SafeReadExcessEnergyWithStars(CombatState combatState, Player player)
    {
        try
        {
            return Hook.ShouldPayExcessEnergyCostWithStars(combatState, player);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static int ReadPreviewBlock(CombatHandCardPayload card)
    {
        var block = card.dynamic_values.FirstOrDefault(entry => entry.name == "CalculatedBlock")
            ?? card.dynamic_values.FirstOrDefault(entry => entry.name == "Block");
        if (block == null)
        {
            return 0;
        }

        var perGain = Math.Max(0, block.current_value);
        var gains = card.dynamic_values.FirstOrDefault(entry => entry.name == "CalculatedBlockGains");
        return gains != null ? perGain * Math.Max(0, gains.current_value) : perGain;
    }

    /// <summary>
    /// Damage the player takes between ending the turn and acting again: player powers (Poison next
    /// turn, Constrict and Magic Bomb at turn end) plus in-hand turn-end self-damage cards (Beckon,
    /// Bad Luck, Regret, Burn, Decay, Infection). Doom is not damage and reaches the threat through
    /// <c>end_turn_will_kill_player</c>.
    /// </summary>
    private static (int Unblockable, int Blockable) ReadEndOfTurnSelfDamage(Creature playerCreature)
    {
        var unblockable = 0;
        var blockable = 0;
        foreach (var power in playerCreature.Powers)
        {
            switch (power)
            {
                case PoisonPower poison:
                    unblockable += Math.Max(0, SafeReadNullableInt(() => poison.CalculateTotalDamageNextTurn()).GetValueOrDefault());
                    break;
                case ConstrictPower constrict:
                    blockable += Math.Max(0, SafeReadNullableInt(() => constrict.Amount).GetValueOrDefault());
                    break;
                case MagicBombPower magicBomb:
                    // MagicBombPower deals ValueProp.Unpowered (blockable) damage only if its Applier is alive.
                    if (magicBomb.Applier is { IsDead: false })
                    {
                        blockable += Math.Max(0, SafeReadNullableInt(() => magicBomb.Amount).GetValueOrDefault());
                    }
                    break;
            }
        }

        var (handUnblockable, handBlockable) = ReadEndOfTurnHandSelfDamage(playerCreature);
        return (unblockable + handUnblockable, blockable + handBlockable);
    }

    private static (int Unblockable, int Blockable) ReadEndOfTurnHandSelfDamage(Creature playerCreature)
    {
        var hand = playerCreature.Player?.PlayerCombatState?.Hand.Cards;
        if (hand == null || hand.Count == 0)
        {
            return (0, 0);
        }

        var unblockable = 0;
        var blockable = 0;
        foreach (var card in hand)
        {
            if (card == null)
            {
                continue;
            }

            switch (card.GetType().Name)
            {
                case "Beckon":
                    unblockable += ReadCardDynamicInt(card, "HpLoss", 6);
                    break;
                case "BadLuck":
                    unblockable += ReadCardDynamicInt(card, "HpLoss", 13);
                    break;
                case "Regret":
                    unblockable += hand.Count;
                    break;
                case "Burn":
                    blockable += ReadCardDynamicInt(card, "Damage", 2);
                    break;
                case "Decay":
                    blockable += ReadCardDynamicInt(card, "Damage", 2);
                    break;
                case "Infection":
                    blockable += ReadCardDynamicInt(card, "Damage", 3);
                    break;
            }
        }

        return (unblockable, blockable);
    }

    private static int ReadCardDynamicInt(CardModel card, string varName, int fallback)
    {
        try
        {
            if (card.DynamicVars.TryGetValue(varName, out var dynamicVar))
            {
                return Math.Max(0, (int)dynamicVar.BaseValue);
            }
        }
        catch (Exception)
        {
            // Fall through to the card's known base value.
        }

        return fallback;
    }

}
