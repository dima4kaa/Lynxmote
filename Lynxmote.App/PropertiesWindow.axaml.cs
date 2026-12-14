using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Lynxmote.Core;

namespace Lynxmote.App;

public partial class PropertiesWindow : Window
{
    readonly ResourceRow? _row;
    readonly MainViewModel? _vm;
    bool _loading = true;

    public PropertiesWindow()
    {
        InitializeComponent();
        this.UseOwnTitleBar(TitleBar, captionButtons: true);
    }

    public PropertiesWindow(ResourceRow row, MainViewModel vm) : this()
    {
        (_row, _vm) = (row, vm);
        DataContext = row;
        if (!row.IsNode) Grid.SetColumnSpan(NetCard, 3); // VMs and containers have no temperature card
        Title = L.F("Свойства: {0}", row.Name);
        void UpdateEvents(object? sender, NotifyCollectionChangedEventArgs? args)
        {
            if (args is not null && args.Action != NotifyCollectionChangedAction.Reset
                && (args.NewItems ?? args.OldItems)?[0] is AlertEvent e && e.Id != row.Key) return;
            var events = vm.Events.Where(e => e.Id == row.Key).ToList();
            EventsList.ItemsSource = events;
            NoEvents.IsVisible = events.Count == 0;
        }
        UpdateEvents(null, null);
        vm.Events.CollectionChanged += UpdateEvents;
        Closed += (_, _) => vm.Events.CollectionChanged -= UpdateEvents;
        Closing += (_, _) => Thresholds_Changed(null, new RoutedEventArgs()); // digits typed but not yet committed

        this.OnFirstOpen(async () =>
        {
            await vm.LoadAddressAsync(row);
            await LoadConnectionsAsync();
        });

        OwnBox.IsChecked = vm.HasOwnThresholds(row.Key);
        ShowThresholds(vm.ThresholdsFor(row.Key));
        _loading = false;
    }

    void ShowThresholds(Thresholds t)
    {
        (CpuBox.Value, TempBox.Value, DiskBox.Value) = ((decimal)t.CpuPct, (decimal)t.TempC, (decimal)t.DiskPct);
        ThresholdsBoxes.IsEnabled = OwnBox.IsChecked == true;
        ThresholdsHint.Text = OwnBox.IsChecked == true ? L.T("Действуют только для этого сервера") : L.T("Сейчас действуют общие значения из настроек");
    }

    void Thresholds_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading || _row is null || _vm is null) return;
        _loading = true;
        if (OwnBox.IsChecked == true)
            _vm.SetThresholds(_row.Key, SettingsWindow.Read(CpuBox, TempBox, DiskBox));
        else
            _vm.SetThresholds(_row.Key, null);
        ShowThresholds(_vm.ThresholdsFor(_row.Key));
        _loading = false;
    }

    async void RefreshConnections_Click(object? sender, RoutedEventArgs e) => await LoadConnectionsAsync();

    async void GuestLogin_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && _row is not null && await LoginWindow.ShowForAsync(this, _row, _vm))
            await LoadConnectionsAsync();
    }

    async Task LoadConnectionsAsync()
    {
        if (_row is null || _vm is null) return;
        if (!_row.Running)
        {
            ShowConnections([], L.T("Сервер выключен"));
            return;
        }
        ConnectionsHint.Text = L.T("Загрузка…");
        var (terminal, problem) = await TerminalWindow.ConnectSavedAsync(_row, _vm);
        if (terminal is null)
        {
            ShowConnections([], problem);
            return;
        }
        using (terminal)
        {
            try
            {
                var windows = terminal is SshTerminal { IsWindows: true };
                var result = await terminal.RunAsync(windows ? WindowsGuest.Connections : NetConnections.Command, default);
                var list = windows ? WindowsGuest.ParseConnections(result.Output) : NetConnections.Parse(result.Output);
                // qm guest exec fails with "No QEMU guest agent configured" or "...agent is not running" (on stderr).
                ShowConnections(list, result.ExitCode != 0 && Shell.NoAgent(result.Output)
                    ? L.T("В VM нет qemu-guest-agent: откройте её «Терминал» один раз и войдите в неё по SSH")
                    : result.ExitCode != 0 ? result.Output
                    : list.Count == 0 ? L.T("Подключений нет") : L.F("Установленных соединений: {0}", list.Count));
                if (result.ExitCode == 0) ConnectionsCount.Text = list.Count.ToString();
            }
            catch (Exception ex)
            {
                ShowConnections([], ex.Message);
            }
        }
    }

    void ShowConnections(List<NetConnection> list, string? hint)
    {
        ConnectionsCount.Text = "—";
        ConnectionsList.ItemsSource = list;
        ConnectionsHeader.IsVisible = list.Count > 0;
        ConnectionsHint.Text = hint;
    }

    void OpenTerminal(object? sender, RoutedEventArgs e)
    {
        if (_row is not null && _vm is not null) new TerminalWindow(_row, _vm).Show(this);
    }
}
