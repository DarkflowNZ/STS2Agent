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

    public static Task ExchangeLog_DeduplicatesStaticPromptsPrefixesToolsAndResetsOnRotate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sts2-exchange-dedup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new ExchangeLog(tempDir, capacity: 10, maxFileBytes: 10 * 1024);
            var sysPrompt = new ExchangeMessage("system", "STATIC SYSTEM PROMPT");
            var runContext1 = new ExchangeMessage("system", "DECK: Strike, Defend");
            var runContext2 = new ExchangeMessage("system", "DECK: Strike, Defend, Bash");
            var state1 = new ExchangeMessage("user", """{"hp":70,"gold":99,"screen":"COMBAT","temp_flag":true,"player":{"block":0,"energy":3}}""");
            var state2 = new ExchangeMessage("user", """{"hp":65,"gold":99,"screen":"COMBAT","player":{"block":5,"energy":2}}""");
            var asst1 = new ExchangeMessage("assistant", null, tool_calls: new[] { new ExchangeToolCallRef("tc1", "read_card_details", "{}") });
            var tool1 = new ExchangeMessage("tool", """{"card":"Strike"}""", tool_call_id: "tc1");

            // Turn 1: two rounds; round 2 repeats round 1's 3 messages verbatim and keeps the same tools/channel.
            log.Record(new ExchangeRecord(
                "turn_1", "run1", "2026-12-21T00:00:00Z", "agent_loop", "gpt-test",
                "play_card", "completed", null, null, 2, 200,
                new[]
                {
                    new ExchangeRound(1, "streamed_tools", false, 10, new[] { sysPrompt, runContext1, state1 }, new[] { "act", "read_card_details" }, "r1", null, Array.Empty<ExchangeToolCall>(), new ExchangeUsage(80, true, 20, true, 100, 0, false), null),
                    new ExchangeRound(2, "streamed_tools", false, 12, new[] { sysPrompt, runContext1, state1, asst1, tool1 }, new[] { "act", "read_card_details" }, "r2", "ok", new[] { new ExchangeToolCall("act", """{"action":"play_card"}""", """{"status":"completed"}""", false, true) }, new ExchangeUsage(90, true, 10, true, 100, 50, true), null)
                }));

            // Turn 2: same static system prompt, runContext1, run_id, source, model; JSON state diffed (with $del); tools cleared to empty.
            log.Record(new ExchangeRecord(
                "turn_2", "run1", "2026-12-21T00:00:01Z", "agent_loop", "gpt-test",
                "play_card", "completed", null, null, 1, 100,
                new[]
                {
                    new ExchangeRound(1, "reply_json", true, 15, new[] { sysPrompt, runContext1, state2 }, null, "r3", "done", Array.Empty<ExchangeToolCall>(), new ExchangeUsage(90, true, 10, true, 100, 0, false), null)
                }));

            // Turn 3: identical user state -> unchanged: true; runContext changed -> s3 while static sysPrompt remains ref s1.
            log.Record(new ExchangeRecord(
                "turn_3", "run1", "2026-12-21T00:00:02Z", "agent_loop", "gpt-test",
                "play_card", "completed", null, null, 1, 100,
                new[]
                {
                    new ExchangeRound(1, "streamed_tools", false, 11, new[] { sysPrompt, runContext2, state2 }, new[] { "act" }, "r4", "ok", Array.Empty<ExchangeToolCall>(), null, null)
                }));

            var path = log.FilePathFor("run1");
            var lines = File.ReadAllLines(path);
            Assert.Equal(3, lines.Length);

            using (var doc1 = JsonDocument.Parse(lines[0]))
            {
                Assert.Equal("run1", doc1.RootElement.GetProperty("run_id").GetString());
                Assert.Equal("agent_loop", doc1.RootElement.GetProperty("source").GetString());
                Assert.Equal("gpt-test", doc1.RootElement.GetProperty("model").GetString());
                Assert.False(doc1.RootElement.TryGetProperty("total_requests", out _));
                Assert.Equal(200, doc1.RootElement.GetProperty("total_tokens").GetInt32());

                var r1 = doc1.RootElement.GetProperty("rounds")[0];
                Assert.Equal("streamed_tools", r1.GetProperty("channel").GetString());
                Assert.False(r1.TryGetProperty("stream_demoted", out _));
                Assert.False(r1.TryGetProperty("tool_calls", out _));
                Assert.Equal(2, r1.GetProperty("tool_names").GetArrayLength());
                var r1Usage = r1.GetProperty("usage");
                Assert.Equal(80, r1Usage.GetProperty("prompt_tokens").GetInt32());
                Assert.False(r1Usage.TryGetProperty("prompt_tokens_reported", out _));
                Assert.False(r1Usage.TryGetProperty("cached_prompt_tokens", out _));

                var r1Msgs = r1.GetProperty("request_messages");
                Assert.Equal("s1", r1Msgs[0].GetProperty("id").GetString());
                Assert.Equal("STATIC SYSTEM PROMPT", r1Msgs[0].GetProperty("content").GetString());
                Assert.Equal("s2", r1Msgs[1].GetProperty("id").GetString());
                Assert.Equal(JsonValueKind.Object, r1Msgs[2].GetProperty("content").ValueKind);
                Assert.Equal(70, r1Msgs[2].GetProperty("content").GetProperty("hp").GetInt32());
                Assert.False(r1Msgs[2].TryGetProperty("has_image", out _));

                var r2 = doc1.RootElement.GetProperty("rounds")[1];
                Assert.False(r2.TryGetProperty("channel", out _));
                Assert.Equal(3, r2.GetProperty("prefix_messages_omitted").GetInt32());
                Assert.Equal(2, r2.GetProperty("request_messages").GetArrayLength());
                Assert.Equal("assistant", r2.GetProperty("request_messages")[0].GetProperty("role").GetString());
                Assert.Equal(JsonValueKind.Object, r2.GetProperty("request_messages")[1].GetProperty("content").ValueKind);
                Assert.False(r2.TryGetProperty("tool_names", out _));
                Assert.Equal(50, r2.GetProperty("usage").GetProperty("cached_prompt_tokens").GetInt32());
                var r2Call = r2.GetProperty("tool_calls")[0];
                Assert.Equal(JsonValueKind.Object, r2Call.GetProperty("arguments").ValueKind);
                Assert.Equal("play_card", r2Call.GetProperty("arguments").GetProperty("action").GetString());
                Assert.Equal(JsonValueKind.Object, r2Call.GetProperty("result").ValueKind);
                Assert.False(r2Call.TryGetProperty("is_error", out _));
                Assert.True(r2Call.GetProperty("is_act").GetBoolean());
            }

            using (var doc2 = JsonDocument.Parse(lines[1]))
            {
                Assert.False(doc2.RootElement.TryGetProperty("run_id", out _));
                Assert.False(doc2.RootElement.TryGetProperty("source", out _));
                Assert.False(doc2.RootElement.TryGetProperty("model", out _));
                Assert.False(doc2.RootElement.TryGetProperty("total_requests", out _));
                Assert.False(doc2.RootElement.TryGetProperty("total_tokens", out _));

                var r1 = doc2.RootElement.GetProperty("rounds")[0];
                Assert.Equal("reply_json", r1.GetProperty("channel").GetString());
                Assert.True(r1.GetProperty("stream_demoted").GetBoolean());
                Assert.Equal(0, r1.GetProperty("tool_names").GetArrayLength());
                var msgs = r1.GetProperty("request_messages");
                Assert.Equal("s1", msgs[0].GetProperty("ref").GetString());
                Assert.False(msgs[0].TryGetProperty("content", out _));
                Assert.Equal("s2", msgs[1].GetProperty("ref").GetString());
                Assert.False(msgs[1].TryGetProperty("content", out _));
                var diff = msgs[2].GetProperty("content_diff");
                Assert.Equal(65, diff.GetProperty("hp").GetInt32());
                Assert.False(diff.TryGetProperty("gold", out _));
                Assert.Equal(5, diff.GetProperty("player").GetProperty("block").GetInt32());
                Assert.Equal("temp_flag", diff.GetProperty("$del")[0].GetString());
            }

            using (var doc3 = JsonDocument.Parse(lines[2]))
            {
                var r1 = doc3.RootElement.GetProperty("rounds")[0];
                Assert.Equal("streamed_tools", r1.GetProperty("channel").GetString());
                Assert.Equal(1, r1.GetProperty("tool_names").GetArrayLength());
                var msgs = r1.GetProperty("request_messages");
                Assert.Equal("s1", msgs[0].GetProperty("ref").GetString());
                Assert.Equal("s3", msgs[1].GetProperty("id").GetString());
                Assert.Equal("DECK: Strike, Defend, Bash", msgs[1].GetProperty("content").GetString());
                Assert.True(msgs[2].GetProperty("unchanged").GetBoolean());
                Assert.False(msgs[2].TryGetProperty("content", out _));
            }

            // In-memory Snapshot stays full and uncompacted.
            var snap = log.Snapshot(10);
            Assert.Equal("STATIC SYSTEM PROMPT", snap[2].rounds[0].request_messages[0].content);

            // Rotating the file resets dedup state so the new file starts self-contained.
            var rotatingLog = new ExchangeLog(tempDir, capacity: 10, maxFileBytes: 1);
            rotatingLog.Record(new ExchangeRecord(
                "turn_rot_1", "run_rot", "2026-12-21T00:00:03Z", "agent_loop", "gpt-test",
                null, null, null, null, 1, 10,
                new[] { new ExchangeRound(1, "streamed_tools", false, 5, new[] { sysPrompt }, new[] { "act" }, null, null, Array.Empty<ExchangeToolCall>(), null, null) }));
            rotatingLog.Record(new ExchangeRecord(
                "turn_rot_2", "run_rot", "2026-12-21T00:00:04Z", "agent_loop", "gpt-test",
                null, null, null, null, 1, 10,
                new[] { new ExchangeRound(1, "streamed_tools", false, 5, new[] { sysPrompt }, new[] { "act" }, null, null, Array.Empty<ExchangeToolCall>(), null, null) }));

            var rotPath = rotatingLog.FilePathFor("run_rot");
            Assert.True(File.Exists(rotPath + ".previous"));
            using var docRot = JsonDocument.Parse(File.ReadLines(rotPath).Single());
            Assert.Equal("run_rot", docRot.RootElement.GetProperty("run_id").GetString());
            Assert.Equal("agent_loop", docRot.RootElement.GetProperty("source").GetString());
            Assert.Equal("gpt-test", docRot.RootElement.GetProperty("model").GetString());
            var rotRound = docRot.RootElement.GetProperty("rounds")[0];
            Assert.Equal("streamed_tools", rotRound.GetProperty("channel").GetString());
            Assert.Equal("s1", rotRound.GetProperty("request_messages")[0].GetProperty("id").GetString());
            Assert.Equal("STATIC SYSTEM PROMPT", rotRound.GetProperty("request_messages")[0].GetProperty("content").GetString());
            Assert.Equal(1, rotRound.GetProperty("tool_names").GetArrayLength());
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

    public static Task ExchangeLog_RecordsPlanStepsAndStopReasonWhenPresent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sts2-exchange-plan-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new ExchangeLog(tempDir, capacity: 10, maxFileBytes: 10 * 1024);
            log.Record(new ExchangeRecord(
                "turn_no_plan", "run_plan", "2026-12-21T00:00:00Z", "agent_loop", "gpt-test",
                "play_card", "completed", null, null, 1, 10,
                Array.Empty<ExchangeRound>()));
            log.Record(new ExchangeRecord(
                "turn_with_plan", "run_plan", "2026-12-21T00:00:01Z", "agent_loop", "gpt-test",
                "end_turn", "completed", null, null, 1, 20,
                Array.Empty<ExchangeRound>(),
                new[]
                {
                    new ExchangePlanStep("play_card", "Gain block sk-secret-token-123456"),
                    new ExchangePlanStep("end_turn", "No energy left")
                },
                "completed"));

            var lines = File.ReadAllLines(log.FilePathFor("run_plan"));
            Assert.Equal(2, lines.Length);

            using (var doc0 = JsonDocument.Parse(lines[0]))
            {
                Assert.False(doc0.RootElement.TryGetProperty("plan_steps", out _));
                Assert.False(doc0.RootElement.TryGetProperty("plan_stop_reason", out _));
            }

            using (var doc1 = JsonDocument.Parse(lines[1]))
            {
                Assert.Equal("completed", doc1.RootElement.GetProperty("plan_stop_reason").GetString());
                var steps = doc1.RootElement.GetProperty("plan_steps");
                Assert.Equal(2, steps.GetArrayLength());
                Assert.Equal("play_card", steps[0].GetProperty("action").GetString());
                Assert.False(steps[0].GetProperty("reason").GetString()!.Contains("sk-secret-token-123456", StringComparison.Ordinal));
                Assert.Equal("end_turn", steps[1].GetProperty("action").GetString());
                Assert.Equal("No energy left", steps[1].GetProperty("reason").GetString());
            }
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

    public static Task ExchangeLog_RecordsFinishReasonWhenPresent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sts2-exchange-fr-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new ExchangeLog(tempDir, capacity: 10, maxFileBytes: 10 * 1024);
            log.Record(new ExchangeRecord(
                "turn_no_fr", "run_fr", "2026-12-22T00:00:00Z", "agent_loop", "gemma-test",
                "play_card", "completed", null, null, 1, 10,
                new[]
                {
                    new ExchangeRound(1, "streamed_tools", false, 100, Array.Empty<ExchangeMessage>(), null, null, "ok", Array.Empty<ExchangeToolCall>(), null, null)
                }));
            log.Record(new ExchangeRecord(
                "turn_len", "run_fr", "2026-12-22T00:00:01Z", "agent_loop", "gemma-test",
                null, null, "empty", null, 1, 3072,
                new[]
                {
                    new ExchangeRound(1, "streamed_tools", false, 25000, Array.Empty<ExchangeMessage>(), null, "thinking...", "", Array.Empty<ExchangeToolCall>(), null, "empty", "length")
                }));

            var lines = File.ReadAllLines(log.FilePathFor("run_fr"));
            Assert.Equal(2, lines.Length);

            using (var doc0 = JsonDocument.Parse(lines[0]))
            {
                Assert.False(doc0.RootElement.GetProperty("rounds")[0].TryGetProperty("finish_reason", out _));
            }

            using (var doc1 = JsonDocument.Parse(lines[1]))
            {
                Assert.Equal("length", doc1.RootElement.GetProperty("rounds")[0].GetProperty("finish_reason").GetString());
            }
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
}
