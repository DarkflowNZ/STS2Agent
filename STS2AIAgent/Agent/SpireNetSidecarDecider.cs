using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

namespace STS2AIAgent.Agent;

/// <summary>
/// One SpireHost <c>obs-schema-v1</c> binary decision frame together with the legal
/// <see cref="JevOption"/> list in SpireHost's canonical action order.
/// </summary>
internal sealed record SpireFrameEnvelope(
    byte[] FrameBytes,
    IReadOnlyList<JevOption> ActionOptions,
    string? Character = null);

/// <summary>
/// Option A local inference <see cref="IActionDecider"/> backed by the loopback SpireNet HTTP
/// sidecar (<c>STS2RLModel/py/scripts/spirenet_sidecar.py</c>).
/// </summary>
/// <remarks>
/// Keeps PyTorch, ROCm and ONNX Runtime completely outside the mod bundle (preserving the strict
/// 3-file release package). Every request posts the raw <c>obs-schema-v1</c> binary payload to
/// <c>POST /decide</c> on <c>127.0.0.1</c>, maps the returned <c>action_index</c> straight into
/// <see cref="SpireFrameEnvelope.ActionOptions"/>, and records <see cref="ExecutionDecision.RequestsSpent"/>
/// as <c>0</c> so local inference never consumes the user's LLM request budget.
///
/// The decider always fails closed: if no frame provider is attached, the frame is empty, the
/// sidecar is unreachable, hashes mismatch, or the returned index is out of range, it returns an
/// <see cref="ExecutionDecision"/> with <see cref="ExecutionDecision.Error"/> set and
/// <see cref="AgentLoop"/> hands the turn straight to the LLM fallback. Only caller cancellation
/// propagates as <see cref="AgentTurnCanceledException"/>.
/// </remarks>
internal sealed class SpireNetSidecarDecider : IActionDecider, IDisposable
{
    internal const int BreakerThreshold = 3;
    internal static readonly TimeSpan FirstBreakerCooldown = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan MaxBreakerCooldown = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan DefaultTurnTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _decideUri;
    private readonly Func<CancellationToken, Task<SpireFrameEnvelope?>>? _captureFrameAsync;
    private readonly TimeSpan _turnTimeout;
    private readonly double _temperature;
    private readonly int _topK;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string>? _onDiagnostic;
    private string? _lastDiagnostic;
    private DateTimeOffset _lastDiagnosticAt = DateTimeOffset.MinValue;

    private readonly object _breakerGate = new();
    private int _consecutiveFailures;
    private int _trips;
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;

    public SpireNetSidecarDecider(
        Uri baseUri,
        Func<CancellationToken, Task<SpireFrameEnvelope?>>? captureFrameAsync = null,
        TimeSpan? turnTimeout = null,
        double temperature = 0.0,
        int topK = 5,
        HttpMessageHandler? handler = null,
        Func<DateTimeOffset>? now = null,
        Action<string>? onDiagnostic = null)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        if (!baseUri.IsAbsoluteUri
            || !string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(baseUri.UserInfo)
            || baseUri.Port <= 0
            || !string.IsNullOrEmpty(baseUri.Query)
            || !string.IsNullOrEmpty(baseUri.Fragment)
            || (baseUri.AbsolutePath.Length > 0 && baseUri.AbsolutePath != "/")
            || !IsLoopbackHost(baseUri.Host))
        {
            throw new ArgumentException(
                "SpireNet sidecar URL must be an http:// loopback address (127.0.0.1, localhost, or ::1) without userinfo, path, query, or fragment.",
                nameof(baseUri));
        }

