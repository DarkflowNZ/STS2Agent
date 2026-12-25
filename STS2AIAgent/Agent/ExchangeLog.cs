using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using STS2AIAgent.Config;

namespace STS2AIAgent.Agent;

/// <summary>One redacted message sent to the model inside an exchange round.</summary>
internal sealed record ExchangeMessage(
    string role,
    string? content,
    string? reasoning = null,
    string? tool_call_id = null,
    IReadOnlyList<ExchangeToolCallRef>? tool_calls = null,
    bool has_image = false);

internal sealed record ExchangeToolCallRef(string id, string name, string arguments);

/// <summary>One tool call executed during a round, with its redacted arguments and result.</summary>
internal sealed record ExchangeToolCall(
    string name,
    string arguments,
    string result,
    bool is_error,
    bool is_act);

/// <summary>Token usage reported for a single model request round.</summary>
internal sealed record ExchangeUsage(
    int prompt_tokens,
    bool prompt_tokens_reported,
    int completion_tokens,
    bool completion_tokens_reported,
    int total_tokens,
    int cached_prompt_tokens,
    bool cached_prompt_tokens_reported);

/// <summary>One physical model round inside a turn, including full unclipped reasoning.</summary>
internal sealed record ExchangeRound(
    int round,
    string channel,
    bool stream_demoted,
    long latency_ms,
    IReadOnlyList<ExchangeMessage> request_messages,
    IReadOnlyList<string>? tool_names,
    string? reasoning,
    string? assistant_text,
    IReadOnlyList<ExchangeToolCall> tool_calls,
    ExchangeUsage? usage,
    string? error,
    string? finish_reason = null);

/// <summary>One executed step of a whole-turn plan recorded in the exchange log.</summary>
internal sealed record ExchangePlanStep(string action, string? reason);

/// <summary>Complete, redacted record of one agent turn (chat or play decision).</summary>
internal sealed record ExchangeRecord(
    string turn_id,
    string? run_id,
    string timestamp,
    string source,
    string model,
    string? acted,
    string? action_outcome,
    string? error,
    string? failure_kind,
    int total_requests,
    int? total_tokens,
    IReadOnlyList<ExchangeRound> rounds,
    IReadOnlyList<ExchangePlanStep>? plan_steps = null,
    string? plan_stop_reason = null);

/// <summary>
/// Opt-in, best-effort recorder for full mod-to-model exchanges.
/// </summary>
/// <remarks>
/// Keeps a small bounded in-memory ring buffer and, when <c>RecordExchanges</c> is enabled, appends
/// redacted JSONL lines to one file per run under <c>exchanges/</c> beside the settings file. Every
/// string passes through <see cref="DiagnosticExport.Redact"/> before storage, image blobs are never
/// written (only <c>has_image: true</c>), and persistence failures are swallowed so diagnostics can
/// never interrupt gameplay.
/// <para>
/// To keep the JSONL file as lean as possible without losing information, serialization tracks
/// per-file state (reset on file creation/rotation): static <c>system</c> messages are emitted once
/// with a short <c>id</c> (<c>s1</c>, <c>s2</c>, …) and replaced with <c>{"role":"system","ref":"s1"}</c>
/// thereafter; repeated <c>request_messages</c> prefixes within a multi-round turn are omitted with
/// <c>prefix_messages_omitted</c>; JSON <c>user</c> state objects are emitted unescaped and diffed
/// losslessly against the prior state (<c>content_diff</c> with <c>$del</c> for removed keys, or
/// <c>unchanged: true</c>); JSON tool-call <c>arguments</c>/<c>result</c> are emitted unescaped;
/// unchanged <c>run_id</c>, <c>source</c>, <c>model</c>, <c>channel</c>, and <c>tool_names</c> are
/// omitted; unreported usage flags, redundant turn totals, default <c>false</c> flags, and empty
/// collections are omitted. The in-memory <see cref="Snapshot"/> ring buffer retains full uncompacted
/// records.
/// </para>
/// </remarks>
internal sealed class ExchangeLog
{
    internal const int DefaultCapacity = 50;
    internal const long DefaultMaxFileBytes = 20 * 1024 * 1024;
    internal const int MaxToolSummaryLen = 120;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed record CompactExchangeUsage(
        int? prompt_tokens = null,
        int? completion_tokens = null,
        int? total_tokens = null,
        int? cached_prompt_tokens = null);

