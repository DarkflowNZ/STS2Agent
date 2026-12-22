namespace STS2AIAgent.Game;

/// <summary>One enemy intent: <see cref="TotalDamage"/> already multiplies per-hit damage by hits.</summary>
internal sealed record IntentMath(int TotalDamage, int Hits, bool? Unblockable);

internal sealed record EnemyMath(int Index, int Hp, int Block, bool Alive, bool Hittable, IReadOnlyList<IntentMath> Intents, bool IsVulnerable = false);

/// <summary>The exact total damage (all hits) one card deals to one enemy, from the game's preview.</summary>
internal sealed record CardVsEnemy(int EnemyIndex, int Damage, bool IgnoresBlock);

/// <summary>A hand card as the arithmetic sees it. <see cref="EnergyCost"/> is null for X-cost cards.</summary>
internal sealed record CardMath(
    int Index,
    uint? Cid,
    int? EnergyCost,
    bool CostsX,
    bool Playable,
    int Block,
    IReadOnlyList<CardVsEnemy> Vs,
    int StarCost = 0,
    bool StarCostsX = false,
    int ArrowCost = 0,
    bool HalvesDamageFromVulnerable = false);

internal sealed record CombatMathInput(
    int PlayerHp,
    int PlayerBlock,
    int Energy,
    int EndOfTurnSelfDamage,
    IReadOnlyList<EnemyMath> Enemies,
    IReadOnlyList<CardMath> Hand,
    int Stars = 0,
    int AvailableArrows = 0,
    int EndOfTurnOrbBlock = 0,
    int EndOfTurnOrbDamage = 0,
    bool CanPayExcessEnergyWithStars = false,
    int EndOfTurnBlockableSelfDamage = 0,
    int? MaxCardsPlayable = null);

internal sealed record EnemyThreat(int Index, int Incoming, int Hits);

internal sealed record ThreatSummary(
    int Incoming,
    int? IncomingUnblockable,
    int Block,
    int BlockNeeded,
    int Unblocked,
    int HpAfter,
    bool Lethal,
    IReadOnlyList<EnemyThreat> PerEnemy,
    int EndOfTurnSelfDamage,
    int EndOfTurnOrbBlock = 0,
    int EndOfTurnOrbDamage = 0);

/// <summary>
/// <see cref="AfterBlock"/>: HP damage this card alone would deal (its damage less the enemy's block,
/// or all of it when it ignores block). <see cref="Kills"/>: that is at least the enemy's HP.
/// </summary>
internal sealed record VsCell(int EnemyIndex, int Damage, int AfterBlock, bool Kills);

internal sealed record KillOption(
    int EnemyIndex,
    bool Killable,
    IReadOnlyList<int> CardIndices,
    IReadOnlyList<uint?> CardCids,
    int Energy,
    int Damage,
    int Overkill,
    int Stars = 0,
    int Arrows = 0);

internal sealed record BlockPlan(
    int Block,
    int Energy,
    IReadOnlyList<int> CardIndices,
    IReadOnlyList<uint?> CardCids,
    int Stars = 0,
    int Arrows = 0);

/// <summary>
/// Conservative single-card mitigation projection for cards that halve incoming damage from
/// Vulnerable enemies (e.g. Colossus), which pure Block sums would otherwise hide.
/// </summary>
internal sealed record DamageReductionOption(
    int CardIndex,
    uint? CardCid,
    int Block,
    int DamagePrevented,
    int IncomingAfter,
    int UnblockedAfter,
    int HpAfter,
    bool Survives);

/// <summary>
/// The combat arithmetic models get wrong: how much is coming, how much block is still needed, which
/// enemy the hand can kill this turn and with which cards, and the most block the energy can buy.
/// </summary>
/// <remarks>
/// Pure arithmetic on numbers the game itself previewed (the game-side half is
/// <c>GameStateService.CombatMath.cs</c>), so it is tested offline. Kill options and max block are
/// <em>estimates</em>: they ignore card draw, mid-turn buffs and on-play effects, and they say so in the
/// payload. An X-cost card spends all current energy (its preview already reflects that), so it never
/// combines with a card that costs energy. The subset search is exhaustive over at most
/// <see cref="MaxCardsSearched"/> candidates (4,096 subsets).
/// </remarks>
internal static class CombatMathPolicy
{
    public const int MaxCardsSearched = 12;

