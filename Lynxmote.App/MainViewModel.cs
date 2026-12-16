using System.Collections.ObjectModel;
using Avalonia.Collections;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lynxmote.Core;

namespace Lynxmote.App;

/// <summary>A sheet tab at the bottom of the table. "Все" shows everything; others show what was moved there.</summary>
public partial class SheetTab(string name, bool isAll = false) : ObservableObject
{
    public string Name { get; } = name;
    public bool IsAll { get; } = isAll;
    [ObservableProperty] private int _count;
}

/// <summary>A connected server (or the demo) with its own alert state.</summary>
public partial class SourceState(IResourceSource source, Func<string, Thresholds> thresholdsFor) : ObservableObject
{
    public IResourceSource Source { get; } = source;
    public AlertEngine Engine { get; } = new(id => thresholdsFor(source.Key + ":" + id));
    public string Title => Source.Title;
    public bool SkipGuestAgent
    {
        get => Source is ProxmoxSource { SkipGuestAgent: true };
        set
        {
            if (Source is not ProxmoxSource pve || pve.SkipGuestAgent == value) return;
            pve.SkipGuestAgent = value;
            LastPoll = default;
            OnPropertyChanged();
        }
    }
    public DateTime LastPoll { get; set; }
    internal Task CurrentPoll { get; set; } = Task.CompletedTask;
    // The creation task records its own event, even when /cluster/resources lags behind.
    internal HashSet<string> Creating { get; } = [];
    internal HashSet<string> Deleting { get; } = [];
    internal HashSet<string> Deleted { get; } = [];
    /// <summary>The server's last reported problem, so it is announced once and not on every poll.</summary>
    public string? Problem { get; set; }
    [ObservableProperty] private bool _online = true;
}

/// <summary>One line of a multi-server widget: who, a short value, and a 0..100 bar.</summary>
public sealed record WidgetLine(ResourceRow Row, string Value, double Pct, string Metric = "cpu")
{
    public bool IsMemory => Metric == "ram";
    public bool IsDisk => Metric == "disk";
}

/// <summary>A floating card over the table; Row is null until its resource has loaded.</summary>
public partial class WidgetVm(WidgetConfig config) : ObservableObject
{
    public WidgetConfig Config { get; } = config;
    public bool IsServer => Config.Kind == WidgetKind.Server;
    public bool IsGroup => Config.Kind == WidgetKind.Group;
    public bool IsSummary => Config.Kind == WidgetKind.Summary;
    public bool IsTop => Config.Kind == WidgetKind.Top;
    public bool IsCommand => Config.Kind == WidgetKind.Command;
    public bool IsList => IsGroup || IsTop;
    /// <summary>The user's name, or the kind's name in the current language.</summary>
    public string Title => Config.Title.Length > 0 ? Config.Title : L.T(KindName(Config.Kind));

    public static string KindName(string kind) => kind switch
    {
        WidgetKind.Group => "Группа серверов",
        WidgetKind.Summary => "Сводка по выборке",
        WidgetKind.Top => "Самые нагруженные",
        WidgetKind.Command => "Быстрая команда",
        _ => "Виджеты",
    };

    /// <summary>What the widget watches, for the widget builder's list.</summary>
    public string ScopeText => IsServer || IsCommand ? Row?.Name ?? "—"
        : Config.Keys.Count == 0 ? L.T("Все VM и контейнеры")
        : L.F("Серверов: {0}", Config.Keys.Count);

    [ObservableProperty] private ResourceRow? _row;
    [ObservableProperty] private IReadOnlyList<WidgetLine> _lines = [];
    [ObservableProperty] private string _summaryRunning = "—";
    [ObservableProperty] private string _summaryCpu = "—";
    [ObservableProperty] private string _summaryTemp = "—";
    [ObservableProperty] private int _summaryProblems;
    [ObservableProperty] private string _commandOutput = "";
    [ObservableProperty] private string _commandStatus = "";
    [ObservableProperty] private bool _commandBusy;

