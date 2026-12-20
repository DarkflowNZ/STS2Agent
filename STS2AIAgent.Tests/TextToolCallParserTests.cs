using System.Text.Json;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Llm;

namespace STS2AIAgent.Tests;

internal static class TextToolCallParserTests
{
    public static IEnumerable<(string Name, Func<Task> Body)> All()
    {
        yield return ("TextToolCall.GemmaSingleAndStreamed", () => Task.Run(GemmaSingleAndStreamed));
        yield return ("TextToolCall.GemmaDelimitersNestedAndMultiple", () => Task.Run(GemmaDelimitersNestedAndMultiple));
        yield return ("TextToolCall.XmlToolCallFormat", () => Task.Run(XmlToolCallFormat));
        yield return ("TextToolCall.UntouchedWhenStructuredOrMalformed", () => Task.Run(UntouchedWhenStructuredOrMalformed));
        yield return ("TextToolCall.RoomFullOfCheeseEndToEnd", RoomFullOfCheeseEndToEnd);
        yield return ("TextToolCall.ReplyJsonChannelAvoidsToolRole", ReplyJsonChannelAvoidsToolRole);
        yield return ("TextToolCall.DeeplyNestedGemmaArgs", () => Task.Run(DeeplyNestedGemmaArgs_ReturnsFalseInsteadOfThrowing));
        yield return ("TextToolCall.GemmaStringContainingCloseTag", () => Task.Run(GemmaStringContainingCloseTag_ParsesCleanly));
        yield return ("TextToolCall.UnclosedTagFollowedByValidTag", () => Task.Run(UnclosedTagFollowedByValidTag_RecoversValidCall));
    }

    private static void GemmaSingleAndStreamed()
    {
        const string payload = """
        {
          "choices": [
            {
              "message": {
                "role": "assistant",
                "reasoning_content": "I should check what Chosen Cheese does.",
                "content": "<|tool_call>call:get_game_data_item{item_id:\"CHOSEN_CHEESE\"}<tool_call|>"
              },
              "finish_reason": "stop"
            }
          ]
        }
        """;

        var completion = OpenAiCompatibleClient.ParseCompletion(payload);
        Assert.Null(completion.Content);
        Assert.Equal("I should check what Chosen Cheese does.", completion.Reasoning);
        Assert.Equal(1, completion.ToolCalls.Count);
        Assert.Equal("call_1", completion.ToolCalls[0].Id);
        Assert.Equal("get_game_data_item", completion.ToolCalls[0].Name);
        using (var args = JsonDocument.Parse(completion.ToolCalls[0].ArgumentsJson))
        {
            Assert.Equal("CHOSEN_CHEESE", args.RootElement.GetProperty("item_id").GetString());
        }

        const string sse =
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Checking relic.\"}}]}\n"
            + "data: {\"choices\":[{\"delta\":{\"content\":\"<|tool_call>call:get_game_data_item{\"}}]}\n"
            + "data: {\"choices\":[{\"delta\":{\"content\":\"item_id:\\\"CHOSEN_CHEESE\\\"}<tool_call|>\"}}]}\n"
            + "data: [DONE]\n";

        var streamed = OpenAiCompatibleClient.ParseSsePayload(sse);
        Assert.Null(streamed.Content);
        Assert.Equal("Checking relic.", streamed.Reasoning);
        Assert.Equal(1, streamed.ToolCalls.Count);
        Assert.Equal("get_game_data_item", streamed.ToolCalls[0].Name);
        using var streamedArgs = JsonDocument.Parse(streamed.ToolCalls[0].ArgumentsJson);
        Assert.Equal("CHOSEN_CHEESE", streamedArgs.RootElement.GetProperty("item_id").GetString());
    }