    private sealed record CompactExchangeMessage(
        string role,
        string? id = null,
        string? @ref = null,
        object? content = null,
        JsonObject? content_diff = null,
        bool? unchanged = null,
        string? reasoning = null,
        string? tool_call_id = null,
        IReadOnlyList<ExchangeToolCallRef>? tool_calls = null,
        bool? has_image = null);

    private sealed record CompactExchangeToolCall(
        string name,
        object arguments,
        object result,
        bool? is_error = null,
        bool? is_act = null);

    private sealed record CompactExchangeRound(
        int round,
        string? channel,
        bool? stream_demoted,
        long latency_ms,
        int? prefix_messages_omitted,
        IReadOnlyList<CompactExchangeMessage>? request_messages,
        IReadOnlyList<string>? tool_names,
        string? reasoning,
        string? assistant_text,
        IReadOnlyList<CompactExchangeToolCall>? tool_calls,
        CompactExchangeUsage? usage,
        string? error,
        string? finish_reason = null);

    private sealed record CompactExchangeRecord(
        string turn_id,
        string? run_id,
        string timestamp,
        string? source,
        string? model,
        string? acted,
        string? action_outcome,
        string? error,
        string? failure_kind,
        int? total_requests,
        int? total_tokens,
        IReadOnlyList<CompactExchangeRound> rounds,
        IReadOnlyList<ExchangePlanStep>? plan_steps = null,
        string? plan_stop_reason = null);

    private sealed class FileDedupState
    {
        public const int MaxSystemPrompts = 32;
        public Dictionary<string, string> SystemPromptIds { get; } = new(StringComparer.Ordinal);
        public string[]? LastToolNames { get; set; }
        public bool HasRunId { get; set; }
        public string? LastRunId { get; set; }
        public string? LastSource { get; set; }
        public string? LastModel { get; set; }
        public string? LastChannel { get; set; }
        public JsonObject? LastUserState { get; set; }
        public string? LastUserStatePrefix { get; set; }

        public FileDedupState Clone()
        {
            var copy = new FileDedupState
            {
                LastToolNames = LastToolNames,
                HasRunId = HasRunId,
                LastRunId = LastRunId,
                LastSource = LastSource,
                LastModel = LastModel,
                LastChannel = LastChannel,
                LastUserState = LastUserState?.DeepClone() as JsonObject,
                LastUserStatePrefix = LastUserStatePrefix
            };
            foreach (var (k, v) in SystemPromptIds)
            {
                copy.SystemPromptIds[k] = v;
            }
            return copy;
        }
    }

    private const int MaxTrackedFiles = 16;
    private const int MaxRetainedRunFiles = 30;
    private readonly object _gate = new();
    private readonly List<ExchangeRecord> _entries = new();
    private readonly LinkedList<string> _fileStateOrder = new();
    private readonly Dictionary<string, FileDedupState> _fileStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _directory;
    private readonly int _capacity;
    private readonly long _maxFileBytes;

    public ExchangeLog(
        string? directory = null,
        int capacity = DefaultCapacity,
        long maxFileBytes = DefaultMaxFileBytes)
    {
        _directory = directory ?? DefaultDirectory();
        _capacity = Math.Max(1, capacity);
        _maxFileBytes = Math.Max(1, maxFileBytes);
    }

    public string Directory => _directory;

    public static string DefaultDirectory()
    {
        var settingsPath = SettingsStore.DefaultPath();
        var root = Path.GetDirectoryName(settingsPath) ?? ".";
        return Path.Combine(root, "exchanges");
    }

    public string FilePathFor(string? runId)
    {
        var bucket = SanitizeFileSegment(runId);
        return Path.Combine(_directory, bucket + ".jsonl");
    }

    public void Record(ExchangeRecord entry)
    {
        var redacted = RedactRecord(entry);
        lock (_gate)
        {
            _entries.Add(redacted);
            if (_entries.Count > _capacity)
            {
                _entries.RemoveRange(0, _entries.Count - _capacity);
            }

            AppendBestEffort(redacted);
        }
    }

    public IReadOnlyList<ExchangeRecord> Snapshot(int limit = 20)
    {
        lock (_gate)
        {
            var take = Math.Clamp(limit, 1, _capacity);
            var start = Math.Max(0, _entries.Count - take);
            return _entries.Skip(start).ToArray();
        }
    }

