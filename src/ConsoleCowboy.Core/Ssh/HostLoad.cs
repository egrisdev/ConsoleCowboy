using System.Globalization;

namespace ConsoleCowboy.Core.Ssh;

/// <summary>
/// One reading of a server's load. CPU counters only mean something as the difference between two readings; memory and
/// disk sizes are bytes.
/// </summary>
public sealed record HostLoadSample(ulong CpuBusy, ulong CpuTotal, long MemTotal, long MemAvailable, long DiskUsed, long DiskFree);

/// <summary>CPU, memory and disk use of a Linux server, for the status bar (as MobaXterm shows it).</summary>
public static class HostLoad
{
    /// <summary>
    /// Prints the first line of /proc/stat, the memory lines of /proc/meminfo and df's line for "/". Linux only; elsewhere
    /// it fails. One line, no single quotes or "!", so any login shell (bash, zsh, fish, csh) passes it to sh.
    /// </summary>
    public const string Command =
        "sh -c 'head -n1 /proc/stat && grep -E \"^(MemTotal|MemFree|MemAvailable):\" /proc/meminfo && df -Pk / | tail -n1'";

    /// <summary>Reads the output of <see cref="Command"/>.</summary>
    public static bool TryParse(string? output, out HostLoadSample sample)
    {
        sample = null!;
        ulong? busy = null, total = null;
        long? memTotal = null, memFree = null, memAvailable = null, diskUsed = null, diskFree = null;
        foreach (var line in (output ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (f[0] == "cpu" && f.Length >= 5)
            {
                // user nice system idle iowait irq softirq steal; guest time is already counted in user.
                ulong sum = 0, idle = 0;
                for (var i = 1; i < Math.Min(f.Length, 9); i++)
                {
                    if (!ulong.TryParse(f[i], NumberStyles.None, CultureInfo.InvariantCulture, out var v)) return false;
                    sum += v;
                    if (i is 4 or 5) idle += v;
                }
                (busy, total) = (sum - idle, sum);
            }
            else if (f.Length == 3 && f[2] == "kB" && Kilobytes(f[1]) is { } kb)
            {
                switch (f[0])
                {
                    case "MemTotal:": memTotal = kb; break;
                    case "MemFree:": memFree = kb; break;
                    case "MemAvailable:": memAvailable = kb; break;
                }
            }
            else if (f.Length >= 6 && f[^1] == "/" && Kilobytes(f[^4]) is { } used && Kilobytes(f[^3]) is { } free)
            {
                // df -P: filesystem (may contain spaces), 1024-blocks, used, available, capacity, mounted on.
                (diskUsed, diskFree) = (used, free);
            }
        }
        if (busy is null || total is null || memTotal is not > 0 || (memAvailable ?? memFree) is not { } available ||
            diskUsed is null || diskFree is null || diskUsed + diskFree <= 0)
            return false;
        sample = new HostLoadSample(busy.Value, total.Value, memTotal.Value, Math.Min(available, memTotal.Value),
            diskUsed.Value, diskFree.Value);
        return true;
    }

    private static long? Kilobytes(string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var kb) && kb < long.MaxValue / 1024 ? kb * 1024 : null;

    /// <summary>How busy the CPUs were between two readings, 0–100. Null for the first reading or after a reboot.</summary>
    public static double? CpuPercent(HostLoadSample? previous, HostLoadSample now)
    {
        if (previous is null || now.CpuTotal <= previous.CpuTotal || now.CpuBusy < previous.CpuBusy) return null;
        var percent = 100.0 * (now.CpuBusy - previous.CpuBusy) / (now.CpuTotal - previous.CpuTotal);
        return Math.Clamp(percent, 0, 100);
    }

    /// <summary>
    /// How full "/" is, as df's "Use%" has it: used of what users can have (blocks kept for root don't count), rounded up.
    /// </summary>
    public static int DiskPercent(HostLoadSample s) => (int)Math.Ceiling(100.0 * s.DiskUsed / (s.DiskUsed + s.DiskFree));

    /// <summary>"CPU 12% · RAM 3.1 / 15.6 GB · Disk 58% full". The CPU shows "–" until there are two readings.</summary>
    public static string Describe(HostLoadSample? previous, HostLoadSample now)
    {
        var cpu = CpuPercent(previous, now) is { } p ? p.ToString("0", CultureInfo.InvariantCulture) + "%" : "–";
        return $"CPU {cpu} · RAM {Size(now.MemTotal - now.MemAvailable, now.MemTotal, unit: false)} / {Size(now.MemTotal, now.MemTotal)} · " +
               $"Disk {DiskPercent(now)}% full";
    }

    /// <summary>In GB (1024³), or MB below 1 GB, as <paramref name="scale"/> decides, so "3.1 / 15.6 GB" match. One decimal below 100.</summary>
    private static string Size(long bytes, long scale, bool unit = true)
    {
        const double gb = 1024.0 * 1024 * 1024, mb = 1024.0 * 1024;
        var value = bytes / (scale >= gb ? gb : mb);
        var text = value.ToString(value < 100 ? "0.0" : "0", CultureInfo.InvariantCulture);
        return unit ? text + (scale >= gb ? " GB" : " MB") : text;
    }
}