        _decideUri = new Uri(baseUri, "/decide");
        _captureFrameAsync = captureFrameAsync;
        _turnTimeout = turnTimeout is { } t && t > TimeSpan.Zero ? t : DefaultTurnTimeout;
        _temperature = double.IsFinite(temperature) ? Math.Clamp(temperature, 0.0, 2.0) : 0.0;
        _topK = Math.Clamp(topK, 1, 32);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _onDiagnostic = onDiagnostic;
        _ownsHttp = handler == null;
        _http = handler != null
            ? new HttpClient(handler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = 1 * 1024 * 1024
            }
            : new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            })
            {
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = 1 * 1024 * 1024
            };
    }

    /// <summary>When the circuit breaker is open, the moment the sidecar will be retried; otherwise null.</summary>
    internal DateTimeOffset? PausedUntil
    {
        get { lock (_breakerGate) return _now() < _pausedUntil ? _pausedUntil : null; }
    }

    public async Task<ExecutionDecision> DecideAsync(
        string snapshotJson,
        PlayStrategy strategy,
        CancellationToken cancellationToken)
    {
        _ = snapshotJson;
        _ = strategy;
        cancellationToken.ThrowIfCancellationRequested();

        if (_captureFrameAsync == null)
        {
            ReportDiagnostic("spirenet frame encoder is not wired");
            return new ExecutionDecision { Error = "spirenet frame encoder is not wired" };
        }

        if (PausedUntil is { } resume)
        {
            var err = $"spirenet paused after repeated failures until {resume:HH:mm:ss}Z";
            ReportDiagnostic(err);
            return new ExecutionDecision
            {
                Error = err
            };
        }

        SpireFrameEnvelope? envelope;
        try
        {
            envelope = await _captureFrameAsync(cancellationToken);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new AgentTurnCanceledException(new AgentTurnResult { RequestsSpent = 0 }, ex, cancellationToken);
        }
        catch (Exception ex)
        {
            RecordFailure();
            var err = $"spirenet frame capture failed: {ex.GetType().Name}: {DiagnosticExport.Redact(ex.Message)}";
            ReportDiagnostic(err);
            return new ExecutionDecision
            {
                Error = err
            };
        }

        if (envelope == null || envelope.FrameBytes.Length == 0 || envelope.ActionOptions.Count == 0)
        {
            ReportDiagnostic("spirenet received no encodable frame");
            return new ExecutionDecision { Error = "spirenet received no encodable frame" };
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_turnTimeout);
        var started = Stopwatch.StartNew();

        using var request = new HttpRequestMessage(HttpMethod.Post, _decideUri);
        var content = new ByteArrayContent(envelope.FrameBytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content = content;
        if (!string.IsNullOrWhiteSpace(envelope.Character))
        {
            request.Headers.TryAddWithoutValidation("X-Character", envelope.Character);
        }
        request.Headers.TryAddWithoutValidation("X-Temperature", _temperature.ToString("G", System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("X-Top-K", _topK.ToString(System.Globalization.CultureInfo.InvariantCulture));

        string body;
        try
        {
            using var response = await _http.SendAsync(request, deadline.Token);
            body = await response.Content.ReadAsStringAsync(deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                RecordFailure();
                var err = $"spirenet HTTP {(int)response.StatusCode}: {ExtractError(body)}";
                ReportDiagnostic(err);
                return new ExecutionDecision
                {
                    Error = err,
                    JevElapsedMilliseconds = started.ElapsedMilliseconds
                };
            }
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new AgentTurnCanceledException(new AgentTurnResult
            {
                RequestsSpent = 0,
                JevElapsedMilliseconds = started.ElapsedMilliseconds
            }, ex, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            RecordFailure();
            ReportDiagnostic("spirenet sidecar request timed out");
            return new ExecutionDecision
            {
                Error = "spirenet sidecar request timed out",
                JevElapsedMilliseconds = started.ElapsedMilliseconds
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            RecordFailure();
            var err = $"spirenet sidecar unreachable: {DiagnosticExport.Redact(ex.Message)}";
            ReportDiagnostic(err);
            return new ExecutionDecision
            {
                Error = err,
                JevElapsedMilliseconds = started.ElapsedMilliseconds
            };
        }

        return ParseDecision(body, envelope.ActionOptions, started.ElapsedMilliseconds);
    }

    private ExecutionDecision ParseDecision(string body, IReadOnlyList<JevOption> options, long elapsedMs)
    {
        ExecutionDecision Fail(string error)
        {
            RecordFailure();
            ReportDiagnostic(error);
            return new ExecutionDecision
            {
                Error = error,
                JevElapsedMilliseconds = elapsedMs
            };
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Fail("spirenet returned non-object JSON");
            }

            if (!root.TryGetProperty("ok", out var okProp) || okProp.ValueKind != JsonValueKind.True)
            {
                var err = root.TryGetProperty("error", out var eProp) && eProp.ValueKind == JsonValueKind.String
                    ? eProp.GetString()
                    : "ok=false";
                return Fail($"spirenet rejected frame: {DiagnosticExport.Redact(err ?? "unknown")}");
            }

            if (!root.TryGetProperty("n_actions", out var nActProp) || nActProp.ValueKind != JsonValueKind.Number
                || !nActProp.TryGetInt32(out var nActions) || nActions != options.Count)
            {
                return Fail("spirenet action count did not match frame options");
            }

            if (!root.TryGetProperty("action_index", out var idxProp) || idxProp.ValueKind != JsonValueKind.Number
                || !idxProp.TryGetInt32(out var actionIndex) || actionIndex < 0 || actionIndex >= options.Count)
            {
                return Fail("spirenet returned out-of-range action_index");
            }

            double? confidence = root.TryGetProperty("confidence", out var confProp)
                && confProp.ValueKind == JsonValueKind.Number
                && confProp.TryGetDouble(out var c) && double.IsFinite(c) && c is >= 0 and <= 1
                ? c
                : null;
            if (confidence == null)
            {
                return Fail("spirenet returned invalid confidence");
            }

            double? pwin = root.TryGetProperty("pwin", out var pwinProp)
                && pwinProp.ValueKind == JsonValueKind.Number
                && pwinProp.TryGetDouble(out var pw) && double.IsFinite(pw) && pw is >= 0 and <= 1
                ? pw
                : null;
            double? value = root.TryGetProperty("value", out var valProp)
                && valProp.ValueKind == JsonValueKind.Number
                && valProp.TryGetDouble(out var v) && double.IsFinite(v)
                ? v
                : null;
            var modelFile = root.TryGetProperty("model_file", out var mfProp) && mfProp.ValueKind == JsonValueKind.String
                ? mfProp.GetString()
                : null;

            Dictionary<string, double>? probabilities = null;
            if (root.TryGetProperty("top_k", out var topKProp) && topKProp.ValueKind == JsonValueKind.Array)
            {
                probabilities = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var entry in topKProp.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    if (entry.TryGetProperty("action_index", out var tiProp) && tiProp.ValueKind == JsonValueKind.Number
                        && tiProp.TryGetInt32(out var ti) && ti >= 0 && ti < options.Count
                        && entry.TryGetProperty("prob", out var tpProp) && tpProp.ValueKind == JsonValueKind.Number
                        && tpProp.TryGetDouble(out var tp) && double.IsFinite(tp) && tp is >= 0 and <= 1)
                    {
                        probabilities[options[ti].Id] = tp;
                    }
                }
            }

            RecordSuccess();
            var chosen = options[actionIndex];
            var tag = string.IsNullOrWhiteSpace(modelFile) ? "SpireNet" : $"SpireNet {modelFile}";
            var summary = pwin is { } p && value is { } vv
                ? $"{tag} (pwin={p:P1}, v={vv:F2}): {chosen.Description}"
                : $"{tag}: {chosen.Description}";

            return new ExecutionDecision
            {
                Action = chosen.Action,
                CardIndex = chosen.CardIndex,
                TargetIndex = chosen.TargetIndex,
                OptionIndex = chosen.OptionIndex,
                X = chosen.X,
                Y = chosen.Y,
                Tool = chosen.Tool,
                Reason = summary,
                Confidence = confidence,
                Probabilities = probabilities,
                DangerScore = pwin is { } winProb ? Math.Clamp((1.0 - winProb) * 4.0, 0.0, 4.0) : null,
                JevElapsedMilliseconds = elapsedMs,
                RequestsSpent = 0,
                OfferedOptionIds = options.Select(o => o.Id).ToArray()
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Fail($"spirenet returned invalid JSON: {DiagnosticExport.Redact(ex.Message)}");
        }
    }

    private void ReportDiagnostic(string message)
    {
        if (_onDiagnostic == null) return;
        var now = _now();
        lock (_breakerGate)
        {
            if (string.Equals(_lastDiagnostic, message, StringComparison.Ordinal)
                && (now - _lastDiagnosticAt) < TimeSpan.FromSeconds(10))
            {
                return;
            }
            _lastDiagnostic = message;
            _lastDiagnosticAt = now;
        }
        try { _onDiagnostic(message); } catch { }
    }

    private void RecordFailure()
    {
        lock (_breakerGate)
        {
            _consecutiveFailures++;
            if (_consecutiveFailures < BreakerThreshold) return;
            var cooldown = TimeSpan.FromTicks(Math.Min(MaxBreakerCooldown.Ticks,
                FirstBreakerCooldown.Ticks << Math.Min(_trips, 8)));
            _trips++;
            _consecutiveFailures = 0;
            _pausedUntil = _now() + cooldown;
        }
    }

    private void RecordSuccess()
    {
        lock (_breakerGate)
        {
            _consecutiveFailures = 0;
            _trips = 0;
            _pausedUntil = DateTimeOffset.MinValue;
        }
    }

    private static string ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "empty body";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var eProp)
                && eProp.ValueKind == JsonValueKind.String)
            {
                return DiagnosticExport.Redact(eProp.GetString() ?? "error");
            }
        }
        catch (JsonException) { }
        return DiagnosticExport.Redact(body.Length > 200 ? body[..200] : body);
    }

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