    /// <summary>Compact player-facing summary of a tool call for the in-game chat stream.</summary>
    public static string FormatToolSummary(string toolName, bool isError, string? detail = null)
    {
        var name = string.IsNullOrWhiteSpace(toolName) ? "tool" : toolName.Trim();
        var status = isError ? "error" : "ok";
        if (!isError || string.IsNullOrWhiteSpace(detail))
        {
            return $"{name} -> {status}";
        }

        var flat = DiagnosticExport.Redact(detail)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        if (flat.Length > MaxToolSummaryLen)
        {
            flat = flat[..MaxToolSummaryLen] + "…";
        }

        return $"{name} -> {status}: {flat}";
    }

    private void AppendBestEffort(ExchangeRecord entry)
    {
        try
        {
            System.IO.Directory.CreateDirectory(_directory);
            var path = FilePathFor(entry.run_id);
            var isNewFile = !File.Exists(path);
            if (isNewFile)
            {
                RemoveFileState(path);
                PruneOldRunFilesBestEffort();
            }
            else if (new FileInfo(path).Length >= _maxFileBytes)
            {
                File.Move(path, path + ".previous", overwrite: true);
                RemoveFileState(path);
            }

            var tentativeState = _fileStates.TryGetValue(path, out var existing)
                ? existing.Clone()
                : new FileDedupState();

            var compact = CompactForJsonl(entry, tentativeState);
            var line = JsonSerializer.Serialize(compact, JsonOptions) + Environment.NewLine;
            File.AppendAllText(path, line);

            // Commit dedup state only after the JSONL line actually reached disk.
            SetFileState(path, tentativeState);
        }
        catch (Exception)
        {
            // Exchange recording is strictly best-effort and must never stop gameplay.
        }
    }

    private void RemoveFileState(string path)
    {
        if (_fileStates.Remove(path))
        {
            var node = _fileStateOrder.First;
            while (node != null)
            {
                var next = node.Next;
                if (string.Equals(node.Value, path, StringComparison.OrdinalIgnoreCase))
                {
                    _fileStateOrder.Remove(node);
                }
                node = next;
            }
        }
    }

    private void SetFileState(string path, FileDedupState state)
    {
        RemoveFileState(path);
        _fileStates[path] = state;
        _fileStateOrder.AddLast(path);
        while (_fileStateOrder.Count > MaxTrackedFiles && _fileStateOrder.First is { } oldest)
        {
            _fileStateOrder.RemoveFirst();
            _fileStates.Remove(oldest.Value);
        }
    }

    private void PruneOldRunFilesBestEffort()
    {
        try
        {
            var files = new DirectoryInfo(_directory)
                .GetFiles("*.jsonl")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(MaxRetainedRunFiles)
                .ToArray();
            foreach (var file in files)
            {
                try { file.Delete(); } catch { }
            }
        }
        catch
        {
        }
    }

