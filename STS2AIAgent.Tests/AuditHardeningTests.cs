using System.Diagnostics;
using System.Text.Json;
using STS2AIAgent.Agent;
using STS2AIAgent.Llm;

namespace STS2AIAgent.Tests;

internal static class AuditHardeningTests
{
    public static void BudgetGuardResetCountsPreservesLimits()
    {
        var guard = new SessionBudgetGuard(maxTokens: 1000, maxRequests: 5, initialTokens: 900, initialRequests: 4);
        guard.ResetCounts();
        Assert.Equal(0, guard.ConsumedTokens);
        Assert.Equal(0, guard.RequestCount);
        Assert.Equal(1000, guard.MaxTokens);
        Assert.Equal(5, guard.MaxRequests);
        Assert.Null(guard.CheckBudget());
    }

    public static void TextToolCallParserHandlesLoneSurrogateAndRepeatedUnclosedTags()
    {
        var loneSurrogate = "<|tool_call>call:act{reason:\"bad\\uD800value\"}<tool_call|>";
        var ok = TextToolCallParser.TryParse(loneSurrogate, out var calls, out _);
        Assert.True(ok);
        Assert.Equal(1, calls!.Count);
        using (var parsed = JsonDocument.Parse(calls[0].ArgumentsJson))
        {
            Assert.Equal("bad\uFFFDvalue", parsed.RootElement.GetProperty("reason").GetString());
        }

        var repeated = string.Concat(Enumerable.Repeat("<|tool_call>call:a{k:\"", 500));
        var sw = Stopwatch.StartNew();
        Assert.False(TextToolCallParser.TryParse(repeated, out _, out _));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Parser took too long on repeated unclosed tags: {sw.Elapsed}");
    }

    public static void ExchangeLogDiffsPrefixedUserStateAndCapsSystemPrompts()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sts2-exchange-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new ExchangeLog(dir);
            var s1 = "Latest compact game state:\n{\"screen\":\"COMBAT\",\"turn\":1,\"run\":{\"hp\":\"70/80\",\"gold\":100}}";
            var s2 = "Latest compact game state:\n{\"screen\":\"COMBAT\",\"turn\":2,\"run\":{\"hp\":\"70/80\",\"gold\":100}}";

            ExchangeRecord Make(string turnId, string sys, string user) => new(
                turnId, "RUN1", "2026-01-01T00:00:00Z", "play", "m", "play_card", "completed", null, null, 1, 0,
                [new ExchangeRound(1, "tools", false, 10, [new ExchangeMessage("system", sys), new ExchangeMessage("user", user)], [], null, null, [], null, null)]);

            log.Record(Make("t1", "sys-0", s1));
            log.Record(Make("t2", "sys-1", s2));
            for (var i = 2; i < 40; i++)
            {
                log.Record(Make("t" + i, "sys-" + i, s2));
            }

            var lines = File.ReadAllLines(log.FilePathFor("RUN1"));
            Assert.Equal(40, lines.Length);

            using var doc2 = JsonDocument.Parse(lines[1]);
            var msg2 = doc2.RootElement.GetProperty("rounds")[0].GetProperty("request_messages")[1];
            Assert.True(msg2.TryGetProperty("content_diff", out var diff), "Expected content_diff for prefixed compact state.");
            Assert.Equal(2, diff.GetProperty("turn").GetInt32());

            using var docLast = JsonDocument.Parse(lines[^1]);
            var sysLast = docLast.RootElement.GetProperty("rounds")[0].GetProperty("request_messages")[0];
            Assert.False(sysLast.TryGetProperty("id", out _), "SystemPromptIds should stop assigning new IDs past the cap.");
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    public static async Task OpenAiHeaderFormatExceptionDoesNotLeakApiKey()
    {
        var secret = "supersecret\ntoken";
        var endpoint = new STS2AIAgent.Config.LlmEndpoint { BaseUrl = "http://127.0.0.1:18080/v1", ApiKey = secret };
        var client = new OpenAiCompatibleClient(endpoint, requestTimeout: TimeSpan.FromSeconds(5));
        LlmException? caught = null;
        try
        {
            await client.CompleteAsync(new LlmRequest
            {
                Model = "test-model",
                Stream = false,
                Messages = [LlmMessage.User("hi")]
            }, CancellationToken.None);
        }
        catch (LlmException ex)
        {
            caught = ex;
        }

        Assert.NotNull(caught);
        Assert.False(caught!.Message.Contains("supersecret", StringComparison.Ordinal), "API key leaked in LlmException message.");
        Assert.Equal(400, caught.StatusCode);
    }

    public static void RouterSessionControlRequiresCompanionAuth()
    {
        var source = AgentSourceFixture.Read("STS2AIAgent/Server/Router.cs");
        var marker = "request.Url?.AbsolutePath == \"/session/control\"";
        var idx = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx >= 0, "Could not locate /session/control handler in Router.cs");
        var slice = source.Substring(idx, Math.Min(1200, source.Length - idx));
        Assert.Contains("InstanceRole.IsCompanion && !CompanionConnection.IsAuthorized", slice);
        Assert.Contains("companion_session_required", slice);
    }
}