    public static ThreatSummary Threat(CombatMathInput input)
    {
        var perEnemy = new List<EnemyThreat>();
        var incoming = 0;
        var unblockable = 0;
        var unblockableKnown = false;
        foreach (var enemy in input.Enemies)
        {
            if (!enemy.Alive)
            {
                continue;
            }

            var enemyIncoming = 0;
            var hits = 0;
            foreach (var intent in enemy.Intents)
            {
                var damage = Math.Max(0, intent.TotalDamage);
                enemyIncoming += damage;
                hits += Math.Max(0, intent.Hits);
                if (intent.Unblockable is { } isUnblockable)
                {
                    unblockableKnown = true;
                    if (isUnblockable)
                    {
                        unblockable += damage;
                    }
                }
            }

            incoming += enemyIncoming;
            perEnemy.Add(new EnemyThreat(enemy.Index, enemyIncoming, hits));
        }

        var block = Math.Max(0, input.PlayerBlock);
        var orbBlock = Math.Max(0, input.EndOfTurnOrbBlock);
        var orbDamage = Math.Max(0, input.EndOfTurnOrbDamage);
        var blockableSelfDamage = Math.Max(0, input.EndOfTurnBlockableSelfDamage);
        var blockable = incoming - unblockable + blockableSelfDamage;
        var blockNeeded = Math.Max(0, blockable - (block + orbBlock));
        var unblocked = blockNeeded + unblockable;
        var selfDamage = Math.Max(0, input.EndOfTurnSelfDamage);
        var hpAfter = input.PlayerHp - unblocked - selfDamage;
        return new ThreatSummary(
            incoming,
            unblockableKnown ? unblockable : null,
            block,
            blockNeeded,
            unblocked,
            hpAfter,
            hpAfter <= 0,
            perEnemy,
            selfDamage + blockableSelfDamage,
            orbBlock,
            orbDamage);
    }

    public static VsCell Cell(CardVsEnemy vs, EnemyMath enemy)
    {
        var damage = Math.Max(0, vs.Damage);
        var afterBlock = vs.IgnoresBlock ? damage : Math.Max(0, damage - Math.Max(0, enemy.Block));
        return new VsCell(vs.EnemyIndex, damage, afterBlock, enemy.Alive && afterBlock >= enemy.Hp);
    }