    private static void GemmaDelimitersNestedAndMultiple()
    {
        const string content =
            "Checking now. "
            + "<|tool_call>call:get_game_data_item{collection:<|\"|>relics<|\"|>,item_id:<|\"|>CHOSEN_CHEESE<|\"|>}<tool_call|>"
            + "<|tool_call>call:act{action:\"play_card\",card_cid:42,target_index:0,raw_state:false,then:[{action:\"end_turn\",reason:\"Done.\"}]}<tool_call|>";

        Assert.True(TextToolCallParser.TryParse(content, out var calls, out var remaining));
        Assert.Equal("Checking now.", remaining);
        Assert.Equal(2, calls.Count);
        Assert.Equal("call_1", calls[0].Id);
        Assert.Equal("get_game_data_item", calls[0].Name);
        using (var args0 = JsonDocument.Parse(calls[0].ArgumentsJson))
        {
            Assert.Equal("relics", args0.RootElement.GetProperty("collection").GetString());
            Assert.Equal("CHOSEN_CHEESE", args0.RootElement.GetProperty("item_id").GetString());
        }

        Assert.Equal("call_2", calls[1].Id);
        Assert.Equal("act", calls[1].Name);
        using (var args1 = JsonDocument.Parse(calls[1].ArgumentsJson))
        {
            Assert.Equal("play_card", args1.RootElement.GetProperty("action").GetString());
            Assert.Equal(42, args1.RootElement.GetProperty("card_cid").GetInt32());
            Assert.False(args1.RootElement.GetProperty("raw_state").GetBoolean());
            Assert.Equal("end_turn", args1.RootElement.GetProperty("then")[0].GetProperty("action").GetString());
        }
    }

    private static void XmlToolCallFormat()
    {
        const string content = """<tool_call>{"name":"get_game_data_item","arguments":{"collection":"relics","item_id":"CHOSEN_CHEESE"}}</tool_call>""";
        Assert.True(TextToolCallParser.TryParse(content, out var calls, out var remaining));
        Assert.Null(remaining);
        Assert.Equal(1, calls.Count);
        Assert.Equal("get_game_data_item", calls[0].Name);
        using var args = JsonDocument.Parse(calls[0].ArgumentsJson);
        Assert.Equal("relics", args.RootElement.GetProperty("collection").GetString());
        Assert.Equal("CHOSEN_CHEESE", args.RootElement.GetProperty("item_id").GetString());
    }

    private static void UntouchedWhenStructuredOrMalformed()
    {
        var structured = new LlmCompletion
        {
            Content = "<|tool_call>call:get_game_data_item{item_id:\"CHOSEN_CHEESE\"}<tool_call|>",
            ToolCalls = new[] { new LlmToolCall { Id = "real_1", Name = "act", ArgumentsJson = "{\"action\":\"end_turn\"}" } }
        };
        var afterStructured = TextToolCallParser.Apply(structured);
        Assert.Equal(1, afterStructured.ToolCalls.Count);
        Assert.Equal("real_1", afterStructured.ToolCalls[0].Id);

        Assert.False(TextToolCallParser.TryParse("Plain advice with {\"action\":\"end_turn\"}", out var proseCalls, out _));
        Assert.Equal(0, proseCalls.Count);

        Assert.False(TextToolCallParser.TryParse("<|tool_call>call:broken{item_id:}<tool_call|>", out var badCalls, out _));
        Assert.Equal(0, badCalls.Count);
    }

    private static void DeeplyNestedGemmaArgs_ReturnsFalseInsteadOfThrowing()
    {
        var depth = 80;
        var open = string.Concat(Enumerable.Repeat("{\"a\":", depth));
        var close = string.Concat(Enumerable.Repeat("}", depth));
        var payload = $"<|tool_call>call:deep_call{open}1{close}<tool_call|>";

        Assert.False(TextToolCallParser.TryParse(payload, out var calls, out _));
        Assert.Equal(0, calls.Count);
    }

    private static void GemmaStringContainingCloseTag_ParsesCleanly()
    {
        const string quoted = "<|tool_call>call:act{action:\"note\",reason:\"literal <tool_call|> inside string\"}<tool_call|>";
        Assert.True(TextToolCallParser.TryParse(quoted, out var calls, out var remaining));
        Assert.Null(remaining);
        Assert.Equal(1, calls.Count);
        Assert.Equal("act", calls[0].Name);
        using (var args = JsonDocument.Parse(calls[0].ArgumentsJson))
        {
            Assert.Equal("literal <tool_call|> inside string", args.RootElement.GetProperty("reason").GetString());
        }

        const string gemmaQuoted = "<|tool_call>call:act{action:<|\"|>note<|\"|>,reason:<|\"|>literal <tool_call|> here<|\"|>}<tool_call|>";
        Assert.True(TextToolCallParser.TryParse(gemmaQuoted, out var gemmaCalls, out var gemmaRemaining));
        Assert.Null(gemmaRemaining);
        Assert.Equal(1, gemmaCalls.Count);
        using (var args = JsonDocument.Parse(gemmaCalls[0].ArgumentsJson))
        {
            Assert.Equal("literal <tool_call|> here", args.RootElement.GetProperty("reason").GetString());
        }
    }

