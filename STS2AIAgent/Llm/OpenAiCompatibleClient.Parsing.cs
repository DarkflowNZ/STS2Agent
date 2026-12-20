using System.Text.Json;
using STS2AIAgent.Agent;

namespace STS2AIAgent.Llm;

internal sealed partial class OpenAiCompatibleClient
{
    internal static LlmUsage? ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usageElement) || usageElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var prompt = ReadUsageCount(usageElement, "prompt_tokens");
        var completion = ReadUsageCount(usageElement, "completion_tokens");
        var total = ReadUsageCount(usageElement, "total_tokens");

        // Two spellings of the same fact: OpenAI nests it, DeepSeek reports it flat. An
        // explicitly reported zero is data, whereas null or an invalid field remains unknown.
        var cached = usageElement.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object
            ? ReadUsageCount(details, "cached_tokens")
            : null;
        cached ??= ReadUsageCount(usageElement, "prompt_cache_hit_tokens");
        if (prompt == null && completion == null && total == null && cached == null) return null;

        return new LlmUsage
        {
            PromptTokens = prompt ?? 0,
            CompletionTokens = completion ?? 0,
            TotalTokens = total ?? (int)Math.Min(int.MaxValue, (long)(prompt ?? 0) + (completion ?? 0)),
            CachedPromptTokens = Math.Min(cached ?? 0, prompt ?? int.MaxValue),
            PromptTokensReported = prompt.HasValue,
            CompletionTokensReported = completion.HasValue,
            CachedPromptTokensReported = cached.HasValue
        };
    }

    private static int? ReadUsageCount(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out var val) && val >= 0)
        {
            return val;
        }
        return null;
    }

    // FormatError intentionally shows the provider's message, not its entire JSON error. Preserve
    // recognized machine-readable codes separately so a generic message cannot trigger a retry.
    internal static bool HasContextLimitCode(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
                return false;
            foreach (var field in new[] { "code", "type" })
            {
                if (!error.TryGetProperty(field, out var code) || code.ValueKind != JsonValueKind.String) continue;
                var value = code.GetString();
                if (string.Equals(value, "context_length_exceeded", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "context_window_exceeded", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "prompt_too_long", StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (JsonException) { }
        return false;
    }

    private static string FormatError(int statusCode, string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error))
            {
                return $"LLM HTTP {statusCode}: {ReadErrorMessage(error, payload)}";
            }
        }
        catch (JsonException)
        {
        }

        var redacted = DiagnosticExport.Redact(payload);
        var snippet = redacted.Length > 400 ? redacted[..400] + "..." : redacted;
        return $"LLM HTTP {statusCode}: {snippet}";
    }

    internal static int? ReadErrorStatusCode(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object) return null;
        foreach (var key in new[] { "status", "status_code", "code" })
            if (error.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.Number
                && el.TryGetInt32(out var code) && code is >= 400 and <= 599)
                return code;
        return null;
    }

    internal static string ReadErrorMessage(JsonElement error, string fallback)
    {
        var redactedFallback = DiagnosticExport.Redact(fallback);
        var safeFallback = redactedFallback.Length > 400 ? redactedFallback[..400] + "..." : redactedFallback;
        string raw;
        if (error.ValueKind == JsonValueKind.String)
        {
            raw = error.GetString() ?? safeFallback;
        }
        else if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message)
            && message.ValueKind == JsonValueKind.String)
        {
            raw = message.GetString() ?? safeFallback;
        }
        else
        {
            raw = safeFallback;
        }

        return DiagnosticExport.Redact(raw);
    }

    private static string? ReadContent(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content))
        {
            return null;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                {
                    parts.Add(part.GetString() ?? string.Empty);
                }
                else if (part.ValueKind == JsonValueKind.Object
                    && part.TryGetProperty("text", out var text)
                    && text.ValueKind == JsonValueKind.String)
                {
                    parts.Add(text.GetString() ?? string.Empty);
                }
            }

            return string.Join("\n", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        }

        return null;
    }

    internal static string? ReadOptionalString(JsonElement message, string name)
    {
        return message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    internal static string? ReadLooseString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            _ => null
        };
    }

    private static IReadOnlyList<LlmToolCall> ReadToolCalls(JsonElement message)
    {
        if (!message.TryGetProperty("tool_calls", out var toolCalls) || toolCalls.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<LlmToolCall>();
        }

        var result = new List<LlmToolCall>();
        var position = 0;
        foreach (var call in toolCalls.EnumerateArray())
        {
            position++;
            if (call.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            // Compat shims differ: a numeric id, an object-valued arguments, or no id at all. Reading
            // them with GetString() threw an unclassified InvalidOperationException that killed the
            // turn, and a missing id silently dropped the model's act call.
            var id = call.TryGetProperty("id", out var idElement) ? ReadLooseString(idElement) : null;
            var function = call.TryGetProperty("function", out var functionElement) ? functionElement : default;
            var name = function.ValueKind == JsonValueKind.Object && function.TryGetProperty("name", out var nameElement)
                ? ReadLooseString(nameElement)
                : null;
            var args = function.ValueKind == JsonValueKind.Object && function.TryGetProperty("arguments", out var argsElement)
                ? argsElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                    ? argsElement.GetRawText()
                    : ReadLooseString(argsElement)
                : "{}";
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(id))
            {
                id = $"call_{position}";
            }

            result.Add(new LlmToolCall
            {
                Id = id,
                Name = name,
                ArgumentsJson = string.IsNullOrWhiteSpace(args) ? "{}" : args
            });
        }

        return result;
    }
}
