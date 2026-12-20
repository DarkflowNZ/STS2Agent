using System.Text.Json;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Llm;

namespace STS2AIAgent.Tests;

internal static class ExchangeLogTests
{
    public static Task Settings_RecordExchanges_DefaultsOffAndClones()
    {
        var defaults = new AgentSettings();
        Assert.False(defaults.RecordExchanges);

        defaults.RecordExchanges = true;
        var clone = SettingsClone.Clone(defaults);
        Assert.True(clone.RecordExchanges);
        return Task.CompletedTask;
    }

    public static Task ExchangeLog_RedactsPreservesNewlinesAndRotates()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sts2-exchange-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new ExchangeLog(tempDir, capacity: 2, maxFileBytes: 150);
            var reasoning = "Step 1: check HP.\nStep 2: play block.\nAuthorization: Bearer sk-secret-token-123456";
            log.Record(new ExchangeRecord(
                "turn_1",
                "run/alpha",
                "2026-12-20T00:00:00Z",
                "agent_loop",
                "gpt-test",
                "play_card",
                "completed",
                null,
                null,
                1,
                123,
                new[]
                {
                    new ExchangeRound(
                        1,
                        "streamed_tools",
                        false,
                        42,
                        new[] { new ExchangeMessage("user", "api_key=sk-1234567890abcdef", has_image: true) },
                        new[] { "act" },
                        reasoning,
                        "Playing defend.",
                        new[] { new ExchangeToolCall("act", """{"api_key":"sk-abc123456789"}""", """{"status":"completed"}""", false, true) },
                        new ExchangeUsage(100, true, 23, true, 123, 0, false),
                        null)
                }));

            var snap = log.Snapshot(10);
            Assert.Single(snap);
            Assert.Contains("\n", snap[0].rounds[0].reasoning);
            Assert.False(snap[0].rounds[0].reasoning!.Contains("sk-secret-token-123456", StringComparison.Ordinal));
            Assert.False(snap[0].rounds[0].request_messages[0].content!.Contains("sk-1234567890abcdef", StringComparison.Ordinal));
            Assert.True(snap[0].rounds[0].request_messages[0].has_image);
            Assert.False(snap[0].rounds[0].tool_calls[0].arguments.Contains("sk-abc123456789", StringComparison.Ordinal));

            var path = log.FilePathFor("run/alpha");
            Assert.True(File.Exists(path));
            Assert.Equal("run_alpha.jsonl", Path.GetFileName(path));

            // Second & third records trigger rotation and ring-buffer cap (capacity = 2).
            log.Record(snap[0] with { turn_id = "turn_2" });
            log.Record(snap[0] with { turn_id = "turn_3" });
            var capped = log.Snapshot(10);
            Assert.Equal(2, capped.Count);
            Assert.Equal("turn_2", capped[0].turn_id);
            Assert.Equal("turn_3", capped[1].turn_id);
            Assert.True(File.Exists(path + ".previous"));

            var lastLine = File.ReadLines(path).Last();
            using var doc = JsonDocument.Parse(lastLine);
            Assert.Equal("turn_3", doc.RootElement.GetProperty("turn_id").GetString());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        return Task.CompletedTask;
    }

    public static Task FormatToolSummary_FormatsOkAndRedactedError()
    {
        Assert.Equal("read_card_details -> ok", ExchangeLog.FormatToolSummary("read_card_details", isError: false, "ignored"));
        var err = ExchangeLog.FormatToolSummary("act", isError: true, "bad token sk-1234567890abcdef\nline2");
        Assert.Contains("act -> error:", err);
        Assert.False(err.Contains("sk-1234567890abcdef", StringComparison.Ordinal));
        Assert.False(err.Contains('\n'));
        return Task.CompletedTask;
    }
}
