using System.Diagnostics;
using System.Text.Json;
using STS2AIAgent.Llm;

namespace STS2AIAgent.Agent;

internal sealed partial class AgentLoop
{
    /// <summary>
    /// Collects per-round request/response data when opt-in exchange recording is active, and always
    /// retains concise tool-call summaries for the in-game conversation stream.
    /// </summary>
    private sealed class ExchangeTurnCapture
    {
        private readonly string _turnId;
        private readonly string _source;
        private readonly string _model;
        private readonly bool _recordFull;
        private readonly List<ExchangeRound> _rounds = new();
        private readonly List<string> _toolSummaries = new();
        private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

        private Stopwatch? _roundWatch;
        private int _roundNumber;
        private string _channel = string.Empty;
        private bool _streamDemoted;
        private IReadOnlyList<ExchangeMessage> _requestMessages = Array.Empty<ExchangeMessage>();
        private IReadOnlyList<string>? _toolNames;
        private readonly List<ExchangeToolCall> _roundToolCalls = new();

        public ExchangeTurnCapture(string source, string model, bool recordFull)
        {
            _turnId = $"turn_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid().ToString("N")[..6]}";
            _source = source;
            _model = model;
            _recordFull = recordFull;
        }

        public bool RecordFull => _recordFull;

        public IReadOnlyList<string>? ToolSummaries => _toolSummaries.Count == 0 ? null : _toolSummaries.ToArray();

        public void BeginRound(
            int round,
            ActChannel channel,
            bool streamDemoted,
            IReadOnlyList<LlmMessage> messages,
            IReadOnlyList<LlmTool>? tools)
        {
            _roundNumber = round;
            _channel = channel switch
            {
                ActChannel.StreamedTools => "streamed_tools",
                ActChannel.Tools => "tools",
                ActChannel.ReplyJson => "reply_json",
                _ => "unknown"
            };
            _streamDemoted = streamDemoted;
            _roundToolCalls.Clear();
            _roundWatch = Stopwatch.StartNew();

            if (_recordFull)
            {
                _requestMessages = SnapshotMessages(messages);
                _toolNames = tools is { Count: > 0 } ? tools.Select(t => t.Name).ToArray() : null;
            }
        }

        public void RecordToolCall(string name, string arguments, string result, bool isError, bool isAct)
        {
            var detail = isError ? ExtractToolError(result) : null;
            _toolSummaries.Add(ExchangeLog.FormatToolSummary(name, isError, detail));
            if (_recordFull)
            {
                _roundToolCalls.Add(new ExchangeToolCall(name, arguments, result, isError, isAct));
            }
        }

        public void FinishRound(LlmCompletion? completion, string? error)
        {
            if (!_recordFull)
            {
                _roundWatch?.Stop();
                return;
            }

            var latency = _roundWatch?.ElapsedMilliseconds ?? 0;
            _roundWatch?.Stop();
            _rounds.Add(new ExchangeRound(
                _roundNumber,
                _channel,
                _streamDemoted,
                latency,
                _requestMessages,
                _toolNames,
                completion?.Reasoning,
                completion?.Content,
                _roundToolCalls.ToArray(),
                ToExchangeUsage(completion?.Usage),
                error,
                completion?.FinishReason));
        }

        public ExchangeRecord Build(
            string? runId,
            string? acted,
            string? actionOutcome,
            string? error,
            string? failureKind,
            int totalRequests,
            int? totalTokens,
            IReadOnlyList<PlanStepReceipt>? planSteps = null,
            string? planStopReason = null) =>
            new(
                _turnId,
                runId,
                _startedAt.ToString("O"),
                _source,
                _model,
                acted,
                actionOutcome,
                error,
                failureKind,
                totalRequests,
                totalTokens,
                _rounds.ToArray(),
                planSteps is { Count: > 0 }
                    ? planSteps.Select(s => new ExchangePlanStep(s.Action, s.Reason)).ToArray()
                    : null,
                planStopReason);
    }

    private ExchangeTurnCapture CreateExchangeCapture(string source, string model) =>
        new(source, model, _recordExchange != null && _settings().RecordExchanges);

    private static string? TryReadRunId(string? stateJson)
    {
        if (string.IsNullOrWhiteSpace(stateJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(stateJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("run_id", out var prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        catch (JsonException)
        {
            // Ignore malformed state JSON.
        }

        return null;
    }

    private void EmitExchange(
        ExchangeTurnCapture capture,
        string? runId,
        AgentTurnResult result)
    {
        if (_recordExchange == null || !capture.RecordFull)
        {
            return;
        }

        try
        {
            var outcome = TryReadStatus(result.ActResultJson);
            _recordExchange(capture.Build(
                runId,
                result.Acted,
                outcome,
                result.Error,
                result.FailureKind,
                result.RequestsSpent,
                result.Usage?.TotalTokens,
                result.PlanSteps,
                result.PlanStopReason));
        }
        catch (Exception)
        {
            // Exchange recording is strictly best-effort and must never fail a turn.
        }
    }

    private static IReadOnlyList<ExchangeMessage> SnapshotMessages(IReadOnlyList<LlmMessage> messages)
    {
        var list = new List<ExchangeMessage>(messages.Count);
        foreach (var msg in messages)
        {
            var toolCalls = msg.ToolCalls is { Count: > 0 }
                ? msg.ToolCalls.Select(tc => new ExchangeToolCallRef(tc.Id, tc.Name, tc.ArgumentsJson)).ToArray()
                : null;
            list.Add(new ExchangeMessage(
                msg.Role,
                msg.Content,
                msg.Reasoning,
                msg.ToolCallId,
                toolCalls,
                has_image: msg.ImageJpeg is { Length: > 0 }));
        }

        return list;
    }

    private static ExchangeUsage? ToExchangeUsage(LlmUsage? usage) => usage == null
        ? null
        : new ExchangeUsage(
            usage.PromptTokens,
            usage.PromptTokensReported,
            usage.CompletionTokens,
            usage.CompletionTokensReported,
            usage.TotalTokens,
            usage.CachedPromptTokens,
            usage.CachedPromptTokensReported);

    private static string? ExtractToolError(string resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                {
                    return err.GetString();
                }

                if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                {
                    return msg.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to raw snippet.
        }

        return resultJson;
    }

    private static string? TryReadStatus(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.String)
            {
                return status.GetString();
            }
        }
        catch (JsonException)
        {
            // Ignore malformed payload.
        }

        return null;
    }

    private static bool LooksLikeToolError(string resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out _))
                {
                    return true;
                }

                if (root.TryGetProperty("status", out var status)
                    && status.ValueKind == JsonValueKind.String
                    && string.Equals(status.GetString(), "error", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // Treat unparseable JSON as non-error here.
        }

        return false;
    }
}
