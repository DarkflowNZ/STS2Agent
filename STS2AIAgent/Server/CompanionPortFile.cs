namespace STS2AIAgent.Server;

internal static class CompanionPortFile
{
    public static string PathFor(int pid) =>
        Path.Combine(Path.GetTempPath(), $"sts2-ai-agent-companion-{pid}.port");

    public static void Write(int pid, int port)
    {
        var path = PathFor(pid);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
            throw;
        }
    }

    public static int? TryRead(int pid)
    {
        try
        {
            var text = File.ReadAllText(PathFor(pid)).Trim();
            return int.TryParse(text, out var port) && port is > 0 and <= 65535 ? port : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Delete(int pid)
    {
        try
        {
            File.Delete(PathFor(pid));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static IEnumerable<int> EnumerateCandidates(int preferredPort, int pid)
    {
        var seen = new HashSet<int>();
        if (preferredPort is > 0 and <= 65535 && seen.Add(preferredPort))
        {
            yield return preferredPort;
        }

        var published = TryRead(pid);
        if (published is > 0 and <= 65535 && seen.Add(published.Value))
        {
            yield return published.Value;
        }

        if (preferredPort is <= 0 or > 65535)
        {
            yield break;
        }

        var nearby = Math.Min(LoopbackListener.NearbyPortCount, Math.Max(0, 65536 - preferredPort));
        for (var offset = 1; offset < nearby; offset++)
        {
            var port = preferredPort + offset;
            if (port is > 0 and <= 65535 && seen.Add(port))
            {
                yield return port;
            }
        }
    }
}
