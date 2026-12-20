namespace STS2AIAgent.Tests;

/// <summary>Fail closed when card semantics are not proven; never reuse another fight's threat.</summary>
internal static class CombatMathSafetyContractTests
{
    public static void CacheAndTargetingAreConservative()
    {
        var source = AgentSourceFixture.Read("STS2AIAgent/Game/GameStateService.CombatMath.cs");
        var build = AgentSourceFixture.MethodBody(source, "BuildCombatMath");
        Assert.Contains("BuildCombatMathKey(combatState, combat)", build);
        Assert.False(build.Contains("GetProcessFrames()", StringComparison.Ordinal), "Frame counter defeats the combat math cache.");
        Assert.False(build.Contains("Serialize(combat)", StringComparison.Ordinal), "Do not serialize the full combat payload on the game thread.");
        Assert.Contains("_combatMathFrame = null", build);
        var key = AgentSourceFixture.MethodBody(source, "BuildCombatMathKey");
        Assert.Contains("GetHashCode(combatState)", key);
        Assert.Contains("RoundNumber", key);
        Assert.Contains("combat.hand", key);
        Assert.Contains("combat.enemies", key);
        Assert.Contains("p.powers", key);
        Assert.Contains("p.orbs", key);
        Assert.Contains("p.arrows", key);
        Assert.Contains("enemy.intents", key);
        Assert.Contains("enemy.powers", key);
        var preview = AgentSourceFixture.MethodBody(source, "PreviewCardAgainstEnemies");
        Assert.Contains("TargetType.AnyEnemy or TargetType.AllEnemies", preview);
        var hits = AgentSourceFixture.MethodBody(source, "ReadHitCount");
        Assert.False(hits.Contains("? null : 1", StringComparison.Ordinal), "Unknown cards must not silently become one hit.");
        Assert.Contains("? 1 : null", hits);
    }
}
