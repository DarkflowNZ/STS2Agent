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
            var path = PathFor(pid);
            var attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[64];
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0 || read == buffer.Length)
                return null;
            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read).Trim();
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
