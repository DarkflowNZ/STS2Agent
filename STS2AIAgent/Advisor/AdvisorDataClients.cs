using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace STS2AIAgent.Advisor;

// Adapted from STS2BuildAdvisor (MIT License).
// All HTTP clients are English-only (lang=eng), disk-cached, Godot-free, and gated by IAdvisorHost.
internal static class AdvisorIo
{
    internal const int MaxResponseBytes = 4 * 1024 * 1024;
    internal const int MaxPickCoachUrlLength = 2_000;

    internal static HttpClient CreateHttpClient(TimeSpan timeout) => new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = timeout,
        MaxResponseContentBufferSize = MaxResponseBytes
    };

    internal static async Task<string> ReadBoundedStringAsync(HttpClient http, string url, CancellationToken token)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } len && len > MaxResponseBytes)
        {
            throw new InvalidDataException($"Advisor response exceeded {MaxResponseBytes} bytes.");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, token)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new InvalidDataException($"Advisor response exceeded {MaxResponseBytes} bytes.");
            }
            buffer.Write(chunk, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    internal static async Task WriteCacheAtomicallyAsync(string disk, string content, CancellationToken token)
    {
        var dir = Path.GetDirectoryName(disk);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = disk + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, content, token);
            File.Move(tmp, disk, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tmp);
            throw;
        }
    }

    internal static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }
}

internal static class StatsVersion
{
    internal const int MinimumRuns = 20_000;
    internal const int OlderFallbacks = 1;

    private static readonly HttpClient Http = AdvisorIo.CreateHttpClient(TimeSpan.FromSeconds(20));
    private static readonly object StateGate = new();
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Task<string?>? _resolving;
    private static string? _resolvedForVersion;
    private static string? _inUse;

    internal static string? InUse
    {
        get => Volatile.Read(ref _inUse);
        private set => Volatile.Write(ref _inUse, value);
    }

    internal static (int Major, int Minor, int Patch)? Parse(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var text = version.Trim().TrimStart('v', 'V');
        if (text.Contains('-')) return null;
        var parts = text.Split('.');
        if (parts.Length != 3) return null;
        return int.TryParse(parts[0], out var a) && int.TryParse(parts[1], out var b) && int.TryParse(parts[2], out var c)
            ? (a, b, c)
            : null;
    }

    internal static IReadOnlyList<string> Candidates(string? game, IEnumerable<string> statVersions)
    {
        if (Parse(game) is not { } played) return [];
        var known = statVersions.Select(v => (Text: v, Parsed: Parse(v))).Where(x => x.Parsed is not null)
            .Select(x => (x.Text, Version: x.Parsed!.Value)).Distinct().ToArray();
        var same = known.Where(x => x.Version.Major == played.Major && x.Version.Minor == played.Minor && x.Version.Patch <= played.Patch)
            .OrderByDescending(x => x.Version.Patch).Select(x => x.Text);
        var older = known.Where(x => x.Version.Major < played.Major || (x.Version.Major == played.Major && x.Version.Minor < played.Minor))
            .OrderByDescending(x => x.Version).Take(OlderFallbacks).Select(x => x.Text);
        return same.Concat(older).ToArray();
    }

    internal static string Apply(string bracket, string? version) => version is null ? bracket : bracket switch
    {
        "all" => version,
        "a10" => "a10:" + version,
        _ => bracket
    };

    internal static string Apply(string bracket) => Apply(bracket, InUse);

    internal static bool IsUsable(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (!root.TryGetProperty("data_through", out var through) || through.ValueKind != JsonValueKind.String) return false;
        if (!root.TryGetProperty("total_runs", out var runs) || !runs.TryGetInt32(out var total) || total < MinimumRuns) return false;
        if (!root.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) return false;
        return rows.EnumerateArray().Any(row => row.TryGetProperty("lift_n", out var n) && n.TryGetInt32(out var count) && count > 0);
    }

