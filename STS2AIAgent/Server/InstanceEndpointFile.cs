using System.Text.Json;
using STS2AIAgent.Config;

namespace STS2AIAgent.Server;

internal static class InstanceEndpointFile
{
    private static string PathForProcess => Path.Combine(Path.GetTempPath(), $"sts2-ai-agent-instance-{Environment.ProcessId}.json");

    public static void Publish(int port)
    {
        var path = PathForProcess;
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(new
            {
                process_id = Environment.ProcessId, instance_role = InstanceRole.Current, api_port = port
            }));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static void Delete()
    {
        try { File.Delete(PathForProcess); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