    private static CompactExchangeRecord CompactForJsonl(ExchangeRecord entry, FileDedupState state)
    {
        IReadOnlyList<ExchangeMessage>? previousRoundMessages = null;
        var rounds = new List<CompactExchangeRound>(entry.rounds.Count);

        foreach (var round in entry.rounds)
        {
            var omittedPrefix = 0;
            if (previousRoundMessages != null)
            {
                var maxShared = Math.Min(previousRoundMessages.Count, round.request_messages.Count);
                while (omittedPrefix < maxShared && MessagesEqual(previousRoundMessages[omittedPrefix], round.request_messages[omittedPrefix]))
                {
                    omittedPrefix++;
                }
            }

            List<CompactExchangeMessage>? compactMessages = null;
            if (omittedPrefix < round.request_messages.Count)
            {
                compactMessages = new List<CompactExchangeMessage>(round.request_messages.Count - omittedPrefix);
                for (var i = omittedPrefix; i < round.request_messages.Count; i++)
                {
                    compactMessages.Add(CompactMessage(round.request_messages[i], state));
                }
            }

            var currentTools = round.tool_names is { Count: > 0 }
                ? round.tool_names as string[] ?? round.tool_names.ToArray()
                : Array.Empty<string>();
            IReadOnlyList<string>? emittedTools = null;
            if (state.LastToolNames == null)
            {
                if (currentTools.Length > 0)
                {
                    emittedTools = currentTools;
                }

                state.LastToolNames = currentTools;
            }
            else if (!state.LastToolNames.SequenceEqual(currentTools, StringComparer.Ordinal))
            {
                emittedTools = currentTools;
                state.LastToolNames = currentTools;
            }

            string? emittedChannel = null;
            if (!string.Equals(state.LastChannel, round.channel, StringComparison.Ordinal))
            {
                emittedChannel = round.channel;
                state.LastChannel = round.channel;
            }

            IReadOnlyList<CompactExchangeToolCall>? compactToolCalls = round.tool_calls.Count > 0
                ? round.tool_calls.Select(tc => new CompactExchangeToolCall(
                    tc.name,
                    ParseJsonOrString(tc.arguments),
                    ParseJsonOrString(tc.result),
                    is_error: tc.is_error ? true : null,
                    is_act: tc.is_act ? true : null)).ToArray()
                : null;

            rounds.Add(new CompactExchangeRound(
                round.round,
                emittedChannel,
                stream_demoted: round.stream_demoted ? true : null,
                round.latency_ms,
                prefix_messages_omitted: omittedPrefix > 0 ? omittedPrefix : null,
                request_messages: compactMessages,
                tool_names: emittedTools,
                round.reasoning,
                round.assistant_text,
                compactToolCalls,
                CompactUsage(round.usage),
                round.error,
                round.finish_reason));

            previousRoundMessages = round.request_messages;
        }

        string? emittedRunId = null;
        if (!state.HasRunId || !string.Equals(state.LastRunId, entry.run_id, StringComparison.Ordinal))
        {
            emittedRunId = entry.run_id;
            state.HasRunId = true;
            state.LastRunId = entry.run_id;
        }

        string? emittedSource = null;
        if (!string.Equals(state.LastSource, entry.source, StringComparison.Ordinal))
        {
            emittedSource = entry.source;
            state.LastSource = entry.source;
        }

        string? emittedModel = null;
        if (!string.Equals(state.LastModel, entry.model, StringComparison.Ordinal))
        {
            emittedModel = entry.model;
            state.LastModel = entry.model;
        }

        int? emittedTotalRequests = entry.total_requests == entry.rounds.Count ? null : entry.total_requests;
        int? emittedTotalTokens = entry.rounds.Count == 1
            && rounds[0].usage?.total_tokens != null
            && rounds[0].usage!.total_tokens == entry.total_tokens
            ? null
            : entry.total_tokens;

        return new CompactExchangeRecord(
            entry.turn_id,
            emittedRunId,
            entry.timestamp,
            emittedSource,
            emittedModel,
            entry.acted,
            entry.action_outcome,
            entry.error,
            entry.failure_kind,
            emittedTotalRequests,
            emittedTotalTokens,
            rounds,
            entry.plan_steps is { Count: > 0 } ? entry.plan_steps : null,
            string.IsNullOrWhiteSpace(entry.plan_stop_reason) ? null : entry.plan_stop_reason);
    }

    private static CompactExchangeUsage? CompactUsage(ExchangeUsage? usage)
    {
        if (usage == null)
        {
            return null;
        }

        int? prompt = usage.prompt_tokens_reported ? usage.prompt_tokens : null;
        int? completion = usage.completion_tokens_reported ? usage.completion_tokens : null;
        int? cached = usage.cached_prompt_tokens_reported ? usage.cached_prompt_tokens : null;
        int? total = usage.total_tokens != 0 || prompt != null || completion != null ? usage.total_tokens : null;

        if (prompt == null && completion == null && cached == null && total == null)
        {
            return null;
        }

        return new CompactExchangeUsage(prompt, completion, total, cached);
    }

