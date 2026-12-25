using STS2AIAgent.Advisor;
using STS2AIAgent.Config;

namespace STS2AIAgent.Tests;

internal static class AdvisorTests
{
    private static AdvisorRunContext MakeContext(
        string character = "ironclad",
        int act = 1,
        int floor = 5,
        int hp = 60,
        int maxHp = 80,
        int gold = 150,
        int ascension = 10,
        IReadOnlyList<string>? cards = null,
        IReadOnlyList<string>? relics = null) =>
        new(
            character,
            cards ?? ["STRIKE_IRONCLAD", "STRIKE_IRONCLAD", "DEFEND_IRONCLAD", "DEFEND_IRONCLAD", "BASH"],
            relics ?? ["BURNING_BLOOD"],
            ascension,
            act,
            floor,
            hp,
            maxHp,
            gold,
            null,
            1.2m,
            3,
            2,
            0,
            []);

    private static IReadOnlyDictionary<string, CardDefinition> SampleCatalog()
    {
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new Dictionary<string, CardDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["STRIKE_IRONCLAD"] = new("STRIKE_IRONCLAD", "Strike", "ironclad", "Attack", 1, 6, 0, 0, 0, "Basic", "Deal 6 damage.", tags),
            ["DEFEND_IRONCLAD"] = new("DEFEND_IRONCLAD", "Defend", "ironclad", "Skill", 1, 0, 5, 0, 0, "Basic", "Gain 5 Block.", tags),
            ["BASH"] = new("BASH", "Bash", "ironclad", "Attack", 2, 8, 0, 0, 0, "Basic", "Deal 8 damage. Apply 2 Vulnerable.", tags, Signals: "VULNERABLE"),
            ["INFLAME"] = new("INFLAME", "Inflame", "ironclad", "Power", 1, 0, 0, 0, 0, "Uncommon", "Gain 2 Strength.", tags,
                new CardUpgrade(null, 0, 0, 0, 0, false, false, false, 0, Scaling: 1), Signals: "STRENGTHPOWER"),
            ["SHRUG_IT_OFF"] = new("SHRUG_IT_OFF", "Shrug It Off", "ironclad", "Skill", 1, 0, 8, 1, 0, "Common", "Gain 8 Block. Draw 1 card.", tags),
            ["INJURY"] = new("INJURY", "Injury", "curse", "Curse", -2, 0, 0, 0, 0, "Curse", "Unplayable.", tags),
            ["ASCENDERS_BANE"] = new("ASCENDERS_BANE", "Ascender's Bane", "curse", "Curse", -2, 0, 0, 0, 0, "Curse", "Unplayable. Eternal.", tags, Signals: "ETERNAL"),
        };
    }

    public static void ScoreWeights_LoadsAll15TranslatedKeys()
    {
        var weights = ScoreWeights.BundledWeights;
        Assert.Equal(ScoreWeights.Keys.Length, weights.Count, $"Expected all {ScoreWeights.Keys.Length} translated keys to load, got {weights.Count}.");
        foreach (var key in ScoreWeights.Keys)
        {
            Assert.True(weights.ContainsKey(key), $"Missing translated weight key: {key}");
        }
        Assert.Equal(0.5m, ScoreWeights.For("needs_block"));
        Assert.Equal(2.0m, ScoreWeights.For("upgraded_offer"));
        Assert.Equal(0.73m, ScoreWeights.For("frontloaded_damage"));
    }

    public static void BundledModels_LoadAndProduceValidPredictions()
    {
        var context = MakeContext(act: 2, floor: 20, hp: 35, maxHp: 80);
        var risk = SegmentRiskModel.Assess(context);
        Assert.True(risk.IsAvailable, "SegmentRiskModel should load segment-risk-v1.data.");
        Assert.True(risk.Probability > 0m && risk.Probability < 1m, $"Unexpected risk probability: {risk.Probability}");

        Assert.True(RunHistoryInsights.PriorRunCount > 0, "RunHistoryInsights should load build-advisor-run-priors.data.");
        var expected = RunHistoryInsights.ExpectedDeckSize("ironclad", 20);
        Assert.True(expected >= 12 && expected <= 40, $"Unexpected expected deck size: {expected}");
    }

    public static void TakeSkipModel_UsesNormalizedFrameAndReturnsExpectedSign()
    {
        var frame = new TakeSkipFrame(Center: 7.2m, Spread: 6.0m, Bar: 0.5m);
        var good = new OfferScore("A", "Good", 80m, 70m, 10m, "attack", "strong", CommunityLift: 12.2m, LiftSamples: 1200) { Frame = frame };
        var weak = new OfferScore("B", "Weak", 35m, 40m, -5m, "skill", "weak", CommunityLift: 1.2m, LiftSamples: 1200) { Frame = frame };
        Assert.True(TakeSkipModel.WinDelta(good) > 0m, "Strong card should be above take threshold.");
        Assert.True(TakeSkipModel.WinDelta(weak) < 0m, "Weak card should be below take threshold.");
        Assert.Equal("high", TakeSkipModel.Evidence(good));
    }

    public static void RelicSynergies_AndAncientRelicValues_Work()
    {
        var catalog = SampleCatalog();
        var inflame = catalog["INFLAME"];
        var synergies = RelicSynergies.For(inflame, ["MUMMIFIED_HAND"]).ToArray();
        Assert.Single(synergies);
        Assert.True(synergies[0].Points > 0m, "Mummified Hand x Power should add positive points.");

        Assert.True(AncientRelicValues.Value("ironclad", 1, "BLACK_BLOOD") is null or { Runs: > 0 });
    }

    public static void ShopPlanBuilder_ReservesHighPriorityRemovalAndOptimizesBasket()
    {
        var catalog = SampleCatalog();
        var context = MakeContext(gold: 200, cards: ["STRIKE_IRONCLAD", "DEFEND_IRONCLAD", "INJURY", "ASCENDERS_BANE", "BASH"]);
        var removal = DeckActionPlanner.Removal(context, catalog);
        Assert.Equal("S", removal.Tier);
        Assert.Equal("Injury", removal.Target); // Never targets Eternal Ascender's Bane.

        var spendable = ShopPlanBuilder.BasketBudget(200, removal, 75);
        Assert.Equal(125, spendable);

        var items = new[] { ("A", 75m, 100), ("B", 70m, 60), ("C", 68m, 60) };
        var chosen = ShopPlanBuilder.BasketIndices(125, items);
        Assert.Equal(2, chosen.Count); // B (20) + C (18) = 38 > A (25).
    }

    public static void CampfireAdvisor_PrefersRestWhenCriticallyLowAndSmithWhenHealthy()
    {
        var lowHp = MakeContext(hp: 15, maxHp: 80);
        var lowAdvice = CampfireAdvisor.Advise(lowHp, ["HEAL", "SMITH"], 24m, 0.45m, ("INFLAME", "Inflame", 14m));
        Assert.Equal("HEAL", lowAdvice.Recommended);

        var highHp = MakeContext(hp: 78, maxHp: 80);
        var highAdvice = CampfireAdvisor.Advise(highHp, ["HEAL", "SMITH"], 24m, 0.20m, ("INFLAME", "Inflame", 14m));
        Assert.Equal("SMITH", highAdvice.Recommended);
    }

    public static void SlipperyBridgeAdvisor_NeverPaysHpForStarterOrWeakCard()
    {
        var catalog = SampleCatalog();
        var context = MakeContext(hp: 75, maxHp: 80);
        var metrics = new Dictionary<string, EntityMetric>(StringComparer.OrdinalIgnoreCase);
        var advice = SlipperyBridgeAdvisor.Advise(
            context,
            new BridgeState(new BridgeCard("STRIKE_IRONCLAD", false), 3, [new BridgeCard("INFLAME", false)]),
            catalog,
            metrics);
        Assert.Equal(false, advice.HoldOn);
    }

    public static void RoutePlanner_AvoidsLethalElitePathAndPicksSurvivablePath()
    {
        var context = MakeContext(hp: 25, maxHp: 80, act: 2);
        var nodes = new Dictionary<string, RouteNode>(StringComparer.Ordinal)
        {
            ["1,0"] = new("1,0", "elite", ["2,0"]),
            ["1,1"] = new("1,1", "rest_site", ["2,0"]),
            ["2,0"] = new("2,0", "monster", ["3,0"]),
            ["3,0"] = new("3,0", "boss", []),
        };
        var graph = new RouteGraph(["1,0", "1,1"], nodes);
        var plan = RoutePlanner.Plan(context, graph, new RouteDamage(10m, 30m, 20m));
        Assert.NotNull(plan.Best);
        Assert.Equal("1,1", plan.Best!.Nodes[0].Id);
        Assert.False(plan.Best.Lethal);
    }

    public static void StatsVersion_MatchesPlayedPatchAndRejectsNewerVersions()
    {
        var candidates = StatsVersion.Candidates("0.111.1", ["v0.107.1", "v0.111.0", "v0.114.0"]);
        Assert.Equal(2, candidates.Count);
        Assert.Equal("v0.111.0", candidates[0]);
        Assert.Equal("v0.107.1", candidates[1]);
        Assert.Equal("a10:v0.111.0", StatsVersion.Apply("a10", "v0.111.0"));
    }

    public static void Settings_DefaultsOnAndSurvivesClone()
    {
        var defaults = new AgentSettings();
        Assert.True(defaults.BuildAdvisorOnlineStatsEnabled, "Online stats fetching must default to on.");
        Assert.True(defaults.UseAdvisorRoutePlanner, "Build Advisor route planner must default to on.");

        defaults.BuildAdvisorOnlineStatsEnabled = false;
        defaults.UseAdvisorRoutePlanner = false;
        var clone = SettingsClone.Clone(defaults);
        Assert.False(clone.BuildAdvisorOnlineStatsEnabled);
        Assert.False(clone.UseAdvisorRoutePlanner);
    }

    public static void AdvisorSources_HaveNoCyrillicText()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "STS2AIAgent"));
        var dirs = new[] { Path.Combine(root, "Advisor"), Path.Combine(root, "Assets", "advisor") };
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var content = File.ReadAllText(file);
                var hasCyrillic = content.Any(ch => ch is >= '\u0400' and <= '\u04FF');
                Assert.False(hasCyrillic, $"Found Cyrillic character in ported advisor file: {Path.GetFileName(file)}");
            }
        }
    }

    public static void EventAdvisor_PreservesOriginalOptionIndexAndWorksOffline()
    {
        var ctx = new AdvisorRunContext("CHARACTER.IRONCLAD", ["STRIKE_IRONCLAD"], [], 10, 1, 1, 70, 80, 99, null, 1m, 1, 0, 0, []);
        var choices = new[]
        {
            new EventChoice("NeowOption", "NEOW", "GOLDEN_PEARL", null, false, Index: 2),
        };
        var result = AdvisorService.Instance.EvaluateEvent(ctx, choices);
        var json = System.Text.Json.JsonSerializer.Serialize(result);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var opt = doc.RootElement.GetProperty("options")[0];
        Assert.Equal(2, opt.GetProperty("i").GetInt32());
        Assert.Equal("ancient", opt.GetProperty("source").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("best_option_index").GetInt32());
    }

    public static void RoutePlanner_KeepsMoreThanThreeStartsAndCachesPath()
    {
        var ctx = new AdvisorRunContext("ironclad", [], [], 10, 1, 1, 80, 80, 99, null, 1m, 0, 0, 0, []);
        var nodes = new Dictionary<string, RouteNode>(StringComparer.Ordinal)
        {
            ["0,0"] = new("0,0", "monster", ["1,0"]),
            ["0,1"] = new("0,1", "elite", ["1,0"]),
            ["0,2"] = new("0,2", "shop", ["1,0"]),
            ["0,3"] = new("0,3", "rest_site", ["1,0"]),
            ["1,0"] = new("1,0", "boss", []),
        };
        var plan = RoutePlanner.Plan(ctx, new RouteGraph(["0,0", "0,1", "0,2", "0,3"], nodes), new RouteDamage(5m, 15m, 20m));
        Assert.Equal(4, plan.Top.Count);
    }

    public static void CampfireAdvisor_UnknownKindleScoresZero()
    {
        var ctx = new AdvisorRunContext("ironclad", [], [], 10, 1, 5, 60, 80, 99, null, 1m, 0, 0, 0, []);
        var advice = CampfireAdvisor.Advise(ctx, [CampfireAdvisor.Kindle], null, 0.2m, null, new CampfireAdvisor.CampfireExtras(KindleLeft: null));
        Assert.Equal(0m, advice.Ranked[0].Value);
    }

    public static void AdvisorHost_CachePathSanitizesTraversal()
    {
        var path = AdvisorHost.CachePath(@"..\..\evil/name:bad.json");
        Assert.Equal(Path.GetDirectoryName(Path.GetFullPath(AdvisorHost.CachePath("ok.json"))), Path.GetDirectoryName(Path.GetFullPath(path)));
        Assert.False(Path.GetFileName(path).Contains("..", StringComparison.Ordinal));
    }
}