    private static void UnclosedTagFollowedByValidTag_RecoversValidCall()
    {
        const string gemma = "oops <|tool_call>call:unfinished{a:1 <|tool_call>call:act{action:\"end_turn\"}<tool_call|>";
        Assert.True(TextToolCallParser.TryParse(gemma, out var gemmaCalls, out var gemmaRem));
        Assert.Equal(1, gemmaCalls.Count);
        Assert.Equal("act", gemmaCalls[0].Name);
        Assert.Contains("oops", gemmaRem ?? string.Empty);

        const string xml = "prefix <tool_call>{\"name\":\"broken\" <tool_call>{\"name\":\"act\",\"arguments\":{\"action\":\"end_turn\"}}</tool_call>";
        Assert.True(TextToolCallParser.TryParse(xml, out var xmlCalls, out var xmlRem));
        Assert.Equal(1, xmlCalls.Count);
        Assert.Equal("act", xmlCalls[0].Name);
        Assert.Contains("prefix", xmlRem ?? string.Empty);
    }

    private static async Task RoomFullOfCheeseEndToEnd()
    {
        const string eventState = """
        {
          "screen": "EVENT",
          "action_readiness": { "ready": true },
          "available_actions": ["choose_event_option"],
          "event": {
            "event_id": "ROOM_FULL_OF_CHEESE",
            "title": "Room Full of Cheese",
            "options": [
              { "i": 0, "label": "Gorge", "description": "Choose 2 of 8 random Common cards.", "enabled": true },
              { "i": 1, "label": "Search", "description": "Lose 14 HP. Obtain the Chosen Cheese.", "enabled": true }
            ]
          }
        }
        """;

        var bridge = new TextToolBridge(eventState);
        var sseRound1 =
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"I should check Chosen Cheese.\"}}]}\n"
            + "data: {\"choices\":[{\"delta\":{\"content\":\"<|tool_call>call:get_game_data_item{item_id:\\\"CHOSEN_CHEESE\\\"}<tool_call|>\"}}]}\n"
            + "data: [DONE]\n";
        var sseRound2 =
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Chosen Cheese is strong.\"}}]}\n"
            + "data: {\"choices\":[{\"delta\":{\"content\":\"<|tool_call>call:act{action:\\\"choose_event_option\\\",option_index:1,reason:\\\"Take Chosen Cheese.\\\"}<tool_call|>\"}}]}\n"
            + "data: [DONE]\n";

        var requests = new List<LlmRequest>();
        var round = 0;
        var client = new ScriptedLlmClient(req =>
        {
            requests.Add(req);
            round++;
            return round == 1
                ? OpenAiCompatibleClient.ParseSsePayload(sseRound1)
                : OpenAiCompatibleClient.ParseSsePayload(sseRound2);
        });

        var settings = AgentSettings.CreateDefault();
        var loop = new AgentLoop(bridge, new FixedLlmFactory(client), () => settings);

        var result = await loop.PlayOnceAsync(CancellationToken.None);
        Assert.Null(result.Error);
        Assert.Equal("choose_event_option", result.Acted);
        Assert.Equal(2, requests.Count);
        Assert.Equal("CHOSEN_CHEESE", bridge.LastQueriedItemId);
        Assert.Equal(1, bridge.LastOptionIndex);
    }

