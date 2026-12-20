using System.Text;
using System.Text.Json;
using STS2AIAgent.Llm;

namespace STS2AIAgent.Agent;

/// <summary>Numeric-only, bounded diagnostics for one primary tool-loop request or refusal.</summary>
internal sealed record ContextRequestStats(
    int Round, bool Sent, bool Trimmed, long Window, long OutputReserve, long Margin,
    long State, long Static, long Guidance, long History, long Tools, long Images, long Other,
    int? ActualInput = null, int? ActualOutput = null, int? ActualCache = null,
    int RemovedMessages = 0, long RemovedEstimate = 0)
{
    public long Input => State + Static + Guidance + History + Tools + Images + Other;
}

/// <summary>
/// Local conservative estimates, not a tokenizer: providers tokenize text and images differently.
/// Cached input still occupies the context. Only explicitly tagged history can be removed.
/// </summary>
internal static class ContextBudget
{
    private const int DefaultOutputReserve = 8192;

    public static ContextRequestStats Prepare(List<LlmMessage> messages, IReadOnlyList<LlmTool>? tools,
        int window, int? maxOutput, int round, bool previouslyTrimmed = false, string? thinkingSuffix = null)
    {
        var reserve = maxOutput is > 0 ? maxOutput.Value : DefaultOutputReserve;
        var margin = Math.Max(128L, window / 10L);
        var trimmed = previouslyTrimmed;

        // Pre-compute per-message and tool-schema token estimates once so eviction runs in O(M).
        var totals = new long[6]; // indexed by (int)ContextPart (0..5)
        var messageSizes = new List<long>(messages.Count);
        var messageParts = new List<ContextPart>(messages.Count);
        var messageImages = new List<long>(messages.Count);
        long images = 0;
        long otherBase = 16 + Text(thinkingSuffix);
        foreach (var message in messages)
        {
            var size = 12L + Text(message.Role) + Text(message.Content) + Text(message.ToolCallId) + Text(message.Reasoning);
            if (message.ToolCalls != null)
                foreach (var call in message.ToolCalls)
                    size += 16 + Text(call.Id) + Text(call.Name) + Text(call.ArgumentsJson);
            var imageSize = message.ImageJpeg is { Length: > 0 } jpeg ? 4096L + (jpeg.LongLength + 63) / 64 : 0L;
            var part = message.Role == "tool" || message.ToolCalls is { Count: > 0 }
                ? ContextPart.Tools : message.ContextPart;
            totals[(int)part] += size;
            images += imageSize;
            messageSizes.Add(size);
            messageParts.Add(part);
            messageImages.Add(imageSize);
        }

        long toolSchemas = 0;
        if (tools != null)
            foreach (var schema in tools)
                toolSchemas += 24 + Text(schema.Name) + Text(schema.Description) + Text(JsonSerializer.Serialize(schema.Parameters));
        totals[(int)ContextPart.Tools] += toolSchemas;

        long CurrentInput() => totals[(int)ContextPart.State] + totals[(int)ContextPart.Static]
            + totals[(int)ContextPart.Guidance] + totals[(int)ContextPart.History]
            + totals[(int)ContextPart.Tools] + images + otherBase + totals[(int)ContextPart.Other];

        var removedMessages = 0;
        long removedEstimate = 0;
        while (CurrentInput() + reserve + margin > window)
        {
            // Evict from the tail so per-turn ContextCompaction drops before the once-per-run RunJournalDigest
            // prefix cache entry. Never remove a tool call, tool reply, reasoning echo, current facts or player input.
            var index = messages.FindLastIndex(m => m.ContextPart == ContextPart.History
                && m.Role != "tool" && m.ToolCalls is not { Count: > 0 });
            if (index < 0) break;
            var removedSize = messageSizes[index];
            var removedImage = messageImages[index];
            totals[(int)messageParts[index]] -= removedSize;
            images -= removedImage;
            messages.RemoveAt(index);
            messageSizes.RemoveAt(index);
            messageParts.RemoveAt(index);
            messageImages.RemoveAt(index);
            trimmed = true;
            removedMessages++;
            removedEstimate += removedSize + removedImage;
        }

        return new ContextRequestStats(round, false, trimmed, window, reserve, margin,
            totals[(int)ContextPart.State], totals[(int)ContextPart.Static], totals[(int)ContextPart.Guidance],
            totals[(int)ContextPart.History], totals[(int)ContextPart.Tools], images,
            otherBase + totals[(int)ContextPart.Other],
            RemovedMessages: removedMessages, RemovedEstimate: removedEstimate);
    }

    public static bool Fits(ContextRequestStats stats) =>
        stats.Input + stats.OutputReserve + stats.Margin <= stats.Window;

    // UTF-8 bytes / 2 deliberately errs high for ordinary English and CJK; this is still an estimate.
    private static long Text(string? value) => string.IsNullOrEmpty(value) ? 0 : (Encoding.UTF8.GetByteCount(value) + 1L) / 2;
}

internal sealed class ContextDispatchException(string message, string kind) : Exception(message)
{
    public string Kind { get; } = kind;
}
