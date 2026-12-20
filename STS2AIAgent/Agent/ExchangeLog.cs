using System.Text.Json;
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
    string? error);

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
    IReadOnlyList<ExchangeRound> rounds);

/// <summary>
/// Opt-in, best-effort recorder for full mod-to-model exchanges.
/// </summary>
/// <remarks>
/// Keeps a small bounded in-memory ring buffer and, when <c>RecordExchanges</c> is enabled, appends
/// redacted JSONL lines to one file per run under <c>exchanges/</c> beside the settings file. Every
/// string passes through <see cref="DiagnosticExport.Redact"/> before storage, image blobs are never
/// written (only <c>has_image: true</c>), and persistence failures are swallowed so diagnostics can
/// never interrupt gameplay.
/// </remarks>
internal sealed class ExchangeLog
{
    internal const int DefaultCapacity = 50;
    internal const long DefaultMaxFileBytes = 20 * 1024 * 1024;
    internal const int MaxToolSummaryLen = 120;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _gate = new();
    private readonly List<ExchangeRecord> _entries = new();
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
            if (File.Exists(path) && new FileInfo(path).Length >= _maxFileBytes)
            {
                File.Move(path, path + ".previous", overwrite: true);
            }

            var line = JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine;
            File.AppendAllText(path, line);
        }
        catch (Exception)
        {
            // Exchange recording is strictly best-effort and must never stop gameplay.
        }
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
        rounds = entry.rounds.Select(RedactRound).ToArray()
    };

    private static ExchangeRound RedactRound(ExchangeRound round) => round with
    {
        channel = Redact(round.channel) ?? "unknown",
        request_messages = round.request_messages.Select(RedactMessage).ToArray(),
        tool_names = round.tool_names?.Select(n => Redact(n) ?? "tool").ToArray(),
        reasoning = Redact(round.reasoning),
        assistant_text = Redact(round.assistant_text),
        tool_calls = round.tool_calls.Select(RedactToolCall).ToArray(),
        error = Redact(round.error)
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
