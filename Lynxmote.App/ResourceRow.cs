using CommunityToolkit.Mvvm.ComponentModel;
using Lynxmote.Core;

namespace Lynxmote.App;

public enum Health { Ok, Danger, Off, Unknown }

/// <summary>One table row; updated in place each poll so the grid keeps sort and selection.</summary>
public partial class ResourceRow(string key, string sourceKey, string localId) : ObservableObject
{
    const int HistoryLength = 1200; // 10 min at the demo's 0.5 s poll
    const int RecentLength = 60;

    public string Key { get; } = key;
    public string SourceKey { get; } = sourceKey;
    public string LocalId { get; } = localId;
    public bool IsGuest => !IsNode;
    public GuestTarget? GuestTarget => LocalId.Split('/') is [var type, var number] && type is "qemu" or "lxc" && int.TryParse(number, out var id)
        ? new(Node, type == "lxc" ? ResourceKind.Container : ResourceKind.Vm, id) : null;

    internal int AddressVersion { get; private set; }

    internal void ResetAddress()
    {
        AddressVersion++;
        LoadingAddress = false;
        Address = null;
        AddressText = Running ? "…" : "—";
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsGuest))] private bool _isNode;
    [ObservableProperty] private bool _canStart;
    [ObservableProperty] private bool _canStop;
    [ObservableProperty] private string _guestsText = ""; // nodes only
    [ObservableProperty] private bool _isFilterActive; // nodes only: the table shows just this node's guests
    [ObservableProperty] private string _addressText = "…"; // IP for the inspector, loaded on first selection
    public string? Address { get; set; }
    public bool LoadingAddress { get; set; }
    [ObservableProperty] private bool _agentless;
    [ObservableProperty] private string _accessText = "";
    [ObservableProperty] private string _addressLabel = L.T("IP-адрес");

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _kindText = "";
    [ObservableProperty] private string _node = "";
    [ObservableProperty] private bool _running;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _stale;
    [ObservableProperty] private bool _hasProblem;
    [ObservableProperty] private bool _needsLogin; // SSH figures are missing until the user saves a login
    [ObservableProperty] private Health _health = Health.Unknown;
    [ObservableProperty] private string _section = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CpuText))] private double? _cpu; // percent
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MemPctText))] private double? _memPct;
    [ObservableProperty] private string _cpuSource = "";
    [ObservableProperty] private string _memSource = "";
    public string CpuText => FormatPercent(Cpu);
    public string MemPctText => FormatPercent(MemPct);
    [ObservableProperty] private string _memText = "";
    [ObservableProperty] private double? _diskPct;
    [ObservableProperty] private string _diskText = "";
    [ObservableProperty] private string _diskPctText = "";
    [ObservableProperty] private double? _temp;
    [ObservableProperty] private string _tempText = "";
    [ObservableProperty] private long _netTotal;
    [ObservableProperty] private string _netText = "";
    [ObservableProperty] private int? _connections;
    [ObservableProperty] private string _connectionsText = "";
    [ObservableProperty] private TimeSpan _uptime;
    [ObservableProperty] private string _uptimeText = "";

    [ObservableProperty] private double[] _cpuRecent = [];
    [ObservableProperty] private double[] _cpuHistory = [];
    [ObservableProperty] private double[] _memHistory = [];
    [ObservableProperty] private double[] _tempHistory = [];
    [ObservableProperty] private double[] _netInHistory = [];
    [ObservableProperty] private double[] _netOutHistory = [];
    [ObservableProperty] private double _netScale = 1;

    PowerAction? _pending;
    DateTime _pendingUntil;
    TimeSpan _uptimeBefore;

    /// <summary>
    /// The server accepted a power command: say so until it reports the new state. Proxmox refreshes its figures
    /// about every 10 s, so without this the row looks as if nothing happened.
    /// </summary>
    // shortcut: only commands sent from this app, a start from the Proxmox web page shows up when done; read /cluster/tasks if that matters.
    public void Expect(PowerAction action)
    {
        if (action == PowerAction.Snapshot) return;
        (_pending, _pendingUntil, _uptimeBefore) = (action, DateTime.UtcNow.AddMinutes(2), Uptime);
        ShowPending();
    }

    void ShowPending()
    {
        StatusText = L.T(_pending switch
        {
            PowerAction.Start => "Запускается…",
            PowerAction.Stop => "Останавливается…",
            _ => "Перезагружается…",
        });
        CanStart = CanStop = false;
    }

    public void Update(ResourceSnapshot s, Thresholds t)
    {
        bool resetAddress = Agentless != s.Agentless || Running != s.Running || Node != s.Node;
        Name = s.Name;
        Node = s.Node;
        Running = s.Running;
        Stale = false;
        NeedsLogin = s.NeedsLogin;
        Agentless = s.Agentless;
        if (resetAddress) ResetAddress();
        if (Agentless || s.GuestIps is not null)
        {
            Address = s.GuestIps ?? s.SuggestedAddress;
            AddressText = Address ?? L.T("неизвестен");
        }
        AddressLabel = Agentless && s.GuestIps is null ? L.T("Адрес для SSH") : L.T("IP-адрес");
        AccessText = Agentless ? L.T(s.GuestSshOnline ? "Без агента · Proxmox и SSH" : "Без агента · данные Proxmox") : "";
        IsNode = s.Kind == ResourceKind.Node;
        KindText = s.Kind switch { ResourceKind.Node => L.T("Нода"), ResourceKind.Vm => "VM", _ => "LXC" };
        StatusText = L.T(s.Running ? "Работает" : "Остановлен");
        CanStart = !IsNode && !s.Running;
        CanStop = !IsNode && s.Running;

        Cpu = s.Running ? s.Cpu * 100 : null;
        MemPct = s.Running ? Pct(s.MemUsed, s.MemTotal) : null;
        var fallback = SourceKey == "demo" ? L.T("демо-режим") : "Proxmox VE";
        CpuSource = Cpu is null ? L.T("Нет данных") : s.CpuFromSsh ? "Linux · SSH · /proc/stat" : fallback;
        MemSource = MemPct is null ? L.T("Нет данных") : s.MemoryFromSsh ? "Linux · SSH · MemTotal − MemAvailable" : fallback;
        MemText = MemPct is null ? "—" : Usage(s.MemUsed, s.MemTotal);
        DiskPct = Pct(s.DiskUsed, s.DiskTotal);
        // No total means nobody knows (a VM without qemu-guest-agent), which is not the same as empty.
        DiskText = s.DiskTotal > 0 ? Usage(s.DiskUsed, s.DiskTotal) : s.Note ?? "—";
        DiskPctText = FormatPercent(DiskPct);
        Temp = s.TempC;
        // A real node's temperature, traffic and connections all come over SSH, so one note explains them.
        var sshNote = IsNode ? s.Note : null;
        TempText = s.TempC is { } c ? $"{c:0} °C" : sshNote ?? "—";
        NetTotal = (s.NetIn + s.NetOut) ?? 0;
        NetText = !s.Running ? "—" : s.NetIn is { } rx && s.NetOut is { } tx
            ? $"↓ {Rate(rx)}  ↑ {Rate(tx)}" : s.NeedsLogin ? sshNote ?? "—" : "—";
        Connections = s.Connections;
        ConnectionsText = s.Connections?.ToString() ?? sshNote ?? "—";
        Uptime = s.Uptime;
        UptimeText = s.Running ? FormatUptime(s.Uptime) : "—";
        Health = !s.Running ? Health.Off
            : Cpu >= t.CpuPct || DiskPct >= t.DiskPct || s.TempC >= t.TempC ? Health.Danger
            : Cpu is null && MemPct is null ? Health.Unknown : Health.Ok;
        HasProblem = Health != Health.Ok;

        if (Cpu is { } cpu) CpuHistory = Append(CpuHistory, cpu);
        CpuRecent = CpuHistory[Math.Max(0, CpuHistory.Length - RecentLength)..];
        if (MemPct is { } ram) MemHistory = Append(MemHistory, ram);
        if (s.TempC is { } temp) TempHistory = Append(TempHistory, temp);
        if (s.NetIn is { } incoming && s.NetOut is { } outgoing)
        {
            NetInHistory = Append(NetInHistory, incoming);
            NetOutHistory = Append(NetOutHistory, outgoing);
            NetScale = Math.Max(1, Math.Max(NetInHistory.Max(), NetOutHistory.Max()));
        }

        var done = _pending switch
        {
            null => true,
            PowerAction.Start => s.Running,
            PowerAction.Stop => !s.Running,
            _ => s.Uptime < _uptimeBefore, // a reboot shows only as the uptime starting over
        };
        if (done || DateTime.UtcNow > _pendingUntil) _pending = null;
        else ShowPending();
    }

    /// <summary>Source stopped answering: keep the last values but show them as outdated.</summary>
    public void MarkStale()
    {
        Stale = true;
        StatusText = L.T("Нет данных");
        Health = Health.Unknown;
        HasProblem = true;
    }

    static double[] Append(double[] history, double value) =>
        history.Length < HistoryLength ? [.. history, value] : [.. history.AsSpan(1), value];

    static double? Pct(long used, long total) => total <= 0 ? null : 100.0 * used / total;

    public static string FormatPercent(double? pct) => pct is null ? "—" : pct is > 0 and < 0.1 ? $"<{0.1:0.0}%" : $"{pct:0.#}%";

    static string Usage(long used, long total)
    {
        var (unit, format) = total >= 1L << 30 ? (1L << 30, "{0} / {1} ГиБ")
            : total >= 1L << 20 ? (1L << 20, "{0} / {1} МиБ") : (1024L, "{0} / {1} КиБ");
        string Amount(long bytes) => bytes > 0 && bytes < unit * 0.01 ? $"<{0.01:0.00}" : (bytes / (double)unit).ToString("0.##");
        return L.F(format, Amount(used), Amount(total));
    }

    static string Rate(long bytesPerSec) => bytesPerSec switch
    {
        >= 1 << 20 => L.F("{0:0.#} МиБ/с", bytesPerSec / (double)(1 << 20)),
        >= 1024 => L.F("{0:0.#} КиБ/с", bytesPerSec / 1024.0),
        _ => L.F("{0} Б/с", bytesPerSec),
    };

    static string FormatUptime(TimeSpan u) =>
        u.TotalDays >= 1 ? L.F("{0} д {1} ч", (int)u.TotalDays, u.Hours)
        : u.TotalHours >= 1 ? L.F("{0} ч {1} мин", u.Hours, u.Minutes)
        : L.F("{0} мин {1} с", u.Minutes, u.Seconds);
}