    internal static IReadOnlyList<string> StatVersions(JsonElement root) =>
        root.TryGetProperty("stat_versions", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : [];

    internal static async Task<string?> ResolveAsync(TimeSpan wait)
    {
        var gameVersion = AdvisorHost.Current.GameVersion;
        if (string.IsNullOrWhiteSpace(gameVersion)) return null;
        Task<string?>? task;
        lock (StateGate)
        {
            if (!string.Equals(_resolvedForVersion, gameVersion, StringComparison.Ordinal))
            {
                _resolvedForVersion = gameVersion;
                _resolving = ResolveCoreAsync(gameVersion);
            }
            task = _resolving;
        }
        if (task is null) return null;
        var finished = await Task.WhenAny(task, Task.Delay(wait));
        return finished == task ? await task : InUse;
    }

    private static async Task<string?> ResolveCoreAsync(string gameVersion)
    {
        await Gate.WaitAsync();
        try
        {
            var disk = AdvisorHost.CachePath($"stats-version-{gameVersion}.txt");
            if (File.Exists(disk) && (!AdvisorHost.Current.OnlineStatsEnabled || DateTime.UtcNow - File.GetLastWriteTimeUtc(disk) < TimeSpan.FromHours(24)))
            {
                try
                {
                    var saved = (await File.ReadAllTextAsync(disk)).Trim();
                    return InUse = saved.Length == 0 ? null : saved;
                }
                catch
                {
                    AdvisorIo.TryDeleteFile(disk);
                }
            }
            AdvisorHost.ThrowIfOffline();
            var versionsJson = await AdvisorIo.ReadBoundedStringAsync(Http, "https://spire-codex.com/api/runs/versions", CancellationToken.None);
            var candidates = await Task.Run(() =>
            {
                using var document = JsonDocument.Parse(versionsJson);
                return Candidates(gameVersion, StatVersions(document.RootElement));
            });
            string? chosen = null;
            foreach (var candidate in candidates)
            {
                var json = await AdvisorIo.ReadBoundedStringAsync(Http, $"https://spire-codex.com/api/runs/metrics/relics?bracket={Uri.EscapeDataString(Apply("a10", candidate))}", CancellationToken.None);
                var usable = await Task.Run(() => { using var document = JsonDocument.Parse(json); return IsUsable(document.RootElement); });
                if (usable) { chosen = candidate; break; }
            }
            await AdvisorIo.WriteCacheAtomicallyAsync(disk, chosen ?? "", CancellationToken.None);
            return InUse = chosen;
        }
        catch (Exception ex)
        {
            AdvisorHost.Current.Log("StatsVersion resolve failed: " + ex.Message);
            return InUse = null;
        }
        finally { Gate.Release(); }
    }
}

internal sealed class SpireCodexMetricsClient
{
    private static readonly HttpClient Http = AdvisorIo.CreateHttpClient(TimeSpan.FromSeconds(30));
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (DateTimeOffset Until, IReadOnlyDictionary<string, EntityMetric> Data)> Cache = new(StringComparer.OrdinalIgnoreCase);

    internal const int CharacterMinimumSamples = 200;
    internal const decimal CharacterMinimumShare = .10m;

    public IReadOnlyDictionary<string, EntityMetric>? TryGetImmediate(string entityType, string bracket, string? character)
    {
        var versioned = StatsVersion.Apply(bracket);
        var charKey = string.IsNullOrWhiteSpace(character) ? null : AdvisorIds.NormalizeCharacter(character);
        lock (Cache)
        {
            var keys = new[] { versioned, bracket, "all" }.Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var b in keys)
            {
                var globalKey = entityType + ":" + b;
                if (!Cache.TryGetValue(globalKey, out var global)) continue;
                if (charKey is not null && Cache.TryGetValue(globalKey + ":" + charKey, out var specific))
                {
                    return Merge(global.Data, specific.Data);
                }
                return global.Data;
            }
        }
        return null;
    }

    public async Task<IReadOnlyDictionary<string, EntityMetric>> GetMetricsAsync(string entityType, string bracket, string? character, CancellationToken cancellationToken = default)
    {
        var (global, used) = await GetGlobalAsync(entityType, bracket, cancellationToken);
        if (string.IsNullOrWhiteSpace(character)) return global;
        var normChar = AdvisorIds.NormalizeCharacter(character);
        IReadOnlyDictionary<string, EntityMetric> specific;
        try { specific = await FetchAsync(entityType, global.Count > 0 && used != "all" ? used : "all", normChar, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AdvisorHost.Current.Log($"Metrics for {entityType}/{normChar} unavailable ({ex.Message}); using global.");
            return global;
        }
        return Merge(global, specific);
    }

    internal static IReadOnlyDictionary<string, EntityMetric> Merge(IReadOnlyDictionary<string, EntityMetric> global, IReadOnlyDictionary<string, EntityMetric> specific)
    {
        var merged = new Dictionary<string, EntityMetric>(global, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, metric) in specific)
        {
            var samples = Math.Max(metric.Samples, metric.LiftSamples);
            if (!global.TryGetValue(key, out var all)) { merged[key] = metric; continue; }
            var globalSamples = Math.Max(all.Samples, all.LiftSamples);
            if (samples >= CharacterMinimumSamples && (globalSamples == 0 || (decimal)samples / globalSamples >= CharacterMinimumShare))
            {
                merged[key] = metric;
            }
        }
        return merged;
    }

