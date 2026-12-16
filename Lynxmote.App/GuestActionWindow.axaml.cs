using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Lynxmote.Core;

namespace Lynxmote.App;

internal enum GuestAction { Edit, Resize, Clone, Delete }

internal sealed record GuestSelection(IGuestManager Source, GuestTarget Target, string Name)
{
    public override string ToString() => $"{Target.Type} {Target.Id} · {Name}  /  {Source.Title} · {Target.Node}";
    public string Location => Source is ProxmoxSource server ? $"{Source.Title}  ·  {Target.Node}  ·  {server.ApiHost}"
        : $"{Source.Title}  ·  {Target.Node}";
}

public partial class GuestActionWindow : Window
{
    readonly MainViewModel _vm = null!;
    readonly GuestAction _action;
    readonly Dictionary<string, GuestNetworkChange> _adapters = [];
    string? _adapterKey;
    GuestSelection? _selection;
    GuestConfig? _guest;
    CloneOptions? _cloning;
    IReadOnlyList<string> _bridges = [];
    IReadOnlyList<string?> _bridgeValues = [];
    CancellationTokenSource? _loading, _sending;
    bool _closed, _uncertain, _ready;
    string _hint = "";

    public GuestActionWindow()
    {
        InitializeComponent();
        this.UseOwnTitleBar(this, captionButtons: false);
    }

    internal GuestActionWindow(MainViewModel vm, GuestAction action, GuestSelection[] choices, bool templates = false) : this()
    {
        _vm = vm;
        _action = action;
        (Title, SubmitButton.Content) = action switch
        {
            GuestAction.Edit => (L.T("Изменить конфигурацию"), L.T("Сохранить")),
            GuestAction.Resize => (L.T("Увеличить диск"), L.T("Увеличить диск")),
            GuestAction.Clone => (L.T(templates ? "Создать из шаблона" : "Клонировать"), L.T(templates ? "Создать" : "Клонировать")),
            _ => (L.T("Удалить безвозвратно"), L.T("Удалить")),
        };
        Heading.Text = Title;
        SubmitButton.Classes.Add(action == GuestAction.Delete ? "danger" : "accent");
        TemplatePanel.IsVisible = templates && choices.Length > 0;
        GuestSummary.IsVisible = !templates;
        SourceBox.ItemsSource = choices;
        if (!templates || choices.Select(c => c.Source).Distinct().Count() == 1) SourceBox.SelectedIndex = 0;
        SourceBox.SelectionChanged += async (_, _) => await LoadAsync();
        EditPanel.IsVisible = action == GuestAction.Edit;
        ResizePanel.IsVisible = action == GuestAction.Resize;
        ClonePanel.IsVisible = action == GuestAction.Clone;
        DeletePanel.IsVisible = action == GuestAction.Delete;
        ConfirmBox.TextChanging += (_, _) => UpdateSubmit();
        DiskBox.SelectionChanged += (_, _) => { SizeBox.Text = ""; UpdateSize(); };
        SizeBox.TextChanging += (_, _) => UpdateSize();
        LinkedBox.IsCheckedChanged += (_, _) => UpdateCloneMode();
        AdapterBox.SelectionChanged += (_, _) => ShowAdapter();
        BridgeBox.SelectionChanged += (_, _) => UpdateIp();
        IpBox.TextChanging += (_, _) => UpdateIp();
        this.OnFirstOpen(LoadAsync);
    }

