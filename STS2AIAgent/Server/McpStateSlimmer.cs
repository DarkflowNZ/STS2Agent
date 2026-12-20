using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using STS2AIAgent.Agent;

namespace STS2AIAgent.Server;

/// <summary>
/// Slims compact MCP game-state payloads inside a single frame and deduplicates unchanged static
/// run/glossary/guidance blocks across consecutive tool calls in the same MCP session.
/// </summary>
internal static class McpStateSlimmer
{
    internal const DietRules McpDietRules =
        DietRules.All & ~(DietRules.DropCardValueNote | DietRules.SoloDropsRedundantParty | DietRules.RunDynamicNoise);

    internal static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Stateless intra-frame projection for MCP compact state. Preserves <c>card_value_note</c> for
    /// session-level first-frame delivery and leaves raw fallback payloads untouched.
    /// </summary>
    public static string SlimCompactState(string? compactStateJson)
    {
        if (compactStateJson is null) return string.Empty;
        if (string.IsNullOrWhiteSpace(compactStateJson)) return compactStateJson;

        try
        {
            var parsed = JsonNode.Parse(compactStateJson);
            if (parsed is not JsonObject obj || IsRawFallback(obj)) return compactStateJson;
            PromptStateDiet.ApplyInPlace(obj, McpDietRules);
            return obj.ToJsonString(CompactJson);
        }
        catch (JsonException)
        {
            return compactStateJson;
        }
    }

    internal static bool SlimStateObjectInPlace(JsonObject? state)
    {
        if (state is null || IsRawFallback(state)) return false;
        PromptStateDiet.ApplyInPlace(state, McpDietRules);
        return true;
    }

    internal static bool IsRawFallback(JsonObject state) =>
        (state["compact_agent_view"] is JsonValue marker && marker.GetValueKind() == JsonValueKind.False)
        || state.ContainsKey("mod_version");

    internal static string HashNode(JsonNode? node)
    {
        var text = node?.ToJsonString(CompactJson) ?? "null";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes);
    }
}

/// <summary>
/// Bounded per-session tracker that replaces unchanged <c>run.deck</c>, <c>run.relic_descriptions</c>,
/// <c>run.ascension_effects</c>, already-sent <c>glossary</c> definitions, <c>combat.card_value_note</c>,
/// and repeated <c>decide()</c> <c>scene_guidance</c> blocks with lightweight markers.
/// </summary>
internal sealed class McpSessionDedup
{
    private const string DefaultSessionKey = "__default__";
    private const string FallbackActiveRunScope = "__active_run__";
    private const int MaxSessions = 16;

    private readonly object _gate = new();
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _lru = new();

    public void ResetSession(string? sessionId)
    {
        lock (_gate)
        {
            var key = NormalizeKey(sessionId);
            if (_sessions.Remove(key))
            {
                _lru.Remove(key);
            }
        }
    }

    public void ResetAll()
    {
        lock (_gate)
        {
            _sessions.Clear();
            _lru.Clear();
        }
    }

    public string ApplyToStateJson(string? sessionId, string? compactStateJson, bool fullState = false)
    {
        if (compactStateJson is null) return string.Empty;
        if (string.IsNullOrWhiteSpace(compactStateJson)) return compactStateJson;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(compactStateJson);
        }
        catch (JsonException)
        {
            return compactStateJson;
        }

        if (root is not JsonObject stateObj || !McpStateSlimmer.SlimStateObjectInPlace(stateObj))
        {
            return compactStateJson;
        }

        var prepared = PrepareStateHashes(stateObj);
        lock (_gate)
        {
            var session = GetOrCreateSession(sessionId);
            DedupStateInPlace(session, stateObj, prepared, fullState);
        }