    private static CompactExchangeMessage CompactMessage(ExchangeMessage message, FileDedupState state)
    {
        if (string.Equals(message.role, "system", StringComparison.Ordinal)
            && message.content != null
            && message.reasoning == null
            && message.tool_call_id == null
            && message.tool_calls == null
            && !message.has_image)
        {
            if (state.SystemPromptIds.TryGetValue(message.content, out var existingId))
            {
                return new CompactExchangeMessage(message.role, @ref: existingId);
            }

            if (state.SystemPromptIds.Count < FileDedupState.MaxSystemPrompts)
            {
                var newId = "s" + (state.SystemPromptIds.Count + 1);
                state.SystemPromptIds[message.content] = newId;
                return new CompactExchangeMessage(message.role, id: newId, content: message.content);
            }

            return new CompactExchangeMessage(message.role, content: message.content);
        }

        if (string.Equals(message.role, "user", StringComparison.Ordinal)
            && message.content != null
            && message.reasoning == null
            && message.tool_call_id == null
            && message.tool_calls == null
            && TryParseUserStateObject(message.content, out var stateObj, out var statePrefix))
        {
            var previous = state.LastUserState;
            var samePrefix = string.Equals(state.LastUserStatePrefix, statePrefix, StringComparison.Ordinal);
            state.LastUserState = stateObj;
            state.LastUserStatePrefix = statePrefix;
            if (previous != null && samePrefix)
            {
                var diff = ComputeJsonDiff(previous, stateObj);
                if (diff.Count == 0)
                {
                    return new CompactExchangeMessage(
                        message.role,
                        unchanged: true,
                        has_image: message.has_image ? true : null);
                }

                var diffLen = diff.ToJsonString(JsonOptions).Length;
                var fullLen = stateObj.ToJsonString(JsonOptions).Length;
                if (diffLen < fullLen)
                {
                    return new CompactExchangeMessage(
                        message.role,
                        content_diff: diff,
                        has_image: message.has_image ? true : null);
                }
            }

            return new CompactExchangeMessage(
                message.role,
                content: statePrefix.Length == 0 ? (object)stateObj : message.content,
                has_image: message.has_image ? true : null);
        }

        return new CompactExchangeMessage(
            message.role,
            content: message.content == null ? null : ParseJsonOrString(message.content),
            reasoning: message.reasoning,
            tool_call_id: message.tool_call_id,
            tool_calls: message.tool_calls,
            has_image: message.has_image ? true : null);
    }

    private static readonly string[] UserStatePrefixes =
    {
        "Latest compact game state:\n",
        "Current compact game state:\n"
    };

    private static bool TryParseUserStateObject(string text, out JsonObject obj, out string prefix)
    {
        foreach (var candidate in UserStatePrefixes)
        {
            if (text.StartsWith(candidate, StringComparison.Ordinal))
            {
                var tail = text[candidate.Length..];
                if (TryParseJsonObject(tail, out obj))
                {
                    prefix = candidate;
                    return true;
                }
                break;
            }
        }

        if (TryParseJsonObject(text, out obj))
        {
            prefix = string.Empty;
            return true;
        }

        prefix = string.Empty;
        return false;
    }