    public static IReadOnlyList<KillOption> KillOptions(CombatMathInput input)
    {
        var candidates = Candidates(input);
        var count = candidates.Count;
        var availableEnergy = Math.Max(0, input.Energy);
        var availableStars = Math.Max(0, input.Stars);
        var availableArrows = Math.Max(0, input.AvailableArrows);
        var totalMasks = 1 << count;

        var indices = new int[count];
        var cids = new uint?[count];
        var energyCosts = new int[count];
        var costsX = new bool[count];
        var starCosts = new int[count];
        var starCostsX = new bool[count];
        var arrowCosts = new int[count];
        for (var i = 0; i < count; i++)
        {
            var card = candidates[i];
            indices[i] = card.Index;
            cids[i] = card.Cid;
            costsX[i] = card.CostsX;
            energyCosts[i] = card.CostsX ? 0 : card.EnergyCost.GetValueOrDefault();
            starCostsX[i] = card.StarCostsX;
            starCosts[i] = card.StarCost > 0 ? card.StarCost : 0;
            arrowCosts[i] = card.ArrowCost > 0 ? card.ArrowCost : 0;
        }

        var blockableDmg = new int[count];
        var unblockableDmg = new int[count];
        var options = new List<KillOption>();
        foreach (var enemy in input.Enemies)
        {
            if (!enemy.Alive || !enemy.Hittable)
            {
                continue;
            }

            if (enemy.Hp <= 0)
            {
                options.Add(new KillOption(enemy.Index, true, Array.Empty<int>(), Array.Empty<uint?>(), 0, 0, 0));
                continue;
            }

            for (var i = 0; i < count; i++)
            {
                var blockable = 0;
                var unblockable = 0;
                foreach (var vs in candidates[i].Vs)
                {
                    if (vs.EnemyIndex != enemy.Index)
                    {
                        continue;
                    }

                    if (vs.IgnoresBlock)
                    {
                        unblockable += Math.Max(0, vs.Damage);
                    }
                    else
                    {
                        blockable += Math.Max(0, vs.Damage);
                    }
                }

                blockableDmg[i] = blockable;
                unblockableDmg[i] = unblockable;
            }

            var enemyBlock = Math.Max(0, enemy.Block);
            var bestMask = 0;
            var bestCount = 0;
            var bestEnergy = 0;
            var bestStars = 0;
            var bestArrows = 0;
            var bestDamage = 0;
            var bestReach = 0;
            for (var mask = 1; mask < totalMasks; mask++)
            {
                if (!TryComputeMaskCost(
                    mask, count, energyCosts, costsX, starCosts, starCostsX, arrowCosts,
                    availableEnergy, availableStars, availableArrows, input.CanPayExcessEnergyWithStars,
                    input.MaxCardsPlayable,
                    out var cardCount, out var energy, out var stars, out var arrows))
                {
                    continue;
                }

                var blockable = 0;
                var unblockable = 0;
                for (var bit = 0; bit < count; bit++)
                {
                    if ((mask & (1 << bit)) != 0)
                    {
                        blockable += blockableDmg[bit];
                        unblockable += unblockableDmg[bit];
                    }
                }

                var damage = Math.Max(0, blockable - enemyBlock) + unblockable;
                if (damage > bestReach)
                {
                    bestReach = damage;
                }

                if (damage < enemy.Hp)
                {
                    continue;
                }

                if (bestMask == 0 || IsBetterKillMask(
                    mask, cardCount, energy, stars, arrows, damage,
                    bestMask, bestCount, bestEnergy, bestStars, bestArrows, bestDamage,
                    indices, count))
                {
                    bestMask = mask;
                    bestCount = cardCount;
                    bestEnergy = energy;
                    bestStars = stars;
                    bestArrows = arrows;
                    bestDamage = damage;
                }
            }

            if (bestMask == 0)
            {
                options.Add(new KillOption(enemy.Index, false, Array.Empty<int>(), Array.Empty<uint?>(), 0, bestReach, 0));
                continue;
            }

            MaterializeMask(bestMask, bestCount, count, indices, cids, out var bestIndices, out var bestCids);
            options.Add(new KillOption(
                enemy.Index,
                true,
                bestIndices,
                bestCids,
                bestEnergy,
                bestDamage,
                bestDamage - enemy.Hp,
                bestStars,
                bestArrows));
        }

        return options;
    }

    public static BlockPlan MaxBlock(CombatMathInput input)
    {
        var candidates = Candidates(input).Where(card => card.Block > 0).ToList();
        var count = candidates.Count;
        var availableEnergy = Math.Max(0, input.Energy);
        var availableStars = Math.Max(0, input.Stars);
        var availableArrows = Math.Max(0, input.AvailableArrows);
        var totalMasks = 1 << count;

        var indices = new int[count];
        var cids = new uint?[count];
        var blocks = new int[count];
        var energyCosts = new int[count];
        var costsX = new bool[count];
        var starCosts = new int[count];
        var starCostsX = new bool[count];
        var arrowCosts = new int[count];
        for (var i = 0; i < count; i++)
        {
            var card = candidates[i];
            indices[i] = card.Index;
            cids[i] = card.Cid;
            blocks[i] = card.Block;
            costsX[i] = card.CostsX;
            energyCosts[i] = card.CostsX ? 0 : card.EnergyCost.GetValueOrDefault();
            starCostsX[i] = card.StarCostsX;
            starCosts[i] = card.StarCost > 0 ? card.StarCost : 0;
            arrowCosts[i] = card.ArrowCost > 0 ? card.ArrowCost : 0;
        }

        var bestMask = 0;
        var bestCount = 0;
        var bestBlock = 0;
        var bestEnergy = 0;
        var bestStars = 0;
        var bestArrows = 0;
        for (var mask = 1; mask < totalMasks; mask++)
        {
            if (!TryComputeMaskCost(
                mask, count, energyCosts, costsX, starCosts, starCostsX, arrowCosts,
                availableEnergy, availableStars, availableArrows, input.CanPayExcessEnergyWithStars,
                input.MaxCardsPlayable,
                out var cardCount, out var energy, out var stars, out var arrows))
            {
                continue;
            }

            var block = 0;
            for (var bit = 0; bit < count; bit++)
            {
                if ((mask & (1 << bit)) != 0)
                {
                    block += blocks[bit];
                }
            }

            if (block == 0)
            {
                continue;
            }

            if (block > bestBlock
                || (block == bestBlock && IsCheaperMask(
                    mask, cardCount, energy, stars, arrows,
                    bestMask, bestCount, bestEnergy, bestStars, bestArrows,
                    indices, count)))
            {
                bestMask = mask;
                bestCount = cardCount;
                bestBlock = block;
                bestEnergy = energy;
                bestStars = stars;
                bestArrows = arrows;
            }
        }

        if (bestMask == 0)
        {
            return new BlockPlan(0, 0, Array.Empty<int>(), Array.Empty<uint?>(), 0, 0);
        }

        MaterializeMask(bestMask, bestCount, count, indices, cids, out var bestIndices, out var bestCids);
        return new BlockPlan(bestBlock, bestEnergy, bestIndices, bestCids, bestStars, bestArrows);
    }

