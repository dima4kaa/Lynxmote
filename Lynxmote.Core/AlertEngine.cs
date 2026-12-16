namespace Lynxmote.Core;

public enum Severity { Info, Warning, Critical }

/// <param name="Id">Resource id the event is about, if any.</param>
public sealed record AlertEvent(DateTime Time, Severity Severity, string ResourceName, string Message, string? Id = null,
    string? SourceName = null);

/// <summary>Danger levels; set globally in settings or per server in its properties.</summary>
public sealed record Thresholds(double CpuPct = 90, double TempC = 80, double DiskPct = 90);

/// <summary>
/// Fires once when a condition shows up in <c>consecutive</c> data updates in a row, or in <c>inWindow</c> updates
/// within <c>window</c>. Counting updates instead of seconds ignores one-update blips at any data rate:
/// Proxmox refreshes its stats about every 10 s, the demo every 0.5 s. Re-arms after a window without the condition.
/// </summary>
public sealed class SustainedCheck(int consecutive, int inWindow, TimeSpan window)
{
    sealed class State
    {
        public readonly Queue<DateTime> Hits = new();
        public int Run;
        public bool Fired;
    }

    readonly Dictionary<string, State> _states = [];

    internal void Forget(string key) => _states.Remove(key);

    public bool Observe(string key, bool active, DateTime now)
    {
        if (!_states.TryGetValue(key, out var s)) _states[key] = s = new State();

        if (active)
        {
            s.Hits.Enqueue(now);
            s.Run++;
        }
        else
        {
            s.Run = 0;
        }
        while (s.Hits.Count > 0 && s.Hits.Peek() <= now - window) s.Hits.Dequeue();
        if (s.Hits.Count == 0) s.Fired = false;

        if (s.Fired || (s.Run < consecutive && s.Hits.Count < inWindow)) return false;
        s.Fired = true;
        return true;
    }
}

/// <summary>Turns a stream of snapshots from one source into events.</summary>
/// <param name="thresholdsFor">Danger levels for a resource id, read on every update so edits apply at once.</param>
public sealed class AlertEngine(Func<string, Thresholds> thresholdsFor)
{
    // Danger in 2 updates in a row, or in 3 within a minute.
    readonly SustainedCheck _hold = new(consecutive: 2, inWindow: 3, TimeSpan.FromMinutes(1));
    Dictionary<string, ResourceSnapshot>? _last;

    // A VM ID can immediately be reused. No samples or pending alarms belong to its next owner.
    public void Forget(string id)
    {
        _last?.Remove(id);
        _hold.Forget(id + "|cpu");
        _hold.Forget(id + "|temp");
        _hold.Forget(id + "|disk");
    }

    /// <summary>The first call only records state, except for sustained-danger tracking.</summary>
    public List<AlertEvent> Observe(IReadOnlyList<ResourceSnapshot> curr, DateTime now,
        IReadOnlySet<string>? creating = null, IReadOnlySet<string>? deleting = null)
    {
        var events = new List<AlertEvent>();
        var old = _last;
        _last = curr.ToDictionary(r => r.Id);

        foreach (var r in curr)
        {
            ResourceSnapshot? p = null;
            if (old is not null && !old.Remove(r.Id, out p) && creating?.Contains(r.Id) != true)
                events.Add(new(now, Severity.Info, r.Name, L.T("Появился новый ресурс"), r.Id));
            if (p is not null && p.Running != r.Running)
                events.Add(r.Running
                    ? new(now, Severity.Info, r.Name, L.T("Запущен"), r.Id)
                    : new(now, Severity.Critical, r.Name, L.T("Остановлен"), r.Id));

            // We poll faster than Proxmox refreshes; an identical snapshot is the same data update, not a new one.
            if (r == p) continue;
            var t = thresholdsFor(r.Id);
            // A new API reply is not a second SSH measurement and vice versa.
            var freshSsh = r.SshReadAt is null || r.SshReadAt != p?.SshReadAt;
            var freshApi = r.Uptime != p?.Uptime || r.Running != p?.Running;
            if ((r.CpuFromSsh ? freshSsh : freshApi || r.Cpu != p?.Cpu)
                && _hold.Observe(r.Id + "|cpu", r.Running && r.Cpu * 100 >= t.CpuPct, now))
                events.Add(new(now, Severity.Warning, r.Name, L.F("Нагрузка CPU {0:0}% (порог {1:0}%)", r.Cpu * 100, t.CpuPct), r.Id));
            if (freshSsh && _hold.Observe(r.Id + "|temp", r.Running && r.TempC >= t.TempC, now))
                events.Add(new(now, Severity.Critical, r.Name, L.F("Перегрев {0:0} °C (порог {1:0} °C)", r.TempC, t.TempC), r.Id));
            var disk = r.DiskTotal == 0 ? 0 : 100.0 * r.DiskUsed / r.DiskTotal;
            var freshDisk = r.DiskReadAt is not null ? r.DiskReadAt != p?.DiskReadAt
                : freshApi || r.DiskTotal != p?.DiskTotal || r.DiskUsed != p?.DiskUsed;
            if (freshDisk
                && _hold.Observe(r.Id + "|disk", r.Running && disk >= t.DiskPct, now))
                events.Add(new(now, Severity.Warning, r.Name, L.F("Диск заполнен на {0:0}%", disk), r.Id));
        }

        if (old is not null)
            foreach (var gone in old.Values)
            {
                Forget(gone.Id);
                if (deleting?.Contains(gone.Id) != true)
                    events.Add(new(now, Severity.Critical, gone.Name, L.T("Пропал из кластера"), gone.Id));
            }
        return events;
    }
}