    private static bool TryParseJsonObject(string text, out JsonObject obj)
    {
        obj = null!;
        var span = text.AsSpan().TrimStart();
        if (span.Length < 2 || span[0] != '{')
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(text) is JsonObject parsed)
            {
                obj = parsed;
                return true;
            }
        }
        catch (JsonException)
        {
            // Not valid JSON; emit as string.
        }

        return false;
    }

    private static object ParseJsonOrString(string text)
    {
        var span = text.AsSpan().TrimStart();
        if (span.Length < 2 || (span[0] != '{' && span[0] != '['))
        {
            return text;
        }

        try
        {
            var node = JsonNode.Parse(text);
            if (node is JsonObject or JsonArray)
            {
                return node;
            }
        }
        catch (JsonException)
        {
            // Keep raw redacted string.
        }

        return text;
    }

    private static JsonObject ComputeJsonDiff(JsonObject previous, JsonObject current)
    {
        var diff = new JsonObject();
        JsonArray? deleted = null;

        foreach (var kvp in previous)
        {
            if (!current.ContainsKey(kvp.Key))
            {
                deleted ??= new JsonArray();
                deleted.Add(kvp.Key);
            }
        }

        foreach (var kvp in current)
        {
            if (!previous.TryGetPropertyValue(kvp.Key, out var oldVal))
            {
                diff[kvp.Key] = kvp.Value?.DeepClone();
                continue;
            }

            if (JsonNode.DeepEquals(oldVal, kvp.Value))
            {
                continue;
            }

            if (oldVal is JsonObject oldObj && kvp.Value is JsonObject newObj)
            {
                var nested = ComputeJsonDiff(oldObj, newObj);
                if (nested.Count > 0)
                {
                    diff[kvp.Key] = nested;
                }
            }
            else
            {
                diff[kvp.Key] = kvp.Value?.DeepClone();
            }
        }

        if (deleted != null)
        {
            diff["$del"] = deleted;
        }

        return diff;
    }

    private static bool MessagesEqual(ExchangeMessage a, ExchangeMessage b)
    {
        if (!string.Equals(a.role, b.role, StringComparison.Ordinal)
            || !string.Equals(a.content, b.content, StringComparison.Ordinal)
            || !string.Equals(a.reasoning, b.reasoning, StringComparison.Ordinal)
            || !string.Equals(a.tool_call_id, b.tool_call_id, StringComparison.Ordinal)
            || a.has_image != b.has_image)
        {
            return false;
        }

        var callsA = a.tool_calls;
        var callsB = b.tool_calls;
        if (callsA == null && callsB == null)
        {
            return true;
        }

        if (callsA == null || callsB == null || callsA.Count != callsB.Count)
        {
            return false;
        }

        for (var i = 0; i < callsA.Count; i++)
        {
            if (!string.Equals(callsA[i].id, callsB[i].id, StringComparison.Ordinal)
                || !string.Equals(callsA[i].name, callsB[i].name, StringComparison.Ordinal)
                || !string.Equals(callsA[i].arguments, callsB[i].arguments, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static ExchangeRecord RedactRecord(ExchangeRecord entry) => entry with
    {
        turn_id = Redact(entry.turn_id) ?? "turn_unknown",
        run_id = RedactOptionalRunId(entry.run_id),
        source = Redact(entry.source) ?? "unknown",
        model = Redact(entry.model) ?? "unknown",
        acted = Redact(entry.acted),
        action_outcome = Redact(entry.action_outcome),
        error = Redact(entry.error),
        failure_kind = Redact(entry.failure_kind),
        rounds = entry.rounds.Select(RedactRound).ToArray(),
        plan_steps = entry.plan_steps?.Select(step => new ExchangePlanStep(
            Redact(step.action) ?? "unknown",
            Redact(step.reason))).ToArray(),
        plan_stop_reason = Redact(entry.plan_stop_reason)
    };

    private static ExchangeRound RedactRound(ExchangeRound round) => round with
    {
        channel = Redact(round.channel) ?? "unknown",
        request_messages = round.request_messages.Select(RedactMessage).ToArray(),
        tool_names = round.tool_names?.Select(n => Redact(n) ?? "tool").ToArray(),
        reasoning = Redact(round.reasoning),
        assistant_text = Redact(round.assistant_text),
        tool_calls = round.tool_calls.Select(RedactToolCall).ToArray(),
        error = Redact(round.error),
        finish_reason = Redact(round.finish_reason)
    };

    private static ExchangeMessage RedactMessage(ExchangeMessage message) => message with
    {
        role = Redact(message.role) ?? "unknown",
        content = Redact(message.content),
        reasoning = Redact(message.reasoning),
        tool_call_id = Redact(message.tool_call_id),
        tool_calls = message.tool_calls?.Select(tc => tc with
        {
            id = Redact(tc.id) ?? "",
            name = Redact(tc.name) ?? "",
            arguments = Redact(tc.arguments) ?? ""
        }).ToArray()
    };

    private static ExchangeToolCall RedactToolCall(ExchangeToolCall call) => call with
    {
        name = Redact(call.name) ?? "tool",
        arguments = Redact(call.arguments) ?? "",
        result = Redact(call.result) ?? ""
    };

    private static string? Redact(string? value) =>
        value == null ? null : DiagnosticExport.Redact(value);

    private static string? RedactOptionalRunId(string? runId)
    {
        if (string.IsNullOrWhiteSpace(runId) || runId == "run_unknown")
        {
            return null;
        }

        return DiagnosticExport.Redact(runId.Trim());
    }

    internal static string SanitizeFileSegment(string? runId)
    {
        if (string.IsNullOrWhiteSpace(runId) || runId == "run_unknown")
        {
            return "general";
        }

        var trimmed = runId.Trim();
        var chars = new char[trimmed.Length];
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            chars[i] = char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_';
        }

        var sanitized = new string(chars).Trim('_');
        return sanitized.Length == 0 ? "general" : sanitized;
    }
}