    public static IReadOnlyList<DamageReductionOption> DamageReductionOptions(CombatMathInput input)
    {
        if (input.MaxCardsPlayable is <= 0)
        {
            return Array.Empty<DamageReductionOption>();
        }

        var threatened = Threat(input);
        var reducedFromVulnerable = 0;
        foreach (var enemy in input.Enemies)
        {
            if (!enemy.Alive || !enemy.IsVulnerable)
            {
                continue;
            }

            foreach (var intent in enemy.Intents)
            {
                var damage = Math.Max(0, intent.TotalDamage);
                if (damage <= 0 || intent.Unblockable == true)
                {
                    continue;
                }

                // Conservative: round remaining damage up so we never overestimate survival.
                var remaining = (damage + 1) / 2;
                reducedFromVulnerable += damage - remaining;
            }
        }

        if (reducedFromVulnerable <= 0)
        {
            return Array.Empty<DamageReductionOption>();
        }

        var options = new List<DamageReductionOption>();
        var availableEnergy = Math.Max(0, input.Energy);
        var availableStars = Math.Max(0, input.Stars);
        var availableArrows = Math.Max(0, input.AvailableArrows);
        var blockableSelf = Math.Max(0, input.EndOfTurnBlockableSelfDamage);
        var unblockableSelf = Math.Max(0, input.EndOfTurnSelfDamage);
        var existingUnblockable = threatened.IncomingUnblockable.GetValueOrDefault();
        var orbBlock = Math.Max(0, input.EndOfTurnOrbBlock);

        foreach (var card in Candidates(input))
        {
            if (!card.HalvesDamageFromVulnerable)
            {
                continue;
            }

            var energyCost = card.CostsX ? availableEnergy : card.EnergyCost.GetValueOrDefault();
            var starCost = card.StarCostsX ? availableStars : Math.Max(0, card.StarCost);
            if (energyCost > availableEnergy || starCost > availableStars || card.ArrowCost > availableArrows)
            {
                continue;
            }

            var incomingAfter = Math.Max(0, threatened.Incoming - reducedFromVulnerable);
            var totalBlock = Math.Max(0, input.PlayerBlock) + orbBlock + Math.Max(0, card.Block);
            var blockableAfter = Math.Max(0, incomingAfter - existingUnblockable) + blockableSelf;
            var unblockedAfter = Math.Max(0, blockableAfter - totalBlock) + existingUnblockable;
            var hpAfter = input.PlayerHp - unblockedAfter - unblockableSelf;
            options.Add(new DamageReductionOption(
                card.Index,
                card.Cid,
                Math.Max(0, card.Block),
                reducedFromVulnerable,
                incomingAfter,
                unblockedAfter,
                hpAfter,
                hpAfter > 0));
        }

        return options;
    }

    private static List<CardMath> Candidates(CombatMathInput input) => input.Hand
        .Where(card => card.Playable && (card.CostsX || card.EnergyCost is >= 0))
        .Take(MaxCardsSearched)
        .ToList();

