using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Lynxmote.Core;

namespace Lynxmote.App;

public partial class CreateVmWindow : Window
{
    sealed record Target(IVmCreator Source, string Node)
    {
        public override string ToString() => $"{Source.Title}  ·  {Node}";
    }

    sealed record Choice(string? Id, string Label)
    {
        public override string ToString() => Label;
    }

    readonly MainViewModel _vm = null!;
    readonly bool _container;
    CancellationTokenSource? _loading, _creating;
    VmOptions? _options;
    string _suggestedName = "";
    bool _updatingNodes, _closed, _uncertain;

    public CreateVmWindow()
    {
        InitializeComponent();
        this.UseOwnTitleBar(this, captionButtons: false);
    }

    public CreateVmWindow(MainViewModel vm, ResourceRow? preferred = null, bool container = false) : this()
    {
        _vm = vm;
        _container = container;
        if (container)
        {
            TitleText.Text = Title = L.T("Новый контейнер LXC");
            IdLabel.Text = "CT ID";
            NameLabel.Text = L.T("Имя контейнера");
            Avalonia.Automation.AutomationProperties.SetName(NameBox, NameLabel.Text);
            Avalonia.Automation.AutomationProperties.SetName(VmIdBox, IdLabel.Text);
            NameBox.Watermark = "ct-112";
            SubmitButton.Content = L.T("Создать LXC");
            VmMediaPanel.IsVisible = AgentBox.IsVisible = false;
            LxcTemplatePanel.IsVisible = true;
            MemoryBox.Text = "1024";
            DiskSizeBox.Text = "8";
        }
        OsBox.ItemsSource = new[] { "Linux", "Windows 11 / Server 2022+", "Windows 10 / Server 2016–2019", L.T("Другая ОС") };
        OsBox.SelectedIndex = 0;
        UpdateHardware();
        OsBox.SelectionChanged += (_, _) => UpdateHardware();
        IsoBox.SelectionChanged += (_, _) => UpdateMedia();
        BridgeBox.SelectionChanged += (_, _) =>
        {
            VlanBox.IsEnabled = Value(BridgeBox) is not null;
            IpPanel.IsVisible = _container && VlanBox.IsEnabled;
        };
        IpBox.TextChanging += (_, _) =>
            GatewayBox.IsEnabled = !string.IsNullOrEmpty(IpBox.Text) && !string.Equals(IpBox.Text.Trim(), "dhcp", StringComparison.OrdinalIgnoreCase);
        GatewayBox.IsEnabled = false;
        NodeBox.SelectionChanged += async (_, _) =>
        {
            if (!_updatingNodes) await LoadOptionsAsync(keepChoices: false);
        };
        VmIdBox.TextChanging += (_, _) => SuggestName();
        StorageBox.SelectionChanged += (_, _) => UpdateWarnings();
        DiskSizeBox.TextChanging += (_, _) => UpdateWarnings();
        this.OnFirstOpen(async () =>
        {
            var target = preferred is not null && vm.SourceOf(preferred) is IVmCreator source
                ? new Target(source, preferred.Node) : null;
            await RefreshNodesAsync(target);
            if (!_closed && _options is not null && NameBox.Text == _suggestedName)
            {
                NameBox.Focus();
                NameBox.SelectAll();
            }
        });
    }