    /// <summary>Recomputes what the widget shows from the current rows.</summary>
    public void Refresh(IReadOnlyDictionary<string, ResourceRow> rows)
    {
        if (IsServer)
        {
            Row = rows.GetValueOrDefault(Config.Key);
            return;
        }
        // An empty selection means every VM and container.
        var pool = Config.Keys.Count == 0
            ? rows.Values.Where(r => !r.IsNode).ToList()
            : Config.Keys.Select(rows.GetValueOrDefault).OfType<ResourceRow>().ToList();
        Row = pool.FirstOrDefault();
        if (IsGroup)
        {
            Lines = pool.Select(r => new WidgetLine(r, r.Running && !r.Stale
                ? $"CPU {r.CpuText}  RAM {r.MemPctText}" : r.StatusText, r.Stale ? 0 : r.Cpu ?? 0)).ToList();
        }
        else if (IsTop)
        {
            Func<ResourceRow, double?> metric = Config.Metric switch
            {
                "ram" => r => r.MemPct,
                "disk" => r => r.DiskPct,
                _ => r => r.Cpu, // also old "temp" widgets: VMs and containers have no sensors
            };
            Lines = pool.Where(r => r.Running && !r.Stale && metric(r).HasValue).OrderByDescending(metric).Take(Math.Max(1, Config.Count))
                .Select(r => new WidgetLine(r, ResourceRow.FormatPercent(metric(r)), Math.Min(100, metric(r)!.Value), Config.Metric)).ToList();
        }
        else if (IsSummary)
        {
            var running = pool.Where(r => r.Running && !r.Stale).ToList();
            SummaryRunning = $"{running.Count}/{pool.Count}";
            SummaryCpu = ResourceRow.FormatPercent(running.Average(r => r.Cpu));
            // Only nodes have sensors: take the nodes the selection runs on.
            var temps = rows.Values
                .Where(n => n.IsNode && n.Running && !n.Stale && n.Temp is not null && pool.Any(r => r.SourceKey == n.SourceKey && r.Node == n.Node))
                .Select(n => n.Temp!.Value).ToList();
            SummaryTemp = temps.Count == 0 ? "—" : $"{temps.Max():0} °C";
            SummaryProblems = pool.Count(r => r.HasProblem);
        }
    }
    [ObservableProperty] private double _x = config.X;
    [ObservableProperty] private double _y = config.Y;
    [ObservableProperty] private bool _cpu = config.Cpu;
    [ObservableProperty] private bool _ram = config.Ram;
    [ObservableProperty] private bool _disk = config.Disk;
    [ObservableProperty] private bool _temp = config.Temp;
    [ObservableProperty] private bool _net = config.Net;

    partial void OnXChanged(double value) => Config.X = value;
    partial void OnYChanged(double value) => Config.Y = value;
    partial void OnCpuChanged(bool value) => Config.Cpu = value;
    partial void OnRamChanged(bool value) => Config.Ram = value;
    partial void OnDiskChanged(bool value) => Config.Disk = value;
    partial void OnTempChanged(bool value) => Config.Temp = value;
    partial void OnNetChanged(bool value) => Config.Net = value;
}

public partial class MainViewModel : ObservableObject, IDisposable
{
    public static string NoSection => L.T("Без раздела");

    readonly AppSettings _settings;
    readonly EventJournal? _journal;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly Dictionary<string, ResourceRow> _rows = [];

