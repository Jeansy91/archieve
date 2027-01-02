using System.Globalization;

namespace Archieve.Server.Library;

/// <summary>How much memory there is for the server, in a container or on a machine.</summary>
public static class ServerMemory
{
    /// <summary>Bytes: the limit of the container or the memory of the machine. Null if neither is known.</summary>
    public static long? Limit()
    {
        // cgroup v2 says "max" without a limit, v1 an absurdly large number.
        var limit = Number("/sys/fs/cgroup/memory.max") ?? Number("/sys/fs/cgroup/memory/memory.limit_in_bytes");
        var total = Total();
        return limit is { } set && (total is null || set < total) ? set : total;
    }

    private static long? Number(string file) =>
        long.TryParse(Read(file)?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static long? Total()
    {
        var parts = Read("/proc/meminfo")?.Split('\n').FirstOrDefault(l => l.StartsWith("MemTotal:", StringComparison.Ordinal))
            ?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts is [_, var size, ..] && long.TryParse(size, CultureInfo.InvariantCulture, out var kib) ? kib * 1024 : null;
    }

    private static string? Read(string file)
    {
        try
        {
            return File.Exists(file) ? File.ReadAllText(file) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