    Target? Destination => NodeBox.SelectedItem as Target;
    static string? Value(ComboBox box) => (box.SelectedItem as Choice)?.Id;
    static int Number(TextBox box) =>
        int.TryParse(box.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;

    static void Fill(ComboBox box, IEnumerable<Choice> choices, string? selected)
    {
        var items = choices.ToArray();
        box.ItemsSource = items;
        box.SelectedItem = items.FirstOrDefault(c => c.Id == selected) ?? items.FirstOrDefault();
    }

    async void Refresh_Click(object? sender, RoutedEventArgs e) => await RefreshNodesAsync(Destination);

    async Task RefreshNodesAsync(Target? preferred)
    {
        var targets = (from node in _vm.Nodes
                       let source = _vm.SourceOf(node) as IVmCreator
                       where node.Running && !node.Stale && source is not null && (!_container || source is IGuestManager)
                       select new Target(source, node.Node)).ToArray();
        var previous = Destination;
        _updatingNodes = true;
        NodeBox.ItemsSource = targets;
        // Don't choose a different server on the user's behalf.
        NodeBox.SelectedItem = targets.FirstOrDefault(t => t == preferred)
            ?? (preferred is null && targets.Select(t => t.Source).Distinct().Count() == 1 ? targets[0] : null);
        _updatingNodes = false;
        await LoadOptionsAsync(keepChoices: previous is not null && previous == Destination);
    }

    async Task LoadOptionsAsync(bool keepChoices)
    {
        _loading?.Cancel();
        using var load = new CancellationTokenSource();
        _loading = load;
        SetError(null);
        _options = null;
        OptionsPanel.IsEnabled = SubmitButton.IsEnabled = VmIdBox.IsEnabled = false;
        var storage = keepChoices ? Value(StorageBox) : null;
        var iso = keepChoices ? Value(IsoBox) : null;
        var template = keepChoices ? Value(TemplateBox) : null;
        var bridge = keepChoices ? Value(BridgeBox) : null;
        if (!keepChoices)
        {
            StartBox.IsChecked = false;
            VlanBox.Text = "";
            IpBox.Text = "dhcp";
            GatewayBox.Text = PasswordBox.Text = PublicKeyBox.Text = "";
        }
        AccessPanel.IsVisible = _container && Destination is { Source: not DemoSource };
        TemplateBox.ItemsSource = StorageBox.ItemsSource = IsoBox.ItemsSource = BridgeBox.ItemsSource = null;
        VmIdBox.Text = "";
        WarningText.IsVisible = false;
        try
        {
            if (Destination is not { } target)
            {
                StatusText.Text = NodeBox.ItemCount == 0 ? L.T("Нет доступных нод. Проверьте подключение и обновите список.")
                    : L.T("Выберите сервер и ноду.");
                return;
            }

            StatusText.Text = L.T("Запрашиваем параметры ноды…");
            var options = _container
                ? await ((IGuestManager)target.Source).GetContainerOptionsAsync(target.Node, load.Token)
                : await target.Source.GetVmOptionsAsync(target.Node, load.Token);
            if (load.IsCancellationRequested) return;
            _options = options;
            VmIdBox.Text = options.NextId.ToString(CultureInfo.InvariantCulture);
            Fill(StorageBox, options.Disks.Select(d => new Choice(d.Id, d.FreeBytes is { } bytes
                ? L.F("{0}  ·  свободно {1:0.#} ГиБ", d.Id, bytes / (double)(1L << 30)) : d.Id)),
                storage ?? (options.Disks.Any(d => d.Id == "local-lvm") ? "local-lvm" : null));
            Fill(IsoBox, options.Isos.Select(id => new Choice(id, id.Replace(":iso/", "  /  ")))
                .Prepend(new(null, L.T("Без ISO-образа"))), iso);
            Fill(TemplateBox, options.Templates.Select(id => new Choice(id, id.Replace(":vztmpl/", "  /  "))), template);
            Fill(BridgeBox, options.Bridges.Select(b => new Choice(b, b))
                .Prepend(new(null, L.T("Без сетевого адаптера"))), keepChoices ? bridge : "vmbr0");
            if (template is not null && template != Value(TemplateBox)) TemplateBox.SelectedIndex = -1;
            if (iso != Value(IsoBox) || keepChoices && (storage != Value(StorageBox) || bridge != Value(BridgeBox)
                || template != Value(TemplateBox)))
            {
                StartBox.IsChecked = false;
                SetError(L.T("Параметры ноды изменились. Проверьте диск, образ и сеть."));
            }
            UpdateMedia();
            UpdateWarnings();
            OptionsPanel.IsEnabled = VmIdBox.IsEnabled = SubmitButton.IsEnabled = true;
            StatusText.Text = DestinationHint(target);
        }
        catch (Exception ex) when (!load.IsCancellationRequested)
        {
            StatusText.Text = L.T("Проверьте подключение и нажмите «Обновить».");
            SetError(ProxmoxSource.Describe(ex));
        }
        catch (Exception) when (load.IsCancellationRequested) { } // Closed or a newer selection won.
        finally
        {
            if (_loading == load) _loading = null;
        }
    }

    string DestinationHint(Target target) => target.Source switch
    {
        DemoSource when _container => L.T("Демо · контейнер не требует пароля и ключа."),
        DemoSource => L.T("Демо · VM сохранится до закрытия приложения."),
        ProxmoxSource server => L.F("Создание на {0}", $"{target.Node}  ·  {server.ApiHost}"),
        _ => L.F("Создание на {0}", target),
    };

    void SuggestName()
    {
        var old = _suggestedName;
        _suggestedName = Number(VmIdBox) is >= 100 and <= 999999999 ? (_container ? "ct-" : "vm-") + Number(VmIdBox) : "";
        if (NameBox.Text == old || string.IsNullOrEmpty(NameBox.Text)) NameBox.Text = _suggestedName;
    }

    void UpdateMedia()
    {
        MediaHint.Text = Value(IsoBox) switch
        {
            not null => L.T("ISO подключится как CD/DVD. Установку ОС можно начать в консоли Proxmox."),
            _ when _options?.Isos.Count == 0 => L.T("Нет доступных ISO. Можно создать VM с пустым диском или добавить образ в Proxmox и обновить список."),
            _ => L.T("VM будет создана с пустым диском. Для установки ОС выберите ISO-образ."),
        };
        ToolTip.SetTip(IsoBox, Value(IsoBox));
    }

    void UpdateHardware()
    {
        if (_container)
        {
            HardwareHint.Text = L.T("Непривилегированный LXC");
            return;
        }
        var os = (VmGuestOs)OsBox.SelectedIndex;
        HardwareHint.Text = os switch
        {
            VmGuestOs.Linux => "VirtIO SCSI  ·  SeaBIOS",
            VmGuestOs.Windows11 => "SATA  ·  UEFI  ·  TPM 2.0",
            _ => "SATA  ·  SeaBIOS",
        };
        if (os == VmGuestOs.Windows11)
        {
            if (MemoryBox.Text == "2048") MemoryBox.Text = "4096";
            if (DiskSizeBox.Text == "32") DiskSizeBox.Text = "64";
        }
    }

    void UpdateWarnings()
    {
        if (_options is not { } options) return;
        var storage = options.Disks.FirstOrDefault(d => d.Id == Value(StorageBox));
        var warning = options.Warning;
        if (storage?.FreeBytes is { } free && ((long)Number(DiskSizeBox) << 30) > free)
            warning = L.T("Размер диска превышает свободное место в хранилище.") + " " + warning;
        WarningText.Text = warning;
        WarningText.IsVisible = !string.IsNullOrEmpty(warning);
    }

    void SetError(string? error)
    {
        ErrorText.Text = error;
        ErrorArea.IsVisible = !string.IsNullOrEmpty(error);
    }

    async void Submit_Click(object? sender, RoutedEventArgs e)
    {
        if (_creating is not null || _uncertain || _options is null || Destination is not { } target) return;
        var id = Number(VmIdBox);
        var name = NameBox.Text?.Trim() ?? "";
        var cores = Number(CoresBox);
        var memory = Number(MemoryBox);
        var size = Number(DiskSizeBox);
        var storage = Value(StorageBox) ?? "";
        var bridge = Value(BridgeBox);
        int? vlan = bridge is not null && !string.IsNullOrWhiteSpace(VlanBox.Text) ? Number(VlanBox) : null;
        var start = StartBox.IsChecked == true;
        string? problem;
        Func<CancellationToken, Task<AlertEvent>> submit;
        if (_container)
        {
            var ip = bridge is null ? null : string.IsNullOrWhiteSpace(IpBox.Text) ? "dhcp" : IpBox.Text.Trim().ToLowerInvariant();
            var gw = bridge is not null && GatewayBox.IsEnabled && !string.IsNullOrWhiteSpace(GatewayBox.Text) ? GatewayBox.Text.Trim() : null;
            var swap = int.TryParse(SwapBox.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : -1;
            var request = new ContainerCreateRequest(target.Node, id, name, cores, memory, swap, size,
                storage, Value(TemplateBox) ?? "", bridge, vlan, ip, gw, start,
                AccessPanel.IsVisible ? PasswordBox.Text : null, AccessPanel.IsVisible ? PublicKeyBox.Text?.Trim() : null);
            problem = request.Problem(demo: target.Source is DemoSource);
            submit = ct => _vm.CreateContainerAsync((IGuestManager)target.Source, request, ct);
        }
        else
        {
            var request = new VmCreateRequest(target.Node, id, name, cores, memory, size, storage,
                (VmGuestOs)OsBox.SelectedIndex, Value(IsoBox), bridge, vlan, start, AgentBox.IsChecked == true);
            problem = request.Problem();
            submit = ct => _vm.CreateVmAsync(target.Source, request, ct);
        }
        if (problem is not null)
        {
            SetError(problem);
            return;
        }

        SetError(null);
        using var create = new CancellationTokenSource();
        _creating = create;
        OptionsPanel.IsEnabled = NodeBox.IsEnabled = VmIdBox.IsEnabled = NameBox.IsEnabled =
            SubmitButton.IsEnabled = RefreshButton.IsEnabled = CloseButton.IsEnabled = false;
        StatusText.Text = L.F("Создаём {0} {1} на {2}… Прекращение ожидания не отменит задачу на сервере.", _container ? "LXC" : "VM", id, target.Node);
        CancelButton.Content = L.T("Перестать ждать");
        AlertEvent? result = null;
        try
        {
            result = await submit(create.Token);
        }
        catch (Exception ex)
        {
            _uncertain = ex is GuestTaskUncertainException;
            SetError(ProxmoxSource.Describe(ex));
        }
        finally
        {
            _creating = null;
        }
        if (_closed) return;
        if (result is not null)
        {
            Close(result);
            return;
        }
        OptionsPanel.IsEnabled = NodeBox.IsEnabled = VmIdBox.IsEnabled = NameBox.IsEnabled =
            SubmitButton.IsEnabled = RefreshButton.IsEnabled = !_uncertain;
        CloseButton.IsEnabled = true;
        CancelButton.Content = _uncertain ? L.T("Закрыть") : L.T("Отмена");
        StatusText.Text = DestinationHint(target);
    }

    void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        if (_creating is not null) _creating.Cancel();
        else Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_creating is not null && e.CloseReason == WindowCloseReason.WindowClosing) e.Cancel = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        PasswordBox.Text = PublicKeyBox.Text = "";
        _loading?.Cancel();
        _creating?.Cancel();
        base.OnClosed(e);
    }
}
