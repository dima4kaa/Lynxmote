namespace Lynxmote.Core;

/// <summary>Linux CPU time across all cores, in ticks. Guest times are already in user and nice.</summary>
public readonly record struct CpuTicks(long Busy, long Other)
{
    public double? FractionSince(CpuTicks? previous)
    {
        if (previous is not { } p || Busy < p.Busy || Other < p.Other) return null;
        var busy = Busy - p.Busy;
        var total = (double)busy + (Other - p.Other);
        return total > 0 ? busy / total : null;
    }
}

public readonly record struct LinuxLoad(CpuTicks? Cpu, long MemUsed, long MemTotal)
{
    // Sample in the same round trip as the other SSH readings. No remote sleep, extra process per CPU or locale-dependent top output.
    public const string Command = """
        head -n 1 /proc/stat 2>/dev/null
        awk '$1 == "MemTotal:" {t=$2} $1 == "MemAvailable:" {a=$2} END {if (t && length(a)) print "M|"t"|"a}' /proc/meminfo 2>/dev/null
        """;

    public static LinuxLoad Parse(string output)
    {
        CpuTicks? cpu = null;
        long total = 0, used = 0;
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("cpu "))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 9) continue;
                var ticks = new long[8];
                var valid = true;
                for (var i = 0; i < ticks.Length; i++)
                    if (!long.TryParse(fields[i + 1], out ticks[i]) || ticks[i] < 0 || ticks[i] > long.MaxValue / 8)
                        valid = false;
                if (valid)
                    cpu = new(ticks[0] + ticks[1] + ticks[2] + ticks[5] + ticks[6], // user, nice, system, IRQ, softirq
                        ticks[3] + ticks[4] + ticks[7]); // idle, I/O wait and stolen time
            }
            else if (line.StartsWith("M|") && line.Split('|') is [_, var t, var a]
                && long.TryParse(t, out var kb) && kb is > 0 and <= long.MaxValue / 1024
                && long.TryParse(a, out var available) && available >= 0 && available <= kb)
            {
                total = kb * 1024;
                used = (kb - available) * 1024;
            }
        }
        return new(cpu, used, total);
    }
}

/// <summary>One interface's cumulative counters, sampled by Proxmox or by the node's SSH probe.</summary>
public sealed class TrafficMeter
{
    (long Rx, long Tx, double At)? _last;
    (long? In, long? Out) _rate;

    public (long? In, long? Out) Read(long rx, long tx, double at)
    {
        var prev = _last;
        if (prev == (rx, tx, at)) return _rate; // re-reading one sample is not a quiet interval
        _last = (rx, tx, at);
        if (prev is not { } p || at <= p.At || rx < p.Rx || tx < p.Tx)
            return _rate = (null, null);

        var seconds = at - p.At;
        return _rate = ((long)((rx - p.Rx) / seconds), (long)((tx - p.Tx) / seconds));
    }
}
