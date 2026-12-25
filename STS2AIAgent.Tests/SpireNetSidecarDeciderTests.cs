using System.Net;
using System.Text;
using STS2AIAgent.Agent;

namespace STS2AIAgent.Tests;

internal static class SpireNetSidecarDeciderTests
{
    private static readonly JevOption[] SampleOptions =
    {
        new() { Id = "play_card:0->0", Description = "Play Strike on Cultist", Action = "play_card", CardIndex = 0, TargetIndex = 0 },
        new() { Id = "play_card:1", Description = "Play Defend", Action = "play_card", CardIndex = 1 },
        new() { Id = "end_turn", Description = "End Turn", Action = "end_turn" }
    };

    private static SpireFrameEnvelope SampleEnvelope() =>
        new(new byte[] { 1, 2, 3, 4 }, SampleOptions, "IRONCLAD");

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;
        public int Calls;
        public byte[]? LastBytes;
        public string? LastContentType;
        public string? LastCharacter;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            LastContentType = request.Content?.Headers.ContentType?.MediaType;
            LastCharacter = request.Headers.TryGetValues("X-Character", out var vals) ? vals.FirstOrDefault() : null;
            LastBytes = request.Content != null ? await request.Content.ReadAsByteArrayAsync(cancellationToken) : null;
            return await _fn(request, cancellationToken);
        }
    }

    public static void RejectsNonLoopbackAddress()
    {
        static void ExpectRejected(string uri)
        {
            try
            {
                using var _ = new SpireNetSidecarDecider(new Uri(uri));
            }
            catch (ArgumentException)
            {
                return;
            }
            throw new InvalidOperationException($"Expected ArgumentException for {uri}");
        }

        ExpectRejected("http://example.com:8787");
        ExpectRejected("https://127.0.0.1:8787");
    }

    public static async Task MapsActionConfidenceDangerAndZeroBudgetSpend()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"ok":true,"action_index":1,"confidence":0.82,"n_actions":3,"pwin":0.75,"value":0.64,"model_file":"unified_stage1.pt","top_k":[{"action_index":1,"prob":0.82},{"action_index":0,"prob":0.15}]}""",
                Encoding.UTF8,
                "application/json")
        }));
        using var decider = new SpireNetSidecarDecider(
            new Uri("http://127.0.0.1:8787"),
            _ => Task.FromResult<SpireFrameEnvelope?>(SampleEnvelope()),
            handler: handler);

        var decision = await decider.DecideAsync("{}", new PlayStrategy(), CancellationToken.None);

        Assert.True(decision.Error == null, decision.Error);
        Assert.Equal("play_card", decision.Action);
        Assert.Equal(1, decision.CardIndex);
        Assert.Equal(0, decision.RequestsSpent);
        Assert.Equal("application/octet-stream", handler.LastContentType);
        Assert.Equal("IRONCLAD", handler.LastCharacter);
        Assert.Equal(4, handler.LastBytes?.Length);
        Assert.Equal(0.82, decision.Confidence);
        Assert.Equal(1.0, decision.DangerScore);
        Assert.Equal(3, decision.OfferedOptionIds?.Count);
        Assert.True(decision.Probabilities != null && decision.Probabilities["play_card:1"] == 0.82);
        Assert.True(decision.Reason?.Contains("unified_stage1.pt", StringComparison.Ordinal) == true);
    }

    public static async Task FailsClosedWithoutFrameProvider()
    {
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("must not be called"));
        using var decider = new SpireNetSidecarDecider(new Uri("http://127.0.0.1:8787"), captureFrameAsync: null, handler: handler);

        var decision = await decider.DecideAsync("{}", new PlayStrategy(), CancellationToken.None);

        Assert.True(decision.Error != null);
        Assert.Equal(0, handler.Calls);
        Assert.Equal(0, decision.RequestsSpent);
    }

    public static async Task FailsClosedOnActionCountOrIndexMismatch()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"ok":true,"action_index":5,"confidence":0.9,"n_actions":3}""",
                Encoding.UTF8,
                "application/json")
        }));
        using var decider = new SpireNetSidecarDecider(
            new Uri("http://127.0.0.1:8787"),
            _ => Task.FromResult<SpireFrameEnvelope?>(SampleEnvelope()),
            handler: handler);

        var decision = await decider.DecideAsync("{}", new PlayStrategy(), CancellationToken.None);
        Assert.True(decision.Error?.Contains("out-of-range", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Equal(0, decision.RequestsSpent);
    }

    public static async Task CircuitBreakerOpensAfterThreeFailuresAndRecovers()
    {
        var clock = new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero);
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"ok":false,"error":"vocab_hash mismatch"}""", Encoding.UTF8, "application/json")
        }));
        using var decider = new SpireNetSidecarDecider(
            new Uri("http://127.0.0.1:8787"),
            _ => Task.FromResult<SpireFrameEnvelope?>(SampleEnvelope()),
            handler: handler,
            now: () => clock);

        for (var i = 0; i < SpireNetSidecarDecider.BreakerThreshold; i++)
        {
            var err = await decider.DecideAsync("{}", new PlayStrategy(), CancellationToken.None);
            Assert.True(err.Error?.Contains("vocab_hash mismatch", StringComparison.Ordinal) == true);
        }

        Assert.True(decider.PausedUntil != null);
        var paused = await decider.DecideAsync("{}", new PlayStrategy(), CancellationToken.None);
        Assert.True(paused.Error?.Contains("paused", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Equal(SpireNetSidecarDecider.BreakerThreshold, handler.Calls);

        clock += SpireNetSidecarDecider.FirstBreakerCooldown + TimeSpan.FromSeconds(1);
        Assert.True(decider.PausedUntil == null);
    }

    public static async Task CancellationPropagatesWithZeroRequestReceipt()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var decider = new SpireNetSidecarDecider(
            new Uri("http://127.0.0.1:8787"),
            _ => Task.FromResult<SpireFrameEnvelope?>(SampleEnvelope()),
            handler: handler);

        cts.CancelAfter(30);
        try
        {
            await decider.DecideAsync("{}", new PlayStrategy(), cts.Token);
            throw new InvalidOperationException("expected AgentTurnCanceledException");
        }
        catch (AgentTurnCanceledException ex)
        {
            Assert.Equal(0, ex.Receipt.RequestsSpent);
        }
    }

    public static void SpireNetSettingsCloneAndValidateLoopback()
    {
        var settings = new STS2AIAgent.Config.AgentSettings
        {
            SpireNetEnabled = true,
            SpireNetSidecarUrl = " http://127.0.0.1:8799/ ",
            SpireNetTemperature = 5.0,
            SpireNetAdapterPath = " C:/adapters/SpireHost.LiveAdapter.dll "
        };
        settings.EnsureValidShape();
        Assert.Equal("http://127.0.0.1:8799", settings.SpireNetSidecarUrl);
        Assert.Equal(2.0, settings.SpireNetTemperature);
        Assert.Equal("C:/adapters/SpireHost.LiveAdapter.dll", settings.SpireNetAdapterPath);
        Assert.True(settings.HasSpireNetConfigured());

        var clone = STS2AIAgent.Config.SettingsClone.Clone(settings);
        Assert.True(clone.SpireNetEnabled);
        Assert.Equal(settings.SpireNetSidecarUrl, clone.SpireNetSidecarUrl);
        Assert.Equal(settings.SpireNetTemperature, clone.SpireNetTemperature);
        Assert.Equal(settings.SpireNetAdapterPath, clone.SpireNetAdapterPath);

        settings.SpireNetSidecarUrl = "http://example.com:8787";
        Assert.False(settings.HasSpireNetConfigured());
        settings.SpireNetSidecarUrl = "https://127.0.0.1:8787";
        Assert.False(settings.HasSpireNetConfigured());
        settings.SpireNetSidecarUrl = "http://user:pass@127.0.0.1:8787";
        Assert.False(settings.HasSpireNetConfigured());
        settings.SpireNetSidecarUrl = "http://127.0.0.1:8787/extra";
        Assert.False(settings.HasSpireNetConfigured());
    }

    public static void SpireFrameCaptureFailsClosedWithoutAdapter()
    {
        Assert.False(SpireFrameCapture.TryBindAdapter(null, out var p1, out var e1));
        Assert.True(p1 == null && !string.IsNullOrWhiteSpace(e1));

        Assert.False(SpireFrameCapture.TryBindAdapter("C:/definitely_missing_adapter_12345.dll", out var p2, out var e2));
        Assert.True(p2 == null && e2?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true);

        Assert.False(SpireFrameCapture.TryBindAdapter(@"\\server\share\adapter.dll", out var p3, out var e3));
        Assert.True(p3 == null && e3?.Contains("network share", StringComparison.OrdinalIgnoreCase) == true);

        Assert.False(SpireFrameCapture.TryBindAdapter("C:/temp/not_a_library.txt", out var p4, out var e4));
        Assert.True(p4 == null && e4?.Contains(".dll", StringComparison.OrdinalIgnoreCase) == true);
    }

    public static async Task SidecarNullMetricsAndIoExceptionFailClosed()
    {
        var envelope = new SpireFrameEnvelope([1, 2, 3], [new JevOption { Id = "end_turn", Action = "end_turn", Description = "End turn" }]);
        using var nullMetrics = new SpireNetSidecarDecider(
            new Uri("http://127.0.0.1:8787"),
            captureFrameAsync: _ => Task.FromResult<SpireFrameEnvelope?>(envelope),
            handler: new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"n_actions\":1,\"action_index\":0,\"confidence\":0.9,\"pwin\":null,\"value\":null,\"model_file\":null,\"top_k\":[null,{\"action_index\":0,\"prob\":0.9}]}")
            })));
        var okDecision = await nullMetrics.DecideAsync("{}", PlayStrategy.Default, CancellationToken.None);
        Assert.Null(okDecision.Error);
        Assert.Equal("end_turn", okDecision.Action);
        Assert.Null(okDecision.DangerScore);

        using var ioFail = new SpireNetSidecarDecider(
            new Uri("http://127.0.0.1:8787"),
            captureFrameAsync: _ => Task.FromResult<SpireFrameEnvelope?>(envelope),
            handler: new StubHandler((_, _) => throw new IOException("truncated read")));
        var failDecision = await ioFail.DecideAsync("{}", PlayStrategy.Default, CancellationToken.None);
        Assert.True(!string.IsNullOrWhiteSpace(failDecision.Error));
    }

    public static void TemperatureInputParsingAndFormatting()
    {
        Assert.Equal("0.00", STS2AIAgent.Ui.SettingsInput.FormatTemperature(0.0));
        Assert.Equal("1.25", STS2AIAgent.Ui.SettingsInput.FormatTemperature(1.25));

        Assert.True(STS2AIAgent.Ui.SettingsInput.TryParseTemperature("0", out var zero) && zero == 0.0);
        Assert.True(STS2AIAgent.Ui.SettingsInput.TryParseTemperature("0.75", out var dot) && dot == 0.75);
        Assert.True(STS2AIAgent.Ui.SettingsInput.TryParseTemperature("1,5", out var comma) && comma == 1.5);
        Assert.True(STS2AIAgent.Ui.SettingsInput.TryParseTemperature("2.0", out var two) && two == 2.0);

        Assert.False(STS2AIAgent.Ui.SettingsInput.TryParseTemperature("", out _));
        Assert.False(STS2AIAgent.Ui.SettingsInput.TryParseTemperature("  ", out _));
        Assert.False(STS2AIAgent.Ui.SettingsInput.TryParseTemperature("-0.1", out _));
        Assert.False(STS2AIAgent.Ui.SettingsInput.TryParseTemperature("2.01", out _));
        Assert.False(STS2AIAgent.Ui.SettingsInput.TryParseTemperature("NaN", out _));
        Assert.False(STS2AIAgent.Ui.SettingsInput.TryParseTemperature("Infinity", out _));
        Assert.False(STS2AIAgent.Ui.SettingsInput.TryParseTemperature("abc", out _));
    }
}