    public MainViewModel(AppSettings? settings = null, EventJournal? journal = null)
    {
        _settings = settings ?? AppSettings.Load();
        _journal = journal;
        // Restoring history must not replay notifications or feed old readings to AlertEngine.
        if (_journal is not null)
            foreach (var e in _journal.Read()) Events.Add(e);
        JournalProblem = _journal?.Problem;
        View = new DataGridCollectionView(Rows) { Filter = o => Matches((ResourceRow)o) };
        Tabs.Add(new SheetTab(L.T("Все"), isAll: true));
        foreach (var name in _settings.Tabs) Tabs.Add(new SheetTab(name));
        _selectedTab = Tabs[0];
        foreach (var w in _settings.Widgets) Widgets.Add(new WidgetVm(w));
        UpdateGrouping();

        if (_settings.Demo) Sources.Add(NewSource(new DemoSource()));
        foreach (var cfg in _settings.Servers)
            Sources.Add(NewSource(new ProxmoxSource(cfg, Secrets.Unprotect(cfg.ProtectedSecret) ?? "")));
        Sources.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasSources));

        _timer.Tick += (_, _) => PollDue();
        _timer.Start();
    }

    public void Dispose()
    {
        _timer.Stop();
        foreach (var source in Sources) (source.Source as IDisposable)?.Dispose();
        Sources.Clear(); // ignore replies that were still in flight at shutdown
    }

    public ObservableCollection<ResourceRow> Rows { get; } = [];
    /// <summary>Physical hosts, shown as cards above the table; the table itself lists only VMs and containers.</summary>
    public ObservableCollection<ResourceRow> Nodes { get; } = [];
    public DataGridCollectionView View { get; }
    public ObservableCollection<AlertEvent> Events { get; } = [];
    [ObservableProperty] private string? _journalProblem;
    public string JournalHint => L.F(DemoOnly ? "Отдельный журнал демо · до {0} событий" : "На этом компьютере · до {0} событий", EventJournal.Limit);
    public ObservableCollection<SheetTab> Tabs { get; } = [];
    public ObservableCollection<SourceState> Sources { get; } = [];
    public ObservableCollection<WidgetVm> Widgets { get; } = [];
    public IReadOnlyList<string> Sections => _settings.Sections;
    public bool HasSources => Sources.Count > 0;
    public bool DemoOnly => _settings.DemoOnly;
    public bool CloseToTray => _settings.CloseToTray;
    public bool DesktopNotifications => _settings.DesktopNotifications;
    public string Theme => _settings.Theme;
    public string Appearance => _settings.Appearance;
    public string Language => _settings.Language;

    public bool NodesCollapsed
    {
        get => _settings.NodesCollapsed;
        set
        {
            _settings.NodesCollapsed = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>Raised for every new event; the window turns warnings into toasts.</summary>
    public event Action<AlertEvent>? Alert;

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _onlyProblems;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(InspectorOpen))] private bool _isLogOpen;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(InspectorOpen))] private bool _roomForBothPanels;
    [ObservableProperty] private string _newTabName = "";
    [ObservableProperty] private SheetTab? _selectedTab;
    /// <summary>What the inspector shows: the selected table row or node card.</summary>
    [ObservableProperty] private ResourceRow? _selected;
    /// <summary>Node whose guests the table is narrowed to, or null for all.</summary>
    [ObservableProperty] private string? _nodeFilter;

    public bool InspectorOpen
    {
        // On a laptop the log borrows the inspector's space without changing its saved preference.
        get => _settings.InspectorOpen && (!IsLogOpen || RoomForBothPanels);
        set
        {
            if (value && !RoomForBothPanels) IsLogOpen = false;
            if (_settings.InspectorOpen == value) return;
            _settings.InspectorOpen = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    [ObservableProperty] private string _nodesSummary = "—";
    [ObservableProperty] private string _guestsSummary = "—";
    [ObservableProperty] private string _cpuSummary = "—";
    [ObservableProperty] private string _tempSummary = "—";
    [ObservableProperty] private int _problemsCount;
    [ObservableProperty] private string _traySummary = "";

    partial void OnSearchChanged(string value) => View.Refresh();
    partial void OnOnlyProblemsChanged(bool value) => View.Refresh();
    partial void OnSelectedTabChanged(SheetTab? value) => View.Refresh();

    partial void OnSelectedChanged(ResourceRow? value) => _ = LoadAddressAsync(value);

    /// <summary>Found addresses are kept; a miss (no guest agent yet) is retried on the next selection.</summary>
    public async Task LoadAddressAsync(ResourceRow? row)
    {
        if (row is null || !row.Running || row.Agentless || row.LoadingAddress || row.Address is not null || SourceOf(row) is not { } source) return;
        var version = row.AddressVersion;
        row.LoadingAddress = true;
        row.AddressText = "…";
        try
        {
            var node = row.Node;
            var address = await source.AddressAsync(row.LocalId, node, default);
            if (version != row.AddressVersion || !row.Running || row.Agentless || node != row.Node) return;
            row.Address ??= address;
            row.AddressText = row.Address ?? L.T("неизвестен");
        }
        finally { if (version == row.AddressVersion) row.LoadingAddress = false; }
    }

    partial void OnNodeFilterChanged(string? value)
    {
        foreach (var n in Nodes) n.IsFilterActive = n.Node == value;
        View.Refresh();
    }

    /// <summary>Clicking a node card selects it; clicking the filtered one again shows all guests.</summary>
    public void ToggleNodeFilter(ResourceRow node)
    {
        Selected = node;
        NodeFilter = NodeFilter == node.Node ? null : node.Node;
    }

    SourceState NewSource(IResourceSource source) => new(source, ThresholdsFor);

    // ---- servers ----

    public void EnableDemo()
    {
        if (Sources.Any(s => s.Source is DemoSource)) return;
        _settings.Demo = true;
        _settings.Save();
        Sources.Insert(0, NewSource(new DemoSource()));
    }

    public void AddServer(ServerConfig cfg, string secret)
    {
        cfg.ProtectedSecret = Secrets.Protect(secret);
        _settings.Servers.Add(cfg);
        _settings.Save();
        Sources.Add(NewSource(new ProxmoxSource(cfg, secret)));
    }

    public void RemoveSource(SourceState s)
    {
        Sources.Remove(s);
        if (s.Source is DemoSource) _settings.Demo = false;
        else _settings.Servers.RemoveAll(c => c.Key == s.Source.Key);
        _settings.Save();
        (s.Source as IDisposable)?.Dispose();
        foreach (var row in Rows.Where(r => r.SourceKey == s.Source.Key).ToList()) RemoveRow(row);
        UpdateSummary();
    }

    public IResourceSource? SourceOf(ResourceRow row) =>
        Sources.FirstOrDefault(s => s.Source.Key == row.SourceKey)?.Source;

    public ServerConfig? ConfigOf(ResourceRow row) => _settings.Servers.FirstOrDefault(c => c.Key == row.SourceKey);

    public string ExportServers() => ServerList.Export(_settings.Servers);

    public bool HasServer(ServerEntry e) => _settings.Servers.Any(s => s.Url == e.Url && s.TokenId == e.TokenId);

    public void SaveSettings() => _settings.Save();

    public void SaveTheme(string theme) =>
        SavePreferences(GlobalThresholds, CloseToTray, DesktopNotifications, Appearance, theme, Language);

    // ---- thresholds ----

    public Thresholds GlobalThresholds => _settings.Thresholds;

    public Thresholds ThresholdsFor(string key) => _settings.ThresholdsOf.GetValueOrDefault(key) ?? _settings.Thresholds;

    public bool HasOwnThresholds(string key) => _settings.ThresholdsOf.ContainsKey(key);

    public void SavePreferences(Thresholds t, bool closeToTray, bool desktopNotifications,
        string appearance, string theme, string language)
    {
        var old = (_settings.Thresholds, _settings.CloseToTray, _settings.DesktopNotifications,
            _settings.Appearance, _settings.Theme, _settings.Language);
        _settings.Thresholds = t;
        _settings.CloseToTray = closeToTray;
        _settings.DesktopNotifications = desktopNotifications;
        _settings.Appearance = appearance;
        _settings.Theme = theme;
        _settings.Language = language;
        try { _settings.Save(); }
        catch
        {
            (_settings.Thresholds, _settings.CloseToTray, _settings.DesktopNotifications,
                _settings.Appearance, _settings.Theme, _settings.Language) = old;
            throw;
        }
    }

    /// <summary>Own danger levels for one resource; null goes back to the global ones.</summary>
    public void SetThresholds(string key, Thresholds? t)
    {
        if (t is null) _settings.ThresholdsOf.Remove(key);
        else _settings.ThresholdsOf[key] = t;
        _settings.Save();
    }

    // ---- tabs ----

    [RelayCommand]
    void CreateTab()
    {
        var name = NewTabName.Trim();
        if (name.Length == 0 || Tabs.Any(t => t.Name == name)) return;
        Tabs.Add(new SheetTab(name));
        _settings.Tabs.Add(name);
        _settings.Save();
        NewTabName = "";
        SelectedTab = Tabs[^1];
    }

    public void DeleteTab(SheetTab tab)
    {
        if (tab.IsAll) return;
        if (SelectedTab == tab) SelectedTab = Tabs[0];
        Tabs.Remove(tab);
        _settings.Tabs.Remove(tab.Name);
        RemoveAssignments(_settings.TabOf, tab.Name);
        _settings.Save();
        UpdateSummary();
    }

    /// <summary>Moves rows into a tab; null takes them out of any tab.</summary>
    public void MoveToTab(IEnumerable<ResourceRow> rows, SheetTab? tab)
    {
        foreach (var r in rows)
            if (tab is null || tab.IsAll) _settings.TabOf.Remove(r.Key);
            else _settings.TabOf[r.Key] = tab.Name;
        _settings.Save();
        View.Refresh();
        UpdateSummary();
    }

    // ---- sections: groups inside the table ----

    /// <summary>Moves rows into a section, creating it if new; null takes them out of any section.</summary>
    public void MoveToSection(IEnumerable<ResourceRow> rows, string? section)
    {
        section = section?.Trim();
        if (section is { Length: > 0 } && !_settings.Sections.Contains(section)) _settings.Sections.Add(section);
        foreach (var r in rows)
        {
            if (string.IsNullOrEmpty(section)) _settings.SectionOf.Remove(r.Key);
            else _settings.SectionOf[r.Key] = section;
            r.Section = SectionOf(r.Key);
        }
        // A section nobody is in any more disappears.
        _settings.Sections.RemoveAll(s => !_settings.SectionOf.ContainsValue(s));
        _settings.Save();
        UpdateGrouping();
    }

    string SectionOf(string key) => _settings.SectionOf.GetValueOrDefault(key) ?? NoSection;

    void UpdateGrouping()
    {
        // No sections: no group headers at all, the table stays flat.
        var want = _settings.Sections.Count > 0;
        if (want == View.GroupDescriptions.Count > 0)
        {
            View.Refresh();
            return;
        }
        if (want) View.GroupDescriptions.Add(new DataGridPathGroupDescription(nameof(ResourceRow.Section)));
        else View.GroupDescriptions.Clear();
    }

    static void RemoveAssignments(Dictionary<string, string> map, string name)
    {
        foreach (var key in map.Where(p => p.Value == name).Select(p => p.Key).ToList()) map.Remove(key);
    }

    // ---- widgets ----

    /// <summary>New widgets go side by side in rows instead of piling up on one spot.</summary>
    (double X, double Y) NextWidgetSpot()
    {
        var n = Widgets.Count;
        return (24 + 266 * (n % 5), 24 + 210 * (n / 5 % 3));
    }

    public void AddWidget(ResourceRow row)
    {
        var (x, y) = NextWidgetSpot();
        var cfg = new WidgetConfig { Key = row.Key, X = x, Y = y };
        _settings.Widgets.Add(cfg);
        _settings.Save();
        Widgets.Add(new WidgetVm(cfg) { Row = row });
    }

    /// <summary>A widget made in the widget builder.</summary>
    public void AddWidget(WidgetConfig cfg)
    {
        (cfg.X, cfg.Y) = NextWidgetSpot();
        _settings.Widgets.Add(cfg);
        _settings.Save();
        var w = new WidgetVm(cfg);
        w.Refresh(_rows);
        Widgets.Add(w);
    }

    /// <summary>Everything a widget can watch: nodes first, then VMs and containers.</summary>
    public IReadOnlyList<ResourceRow> AllResources => Rows.OrderBy(r => !r.IsNode).ThenBy(r => r.Name).ToList();

    public ResourceRow? RowOf(string key) => _rows.GetValueOrDefault(key);

    public void RemoveWidget(WidgetVm w)
    {
        Widgets.Remove(w);
        _settings.Widgets.Remove(w.Config);
        _settings.Save();
    }

    // ---- actions ----

    // Guest configuration and lifecycle actions are in MainViewModel.Guests.cs.

    internal async Task<ResourceRow?> WaitForRowAsync(string key)
    {
        if (_rows.TryGetValue(key, out var current)) return current;
        var listed = new TaskCompletionSource<ResourceRow>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
        {
            if (_rows.TryGetValue(key, out var row)) listed.TrySetResult(row);
        }
        Rows.CollectionChanged += Check;
        try { return await listed.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { return null; }
        finally { Rows.CollectionChanged -= Check; }
    }

    public async Task RunAsync(PowerAction action, IReadOnlyList<ResourceRow> rows)
    {
        foreach (var r in rows)
        {
            if (SourceOf(r) is not { } source) continue;
            try
            {
                Push(new AlertEvent(DateTime.Now, Severity.Info, r.Name, await source.ApplyAsync(r.LocalId, action, default), r.Key, source.Title));
                r.Expect(action);
            }
            catch (Exception e)
            {
                Log.Write(r.Name, $"{action} failed: {e}");
                Push(new AlertEvent(DateTime.Now, Severity.Warning, r.Name, L.F("Ошибка: {0}", ProxmoxSource.Describe(e)), r.Key, source.Title));
            }
        }
    }

    public void ClearEvents()
    {
        if (SaveEvents([])) Events.Clear();
    }

    bool SaveEvents(IEnumerable<AlertEvent> events)
    {
        if (_journal is null) return true;
        var saved = _journal.Save(events);
        JournalProblem = _journal.Problem;
        return saved;
    }

    /// <summary>The row for an event, with the tab and filters cleared if they hide it; null if it is gone.</summary>
    public ResourceRow? Reveal(string key)
    {
        if (!_rows.TryGetValue(key, out var row)) return null;
        if (!row.IsNode && !Matches(row))
        {
            Search = "";
            OnlyProblems = false;
            NodeFilter = null;
            SelectedTab = Tabs[0];
        }
        Selected = row;
        return row;
    }

    // ---- polling ----

    void PollDue()
    {
        var now = DateTime.UtcNow;
        foreach (var s in Sources)
            if (s.CurrentPoll.IsCompleted && now - s.LastPoll >= s.Source.Interval)
                s.CurrentPoll = PollAsync(s);
    }

    async Task PollAsync(SourceState s)
    {
        var real = s.Source is ProxmoxSource; // the demo's made-up alerts stay out of the log
        var reports = new List<AlertEvent>();
        void Report(AlertEvent e)
        {
            if (real) Log.Write(s.Title, $"{e.Severity}: {e.ResourceName}: {e.Message}");
            reports.Add(e with { SourceName = e.Id is null ? null : s.Title });
        }
        s.LastPoll = DateTime.UtcNow;
        try
        {
            var snaps = await s.Source.FetchAsync(default);
            if (!Sources.Contains(s)) return; // removed while we were waiting
            if (!s.Online)
            {
                s.Online = true;
                Report(new AlertEvent(DateTime.Now, Severity.Info, s.Title, L.T("Связь восстановлена")));
            }
            if (s.Deleted.Count > 0)
            {
                // A just-deleted guest may still be in the cluster cache for a few seconds.
                s.Deleted.IntersectWith(snaps.Select(r => r.Id));
                snaps = snaps.Where(r => !s.Deleted.Contains(r.Id)).ToList();
            }
            Merge(s, snaps);
            if (s.Source is ProxmoxSource { Problem: var problem } && problem != s.Problem)
            {
                s.Problem = problem;
                if (problem is not null) Report(new AlertEvent(DateTime.Now, Severity.Warning, s.Title, problem));
            }
            foreach (var e in s.Engine.Observe(snaps, DateTime.Now, s.Creating, s.Deleting))
                Report(e with { Id = e.Id is null ? null : s.Source.Key + ":" + e.Id });
            if (s.Creating.Count != 0) s.Creating.ExceptWith(snaps.Select(r => r.Id));
        }
        catch (Exception e)
        {
            if (Sources.Contains(s) && s.Online)
            {
                s.Online = false;
                if (real) Log.Write(s.Title, "poll failed: " + e);
                reports.Add(new AlertEvent(DateTime.Now, Severity.Critical, s.Title, L.F("Нет связи: {0}", ProxmoxSource.Describe(e))));
                foreach (var row in Rows.Where(r => r.SourceKey == s.Source.Key)) row.MarkStale();
                foreach (var w in Widgets) w.Refresh(_rows);
                if (OnlyProblems) View.Refresh();
            }
        }
        if (reports.Count > 0) Publish(reports);
        UpdateSummary();
    }

    void Merge(SourceState s, IReadOnlyList<ResourceSnapshot> snaps)
    {
        var seen = new HashSet<string>();
        foreach (var snap in snaps)
        {
            var key = s.Source.Key + ":" + snap.Id;
            seen.Add(key);
            if (_rows.TryGetValue(key, out var row))
            {
                row.Update(snap, ThresholdsFor(key));
                if (Selected == row && row.AddressText == "…") _ = LoadAddressAsync(row);
                continue;
            }
            // Fill the row before adding it: the table filter decides on IsNode when the row arrives.
            row = new ResourceRow(key, s.Source.Key, snap.Id) { Section = SectionOf(key) };
            row.Update(snap, ThresholdsFor(key));
            _rows[key] = row;
            Rows.Add(row);
            if (row.IsNode)
            {
                row.IsFilterActive = row.Node == NodeFilter;
                Nodes.Add(row);
            }
        }
        foreach (var gone in Rows.Where(r => r.SourceKey == s.Source.Key && !seen.Contains(r.Key)).ToList())
            RemoveRow(gone);
        foreach (var w in Widgets) w.Refresh(_rows);
        if (OnlyProblems) View.Refresh(); // the problem set changes every poll
    }

    void RemoveRow(ResourceRow row)
    {
        Rows.Remove(row);
        Nodes.Remove(row);
        _rows.Remove(row.Key);
        if (Selected == row) Selected = null;
        if (row.IsNode && NodeFilter == row.Node) NodeFilter = null;
        foreach (var w in Widgets) w.Refresh(_rows);
    }

    void UpdateSummary()
    {
        var nodes = Rows.Where(r => r.IsNode).ToList();
        var guests = Rows.Where(r => !r.IsNode).ToList();
        NodesSummary = $"{nodes.Count(n => n.Running && !n.Stale)}/{nodes.Count}";
        GuestsSummary = $"{guests.Count(g => g.Running && !g.Stale)}/{guests.Count}";
        CpuSummary = ResourceRow.FormatPercent(nodes.Where(n => n.Running && !n.Stale).Average(n => n.Cpu));
        var temps = nodes.Where(n => n.Running && !n.Stale && n.Temp is not null).Select(n => n.Temp!.Value).ToList();
        TempSummary = temps.Count == 0 ? "—" : $"{temps.Max():0} °C";
        ProblemsCount = Rows.Count(r => r.HasProblem);
        TraySummary = Rows.Count == 0 ? "" : L.F("Ноды {0} · VM и LXC {1} · Проблемы {2}", NodesSummary, GuestsSummary, ProblemsCount);
        foreach (var tab in Tabs)
            tab.Count = tab.IsAll ? guests.Count : guests.Count(r => _settings.TabOf.GetValueOrDefault(r.Key) == tab.Name);
        foreach (var n in nodes)
        {
            var mine = guests.Where(g => g.SourceKey == n.SourceKey && g.Node == n.Node).ToList();
            n.GuestsText = L.F("{0} из {1} запущено", mine.Count(g => g.Running), mine.Count);
        }
    }

    void Push(AlertEvent e) => Publish([e]);

    void Publish(IReadOnlyList<AlertEvent> batch)
    {
        foreach (var e in batch)
        {
            Events.Insert(0, e);
            if (Events.Count > EventJournal.Limit) Events.RemoveAt(Events.Count - 1);
        }
        // One atomic replacement per update, even if a node and all its guests go offline together.
        SaveEvents(Events);
        foreach (var e in batch) Alert?.Invoke(e);
    }

    bool Matches(ResourceRow r) =>
        !r.IsNode &&
        (NodeFilter is null || r.Node == NodeFilter) &&
        (SelectedTab is null || SelectedTab.IsAll || _settings.TabOf.GetValueOrDefault(r.Key) == SelectedTab.Name) &&
        (!OnlyProblems || r.HasProblem) &&
        (Search.Length == 0
         || r.Name.Contains(Search, StringComparison.OrdinalIgnoreCase)
         || r.Node.Contains(Search, StringComparison.OrdinalIgnoreCase));
}
