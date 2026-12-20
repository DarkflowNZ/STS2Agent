using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace STS2AIAgent.Multiplayer;

/// <summary>
/// The companion's link to the host process that launched it. Nothing else ended the AI teammate
/// when the host went away: closing, crashing or force-killing the host window left the second game
/// running with no UI (companions skip the overlay), its own API port, and -- with auto-play on --
/// its own LLM loop still spending the player's budget. The launcher hands the host PID over in
/// <see cref="EnvironmentName"/> (and its UTC start ticks in <see cref="StartTimeUtcTicksEnvironmentName"/>);
/// the companion polls it and quits once the host is gone. A watchdog on the companion side also covers
/// the host dying without running any managed shutdown hook.
/// </summary>
internal static class CompanionHostWatch
{
    public const string EnvironmentName = "STS2_AGENT_HOST_PID";
    public const string StartTimeUtcTicksEnvironmentName = "STS2_AGENT_HOST_START_UTC_TICKS";

    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    /// <summary>Reads the host PID from the environment value; false when absent or malformed.</summary>
    public static bool TryReadHostPid(string? raw, out int pid)
    {
        pid = 0;
        return int.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out pid)
            && pid > 0;
    }

    /// <summary>Reads the host start time in UTC ticks from the environment value; false when absent or malformed.</summary>
    public static bool TryReadHostStartUtc(string? raw, out DateTime utc)
    {
        utc = default;
        if (!long.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks <= 0
            || ticks > DateTime.MaxValue.Ticks)
        {
            return false;
        }

        utc = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }

    /// <summary>The host's start time in UTC, captured once so a recycled PID is not mistaken for it.</summary>
    public static DateTime? TryReadStartTime(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.ToUniversalTime();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True once the host process is gone: no process with that id, it has exited, access is denied
    /// because the PID was recycled by an elevated/SYSTEM process, or the id now belongs to a process
    /// started after the host we were launched by.
    /// </summary>
    public static bool IsHostGone(int pid, DateTime? hostStartTime)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return true;
            }

            return IsDifferentProcess(hostStartTime, process.StartTime.ToUniversalTime());
        }
        catch (ArgumentException)
        {
            // No process with this id.
            return true;
        }
        catch (Win32Exception ex) when (IsAccessDenied(ex))
        {
            // A same-user host PID refusing inspection indicates it was recycled by an elevated/SYSTEM process.
            return true;
        }
        catch
        {
            // Racing exit or transient failure: not proof the host is gone.
            return false;
        }
    }

    /// <summary>A process whose UTC start time differs from the recorded host's is a recycled PID.</summary>
    public static bool IsDifferentProcess(DateTime? hostStartTime, DateTime currentStartTime)
    {
        if (hostStartTime is not { } known)
        {
            return false;
        }

        var knownUtc = known.Kind == DateTimeKind.Utc ? known : known.ToUniversalTime();
        var currentUtc = currentStartTime.Kind == DateTimeKind.Utc ? currentStartTime : currentStartTime.ToUniversalTime();
        return (currentUtc - knownUtc).Duration() > TimeSpan.FromSeconds(2);
    }

    private static bool IsAccessDenied(Win32Exception ex) =>
        ex.NativeErrorCode == 5
        || ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && ex.NativeErrorCode is 1 or 13);
}