        return stateObj.ToJsonString(McpStateSlimmer.CompactJson);
    }

    public string ApplyToWaitResultJson(string? sessionId, string waitResultJson, bool rawState)
    {
        if (rawState || string.IsNullOrWhiteSpace(waitResultJson)) return waitResultJson;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(waitResultJson);
        }
        catch (JsonException)
        {
            return waitResultJson;
        }

        if (root is not JsonObject obj || obj["state"] is not JsonObject stateObj)
        {
            return waitResultJson;
        }

        if (!McpStateSlimmer.SlimStateObjectInPlace(stateObj))
        {
            return waitResultJson;
        }

        var prepared = PrepareStateHashes(stateObj);
        lock (_gate)
        {
            var session = GetOrCreateSession(sessionId);
            DedupStateInPlace(session, stateObj, prepared, fullState: false);
        }

        return obj.ToJsonString(McpStateSlimmer.CompactJson);
    }

    public string ApplyToActResultJson(string? sessionId, string actResultJson, bool rawState)
    {
        if (rawState || string.IsNullOrWhiteSpace(actResultJson)) return actResultJson;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(actResultJson);
        }
        catch (JsonException)
        {
            return actResultJson;
        }

        if (root is not JsonObject obj)
        {
            return actResultJson;
        }

        var hasError = obj.ContainsKey("error");
        if (hasError && obj["reconciliation"] is not JsonObject && obj["plan"] is not JsonObject)
        {
            return actResultJson;
        }

        var pending = new List<(JsonObject State, PreparedStateHashes Hashes)>();
        var mutated = false;
        if (!hasError && obj["plan"] is JsonObject)
        {
            if (obj["final_state"] is JsonObject finalState && McpStateSlimmer.SlimStateObjectInPlace(finalState))
            {
                pending.Add((finalState, PrepareStateHashes(finalState)));
                obj.Remove("state");
                mutated = true;
            }
            else if (obj["state"] is JsonObject singlePlanState && McpStateSlimmer.SlimStateObjectInPlace(singlePlanState))
            {
                pending.Add((singlePlanState, PrepareStateHashes(singlePlanState)));
                mutated = true;
            }
        }
        else if (!hasError && obj["state"] is JsonObject stateObj && McpStateSlimmer.SlimStateObjectInPlace(stateObj))
        {
            pending.Add((stateObj, PrepareStateHashes(stateObj)));
            if (obj["previous"] is JsonObject previous) previous.Remove("state");
            mutated = true;
        }

        if (obj["reconciliation"] is JsonObject recon && recon["state"] is JsonObject reconState && McpStateSlimmer.SlimStateObjectInPlace(reconState))
        {
            pending.Add((reconState, PrepareStateHashes(reconState)));
            mutated = true;
        }

        if (obj["plan"] is JsonObject planObj && planObj["steps"] is JsonArray steps)
        {
            foreach (var stepNode in steps)
            {
                if (stepNode is JsonObject stepObj
                    && stepObj["reconciliation"] is JsonObject stepRecon
                    && stepRecon["state"] is JsonObject stepReconState
                    && McpStateSlimmer.SlimStateObjectInPlace(stepReconState))
                {
                    pending.Add((stepReconState, PrepareStateHashes(stepReconState)));
                    mutated = true;
                }
            }
        }

        if (pending.Count > 0)
        {
            lock (_gate)
            {
                var session = GetOrCreateSession(sessionId);
                foreach (var (target, hashes) in pending)
                {
                    DedupStateInPlace(session, target, hashes, fullState: false);
                }
            }
        }

        return hasError && !mutated ? actResultJson : obj.ToJsonString(McpStateSlimmer.CompactJson);
    }

    public string ApplyToDecideResultJson(string? sessionId, string decideResultJson)
    {
        if (string.IsNullOrWhiteSpace(decideResultJson)) return decideResultJson;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(decideResultJson);
        }
        catch (JsonException)
        {
            return decideResultJson;
        }

        if (root is not JsonObject obj) return decideResultJson;

        JsonObject? slimState = null;
        PreparedStateHashes? preparedState = null;
        if (obj["state"] is JsonObject stateObj && McpStateSlimmer.SlimStateObjectInPlace(stateObj))
        {
            slimState = stateObj;
            preparedState = PrepareStateHashes(stateObj);
        }

        JsonObject? guidance = obj["scene_guidance"] as JsonObject;
        string? guidanceHash = guidance is not null ? McpStateSlimmer.HashNode(guidance) : null;

        lock (_gate)
        {
            var session = GetOrCreateSession(sessionId);
            if (slimState is not null && preparedState is { } prepared)
            {
                DedupStateInPlace(session, slimState, prepared, fullState: false);
            }

            if (guidance is not null && guidanceHash is not null)
            {
                if (string.Equals(session.LastGuidanceHash, guidanceHash, StringComparison.Ordinal))
                {
                    obj["scene_guidance"] = new JsonObject
                    {
                        ["screen"] = guidance["screen"]?.DeepClone(),
                        ["scene"] = guidance["scene"]?.DeepClone(),
                        ["guidance_unchanged"] = true,
                    };
                }
                else
                {
                    session.LastGuidanceHash = guidanceHash;
                }
            }
        }

        return obj.ToJsonString(McpStateSlimmer.CompactJson);
    }

    private readonly record struct PreparedStateHashes(
        string? RunScope,
        string? DeckHash,
        int DeckGroups,
        string? RelicDescHash,
        string? AscensionHash,
        List<(string Term, string DefText)>? GlossaryEntries);

    private static PreparedStateHashes PrepareStateHashes(JsonObject state)
    {
        var runScope = ReadRunScope(state);
        if (runScope is null) return default;

        string? deckHash = null;
        var deckGroups = 0;
        string? relicHash = null;
        string? ascHash = null;
        if (state["run"] is JsonObject run)
        {
            if (run["deck"] is JsonArray deck && deck.Count > 0)
            {
                deckHash = McpStateSlimmer.HashNode(deck);
                deckGroups = deck.Count;
            }

            if (run["relic_descriptions"] is JsonArray relicDescriptions && relicDescriptions.Count > 0)
            {
                var composite = new JsonArray(
                    run["relics"]?.DeepClone(),
                    run["relic_ids"]?.DeepClone(),
                    relicDescriptions.DeepClone());
                relicHash = McpStateSlimmer.HashNode(composite);
            }

            if (run["ascension_effects"] is JsonArray ascensionEffects && ascensionEffects.Count > 0)
            {
                ascHash = McpStateSlimmer.HashNode(ascensionEffects);
            }
        }

        List<(string Term, string DefText)>? glossaryEntries = null;
        if (state["glossary"] is JsonObject glossary && glossary.Count > 0)
        {
            glossaryEntries = new List<(string, string)>(glossary.Count);
            foreach (var (term, defNode) in glossary)
            {
                glossaryEntries.Add((term, defNode?.ToJsonString(McpStateSlimmer.CompactJson) ?? "null"));
            }
        }

        return new PreparedStateHashes(runScope, deckHash, deckGroups, relicHash, ascHash, glossaryEntries);
    }

    private static void DedupStateInPlace(SessionState session, JsonObject state, PreparedStateHashes hashes, bool fullState)
    {
        var runScope = hashes.RunScope;
        if (runScope is null)
        {
            session.ResetRun();
            if (fullState) session.LastGuidanceHash = null;
            return;
        }

        if (fullState || !string.Equals(session.LastRunScope, runScope, StringComparison.Ordinal))
        {
            session.ResetRun();
            session.LastRunScope = runScope;
            if (fullState) session.LastGuidanceHash = null;
        }

        if (state["run"] is JsonObject run)
        {
            if (hashes.DeckHash is { } deckHash)
            {
                if (!fullState && string.Equals(session.DeckHash, deckHash, StringComparison.Ordinal))
                {
                    run.Remove("deck");
                    run["deck_unchanged"] = true;
                    run["deck_groups"] = hashes.DeckGroups;
                }
                else
                {
                    session.DeckHash = deckHash;
                }
            }
            else if (run.ContainsKey("deck"))
            {
                session.DeckHash = null;
            }

            if (hashes.RelicDescHash is { } relicHash)
            {
                if (!fullState && string.Equals(session.RelicDescHash, relicHash, StringComparison.Ordinal))
                {
                    run.Remove("relic_descriptions");
                    run["relic_descriptions_unchanged"] = true;
                }
                else
                {
                    session.RelicDescHash = relicHash;
                }
            }
            else if (run.ContainsKey("relic_descriptions"))
            {
                session.RelicDescHash = null;
            }

            if (hashes.AscensionHash is { } ascHash)
            {
                if (!fullState && string.Equals(session.AscensionHash, ascHash, StringComparison.Ordinal))
                {
                    run.Remove("ascension_effects");
                    run["ascension_effects_unchanged"] = true;
                }
                else
                {
                    session.AscensionHash = ascHash;
                }
            }
            else if (run.ContainsKey("ascension_effects"))
            {
                session.AscensionHash = null;
            }
        }

        if (state["combat"] is JsonObject combat
            && combat["card_value_note"] is JsonValue noteValue
            && noteValue.GetValueKind() == JsonValueKind.String
            && !string.IsNullOrEmpty(noteValue.GetValue<string>()))
        {
            if (!fullState && session.CardValueNoteSent)
            {
                combat.Remove("card_value_note");
            }
            else
            {
                session.CardValueNoteSent = true;
            }
        }

        if (state["glossary"] is JsonObject glossary)
        {
            if (hashes.GlossaryEntries is null || hashes.GlossaryEntries.Count == 0)
            {
                session.Glossary.Clear();
            }
            else
            {
                var toRemove = new List<string>();
                foreach (var (term, defText) in hashes.GlossaryEntries)
                {
                    if (!fullState
                        && session.Glossary.TryGetValue(term, out var previousDef)
                        && string.Equals(previousDef, defText, StringComparison.Ordinal))
                    {
                        toRemove.Add(term);
                    }
                    else
                    {
                        session.Glossary[term] = defText;
                    }
                }

                if (toRemove.Count > 0)
                {
                    foreach (var term in toRemove)
                    {
                        glossary.Remove(term);
                    }

                    if (glossary.Count == 0)
                    {
                        state.Remove("glossary");
                        state["glossary_unchanged"] = true;
                    }
                    else
                    {
                        state["glossary_delta"] = true;
                    }
                }
            }
        }
    }

    private static string? ReadRunScope(JsonObject state)
    {
        if (state["run_id"] is JsonValue idVal && idVal.GetValueKind() == JsonValueKind.String)
        {
            var id = idVal.GetValue<string>().Trim();
            if (id.Length > 0 && !string.Equals(id, "run_unknown", StringComparison.Ordinal))
            {
                return id;
            }
        }

        if (state["run"] is JsonObject)
        {
            return FallbackActiveRunScope;
        }

        if (state["combat"] is JsonObject || state["glossary"] is JsonObject { Count: > 0 })
        {
            return FallbackActiveRunScope;
        }

        return null;
    }

    private static string NormalizeKey(string? sessionId) =>
        string.IsNullOrWhiteSpace(sessionId) ? DefaultSessionKey : sessionId.Trim();

    private SessionState GetOrCreateSession(string? sessionId)
    {
        var key = NormalizeKey(sessionId);
        if (_sessions.TryGetValue(key, out var existing))
        {
            _lru.Remove(key);
            _lru.AddLast(key);
            return existing;
        }

        while (_sessions.Count >= MaxSessions && _lru.First is { } oldest)
        {
            _sessions.Remove(oldest.Value);
            _lru.RemoveFirst();
        }

        var created = new SessionState();
        _sessions[key] = created;
        _lru.AddLast(key);
        return created;
    }

    private sealed class SessionState
    {
        public string? LastRunScope { get; set; }
        public string? DeckHash { get; set; }
        public string? RelicDescHash { get; set; }
        public string? AscensionHash { get; set; }
        public bool CardValueNoteSent { get; set; }
        public Dictionary<string, string> Glossary { get; } = new(StringComparer.Ordinal);
        public string? LastGuidanceHash { get; set; }

        public void ResetRun()
        {
            LastRunScope = null;
            DeckHash = null;
            RelicDescHash = null;
            AscensionHash = null;
            CardValueNoteSent = false;
            Glossary.Clear();
        }
    }
}
