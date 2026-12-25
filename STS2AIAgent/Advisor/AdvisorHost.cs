using System.Reflection;

namespace STS2AIAgent.Advisor;

/// <summary>
/// Runtime bridge for the headless advisor module. Keeps all scoring, calibration, and Spire Codex
/// clients completely free of Godot, Harmony, and game-assembly references so the entire module
/// compiles and runs offline in <c>STS2AIAgent.Tests</c>.
/// </summary>
internal interface IAdvisorHost
{
    string CacheDirectory { get; }
    bool OnlineStatsEnabled { get; }
    string? GameVersion { get; }
    void Log(string message);
}

internal sealed class DefaultAdvisorHost : IAdvisorHost
{
    public string CacheDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "STS2AIAgent",
        "advisor-cache");

    public bool OnlineStatsEnabled { get; init; } = true;
    public string? GameVersion { get; init; }
    public void Log(string message) { }
}

internal static class AdvisorHost
{
    private static IAdvisorHost _current = new DefaultAdvisorHost();

    public static IAdvisorHost Current
    {
        get => Volatile.Read(ref _current);
        set => Volatile.Write(ref _current, value ?? new DefaultAdvisorHost());
    }

    public static string CachePath(string fileName)
    {
        var raw = (fileName ?? string.Empty).Replace('\\', '_').Replace('/', '_').Replace("..", "_");
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Select(ch => Array.IndexOf(invalid, ch) >= 0 ? '_' : ch).ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = "cache.json";
        return Path.Combine(Current.CacheDirectory, cleaned);
    }

    public static void ThrowIfOffline()
    {
        if (!Current.OnlineStatsEnabled)
        {
            throw new OperationCanceledException("Advisor online stats fetching is disabled.");
        }
    }
}

/// <summary>
/// Loads bundled calibrated data files (<c>score-weights-v1.data</c>, <c>segment-risk-v1.data</c>,
/// <c>build-advisor-run-priors.data</c>) from embedded resources first, then next to the assembly.
/// </summary>
internal static class AdvisorResources
{
    private const string ResourcePrefix = "STS2AIAgent.AdvisorData.";

    public static string? ReadText(string fileName)
    {
        var assembly = typeof(AdvisorResources).Assembly;
        var resourceName = ResourcePrefix + fileName;
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream != null)
        {
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        var dir = Path.GetDirectoryName(assembly.Location);
        if (!string.IsNullOrEmpty(dir))
        {
            var path = Path.Combine(dir, fileName);
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
        }

        return null;
    }
}

internal static class AdvisorIds
{
    public static string NormalizeId(string id) =>
        (id ?? string.Empty).Trim().Replace(' ', '_').Replace('-', '_').ToUpperInvariant();

    public static string NormalizeCharacter(string value) =>
        (value ?? string.Empty).Replace("CHARACTER.", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();

    public static string Compact(string id) =>
        new((id ?? string.Empty).Where(char.IsLetterOrDigit).ToArray());

    public static string CompactUpper(string id) => Compact(id).ToUpperInvariant();
}