    private async Task<(IReadOnlyDictionary<string, EntityMetric> Data, string Used)> GetGlobalAsync(string entityType, string bracket, CancellationToken cancellationToken)
    {
        var versioned = StatsVersion.Apply(bracket, await StatsVersion.ResolveAsync(TimeSpan.FromSeconds(5)));
        if (versioned != bracket)
        {
            try { return (await FetchAsync(entityType, versioned, null, cancellationToken), versioned); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { AdvisorHost.Current.Log($"Version slice {versioned} unavailable ({ex.Message}); falling back to {bracket}."); }
        }
        try { return (await FetchAsync(entityType, bracket, null, cancellationToken), bracket); }
        catch (HttpRequestException ex) when (bracket != "all" && ex.StatusCode == HttpStatusCode.BadRequest)
        {
            return (await FetchAsync(entityType, "all", null, cancellationToken), "all");
        }
    }

    private async Task<IReadOnlyDictionary<string, EntityMetric>> FetchAsync(string entityType, string bracket, string? character, CancellationToken cancellationToken)
    {
        var cacheKey = entityType + ":" + bracket + (character is null ? "" : ":" + character);
        lock (Cache) if (Cache.TryGetValue(cacheKey, out var cached) && cached.Until > DateTimeOffset.UtcNow) return cached.Data;
        var gate = Gates.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            lock (Cache) if (Cache.TryGetValue(cacheKey, out var cached) && cached.Until > DateTimeOffset.UtcNow) return cached.Data;
            var disk = AdvisorHost.CachePath("metrics-" + cacheKey.Replace(':', '_').Replace('/', '_') + ".json");
            if (File.Exists(disk) && (!AdvisorHost.Current.OnlineStatsEnabled || DateTime.UtcNow - File.GetLastWriteTimeUtc(disk) < TimeSpan.FromMinutes(30)))
            {
                try
                {
                    var saved = await File.ReadAllTextAsync(disk, cancellationToken);
                    var fromDisk = await Task.Run(() => ParseJson(saved, entityType), cancellationToken);
                    if (fromDisk.Count > 0) { lock (Cache) Cache[cacheKey] = (DateTimeOffset.UtcNow.AddMinutes(30), fromDisk); return fromDisk; }
                }
                catch (JsonException)
                {
                    AdvisorIo.TryDeleteFile(disk);
                }
            }
            try
            {
                AdvisorHost.ThrowIfOffline();
                var url = $"https://spire-codex.com/api/runs/metrics/{entityType}?bracket={Uri.EscapeDataString(bracket)}" +
                          (character is null ? "" : "&character=" + Uri.EscapeDataString(character));
                var json = await AdvisorIo.ReadBoundedStringAsync(Http, url, cancellationToken);
                var data = await Task.Run(() => ParseJson(json, entityType), cancellationToken);
                if (data.Count == 0) throw new InvalidDataException($"Spire Codex returned no {entityType} metrics.");
                await AdvisorIo.WriteCacheAtomicallyAsync(disk, json, cancellationToken);
                lock (Cache) Cache[cacheKey] = (DateTimeOffset.UtcNow.AddMinutes(15), data);
                return data;
            }
            catch when (!cancellationToken.IsCancellationRequested && File.Exists(disk))
            {
                try
                {
                    var staleJson = await File.ReadAllTextAsync(disk, cancellationToken);
                    var stale = await Task.Run(() => ParseJson(staleJson, entityType), cancellationToken);
                    if (stale.Count == 0) throw new InvalidDataException("Stale metrics cache empty.");
                    lock (Cache) Cache[cacheKey] = (DateTimeOffset.UtcNow.AddMinutes(10), stale);
                    return stale;
                }
                catch (JsonException)
                {
                    AdvisorIo.TryDeleteFile(disk);
                    throw;
                }
            }
        }
        finally { gate.Release(); }
    }

    private static Dictionary<string, EntityMetric> ParseJson(string json, string entityType)
    {
        using var document = JsonDocument.Parse(json);
        return ParseMetrics(document.RootElement, entityType);
    }