    private static bool TryComputeMaskCost(
        int mask,
        int count,
        int[] energyCosts,
        bool[] costsX,
        int[] starCosts,
        bool[] starCostsX,
        int[] arrowCosts,
        int availableEnergy,
        int availableStars,
        int availableArrows,
        bool canPayExcessEnergyWithStars,
        int? maxCardsPlayable,
        out int cardCount,
        out int totalEnergy,
        out int totalStars,
        out int arrowCost)
    {
        cardCount = 0;
        var energyCost = 0;
        var xEnergyCards = 0;
        var starCost = 0;
        var xStarCards = 0;
        arrowCost = 0;
        totalEnergy = 0;
        totalStars = 0;

        for (var bit = 0; bit < count; bit++)
        {
            if ((mask & (1 << bit)) == 0)
            {
                continue;
            }

            cardCount++;
            if (costsX[bit])
            {
                xEnergyCards++;
            }
            else
            {
                energyCost += energyCosts[bit];
            }

            if (starCostsX[bit])
            {
                xStarCards++;
            }
            else
            {
                starCost += starCosts[bit];
            }

            arrowCost += arrowCosts[bit];
        }

        if (maxCardsPlayable is int maxCards && cardCount > maxCards)
        {
            return false;
        }

        // An X card eats all of its resource: at most one, and only beside cards that cost 0 of it.
        if (xEnergyCards > 1 || (xEnergyCards == 1 && energyCost > 0))
        {
            return false;
        }

        if (xStarCards > 1 || (xStarCards == 1 && starCost > 0))
        {
            return false;
        }

        if (arrowCost > 0 && arrowCost > availableArrows)
        {
            return false;
        }

        totalEnergy = xEnergyCards == 1 ? availableEnergy : energyCost;
        var excessEnergyStars = 0;
        if (totalEnergy > availableEnergy)
        {
            if (!canPayExcessEnergyWithStars || xEnergyCards > 0)
            {
                return false;
            }

            excessEnergyStars = (totalEnergy - availableEnergy) * 2;
            totalEnergy = availableEnergy;
        }

        if (xStarCards == 1 && excessEnergyStars > 0)
        {
            return false;
        }

        totalStars = xStarCards == 1 ? availableStars : starCost + excessEnergyStars;
        return totalStars <= availableStars;
    }

    private static bool IsCheaperMask(
        int mask,
        int cardCount,
        int energy,
        int stars,
        int arrows,
        int bestMask,
        int bestCount,
        int bestEnergy,
        int bestStars,
        int bestArrows,
        int[] indices,
        int count)
    {
        if (energy != bestEnergy) return energy < bestEnergy;
        if (stars != bestStars) return stars < bestStars;
        if (arrows != bestArrows) return arrows < bestArrows;
        if (cardCount != bestCount) return cardCount < bestCount;
        return CompareMasks(mask, bestMask, indices, count) < 0;
    }

    private static bool IsBetterKillMask(
        int mask,
        int cardCount,
        int energy,
        int stars,
        int arrows,
        int damage,
        int bestMask,
        int bestCount,
        int bestEnergy,
        int bestStars,
        int bestArrows,
        int bestDamage,
        int[] indices,
        int count)
    {
        if (energy != bestEnergy) return energy < bestEnergy;
        if (stars != bestStars) return stars < bestStars;
        if (arrows != bestArrows) return arrows < bestArrows;
        if (cardCount != bestCount) return cardCount < bestCount;
        if (damage != bestDamage) return damage < bestDamage;
        return CompareMasks(mask, bestMask, indices, count) < 0;
    }

    private static int CompareMasks(int leftMask, int rightMask, int[] indices, int count)
    {
        var leftBit = 0;
        var rightBit = 0;
        while (true)
        {
            while (leftBit < count && (leftMask & (1 << leftBit)) == 0) leftBit++;
            while (rightBit < count && (rightMask & (1 << rightBit)) == 0) rightBit++;
            if (leftBit >= count || rightBit >= count)
            {
                if (leftBit >= count && rightBit >= count) return 0;
                return leftBit >= count ? -1 : 1;
            }

            if (indices[leftBit] != indices[rightBit])
            {
                return indices[leftBit].CompareTo(indices[rightBit]);
            }

            leftBit++;
            rightBit++;
        }
    }

    private static void MaterializeMask(int mask, int cardCount, int count, int[] indices, uint?[] cids, out int[] resultIndices, out uint?[] resultCids)
    {
        resultIndices = new int[cardCount];
        resultCids = new uint?[cardCount];
        var pos = 0;
        for (var bit = 0; bit < count; bit++)
        {
            if ((mask & (1 << bit)) != 0)
            {
                resultIndices[pos] = indices[bit];
                resultCids[pos] = cids[bit];
                pos++;
            }
        }
    }
}