    private static async Task ReplyJsonChannelAvoidsToolRole()
    {
        const string eventState = """
        {
          "screen": "EVENT",
          "action_readiness": { "ready": true },
          "available_actions": ["choose_event_option"],
          "event": {
            "event_id": "ROOM_FULL_OF_CHEESE",
            "options": [
              { "i": 0, "label": "Gorge", "enabled": true },
              { "i": 1, "label": "Search", "enabled": true }
            ]
          }
        }
        """;

        var bridge = new TextToolBridge(eventState);
        var requests = new List<LlmRequest>();
        var round = 0;
        var client = new ScriptedLlmClient(req =>
        {
            requests.Add(req);
            round++;
            return round == 1
                ? TextToolCallParser.Apply(new LlmCompletion
                {
                    Content = "<|tool_call>call:get_game_data_item{item_id:\"CHOSEN_CHEESE\"}<tool_call|>"
                })
                : new LlmCompletion
                {
                    Content = "{\"action\":\"choose_event_option\",\"option_index\":1,\"reason\":\"Take Chosen Cheese.\"}"
                };
        });

        var settings = AgentSettings.CreateDefault();
        settings.Models[0].SupportsTools = false;
        var loop = new AgentLoop(bridge, new FixedLlmFactory(client), () => settings);

        var result = await loop.PlayOnceAsync(CancellationToken.None);
        Assert.Null(result.Error);
        Assert.Equal("choose_event_option", result.Acted);
        Assert.Equal(2, requests.Count);
        Assert.False(requests[1].Messages.Any(m => string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase)));
        Assert.True(requests[1].Messages.Any(m => m.Role == "user" && (m.Content?.Contains("CHOSEN_CHEESE", StringComparison.Ordinal) ?? false)));
    }

    private sealed class FixedLlmFactory : ILlmClientFactory
    {
        private readonly ILlmClient _client;
        public FixedLlmFactory(ILlmClient client) => _client = client;
        public ILlmClient Create(LlmEndpoint endpoint, TimeSpan? requestTimeout = null) => _client;
    }

    private sealed class ScriptedLlmClient : ILlmClient
    {
        private readonly Func<LlmRequest, LlmCompletion> _respond;
        public ScriptedLlmClient(Func<LlmRequest, LlmCompletion> respond) => _respond = respond;
        public Task<LlmCompletion> CompleteAsync(LlmRequest request, CancellationToken cancellationToken) => Task.FromResult(_respond(request));
        public Task<string> PingAsync(string model, CancellationToken cancellationToken) => Task.FromResult("pong");
        public Task<bool> ProbeToolCallingAsync(string model, LlmTool probeTool, string prompt, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class TextToolBridge : IGameBridge
    {
        private readonly string _stateJson;
        public string? LastQueriedItemId { get; private set; }
        public int? LastOptionIndex { get; private set; }

        public TextToolBridge(string stateJson) => _stateJson = stateJson;

        public Task<string> GetCompactStateJsonAsync(CancellationToken cancellationToken) => Task.FromResult(_stateJson);
        public Task<string> GetRawStateJsonAsync(CancellationToken cancellationToken) => Task.FromResult(_stateJson);
        public Task<string> GetAvailableActionsJsonAsync(CancellationToken cancellationToken) => Task.FromResult("""[{"name":"choose_event_option","requires_index":true}]""");
        public Task<string> GetActionSnapshotJsonAsync(CancellationToken cancellationToken) => Task.FromResult($$"""{"state":{{_stateJson}},"available_actions":[{"name":"choose_event_option","requires_index":true}]}""");
        public Task<string> GetScreenAsync(CancellationToken cancellationToken) => Task.FromResult("EVENT");
        public Task<string> ActAsync(
            string action,
            int? cardIndex,
            int? targetIndex,
            int? optionIndex,
            int? x,
            int? y,
            string? tool,
            CancellationToken cancellationToken,
            bool rawState = false,
            Action<string>? validateState = null,
            string? mode = null)
        {
            validateState?.Invoke(_stateJson);
            LastOptionIndex = optionIndex;
            return Task.FromResult("""{"status":"completed","stable":true,"action":"choose_event_option","state":{"screen":"MAP","available_actions":["choose_map_node"]}}""");
        }
        public Task<string> GetGameDataItemJsonAsync(string collection, string itemId, CancellationToken cancellationToken)
        {
            LastQueriedItemId = itemId;
            return Task.FromResult("""{"id":"CHOSEN_CHEESE","name":"Chosen Cheese","description":"Gain 1 Max HP whenever you receive a card."}""");
        }
        public Task<string> GetGameDataItemsJsonAsync(string collection, IReadOnlyList<string> itemIds, CancellationToken cancellationToken) => Task.FromResult("{}");
        public Task<string> GetRelevantGameDataJsonAsync(string collection, IReadOnlyList<string> itemIds, CancellationToken cancellationToken) => Task.FromResult("{}");
        public Task<bool> WaitUntilActionableAsync(TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<byte[]?> CaptureScreenshotJpegAsync(CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
    }
}