    internal static Dictionary<string, EntityMetric> ParseMetrics(JsonElement root, string entityType)
    {
        var result = new Dictionary<string, EntityMetric>(StringComparer.OrdinalIgnoreCase);
        var rows = Rows(root).ToArray();
        var pickPercent = UsesPercent(rows, "pick_rate", "take_rate");
        var winPercent = UsesPercent(rows, "win_rate", "winrate");
        var actPercent = UsesPercentArray(rows, "pick_rate_by_act") ?? pickPercent;
        var usePercent = UsesPercent(rows, "use_rate");
        foreach (var row in rows)
        {
            if (row.TryGetProperty("upgraded", out var upgraded) && upgraded.ValueKind is JsonValueKind.True) continue;
            var id = Text(row, $"{entityType.TrimEnd('s')}_id", "entity_id", "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var picks = (int)Number(row, "samples", "picks", "pick_count");
            var offered = (int)Number(row, "offered");
            var picked = (int)Number(row, "picked");
            result[AdvisorIds.NormalizeId(id)] = new EntityMetric(
                id,
                Text(row, "name", $"{entityType.TrimEnd('s')}_name") ?? id,
                RatioOrNull(row, pickPercent, "pick_rate", "take_rate"),
                Ratio(Number(row, "win_rate", "winrate"), winPercent),
                picks > 0 ? picks : Math.Max(picked, offered),
                NullableNumber(row, "score", "codex_score"),
                Text(row, "tier"),
                NullableNumber(row, "elo", "codex_elo"),
                offered,
                picked,
                DecimalArray(row, "pick_rate_by_act", actPercent),
                NullableNumber(row, "lift"),
                (int)Number(row, "lift_n"),
                RatioOrNull(row, usePercent, "use_rate"));
        }
        return result;
    }

    private static IEnumerable<JsonElement> Rows(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root.EnumerateArray().ToArray();
        if (root.ValueKind != JsonValueKind.Object) return [];
        foreach (var key in new[] { "rows", "data", "items", "metrics", "results" })
        {
            if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().ToArray();
        }
        return root.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Object).Select(p => p.Value).ToArray();
    }

    private static string? Text(JsonElement row, params string[] keys)
    {
        foreach (var key in keys) if (row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String) return value.GetString();
        return null;
    }