    static int Number(TextBox field, int invalid = 0) =>
        int.TryParse(field.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : invalid;

    void SetError(string? error)
    {
        ErrorText.Text = error;
        ErrorArea.IsVisible = !string.IsNullOrEmpty(error);
    }

    async void Reload_Click(object? sender, RoutedEventArgs e) => await LoadAsync();

    async Task LoadAsync()
    {
        if (_sending is not null || _uncertain || _closed) return;
        _loading?.Cancel();
        using var load = new CancellationTokenSource();
        _loading = load;
        _ready = SubmitButton.IsEnabled = GuestPanel.IsVisible = false;
        _guest = null;
        _adapterKey = null;
        _adapters.Clear();
        _cloning = null;
        ConfirmBox.Text = "";
        _selection = SourceBox.SelectedItem as GuestSelection;
        Destination.Text = _selection?.Location;
        SetError(null);
        try
        {
            if (_selection is not { } choice)
            {
                ReloadButton.IsVisible = SourceBox.ItemCount > 0;
                SubmitButton.IsVisible = SourceBox.ItemCount > 0;
                StatusText.Text = SourceBox.ItemCount == 0 ? L.T("На доступных нодах нет шаблонов VM или LXC.")
                    : L.T("Выберите шаблон и проверьте сервер.");
                return;
            }
            StatusText.Text = L.T("Читаем конфигурацию…");
            var guest = await choice.Source.GetGuestConfigAsync(choice.Target, load.Token);
            if (load.IsCancellationRequested) return;
            if (guest.IsTemplate != TemplatePanel.IsVisible || guest.Target != choice.Target)
                throw new ProxmoxException(L.T("Конфигурация изменилась или занята. Обновите данные и проверьте параметры."));
            KindText.Text = guest.Target.Type;
            GuestName.Text = guest.DisplayName;
            ToolTip.SetTip(GuestName, guest.DisplayName);
            StateText.Text = L.T(guest.IsTemplate ? "Шаблон" : guest.Running ? "Работает" : "Остановлен");
            _guest = guest;
            _hint = choice.Source is DemoSource ? L.T("Только в демо-кластере.") : choice.Location;
            string? blocked = _action switch
            {
                GuestAction.Delete => guest.DeletionProblem(),
                GuestAction.Clone => string.IsNullOrEmpty(guest.Lock) ? null : L.F("Ресурс заблокирован задачей Proxmox ({0}).", guest.Lock),
                _ => guest.ModificationProblem(),
            };
            switch (_action)
            {
                case GuestAction.Edit:
                    IReadOnlyList<string>? bridges = null;
                    try { bridges = await choice.Source.GetBridgesAsync(choice.Target.Node, load.Token); }
                    catch (Exception e) when (!load.IsCancellationRequested && e is ProxmoxException or HttpRequestException or TaskCanceledException)
                    {
                        // Reading interfaces requires rights separate from editing CPU and memory.
                        Log.Write(choice.Source.Title, ProxmoxSource.Describe(e));
                    }
                    if (load.IsCancellationRequested) return;
                    LoadEditor(guest, bridges);
                    break;
                case GuestAction.Resize:
                    if (guest.Target.Container) SizeWarning.Text = L.T("Уменьшить диск обратно нельзя.");
                    DiskBox.ItemsSource = guest.Disks.Select(d => L.F("{0}  ·  {1}  ·  {2:0.##} ГиБ", d.Key, d.Storage, d.SizeGiB)).ToArray();
                    DiskBox.SelectedIndex = 0;
                    SizeBox.Text = "";
                    UpdateSize();
                    if (guest.Disks.Count == 0) blocked ??= L.T("Нет дисков с доступным размером для расширения.");
                    break;
                case GuestAction.Clone:
                    var options = await choice.Source.GetCloneOptionsAsync(choice.Target, load.Token);
                    if (load.IsCancellationRequested) return;
                    _cloning = options;
                    LoadClone(guest, options);
                    if (guest.Target.Container && guest.Running && options.Snapshots.Count == 0)
                        blocked ??= L.T("Для работающего LXC выберите снапшот или сначала завершите работу контейнера.");
                    break;
                case GuestAction.Delete:
                    DeletionWarning.Text = L.F("Proxmox удалит «{0}» вместе с дисками. Это действие нельзя отменить.", guest.DisplayName);
                    DeletionWarning.IsVisible = ConfirmPanel.IsVisible = blocked is null;
                    ConfirmLabel.Text = L.F("Для удаления введите ID {0}.", guest.Target.Id);
                    ConfirmBox.IsEnabled = blocked is null;
                    break;
            }
            DeletePanel.IsVisible = _action == GuestAction.Delete && blocked is null;
            GuestPanel.IsVisible = true;
            StatusText.Text = _hint;
            SetError(blocked);
            _ready = blocked is null;
            UpdateSubmit();
        }
        catch (Exception e) when (!load.IsCancellationRequested)
        {
            StatusText.Text = L.T("Проверьте подключение и нажмите «Обновить».");
            SetError(ProxmoxSource.Describe(e));
        }
        catch (Exception) when (load.IsCancellationRequested) { }
        finally
        {
            if (_loading == load) _loading = null;
        }
    }

    void LoadEditor(GuestConfig guest, IReadOnlyList<string>? bridges)
    {
        var lxc = guest.Target.Container;
        NameBox.Text = guest.Name;
        CoresBox.Text = guest.Cores?.ToString();
        CoresLabel.Text = L.T(lxc ? "Ядра CPU" : "Ядра на сокет");
        CoresBox.Watermark = lxc ? L.T("Без ограничения") : "";
        MemoryBox.Text = guest.MemoryMiB.ToString();
        SwapPanel.IsVisible = lxc;
        SwapBox.Text = guest.SwapMiB.ToString();
        BootBox.IsChecked = guest.OnBoot;
        Grid.SetRow(BootBox, lxc ? 1 : 0);
        Grid.SetColumn(BootBox, lxc ? 0 : 1);
        BootBox.Margin = lxc ? new Thickness(0, 8, 0, 0) : default;
        NetworkPanel.IsEnabled = bridges is not null;
        IpPanel.IsVisible = lxc;
        _bridges = bridges ?? [];
        AdapterBox.ItemsSource = guest.Networks.Count > 0 ? guest.Networks.Select(n => n.Key).ToArray() : new[] { "net0" };
        AdapterBox.SelectedIndex = 0;
        ShowAdapter();
        EditHint.Text = bridges is null ? L.T("Список мостов недоступен. Настройки сети останутся без изменений.")
            : guest.Running ? L.T("Часть изменений вступит в силу после выключения и запуска гостевой системы.")
            : L.T("Текущие параметры адаптеров сохраняются при смене моста и VLAN.");
    }

    string? Bridge => BridgeBox.SelectedIndex is var index && index >= 0 && index < _bridgeValues.Count ? _bridgeValues[index] : null;

    void SaveAdapter()
    {
        if (_adapterKey is not { } key || !NetworkPanel.IsEnabled || _guest is null) return;
        var original = _guest.Networks.FirstOrDefault(n => n.Key == key);
        // Never reserialize an untouched adapter. Existing configurations may use options
        // (e.g. a gateway with manual addressing) that the editor cannot express.
        if (Bridge == original?.Get("bridge") && (VlanBox.Text ?? "") == (original?.Get("tag") ?? "") &&
            (!_guest.Target.Container || (IpBox.Text ?? "") == (original is null ? "dhcp" : original.Get("ip") ?? "") &&
                (GatewayBox.Text ?? "") == (original?.Get("gw") ?? "")))
        {
            _adapters.Remove(key);
            return;
        }
        var ip = _guest.Target.Container && !string.IsNullOrWhiteSpace(IpBox.Text) ? IpBox.Text.Trim().ToLowerInvariant() : null;
        if (Bridge is null && _guest.Networks.Count == 0) ip = null;
        var gateway = GatewayBox.IsEnabled || original is not null && ip == original.Get("ip") ? GatewayBox.Text?.Trim() : null;
        if (string.IsNullOrEmpty(gateway)) gateway = null;
        int? vlan = Bridge is not null && !string.IsNullOrWhiteSpace(VlanBox.Text) ? Number(VlanBox) : null;
        _adapters[key] = new(key, Bridge, vlan, ip, gateway);
    }

    void ShowAdapter()
    {
        if (_guest is not { } guest || AdapterBox.SelectedItem is not string key) return;
        SaveAdapter();
        _adapterKey = key;
        var adapter = guest.Networks.FirstOrDefault(n => n.Key == key);
        var values = _adapters.GetValueOrDefault(key);
        var savedBridge = adapter?.Get("bridge");
        var bridges = _bridges.Cast<string?>().ToList();
        if (!bridges.Contains(savedBridge)) bridges.Insert(0, savedBridge);
        _bridgeValues = bridges;
        BridgeBox.ItemsSource = bridges.Select(b => b ?? L.T(adapter is null ? "Без сетевого адаптера" : "Без моста")).ToArray();
        BridgeBox.SelectedIndex = bridges.IndexOf(values is null ? savedBridge : values.Bridge);
        VlanBox.Text = values is null ? adapter?.Get("tag") : values.Vlan?.ToString();
        IpBox.Text = values is null ? (adapter is null ? "dhcp" : adapter.Get("ip")) : values.IPv4;
        GatewayBox.Text = values is null ? adapter?.Get("gw") : values.Gateway;
        UpdateIp();
    }

    void UpdateIp()
    {
        VlanBox.IsEnabled = Bridge is not null;
        IpPanel.IsEnabled = Bridge is not null || _guest?.Networks.Count > 0;
        GatewayBox.IsEnabled = _guest?.Target.Container == true && IpPanel.IsEnabled && IpBox.Text?.Contains('/') == true;
    }

    GuestDiskInfo? SelectedDisk => DiskBox.SelectedIndex >= 0 ? _guest?.Disks.ElementAtOrDefault(DiskBox.SelectedIndex) : null;

    void UpdateSize()
    {
        if (SelectedDisk is not { } disk) return;
        var size = Number(SizeBox);
        SizeHint.Text = size > disk.SizeGiB
            ? L.F("Будет добавлено {0:0.##} ГиБ.", size - disk.SizeGiB)
            : L.F("Укажите целое число больше {0:0.##} ГиБ.", disk.SizeGiB);
        UpdateSubmit();
    }

    void LoadClone(GuestConfig guest, CloneOptions choices)
    {
        NewIdBox.Text = choices.NextId.ToString();
        CloneNameBox.Text = string.IsNullOrEmpty(guest.Name) ? $"copy-{choices.NextId}" : guest.Name + "-copy";
        var snapshotRequired = guest.Target.Container && guest.Running;
        SnapshotPanel.IsVisible = !guest.IsTemplate && (choices.Snapshots.Count > 0 || snapshotRequired);
        SnapshotBox.ItemsSource = choices.Snapshots.Prepend(L.T(snapshotRequired ? "Выберите снапшот" : "Текущее состояние")).ToArray();
        SnapshotBox.SelectedIndex = 0;
        StorageBox.ItemsSource = choices.Disks.Select(d => d.FreeBytes is { } bytes
            ? L.F("{0}  ·  свободно {1:0.#} ГиБ", d.Id, bytes / (double)(1L << 30)) : d.Id)
            .Prepend(L.T("Как у источника")).ToArray();
        StorageBox.SelectedIndex = 0;
        LinkedBox.IsVisible = guest.IsTemplate;
        LinkedBox.IsChecked = false;
        UpdateCloneMode();
    }

    void UpdateCloneMode()
    {
        var linked = LinkedBox.IsChecked == true;
        StorageBox.IsEnabled = !linked;
        if (linked) StorageBox.SelectedIndex = 0;
        CloneHint.Text = L.T(linked
            ? "Копия будет зависеть от дисков шаблона. Нужна поддержка связанных копий в хранилище."
            : "Полная копия получит собственные диски и останется выключенной.");
    }

    void UpdateSubmit()
    {
        SubmitButton.IsEnabled = _ready && !_uncertain && _sending is null && _guest is { } guest && _action switch
        {
            GuestAction.Delete => ConfirmBox.Text == guest.Target.Id.ToString(CultureInfo.InvariantCulture),
            GuestAction.Resize => SelectedDisk is { } disk && Number(SizeBox) > disk.SizeGiB,
            _ => true,
        };
    }

    Func<CancellationToken, Task<AlertEvent>> Prepare(IGuestManager source, GuestConfig guest)
    {
        switch (_action)
        {
            case GuestAction.Clone:
                var storage = StorageBox.SelectedIndex > 0 ? _cloning!.Disks[StorageBox.SelectedIndex - 1].Id : null;
                var snapshot = SnapshotBox.SelectedIndex > 0 ? _cloning!.Snapshots[SnapshotBox.SelectedIndex - 1] : null;
                var clone = new GuestClone(guest, Number(NewIdBox), CloneNameBox.Text?.Trim() ?? "",
                    LinkedBox.IsChecked == true, storage, snapshot);
                clone.Validate();
                return ct => _vm.CloneGuestAsync(source, clone, ct);
            case GuestAction.Edit:
                SaveAdapter();
                int? cores = guest.Target.Container && string.IsNullOrWhiteSpace(CoresBox.Text) ? null : Number(CoresBox);
                var edit = new GuestUpdate(guest, NameBox.Text?.Trim() ?? "", cores, Number(MemoryBox), Number(SwapBox, -1),
                    BootBox.IsChecked == true, _adapters.Values.ToArray());
                edit.Changes();
                return ct => _vm.UpdateGuestAsync(source, edit, ct);
            case GuestAction.Resize:
                var resize = new DiskResize(guest, SelectedDisk!.Key, Number(SizeBox));
                resize.Validate();
                return ct => _vm.ResizeDiskAsync(source, resize, ct);
            case GuestAction.Delete:
                var confirmation = ConfirmBox.Text ?? "";
                guest.CheckDelete(confirmation);
                return ct => _vm.DeleteGuestAsync(source, guest, confirmation, ct);
            default: throw new InvalidOperationException();
        }
    }

    async void Submit_Click(object? sender, RoutedEventArgs e)
    {
        if (_sending is not null || _closed || _uncertain || !SubmitButton.IsEnabled ||
            _selection is not { } selection || _guest is not { } guest) return;
        Func<CancellationToken, Task<AlertEvent>> submit;
        try { submit = Prepare(selection.Source, guest); }
        catch (ProxmoxException ex) { SetError(ex.Message); return; }
        using var request = new CancellationTokenSource();
        _sending = request;
        GuestPanel.IsEnabled = SourceBox.IsEnabled = ReloadButton.IsEnabled = SubmitButton.IsEnabled = CloseButton.IsEnabled = false;
        SetError(null);
        StatusText.Text = L.T("Задача выполняется. Прекращение ожидания не отменит её на сервере.");
        CancelButton.Content = L.T("Перестать ждать");
        AlertEvent? result = null;
        try { result = await submit(request.Token); }
        catch (Exception ex)
        {
            _uncertain = ex is GuestTaskUncertainException;
            SetError(ProxmoxSource.Describe(ex));
        }
        finally { _sending = null; }
        if (_closed) return;
        if (result is not null)
        {
            Close(result);
            return;
        }
        GuestPanel.IsEnabled = SourceBox.IsEnabled = ReloadButton.IsEnabled = !_uncertain;
        CloseButton.IsEnabled = true;
        ConfirmBox.Text = "";
        CancelButton.Content = L.T(_uncertain ? "Закрыть" : "Отмена");
        StatusText.Text = _hint;
        UpdateSubmit();
    }

    void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        if (_sending is not null) _sending.Cancel();
        else Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_sending is not null && e.CloseReason == WindowCloseReason.WindowClosing) e.Cancel = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _loading?.Cancel();
        _sending?.Cancel();
        base.OnClosed(e);
    }
}
