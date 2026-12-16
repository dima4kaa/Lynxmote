using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Lynxmote.Core;

namespace Lynxmote.App;

public partial class MainWindow : Window
{
    const double BothPanelsWidth = 1700;
    WindowNotificationManager? _toasts;

    public MainWindow()
    {
        InitializeComponent();
        // Right-click acts on the row under the cursor, like in a spreadsheet.
        ResourceGrid.AddHandler(PointerPressedEvent, SelectRowOnRightClick, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, Shortcuts, RoutingStrategies.Tunnel);
        // Fit the summary in the actual gap between search and the title bar actions.
        SummarySlot.SizeChanged += (_, e) =>
        {
            HeaderStats.IsVisible = e.NewSize.Width >= 208;
            HeaderLoad.IsVisible = e.NewSize.Width >= 380;
        };
        SizeChanged += (_, e) =>
        {
            if (DataContext is MainViewModel vm) vm.RoomForBothPanels = e.NewSize.Width >= BothPanelsWidth;
        };
    }

    void Shortcuts(object? sender, KeyEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (e.Key == Key.F)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.I)
        {
            Vm.InspectorOpen = !Vm.InspectorOpen;
            e.Handled = true;
        }
    }

    void Search_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Vm.Search = "";
        ResourceGrid.Focus();
    }

    MainViewModel Vm => (MainViewModel)DataContext!;

    List<ResourceRow> SelectedRows => ResourceGrid.SelectedItems.OfType<ResourceRow>().ToList();

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Vm.RoomForBothPanels = Bounds.Width >= BothPanelsWidth;
        if (_toasts is not null) return;
        _toasts = new WindowNotificationManager(this) { Position = NotificationPosition.BottomRight, MaxItems = 4, Margin = new Thickness(0, 0, 8, 48) };
        if (_tray is null && OperatingSystem.IsWindows() && this.TryGetPlatformHandle() is { HandleDescriptor: "HWND", Handle: var hwnd } && hwnd != 0)
            AttachTray(new WindowsTray(this, hwnd, Vm));
        Vm.Alert += OnAlert;
    }

    void ShowToast(AlertEvent e)
    {
        var type = e.Severity == Severity.Critical ? NotificationType.Error : NotificationType.Warning;
        _toasts?.Show(new Notification(e.ResourceName, e.Message, type));
    }

    // ---- title bar ----

    void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else
            BeginMoveDrag(e);
    }

    void ToggleTheme(object? sender, RoutedEventArgs e)
    {
        var toLight = ActualThemeVariant == ThemeVariant.Dark;
        try
        {
            Vm.SaveTheme(toLight ? "Light" : "Dark");
            Application.Current!.RequestedThemeVariant = toLight ? ThemeVariant.Light : ThemeVariant.Dark;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _toasts?.Show(new Notification(L.T("Оформление"),
                L.F("Не удалось сохранить настройки. {0}", ex.Message), NotificationType.Error));
        }
    }

    void OpenSettings(object? sender, RoutedEventArgs e)
    {
        var settings = new SettingsWindow(Vm, _tray?.EnsureIcon() == true);
        if (Screens.ScreenFromWindow(this) is { } screen)
            settings.MaxHeight = Math.Min(settings.MaxHeight, screen.WorkingArea.Height / screen.Scaling - 24);
        _ = settings.ShowDialog(this);
    }

    void ToTray_Click(object? sender, RoutedEventArgs e)
    {
        if (!TryHideToTray())
            _toasts?.Show(new Notification("Lynxmote", L.T("Не удалось создать значок в трее."), NotificationType.Warning));
    }

    void OpenWidgets(object? sender, RoutedEventArgs e) => new WidgetsWindow(Vm).ShowDialog(this);

    void Exit_Click(object? sender, RoutedEventArgs e) => ExitApplication();

    // shortcut: Explorer is Windows only; use TopLevel.Launcher when the app ships for other OSes.
    void OpenLog(object? sender, RoutedEventArgs e) =>
        System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{Log.FilePath}\"");

    void ToggleNodes_Click(object? sender, RoutedEventArgs e) => Vm.NodesCollapsed = !Vm.NodesCollapsed;

    async void ConnectServer(object? sender, RoutedEventArgs e)
    {
        if (await new ConnectWindow().ShowDialog<NewServer?>(this) is { } server)
            Vm.AddServer(server.Config, server.Secret);
    }

    void OpenDemo(object? sender, RoutedEventArgs e) => Vm.EnableDemo();

    void CreateVm_Click(object? sender, RoutedEventArgs e) => OpenCreateVm(Vm.Selected);
    void CreateLxc_Click(object? sender, RoutedEventArgs e) => OpenCreateVm(Vm.Selected, container: true);
    void CreateTemplate_Click(object? sender, RoutedEventArgs e) => OpenTemplates();

    void OpenCreateVm(ResourceRow? preferred, bool container = false) =>
        ShowGuestDialog(new CreateVmWindow(Vm, preferred, container), reveal: true);

    void OpenTemplates(ResourceRow? node = null)
    {
        var choices = (from state in Vm.Sources
                       where state.Online
                       let source = state.Source as IGuestManager
                       where source is not null
                       from template in source.Templates
                       where node is null || node.SourceKey == source.Key && node.Node == template.Target.Node
                       where Vm.Nodes.Any(n => n.SourceKey == source.Key && n.Node == template.Target.Node && n.Running && !n.Stale)
                       select new GuestSelection(source, template.Target, template.Name)).ToArray();
        ShowGuestDialog(new GuestActionWindow(Vm, GuestAction.Clone, choices, templates: true), reveal: true);
    }

    void Manage(ResourceRow? row, GuestAction action)
    {
        if (row is not { GuestTarget: { } target, Stale: false } || Vm.SourceOf(row) is not IGuestManager source) return;
        var choice = new GuestSelection(source, target, row.Name);
        ShowGuestDialog(new GuestActionWindow(Vm, action, [choice]), reveal: action == GuestAction.Clone);
    }

    async void ShowGuestDialog(Window dialog, bool reveal)
    {
        if (Screens.ScreenFromWindow(this) is { } screen)
        {
            dialog.MaxHeight = Math.Min(dialog.MaxHeight, screen.WorkingArea.Height / screen.Scaling - 24);
            dialog.MaxWidth = Math.Min(dialog.MaxWidth, screen.WorkingArea.Width / screen.Scaling - 24);
        }
        // CenterOwner positions the loading view. The form grows when the node responds.
        dialog.SizeChanged += (_, e) =>
        {
            if (!dialog.IsVisible || e.NewSize.Height <= e.PreviousSize.Height ||
                dialog.Screens.ScreenFromWindow(dialog) is not { } display) return;
            var area = display.WorkingArea;
            var bottom = area.Bottom - (int)Math.Ceiling((e.NewSize.Height + 8) * display.Scaling);
            if (dialog.Position.Y > bottom)
                dialog.Position = new PixelPoint(dialog.Position.X, Math.Max(area.Y, bottom));
        };
        if (await dialog.ShowDialog<AlertEvent?>(this) is not { } created || _exiting) return;
        if (!reveal || created.Id is not { } key)
        {
            _toasts?.Show(new Notification(created.ResourceName, created.Message, NotificationType.Success));
            return;
        }
        var row = Vm.Rows.FirstOrDefault(r => r.Key == key);
        var message = row is null ? created.Message + " " + L.T("Ожидаем обновления списка VM.") : created.Message;
        _toasts?.Show(new Notification(created.ResourceName, message, NotificationType.Success));
        if (row is null)
        {
            // Proxmox can finish qmcreate before its cluster cache lists the guest.
            var before = (Vm.Selected, Vm.Search, Vm.NodeFilter, Vm.OnlyProblems, Vm.SelectedTab);
            row = await Vm.WaitForRowAsync(key);
            if (_exiting || !IsVisible || before != (Vm.Selected, Vm.Search, Vm.NodeFilter, Vm.OnlyProblems, Vm.SelectedTab)) return;
        }
        if (row is not null) GoTo(row);
    }

    // ---- table ----

    void SelectRowOnRightClick(object? sender, PointerPressedEventArgs e)
    {
        var source = e.Source as Visual;
        // A click on empty space (not a row, header or scrollbar) clears the selection.
        if (e.GetCurrentPoint(ResourceGrid).Properties.IsLeftButtonPressed
            && source?.FindAncestorOfType<DataGridRow>(includeSelf: true) is null
            && source?.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true) is null
            && source?.FindAncestorOfType<Avalonia.Controls.Primitives.ScrollBar>(includeSelf: true) is null
            && source?.FindAncestorOfType<DataGridRowGroupHeader>(includeSelf: true) is null)
        {
            ResourceGrid.SelectedItem = null;
            Vm.Selected = null;
            return;
        }
        if (!e.GetCurrentPoint(ResourceGrid).Properties.IsRightButtonPressed) return;
        if ((e.Source as StyledElement)?.DataContext is ResourceRow row && !ResourceGrid.SelectedItems.Contains(row))
            ResourceGrid.SelectedItem = row;
    }

    void Grid_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as StyledElement)?.DataContext is ResourceRow row) OpenProperties(row);
    }

    void Grid_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ResourceGrid.SelectedItem is ResourceRow row) Vm.Selected = row;
    }

    void Log_DoubleTapped(object? sender, TappedEventArgs e)
    {
        // Server-wide events (lost connection) have no row to point at.
        if ((e.Source as StyledElement)?.DataContext is AlertEvent { Id: { } key } && Vm.RowOf(key) is { } row)
        {
            if (!Vm.RoomForBothPanels) Vm.IsLogOpen = false;
            GoTo(row);
        }
    }

    async void ClearEvents_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm.Events.Count > 0 && await ConfirmAsync(L.T("Очистить журнал событий?"),
            L.T("Сохранённые события будут удалены и из свойств машин. Это действие нельзя отменить."),
            L.T("Очистить"), allowSkip: false))
            Vm.ClearEvents();
    }

    /// <summary>Shows a VM in the table or a node in the inspector.</summary>
    void GoTo(ResourceRow row)
    {
        Vm.Reveal(row.Key);
        if (row.IsNode)
        {
            ResourceGrid.SelectedItem = null;
            Vm.Selected = row;
            Vm.InspectorOpen = true;
            return;
        }
        ResourceGrid.SelectedItem = row;
        ResourceGrid.ScrollIntoView(row, null);
    }

    // ---- nodes ----

    void Node_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: ResourceRow node } c || !e.GetCurrentPoint(c).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            OpenProperties(node);
            return;
        }
        ResourceGrid.SelectedItem = null;
        Vm.ToggleNodeFilter(node);
    }

    void Node_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: ResourceRow node } c) return;
        e.Handled = true;
        var create = Item(L.T("Создать VM…"), () => OpenCreateVm(node));
        create.IsEnabled = node.Running && !node.Stale && Vm.SourceOf(node) is IVmCreator;
        var container = Item(L.T("Создать LXC…"), () => OpenCreateVm(node, container: true));
        var template = Item(L.T("Из шаблона VM или LXC…"), () => OpenTemplates(node));
        container.IsEnabled = template.IsEnabled = create.IsEnabled && Vm.SourceOf(node) is IGuestManager;
        new ContextMenu
        {
            ItemsSource = new Control[]
            {
                Item(L.T(node.IsFilterActive ? "Показать все VM" : "Показать только VM этой ноды"), () => Vm.ToggleNodeFilter(node)),
                create, container, template, new Separator(),
                Item(L.T("Терминал"), () => OpenTerminal(node)),
                Item(L.T("Файлы"), () => OpenFiles(node)),
                Item(L.T("Вход по SSH…"), () => OpenLogin(node)),
                Item(L.T("Добавить виджет"), () => Vm.AddWidget(node)),
                new Separator(),
                Bold(Item(L.T("Свойства"), () => OpenProperties(node))),
            },
        }.Open(c);
    }

    // ---- inspector ----

    ResourceRow? Inspected => Vm.Selected;

    void InspectorEdit_Click(object? sender, RoutedEventArgs e) => Manage(Inspected, GuestAction.Edit);
    void InspectorMore_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control c || Inspected is not { } row) return;
        OpenMenu(c,
            Item(L.T("Увеличить диск…"), () => Manage(row, GuestAction.Resize)),
            Item(L.T("Клонировать…"), () => Manage(row, GuestAction.Clone)),
            new Separator(),
            Item(L.T("Удалить…"), () => Manage(row, GuestAction.Delete)));
    }

    ResourceRow? SingleGuest => SelectedRows is [var row] ? row : null;
    void Edit_Click(object? sender, RoutedEventArgs e) => Manage(SingleGuest, GuestAction.Edit);
    void Resize_Click(object? sender, RoutedEventArgs e) => Manage(SingleGuest, GuestAction.Resize);
    void Clone_Click(object? sender, RoutedEventArgs e) => Manage(SingleGuest, GuestAction.Clone);
    void DeleteGuest_Click(object? sender, RoutedEventArgs e) => Manage(SingleGuest, GuestAction.Delete);

    void CloseInspector(object? sender, RoutedEventArgs e) => Vm.InspectorOpen = false;

    async void InspectorStart_Click(object? sender, RoutedEventArgs e) => await Act(PowerAction.Start, Inspected);
    async void InspectorStop_Click(object? sender, RoutedEventArgs e) => await Act(PowerAction.Stop, Inspected);
    async void InspectorReboot_Click(object? sender, RoutedEventArgs e) => await Act(PowerAction.Reboot, Inspected);
    async void InspectorSnapshot_Click(object? sender, RoutedEventArgs e) => await Act(PowerAction.Snapshot, Inspected);

    void InspectorTerminal_Click(object? sender, RoutedEventArgs e)
    {
        if (Inspected is { } row) OpenTerminal(row);
    }

    void InspectorWidget_Click(object? sender, RoutedEventArgs e)
    {
        if (Inspected is { } row) Vm.AddWidget(row);
    }

    void InspectorProperties_Click(object? sender, RoutedEventArgs e)
    {
        if (Inspected is { } row) OpenProperties(row);
    }

    void InspectorFiles_Click(object? sender, RoutedEventArgs e)
    {
        if (Inspected is { } row) OpenFiles(row);
    }

    void OpenTerminal(ResourceRow row) => new TerminalWindow(row, Vm).Show(this);

    void OpenFiles(ResourceRow row) => new FilesWindow(row, Vm).Show(this);

    // ---- SSH login without the terminal ----

    void Login_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ResourceRow row) OpenLogin(row);
    }

    void LoginMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedRows.FirstOrDefault() is { } row) OpenLogin(row);
    }

    void OpenLogin(ResourceRow row) => _ = LoginWindow.ShowForAsync(this, row, Vm);

    void RowMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var rows = SelectedRows;
        if (rows.Count == 0)
        {
            e.Cancel = true;
            return;
        }

        // Power actions only make sense for guests, and only the ones that change their state.
        StartItem.IsVisible = rows.Any(r => r.CanStart);
        StopItem.IsVisible = RebootItem.IsVisible = rows.Any(r => r.CanStop);
        SnapshotItem.IsVisible = PowerSeparator.IsVisible = rows.Any(r => !r.IsNode);
        LoginItem.IsVisible = rows.Count == 1 && LoginWindow.Available(rows[0], Vm);
        EditItem.IsVisible = ResizeItem.IsVisible = CloneItem.IsVisible = DeleteGuestItem.IsVisible =
            ManageSeparator.IsVisible = rows is [{ IsGuest: true, Stale: false } guest] && Vm.SourceOf(guest) is IGuestManager;

        SectionMenu.Items.Clear();
        foreach (var section in Vm.Sections)
            SectionMenu.Items.Add(Item(section, () => Vm.MoveToSection(rows, section)));
        if (SectionMenu.Items.Count > 0) SectionMenu.Items.Add(new Separator());
        SectionMenu.Items.Add(Item(L.T("Новый раздел…"), async () =>
        {
            if (await PromptAsync(L.T("Новый раздел"), L.T("Например, Продакшн")) is { } name) Vm.MoveToSection(rows, name);
        }));
        SectionMenu.Items.Add(Item(L.T("Убрать из раздела"), () => Vm.MoveToSection(rows, null)));

        MoveMenu.Items.Clear();
        foreach (var tab in Vm.Tabs.Where(t => !t.IsAll))
            MoveMenu.Items.Add(Item(tab.Name, () => Vm.MoveToTab(rows, tab)));
        if (MoveMenu.Items.Count == 0)
            MoveMenu.Items.Add(new MenuItem { Header = L.T("Сначала создайте вкладку кнопкой + внизу"), IsEnabled = false });
        MoveMenu.Items.Add(new Separator());
        MoveMenu.Items.Add(Item(L.T("Убрать из вкладки"), () => Vm.MoveToTab(rows, null)));
    }

    void Details_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedRows.FirstOrDefault() is { } row) OpenProperties(row);
    }

    void OpenProperties(ResourceRow row) => new PropertiesWindow(row, Vm).Show(this);

    void AddWidget_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var row in SelectedRows) Vm.AddWidget(row);
    }

    async void Start_Click(object? sender, RoutedEventArgs e) => await Act(PowerAction.Start, SelectedRows);
    async void Snapshot_Click(object? sender, RoutedEventArgs e) => await Act(PowerAction.Snapshot, SelectedRows);
    async void Stop_Click(object? sender, RoutedEventArgs e) => await Act(PowerAction.Stop, SelectedRows);
    async void Reboot_Click(object? sender, RoutedEventArgs e) => await Act(PowerAction.Reboot, SelectedRows);

    Task Act(PowerAction action, ResourceRow? row) => row is null ? Task.CompletedTask : Act(action, [row]);

    /// <summary>Runs an action on the guests it applies to; stop and reboot ask first.</summary>
    async Task Act(PowerAction action, IEnumerable<ResourceRow> selection)
    {
        var rows = selection.Where(r => !r.IsNode && action switch
        {
            PowerAction.Start => r.CanStart, // false while an earlier command is still in progress
            PowerAction.Snapshot => true,
            _ => r.CanStop,
        }).ToList();
        if (rows.Count == 0) return;
        if (action is PowerAction.Stop or PowerAction.Reboot)
        {
            var verb = L.T(action == PowerAction.Stop ? "Остановить" : "Перезагрузить");
            var what = rows.Count == 1 ? rows[0].Name : L.F("{0} шт.", rows.Count);
            if (!await ConfirmAsync($"{verb} {what}?", L.T("Несохранённые данные внутри гостевой системы могут быть потеряны."), verb))
                return;
        }
        await Vm.RunAsync(action, rows);
    }

    // ---- widgets ----

    WidgetVm? _dragged;
    Point _dragStart, _dragOrigin;

    void Widget_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: WidgetVm w } c || !e.GetCurrentPoint(c).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2 && w.Row is { } row)
        {
            OpenProperties(row);
            return;
        }
        _dragged = w;
        _dragStart = e.GetPosition(WidgetLayer);
        _dragOrigin = new Point(w.X, w.Y);
        e.Pointer.Capture(c);
        e.Handled = true;
    }

    void Widget_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragged is null || sender is not Control c) return;
        var p = e.GetPosition(WidgetLayer);
        // Keep the card inside the table area.
        _dragged.X = Math.Clamp(_dragOrigin.X + p.X - _dragStart.X, 0, Math.Max(0, WidgetLayer.Bounds.Width - c.Bounds.Width));
        _dragged.Y = Math.Clamp(_dragOrigin.Y + p.Y - _dragStart.Y, 0, Math.Max(0, WidgetLayer.Bounds.Height - c.Bounds.Height));
    }

    void Widget_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragged is null) return;
        _dragged = null;
        e.Pointer.Capture(null);
        Vm.SaveSettings();
    }

    void Widget_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: WidgetVm w } c) return;
        e.Handled = true;
        MenuItem Toggle(string header, bool on, Action<bool> set)
        {
            var item = new MenuItem { Header = header, ToggleType = MenuItemToggleType.CheckBox, IsChecked = on };
            item.Click += (_, _) =>
            {
                set(!on);
                Vm.SaveSettings();
            };
            return item;
        }
        var menu = new List<Control>();
        if (w.IsServer)
        {
            menu.AddRange([
                Toggle("CPU", w.Cpu, v => w.Cpu = v),
                Toggle("RAM", w.Ram, v => w.Ram = v),
                Toggle(L.T("Диск"), w.Disk, v => w.Disk = v),
                Toggle(L.T("Температура"), w.Temp, v => w.Temp = v),
                Toggle(L.T("Сеть"), w.Net, v => w.Net = v),
                new Separator(),
            ]);
        }
        menu.Add(Item(L.T("Удалить виджет"), () => Vm.RemoveWidget(w)));
        // Multi-server widgets point at their first server, the command widget at its target.
        if (w.Row is { } row && (w.IsServer || w.IsCommand))
        {
            menu.Insert(0, Item(L.F(row.IsNode ? "Перейти к ноде {0}" : "Перейти к {0}", row.Name), () => GoTo(row)));
            menu.Insert(1, new Separator());
            menu.Add(new Separator());
            menu.Add(Bold(Item(L.T("Свойства"), () => OpenProperties(row))));
        }
        new ContextMenu { ItemsSource = menu }.Open(c);
    }

    async void WidgetRun_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not WidgetVm { Row: { } row } w) return;
        w.CommandBusy = true;
        w.CommandStatus = L.T("Выполняется…");
        var (terminal, problem) = await TerminalWindow.ConnectSavedAsync(row, Vm);
        if (terminal is null)
        {
            (w.CommandOutput, w.CommandStatus, w.CommandBusy) = ("", problem ?? "", false);
            return;
        }
        using (terminal)
        {
            try
            {
                var r = await terminal.RunAsync(w.Config.Command, default);
                // The card is small: keep the tail, where the answer usually is.
                w.CommandOutput = string.Join('\n', r.Output.Split('\n').TakeLast(8));
                w.CommandStatus = L.F(r.ExitCode == 0 ? "Готово в {0:HH:mm:ss}" : "Код {1} в {0:HH:mm:ss}", DateTime.Now, r.ExitCode);
            }
            catch (Exception ex)
            {
                (w.CommandOutput, w.CommandStatus) = ("", ex.Message);
            }
        }
        w.CommandBusy = false;
    }

    // ---- tabs and servers ----

    void CreateTab_Click(object? sender, RoutedEventArgs e)
    {
        Vm.CreateTabCommand.Execute(null);
        NewTabButton.Flyout?.Hide();
    }

    void NewTab_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) CreateTab_Click(sender, e);
    }

    void Tabs_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as StyledElement)?.DataContext is not SheetTab { IsAll: false } tab) return;
        e.Handled = true;
        OpenMenu((Control)e.Source!, Item(L.T("Удалить вкладку"), () => Vm.DeleteTab(tab)));
    }

    void Sources_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as StyledElement)?.DataContext is not SourceState source) return;
        e.Handled = true;
        var disconnect = Item(L.T("Отключить сервер"), async () =>
        {
            if (await ConfirmAsync(L.F("Отключить «{0}»?", source.Title), L.T("Сервер пропадёт из таблицы, токен будет удалён."), L.T("Отключить")))
                Vm.RemoveSource(source);
        });
        if (source.Source is not ProxmoxSource)
        {
            OpenMenu((Control)e.Source!, disconnect);
            return;
        }
        var mode = new MenuItem
        {
            Header = L.T("Без гостевого агента"),
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = source.SkipGuestAgent,
        };
        mode.Click += (_, _) =>
        {
            source.SkipGuestAgent = mode.IsChecked;
            Vm.SaveSettings();
        };
        OpenMenu((Control)e.Source!, mode, disconnect);
    }

    // ---- helpers ----

    static MenuItem Item(string header, Action onClick)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => onClick();
        return item;
    }

    static MenuItem Bold(MenuItem item)
    {
        item.FontWeight = FontWeight.SemiBold;
        return item;
    }

    static void OpenMenu(Control target, params Control[] items) =>
        new ContextMenu { ItemsSource = items }.Open(target);

    // Confirmations the user switched off until the app restarts, keyed by the action's verb.
    static readonly HashSet<string> SkippedConfirmations = [];

    async Task<bool> ConfirmAsync(string title, string text, string ok, bool allowSkip = true)
    {
        if (allowSkip && SkippedConfirmations.Contains(ok)) return true;
        var yes = new Button { Content = ok, Padding = new Thickness(16, 6) };
        yes.Classes.Add("accent");
        var no = new Button { Content = L.T("Отмена"), Padding = new Thickness(16, 6) };
        var skip = new CheckBox { Content = L.T("Не показывать в этой сессии"), FontSize = 12, IsVisible = allowSkip };
        var body = new StackPanel
        {
            Spacing = 12,
            Children = { new TextBlock { Text = text, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap }, skip },
        };
        var dialog = Dialog(no, title, body, no, yes);
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        var confirmed = await dialog.ShowDialog<bool>(this);
        if (confirmed && skip.IsChecked == true) SkippedConfirmations.Add(ok);
        return confirmed;
    }

    async Task<string?> PromptAsync(string title, string watermark)
    {
        var box = new TextBox { Watermark = watermark };
        var ok = new Button { Content = L.T("Создать"), Padding = new Thickness(16, 6), IsDefault = true };
        ok.Classes.Add("accent");
        var cancel = new Button { Content = L.T("Отмена"), Padding = new Thickness(16, 6) };
        var dialog = Dialog(box, title, box, cancel, ok);
        ok.Click += (_, _) => dialog.Close(box.Text?.Trim());
        cancel.Click += (_, _) => dialog.Close(null);
        return await dialog.ShowDialog<string?>(this) is { Length: > 0 } name ? name : null;
    }

    /// <summary>Small modal window: title, body, buttons on the right; Esc closes it.</summary>
    static Window Dialog(Control focus, string title, Control body, params Button[] buttons)
    {
        var dialog = new Window
        {
            Title = "Lynxmote", Width = 400, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 10,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    body,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8, Margin = new Thickness(0, 10, 0, 0), Children = { buttons[0], buttons[1] },
                    },
                },
            },
        };
        dialog.UseOwnTitleBar(dialog, captionButtons: false);
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) dialog.Close();
        };
        // Often opened from a context menu, which hands activation back to the main window as it closes.
        dialog.Opened += (_, _) =>
        {
            dialog.Activate();
            focus.Focus();
        };
        return dialog;
    }
}