    private static decimal Number(JsonElement row, params string[] keys)
    {
        foreach (var key in keys) if (row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        return 0;
    }

    private static decimal? RatioOrNull(JsonElement row, bool percent, params string[] keys)
    {
        foreach (var key in keys) if (row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return Ratio(number, percent);
        return null;
    }

    private static bool UsesPercent(IEnumerable<JsonElement> rows, params string[] keys) =>
        rows.Any(row => keys.Any(key => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                                        value.TryGetDecimal(out var number) && number > 1m));

    private static bool? UsesPercentArray(IEnumerable<JsonElement> rows, string key)
    {
        var values = rows.Where(row => row.TryGetProperty(key, out var array) && array.ValueKind == JsonValueKind.Array)
            .SelectMany(row => row.GetProperty(key).EnumerateArray())
            .Where(item => item.ValueKind == JsonValueKind.Number && item.TryGetDecimal(out _))
            .Select(item => item.GetDecimal()).ToArray();
        return values.Length == 0 ? null : values.Any(x => x > 1m);
    }

    private static decimal? NullableNumber(JsonElement row, params string[] keys)
    {
        foreach (var key in keys) if (row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        return null;
    }

    private static IReadOnlyList<decimal?>? DecimalArray(JsonElement row, string key, bool percent)
    {
        if (!row.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Array) return null;
        return value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.Number && item.TryGetDecimal(out var number) ? (decimal?)Ratio(number, percent) : null).ToArray();
    }

    private static decimal Ratio(decimal value, bool percent) => percent ? value / 100m : value;
}

internal sealed class CardCatalogClient
{
    private sealed record CardCatalogEntry(IReadOnlyDictionary<string, CardDefinition> Data, DateTimeOffset Until);
    private static readonly HttpClient Http = AdvisorIo.CreateHttpClient(TimeSpan.FromSeconds(20));
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static CardCatalogEntry? _entry;
    private static readonly TimeSpan DiskLifetime = TimeSpan.FromHours(24);

    public IReadOnlyDictionary<string, CardDefinition> TryGetImmediate() =>
        Volatile.Read(ref _entry)?.Data ?? new Dictionary<string, CardDefinition>(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyDictionary<string, CardDefinition>> GetAsync(CancellationToken token = default)
    {
        var snap = Volatile.Read(ref _entry);
        if (snap is { Data.Count: > 0 } && snap.Until > DateTimeOffset.UtcNow) return snap.Data;
        await Gate.WaitAsync(token);
        try
        {
            snap = Volatile.Read(ref _entry);
            if (snap is { Data.Count: > 0 } && snap.Until > DateTimeOffset.UtcNow) return snap.Data;
            var disk = AdvisorHost.CachePath("cards-eng-v1.json");
            if (File.Exists(disk) && (!AdvisorHost.Current.OnlineStatsEnabled || DateTime.UtcNow - File.GetLastWriteTimeUtc(disk) < DiskLifetime))
            {
                try
                {
                    var saved = await File.ReadAllTextAsync(disk, token);
                    var data = await Task.Run(() => Parse(saved), token);
                    if (data.Count > 0) { Volatile.Write(ref _entry, new CardCatalogEntry(data, DateTimeOffset.UtcNow.Add(DiskLifetime))); return data; }
                }
                catch (JsonException)
                {
                    AdvisorIo.TryDeleteFile(disk);
                }
            }
            try
            {
                AdvisorHost.ThrowIfOffline();
                var json = await AdvisorIo.ReadBoundedStringAsync(Http, "https://spire-codex.com/api/cards?lang=eng", token);
                var data = await Task.Run(() => Parse(json), token);
                if (data.Count == 0) throw new InvalidDataException("Spire Codex returned an empty card catalog.");
                await AdvisorIo.WriteCacheAtomicallyAsync(disk, json, token);
                Volatile.Write(ref _entry, new CardCatalogEntry(data, DateTimeOffset.UtcNow.Add(DiskLifetime)));
                return data;
            }
            catch when (!token.IsCancellationRequested && File.Exists(disk))
            {
                try
                {
                    var saved = await File.ReadAllTextAsync(disk, token);
                    var data = await Task.Run(() => Parse(saved), token);
                    if (data.Count == 0) throw new InvalidDataException("Card catalog cache empty.");
                    Volatile.Write(ref _entry, new CardCatalogEntry(data, DateTimeOffset.UtcNow.AddHours(1)));
                    return data;
                }
                catch (JsonException)
                {
                    AdvisorIo.TryDeleteFile(disk);
                    throw;
                }
            }
        }
        finally { Gate.Release(); }
    }

    internal static IReadOnlyDictionary<string, CardDefinition> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var map = new Dictionary<string, CardDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Rows(doc.RootElement))
        {
            var id = Text(row, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddTags(row, "tags", tags);
            AddTags(row, "keywords_key", tags);
            var description = Text(row, "description", "description_raw") ?? "";
            var definition = new CardDefinition(
                id,
                Text(row, "name") ?? id,
                Text(row, "color") ?? "",
                Text(row, "type_key", "type") ?? "",
                Number(row, "cost"),
                Number(row, "damage"),
                Number(row, "block"),
                Number(row, "cards_draw"),
                Number(row, "energy_gain"),
                Text(row, "rarity_key", "rarity") ?? "",
                description,
                tags,
                CardUpgrades.Parse(row),
                Text(row, "target") ?? "",
                row.TryGetProperty("multiplayer_only", out var mp) && mp.ValueKind == JsonValueKind.True,
                Signals(row));
            map[AdvisorIds.NormalizeId(id)] = definition;
            map[AdvisorIds.NormalizeId(definition.Name)] = definition;
        }
        return map;
    }

    internal static string Signals(JsonElement row)
    {
        var parts = new List<string>();
        if (row.TryGetProperty("vars", out var vars) && vars.ValueKind == JsonValueKind.Object)
            parts.AddRange(vars.EnumerateObject().Select(x => x.Name));
        if (row.TryGetProperty("powers_applied", out var powers) && powers.ValueKind == JsonValueKind.Array)
            foreach (var power in powers.EnumerateArray())
                if (power.ValueKind == JsonValueKind.Object && Text(power, "power_key") is { } key) parts.Add(key);
        if (row.TryGetProperty("keywords_key", out var keywords) && keywords.ValueKind == JsonValueKind.Array)
            parts.AddRange(keywords.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? ""));
        if (row.TryGetProperty("spawns_cards", out var spawns) && spawns.ValueKind == JsonValueKind.Array)
            parts.AddRange(spawns.EnumerateArray().Select(x =>
                x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" :
                x.ValueKind == JsonValueKind.Object && Text(x, "id") is { } id ? id : ""));
        return string.Join(" ", parts.Where(x => x.Length > 0)).ToUpperInvariant();
    }

    private static IEnumerable<JsonElement> Rows(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root.EnumerateArray().ToArray();
        foreach (var key in new[] { "rows", "data", "items" })
            if (root.TryGetProperty(key, out var rows) && rows.ValueKind == JsonValueKind.Array) return rows.EnumerateArray().ToArray();
        return [];
    }

    private static string? Text(JsonElement row, params string[] names)
    {
        foreach (var name in names) if (row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String) return value.GetString();
        return null;
    }

    private static int Number(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;

    private static void AddTags(JsonElement row, string name, ISet<string> target)
    {
        if (!row.TryGetProperty(name, out var value)) return;
        if (value.ValueKind == JsonValueKind.String) target.Add(value.GetString() ?? "");
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var tag in value.EnumerateArray()) if (tag.ValueKind == JsonValueKind.String) target.Add(tag.GetString() ?? "");
    }
}

internal sealed class NameCatalogClient(string entity)
{
    private static readonly HttpClient Http = AdvisorIo.CreateHttpClient(TimeSpan.FromSeconds(12));
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Caches = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, string> TryGetImmediate() =>
        Caches.TryGetValue(entity, out var cached) ? cached : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken token = default)
    {
        if (Caches.TryGetValue(entity, out var cached) && cached.Count > 0) return cached;
        var gate = Gates.GetOrAdd(entity, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try
        {
            if (Caches.TryGetValue(entity, out cached) && cached.Count > 0) return cached;
            var disk = AdvisorHost.CachePath($"{entity}-eng-v1.json");
            string? json = null;
            var fromDisk = false;
            if (File.Exists(disk) && (!AdvisorHost.Current.OnlineStatsEnabled || DateTime.UtcNow - File.GetLastWriteTimeUtc(disk) < TimeSpan.FromHours(24)))
            {
                try
                {
                    json = await File.ReadAllTextAsync(disk, token);
                    fromDisk = true;
                }
                catch
                {
                    AdvisorIo.TryDeleteFile(disk);
                }
            }
            if (json == null)
            {
                AdvisorHost.ThrowIfOffline();
                json = await AdvisorIo.ReadBoundedStringAsync(Http, $"https://spire-codex.com/api/{entity}?lang=eng", token);
            }
            Dictionary<string, string> map;
            try
            {
                using var doc = JsonDocument.Parse(json);
                map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in doc.RootElement.EnumerateArray())
                    {
                        if (row.ValueKind == JsonValueKind.Object
                            && row.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                            && row.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                            && id.GetString() is { } key && name.GetString() is { } value)
                        {
                            map[AdvisorIds.NormalizeId(key)] = value;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                if (fromDisk) AdvisorIo.TryDeleteFile(disk);
                throw;
            }
            if (!fromDisk && map.Count > 0)
            {
                await AdvisorIo.WriteCacheAtomicallyAsync(disk, json, token);
            }
            Caches[entity] = map;
            return map;
        }
        catch (Exception ex)
        {
            AdvisorHost.Current.Log($"{entity} catalog load failed: {ex.Message}");
            return TryGetImmediate();
        }
        finally { gate.Release(); }
    }
}

internal sealed class EventMetricsClient
{
    private static readonly HttpClient Http = AdvisorIo.CreateHttpClient(TimeSpan.FromSeconds(15));
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<string, (DateTimeOffset Until, IReadOnlyDictionary<string, EventOptionMetric> Data)> Cache = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, EventOptionMetric> TryGetImmediate(string bracket)
    {
        var versioned = StatsVersion.Apply(bracket);
        lock (Cache)
        {
            if (Cache.TryGetValue(versioned, out var v)) return v.Data;
            if (Cache.TryGetValue(bracket, out var b)) return b.Data;
            if (Cache.TryGetValue("all", out var a)) return a.Data;
        }
        return new Dictionary<string, EventOptionMetric>(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyDictionary<string, EventOptionMetric>> GetAsync(string bracket, CancellationToken token = default)
    {
        var versioned = StatsVersion.Apply(bracket, await StatsVersion.ResolveAsync(TimeSpan.FromSeconds(5)));
        if (versioned != bracket)
        {
            try { return await FetchAsync(versioned, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { }
        }
        return await FetchAsync(bracket, token);
    }

    private async Task<IReadOnlyDictionary<string, EventOptionMetric>> FetchAsync(string bracket, CancellationToken token)
    {
        lock (Cache) if (Cache.TryGetValue(bracket, out var cached) && cached.Until > DateTimeOffset.UtcNow) return cached.Data;
        await Gate.WaitAsync(token);
        try
        {
            lock (Cache) if (Cache.TryGetValue(bracket, out var cached) && cached.Until > DateTimeOffset.UtcNow) return cached.Data;
            var disk = AdvisorHost.CachePath($"events-{bracket.Replace(':', '_')}-v1.json");
            if (File.Exists(disk) && (!AdvisorHost.Current.OnlineStatsEnabled || DateTime.UtcNow - File.GetLastWriteTimeUtc(disk) < TimeSpan.FromHours(24)))
            {
                try
                {
                    var saved = await File.ReadAllTextAsync(disk, token);
                    var fromDisk = await Task.Run(() => EventAdvisor.Parse(saved), token);
                    if (fromDisk.Count > 0) { lock (Cache) Cache[bracket] = (DateTimeOffset.UtcNow.AddHours(1), fromDisk); return fromDisk; }
                }
                catch (JsonException)
                {
                    AdvisorIo.TryDeleteFile(disk);
                }
            }
            AdvisorHost.ThrowIfOffline();
            var json = await AdvisorIo.ReadBoundedStringAsync(Http, $"https://spire-codex.com/api/runs/metrics/events?bracket={Uri.EscapeDataString(bracket)}", token);
            var data = await Task.Run(() => EventAdvisor.Parse(json), token);
            if (data.Count == 0) throw new InvalidDataException("Spire Codex returned no event metrics.");
            await AdvisorIo.WriteCacheAtomicallyAsync(disk, json, token);
            lock (Cache) Cache[bracket] = (DateTimeOffset.UtcNow.AddHours(1), data);
            return data;
        }
        finally { Gate.Release(); }
    }
}

internal sealed class ArchetypeCatalogClient
{
    private static readonly HttpClient Http = AdvisorIo.CreateHttpClient(TimeSpan.FromSeconds(15));
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly ConcurrentDictionary<string, IReadOnlyList<ArchetypeCluster>> ParsedCache = new(StringComparer.OrdinalIgnoreCase);
    private static string? _json;

    public static IReadOnlyList<ArchetypeCluster> TryGetCached(string character)
    {
        var key = AdvisorIds.NormalizeCharacter(character);
        if (ParsedCache.TryGetValue(key, out var cached)) return cached;
        var raw = Volatile.Read(ref _json);
        if (raw is null) return [];
        try
        {
            var parsed = ArchetypeAdvisor.ParseCatalog(raw, key);
            ParsedCache[key] = parsed;
            return parsed;
        }
        catch
        {
            return [];
        }
    }

    public async Task<IReadOnlyList<ArchetypeCluster>> GetAsync(string character, CancellationToken token = default)
    {
        if (Volatile.Read(ref _json) is not null) return TryGetCached(character);
        await Gate.WaitAsync(token);
        try
        {
            if (Volatile.Read(ref _json) is not null) return TryGetCached(character);
            var disk = AdvisorHost.CachePath("archetypes-eng-v1.json");
            string? text = null;
            if (File.Exists(disk) && (!AdvisorHost.Current.OnlineStatsEnabled || DateTime.UtcNow - File.GetLastWriteTimeUtc(disk) < TimeSpan.FromHours(24)))
            {
                try
                {
                    var saved = await File.ReadAllTextAsync(disk, token);
                    if ((await Task.Run(() => ArchetypeAdvisor.ParseCatalog(saved, "IRONCLAD"), token)).Count > 0)
                        text = saved;
                    else
                        AdvisorIo.TryDeleteFile(disk);
                }
                catch (JsonException)
                {
                    AdvisorIo.TryDeleteFile(disk);
                }
            }
            if (text is null && AdvisorHost.Current.OnlineStatsEnabled)
            {
                text = await AdvisorIo.ReadBoundedStringAsync(Http, "https://spire-codex.com/api/runs/archetypes?lang=eng", token);
                var probe = text;
                if ((await Task.Run(() => ArchetypeAdvisor.ParseCatalog(probe, "IRONCLAD"), token)).Count == 0)
                    throw new InvalidDataException("Spire Codex returned no archetypes.");
                await AdvisorIo.WriteCacheAtomicallyAsync(disk, text, token);
            }
            ParsedCache.Clear();
            Volatile.Write(ref _json, text);
            return TryGetCached(character);
        }
        finally { Gate.Release(); }
    }
}

internal sealed class EncounterDamageClient
{
    private static readonly HttpClient Http = AdvisorIo.CreateHttpClient(TimeSpan.FromSeconds(30));
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<string, RouteDamage> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static RouteDamage Immediate(int act, string character)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue($"{act}:{AdvisorIds.NormalizeCharacter(character)}", out var cached)) return cached;
        }
        return RoutePlanner.DefaultDamage.GetValueOrDefault(Math.Clamp(act, 1, 3)) ?? RoutePlanner.DefaultDamage[1];
    }

    public async Task<RouteDamage> GetAsync(int act, string character, CancellationToken token = default)
    {
        var fallback = RoutePlanner.DefaultDamage.GetValueOrDefault(Math.Clamp(act, 1, 3)) ?? RoutePlanner.DefaultDamage[1];
        var key = $"{act}:{AdvisorIds.NormalizeCharacter(character)}";
        lock (Cache) if (Cache.TryGetValue(key, out var cached)) return cached;
        await Gate.WaitAsync(token);
        try
        {
            lock (Cache) if (Cache.TryGetValue(key, out var cached)) return cached;
            var disk = AdvisorHost.CachePath($"encounters-a10-act{act}-v1.json");
            string? json = null;
            if (File.Exists(disk) && (!AdvisorHost.Current.OnlineStatsEnabled || DateTime.UtcNow - File.GetLastWriteTimeUtc(disk) < TimeSpan.FromHours(24)))
            {
                json = await File.ReadAllTextAsync(disk, token);
            }
            if (json is null && AdvisorHost.Current.OnlineStatsEnabled)
            {
                try
                {
                    var fresh = await AdvisorIo.ReadBoundedStringAsync(Http, $"https://spire-codex.com/api/runs/encounter-stats?act={act}&bracket=a10&limit=200", token);
                    var probe = await Task.Run(() => RoutePlanner.ParseDamage(fresh, character), token);
                    if (probe.Monster <= 0) throw new InvalidDataException("Spire Codex returned no encounter stats.");
                    await AdvisorIo.WriteCacheAtomicallyAsync(disk, fresh, token);
                    json = fresh;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    AdvisorHost.Current.Log("Encounter stats fetch failed: " + ex.Message);
                    if (File.Exists(disk))
                    {
                        try { json = await File.ReadAllTextAsync(disk, token); }
                        catch { AdvisorIo.TryDeleteFile(disk); }
                    }
                }
            }
            if (json is null) return fallback;
            RouteDamage parsed;
            try
            {
                parsed = await Task.Run(() => RoutePlanner.ParseDamage(json, character), token);
            }
            catch (JsonException)
            {
                AdvisorIo.TryDeleteFile(disk);
                return fallback;
            }
            var result = new RouteDamage(
                parsed.Monster > 0 ? parsed.Monster : fallback.Monster,
                parsed.Elite > 0 ? parsed.Elite : fallback.Elite,
                parsed.Boss > 0 ? parsed.Boss : fallback.Boss,
                parsed.Fatal);
            lock (Cache) Cache[key] = result;
            return result;
        }
        finally { Gate.Release(); }
    }
}

internal sealed class PickCoachClient
{
    private static readonly HttpClient Http = AdvisorIo.CreateHttpClient(TimeSpan.FromSeconds(6));
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (DateTimeOffset Until, CoachAdvice? Advice)> Cache = new(StringComparer.Ordinal);

    public bool TryGetImmediate(AdvisorRunContext context, IEnumerable<string> offer, out CoachAdvice? advice)
    {
        var key = BuildKey(context, offer);
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var cached) && cached.Until > DateTimeOffset.UtcNow)
            {
                advice = cached.Advice;
                return true;
            }
        }
        advice = null;
        return false;
    }

    public async Task<CoachAdvice?> GetAsync(AdvisorRunContext context, IEnumerable<string> offer, CancellationToken token = default)
    {
        if (!AdvisorHost.Current.OnlineStatsEnabled) return null;
        var offered = offer.ToArray();
        if (offered.Length == 0) return null;
        var key = BuildKey(context, offered);
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var cached) && cached.Until > DateTimeOffset.UtcNow) return cached.Advice;
            if (Cache.Count > 64)
            {
                foreach (var stale in Cache.Where(x => x.Value.Until <= DateTimeOffset.UtcNow).Select(x => x.Key).ToArray())
                {
                    Cache.Remove(stale);
                }
            }
        }
        var character = AdvisorIds.NormalizeCharacter(context.Character).ToUpperInvariant();
        var query = $"character={Uri.EscapeDataString(character)}&cards={Uri.EscapeDataString(string.Join(',', context.Cards))}&relics={Uri.EscapeDataString(string.Join(',', context.Relics))}&offer={Uri.EscapeDataString(string.Join(',', offered))}&lang=eng";
        var fullUrl = "https://spire-codex.com/api/runs/pick-coach?" + query;
        if (fullUrl.Length > AdvisorIo.MaxPickCoachUrlLength)
        {
            lock (Gate) Cache[key] = (DateTimeOffset.UtcNow.AddMinutes(10), null);
            return null;
        }
        string body;
        try
        {
            body = await AdvisorIo.ReadBoundedStringAsync(Http, fullUrl, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            lock (Gate) Cache[key] = (DateTimeOffset.UtcNow.AddMinutes(2), null);
            AdvisorHost.Current.Log("PickCoach request failed: " + ex.Message);
            return null;
        }
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("available", out var available) || available.ValueKind != JsonValueKind.True)
        {
            lock (Gate) Cache[key] = (DateTimeOffset.UtcNow.AddMinutes(3), null);
            return null;
        }
        var target = root.TryGetProperty("target", out var targetElement) ? targetElement : default;
        var archetype = Text(target, "name") ?? "mixed build";
        var winRate = Number(target, "win_rate") / 100m;
        var offers = root.TryGetProperty("offers", out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Select(row => new CoachOffer(
                Text(row, "id") ?? "?",
                Text(row, "name") ?? Text(row, "id") ?? "?",
                Number(row, "coach_score"),
                Number(row, "winner_support"))).OrderByDescending(x => x.Score).ToArray()
            : [];
        var candidates = root.TryGetProperty("candidates", out var clusters) ? ArchetypeAdvisor.ParseClusters(clusters) : [];
        var result = new CoachAdvice(archetype, winRate, offers) { Candidates = candidates };
        lock (Gate) Cache[key] = (DateTimeOffset.UtcNow.AddMinutes(10), result);
        return result;
    }

    private static string BuildKey(AdvisorRunContext context, IEnumerable<string> offer) =>
        AdvisorIds.NormalizeCharacter(context.Character) + "|" +
        string.Join(',', context.Cards.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) + "|" +
        string.Join(',', context.Relics.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) + "|" +
        string.Join(',', offer.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static decimal Number(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var prop) && prop.TryGetDecimal(out var num) ? num : 0m;
}
