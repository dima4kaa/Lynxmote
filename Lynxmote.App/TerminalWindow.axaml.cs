using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Lynxmote.Core;

namespace Lynxmote.App;

/// <summary>One command and its answer, shown as a card.</summary>
public partial class TerminalBlock(string command) : ObservableObject
{
    public static readonly FuncValueConverter<bool, IBrush> FooterBrush =
        new(failed => new SolidColorBrush(Color.Parse(failed ? "#F87171" : "#A3B0C9")));

    public string Command { get; } = command;
    [ObservableProperty] private string _output = "";
    [ObservableProperty] private string _footer = L.T("выполняется…");
    [ObservableProperty] private bool _failed;
}

public partial class TerminalWindow : Window
{
    readonly ResourceRow? _row;
    readonly MainViewModel? _vm;
    readonly ObservableCollection<TerminalBlock> _blocks = [];
    readonly List<string> _history = [];
    ITerminal? _terminal;
    InteractiveShell? _shell;
    DemoShell? _demo;
    TerminalView? _screen;
    readonly CancellationTokenSource _closed = new();
    CancellationTokenSource? _running;
    int _historyPos;
    string? _host, _seenHostKey;
    bool _interactive, _directGuest;
    static string ShellHelp => L.T("Ctrl+C прервать   ·   Ctrl+Shift+C / V копировать и вставить   ·   Shift+PgUp / PgDn прокрутка");

    public TerminalWindow()
    {
        InitializeComponent();
        this.UseOwnTitleBar(TitleBar, captionButtons: true);
    }

    public TerminalWindow(ResourceRow row, MainViewModel vm) : this()
    {
        (_row, _vm) = (row, vm);
        Title = L.F("Терминал: {0}", row.Name);
        TargetText.Text = row.Name;
        Blocks.ItemsSource = _blocks;
        string[] common = ["uptime", "df -h", "free -h", "ip -br a", "systemctl --failed", "journalctl -n 30 --no-pager"];
        Chips.ItemsSource = row.IsNode ? ["pveversion", "qm list", "pct list", .. common] : common;
        this.OnFirstOpen(async () =>
        {
            var cfg = vm.ConfigOf(row);
            var source = vm.SourceOf(row);
            var direct = source is ProxmoxSource pve && row.IsGuest && row.Running &&
                await pve.DirectGuestAsync(row.LocalId, row.Node, default);
            if (source is ProxmoxSource server && server.IsWindows(row.LocalId))
                Chips.ItemsSource = new[] { "hostname", "whoami", "ipconfig", "systeminfo", "tasklist" };
            if (!_closed.IsCancellationRequested)
                await StartAsync(source is DemoSource || row.IsNode || direct || row.NeedsLogin
                    || (row.LocalId.StartsWith("qemu/") && cfg?.SshUser is null));
        });
        Closed += (_, _) =>
        {
            _closed.Cancel();
            Disconnect();
        };
    }

    static (TerminalTarget Target, int Vmid) TargetOf(ResourceRow r) => r.IsNode
        ? (TerminalTarget.Node, 0)
        : (r.LocalId.StartsWith("lxc/") ? TerminalTarget.Container : TerminalTarget.Vm, int.Parse(r.LocalId.Split('/')[1]));

    static string LabelOf(ResourceRow r) => r.IsNode ? r.Node : r.Name.Split(' ').Last();

    static DemoTerminal Demo(ResourceRow row) => new(LabelOf(row), command => command switch
    {
        "uptime" => $"{row.StatusText}   {row.UptimeText}   CPU {row.CpuText}",
        "free" => $"RAM   {row.MemText}   {row.MemPctText}",
        "df" => $"/     {row.DiskText}   {row.DiskPctText}",
        _ => null,
    });

    /// <summary>A terminal without asking anything: demo, or SSH with a saved login and an already confirmed host key.</summary>
    public static async Task<(ITerminal? Terminal, string? Problem)> ConnectSavedAsync(ResourceRow row, MainViewModel vm)
    {
        if (vm.SourceOf(row) is DemoSource) return (Demo(row), null);
        if (vm.SourceOf(row) is not ProxmoxSource source || vm.ConfigOf(row) is not { } cfg) return (null, L.T("Сервер не подключён"));
        if (!row.Running) return (null, L.T("Сервер выключен"));
        var (target, vmid) = TargetOf(row);
        string host;
        string? user, password;
        if (row.IsGuest && await source.DirectGuestAsync(row.LocalId, row.Node, default))
        {
            if (!cfg.GuestLogins.TryGetValue(row.LocalId, out var guest))
                return (null, L.T("Для доступа внутрь VM выберите «Вход по SSH…» и войдите в саму машину."));
            (host, user, password) = (guest.Host, guest.User, Secrets.Unprotect(guest.ProtectedPassword));
            target = source.IsWindows(row.LocalId) ? TerminalTarget.DirectWindows : TerminalTarget.Node;
        }
        else
            (host, user, password) = (await source.NodeAddressAsync(row.Node, default), cfg.SshUser, Secrets.Unprotect(cfg.ProtectedSshPassword));
        if (user is null || (password is null && !SshLogin.HasKeys) || !cfg.SshHostKeys.TryGetValue(host, out var key))
            return (null, L.T("Нужен вход по SSH: откройте «Терминал» один раз, чтобы сохранить его"));
        var r = await SshTerminal.ConnectAsync(host, user, password, key, LabelOf(row), target, vmid, default,
            agentAllowed: () => !cfg.SkipGuestAgent);
        return (r.Terminal, r.Terminal is null ? r.Error ?? L.T("Ключ сервера изменился, откройте «Терминал»") : null);
    }

    async Task StartAsync(bool interactive)
    {
        _interactive = interactive;
        ClearButton.IsVisible = InputBar.IsVisible = Scroll.IsVisible = !interactive;
        if (_vm!.SourceOf(_row!) is DemoSource)
        {
            var demo = Demo(_row!);
            ModeButton.IsVisible = true;
            ModeButton.Content = interactive ? L.T("По одной команде") : L.T("Интерактивное демо");
            Chips.ItemsSource = interactive ? new[] { "top", "uptime", "df -h", "free -h", "pwd", "ls", "whoami" }
                : new[] { "uptime", "df -h", "free -h", "pwd", "ls", "whoami" };
            if (interactive)
            {
                _terminal = demo;
                var view = CreateScreen();
                _demo = new DemoShell(view, demo, _row!, () => SessionEnded(null));
                ShowScreen(view, L.T("демо-режим"));
            }
            else
            {
                Connected(demo, L.T("демо-режим"));
                _ = GreetAsync(demo);
            }
            return;
        }
        if (_vm.SourceOf(_row!) is not ProxmoxSource source || _vm.ConfigOf(_row!) is not { } cfg)
        {
            StatusText.Text = L.T("сервер не подключён");
            return;
        }
        var row = _row!;
        if (row.IsGuest && !row.Running)
        {
            StatusText.Text = L.T("Сервер выключен");
            Chips.IsEnabled = ModeButton.IsVisible = false;
            return;
        }
        var saved = cfg.GuestLogins.GetValueOrDefault(row.LocalId);
        var requiresDirect = row.IsGuest && source.DirectGuest(row.LocalId);
        _directGuest = row.IsGuest && (interactive || requiresDirect);
        ModeButton.IsVisible = true;
        ModeButton.IsEnabled = false;
        ModeButton.Content = !interactive ? L.T("Интерактивный SSH")
            : row.IsGuest && !requiresDirect ? L.T("Команды через ноду") : L.T("По одной команде");
        Chips.IsEnabled = false;
        LoginPanel.IsVisible = HostKeyPanel.IsVisible = false;
        TrustBox.IsChecked = false;
        _seenHostKey = null;
        LoginError.Text = PasswordBox.Text = "";
        AddressBox.IsVisible = _directGuest;
        StatusText.Text = L.T("поиск адреса…");
        string? user, password;
        try
        {
            if (_directGuest)
            {
                var address = saved?.Host ?? row.Address ?? source.GuessAddress(row.LocalId)
                    ?? await source.AddressAsync(row.LocalId, row.Node, _closed.Token);
                _host = AddressBox.Text = address?.Split(',')[0].Trim() ?? "";
                user = saved?.User;
                password = Secrets.Unprotect(saved?.ProtectedPassword);
                LoginHint.Text = L.F("Прямой вход в {0}. Проверьте адрес и укажите учётную запись самой VM. По умолчанию используется порт 22.", row.Name);
            }
            else
            {
                _host = await source.NodeAddressAsync(row.Node, _closed.Token);
                user = cfg.SshUser;
                password = Secrets.Unprotect(cfg.ProtectedSshPassword);
                LoginHint.Text = L.F(row.IsNode ? "Команды выполняются на ноде {0} ({1})."
                    : row.LocalId.StartsWith("lxc/") ? "Команды выполняются на ноде {0} ({1}) внутри контейнера через pct exec."
                    : "Команды выполняются на ноде {0} ({1}) внутри VM через qemu-guest-agent.", row.Node, _host);
            }
            if (_closed.IsCancellationRequested) return;
            UserBox.Text = user ?? "root";
            if (user is not null && (password is not null || SshLogin.HasKeys))
            {
                PasswordBox.Text = password ?? "";
                await ConnectAsync(cfg);
            }
            else ShowLogin();
        }
        catch (Exception ex) { if (!_closed.IsCancellationRequested) SessionEnded(ex.Message); }
        finally { ModeButton.IsEnabled = true; }
    }

    void Disconnect()
    {
        _running?.Cancel();
        _running = null;
        StopButton.IsVisible = false;
        var (shell, terminal) = (_shell, _terminal);
        _shell = null;
        _terminal = null;
        _demo?.Dispose();
        _demo = null;
        _screen?.Dispose();
        _screen = null;
        ShellHost.Child = null;
        ShellBar.IsVisible = ShellHost.IsVisible = ReconnectButton.IsVisible = false;
        UserButton.IsVisible = Input.IsEnabled = Chips.IsEnabled = false;
        StatusDot.Fill = new SolidColorBrush(Color.Parse("#F59E0B"));
        _blocks.Clear();
        _history.Clear();
        _historyPos = 0;
        PromptText.Text = Input.Text = "";
        // Closing a stalled SSH channel can block. It never needs the UI thread.
        _ = Task.Run(() => { shell?.Dispose(); terminal?.Dispose(); });
    }

    async void Mode_Click(object? sender, RoutedEventArgs e)
    {
        Disconnect();
        await StartAsync(!_interactive);
    }

    async void Reconnect_Click(object? sender, RoutedEventArgs e)
    {
        Disconnect();
        await StartAsync(_interactive);
    }

    async Task ConnectAsync(ServerConfig cfg)
    {
        if (!LoginButton.IsEnabled || _closed.IsCancellationRequested) return;
        LoginButton.IsEnabled = ModeButton.IsEnabled = false;
        AddressBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = false;
        try { await LoginAsync(cfg); }
        catch (Exception ex)
        {
            if (!_closed.IsCancellationRequested) SessionEnded(ex.Message);
        }
        finally
        {
            LoginButton.IsEnabled = ModeButton.IsEnabled = true;
            AddressBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = true;
        }
    }

    async Task LoginAsync(ServerConfig cfg)
    {
        var user = UserBox.Text?.Trim() ?? "";
        var password = PasswordBox.Text ?? "";
        if (_directGuest && AddressBox.Text?.Trim() is var address && address != _host)
        {
            _host = address ?? "";
            _seenHostKey = null; // a fingerprint belongs to the address it came from
            HostKeyPanel.IsVisible = false;
        }
        var pinned = TrustBox.IsChecked == true && _seenHostKey is not null ? _seenHostKey : cfg.SshHostKeys.GetValueOrDefault(_host!);

        StatusText.Text = L.T("подключение…");
        var directTarget = _vm!.SourceOf(_row!) is ProxmoxSource source && source.IsWindows(_row!.LocalId)
            ? TerminalTarget.DirectWindows : TerminalTarget.Node;
        var (target, vmid) = _directGuest ? (directTarget, 0) : TargetOf(_row!);
        var result = await SshTerminal.ConnectAsync(_host!, user, password, pinned,
            LabelOf(_row!), target, vmid, _closed.Token, agentAllowed: () => !cfg.SkipGuestAgent);
        if (_closed.IsCancellationRequested)
        {
            result.Terminal?.Dispose();
            return;
        }

        if (result.Terminal is { } terminal)
        {
            _terminal = terminal;
            PasswordBox.Text = "";
            SaveLogin(cfg, user, password, pinned!);
            if (_interactive)
            {
                await OpenShellAsync(terminal, $"{user}@{_host}");
                return;
            }

            // A stopped guest or a VM without the agent fails every command the same way: find out once, up front.
            CommandResult? failed = null;
            if (target is TerminalTarget.Vm or TerminalTarget.Container)
            {
                try
                {
                    var probe = await terminal.RunAsync("true", _closed.Token);
                    if (probe.ExitCode != 0) failed = probe;
                }
                catch (Exception)
                {
                    // The connection itself broke: the first real command reports it.
                }
            }
            if (_closed.IsCancellationRequested) return;
            if (target == TerminalTarget.Vm && failed is not null && Shell.NoAgent(failed.Output))
            {
                Disconnect();
                LoginButton.IsEnabled = true;
                await StartAsync(true);
                return;
            }
            Connected(terminal, $"{user}@{_host} · " + L.T("по одной команде"));
            if (failed is null) _ = GreetAsync(terminal);
            else
            {
                _blocks.Add(new TerminalBlock(Shell.Compose("true", "~", target, vmid))
                {
                    Output = failed.Output,
                    Footer = L.F("код {0} · {1:0.00} с", failed.ExitCode, failed.Duration.TotalSeconds),
                    Failed = true,
                });
                StatusDot.Fill = new SolidColorBrush(Color.Parse("#F59E0B"));
                StatusText.Text = L.T("гостевая система не отвечает");
            }
            return;
        }
        ShowLogin();
        if (result.UnknownHostKey is { } key)
        {
            _seenHostKey = key;
            HostKeyText.Text = "SHA256:" + key;
            TrustBox.IsChecked = false;
            HostKeyPanel.IsVisible = true;
            LoginError.Text = cfg.SshHostKeys.ContainsKey(_host!)
                ? L.T("Ключ сервера изменился! Если вы не переустанавливали сервер, не подключайтесь.")
                : L.T("Подтвердите отпечаток и нажмите «Подключиться» ещё раз");
        }
        else
        {
            LoginError.Text = result.Error;
        }
    }

    void SaveLogin(ServerConfig cfg, string user, string password, string key)
    {
        var row = _row!;
        var login = cfg.GuestLogins.GetValueOrDefault(row.LocalId);
        var unchanged = _directGuest
            ? login?.Host == _host && login?.User == user && (Secrets.Unprotect(login?.ProtectedPassword) ?? "") == password
            : cfg.SshUser == user && (Secrets.Unprotect(cfg.ProtectedSshPassword) ?? "") == password;
        if (_directGuest && _interactive) ModeButton.Content = L.T("По одной команде");
        // A new terminal using a working login must not reset the monitor's CPU sampling interval.
        if (unchanged && cfg.SshHostKeys.GetValueOrDefault(_host!) == key && !row.NeedsLogin) return;
        cfg.SshHostKeys[_host!] = key;
        if (_directGuest) cfg.GuestLogins[row.LocalId] = new(_host!, user, Secrets.ProtectPassword(password));
        else (cfg.SshUser, cfg.ProtectedSshPassword) = (user, Secrets.ProtectPassword(password));
        _vm!.SaveSettings();
        (_vm.SourceOf(row) as ProxmoxSource)?.Relogin(_directGuest ? row.LocalId : "node/" + row.Node);
    }

    void ShowLogin()
    {
        LoginPanel.IsVisible = true;
        StatusText.Text = L.T("нужен вход");
        Dispatcher.UIThread.Post(() =>
        {
            if (LoginPanel.IsVisible)
                (_directGuest && string.IsNullOrEmpty(AddressBox.Text) ? AddressBox : PasswordBox).Focus();
        });
    }

    TerminalView CreateScreen()
    {
        var view = _screen = new TerminalView();
        LoginPanel.IsVisible = false;
        ShellHost.Child = view;
        ShellHost.IsVisible = ShellBar.IsVisible = true;
        ShellHint.Text = ShellHelp;
        ShellHost.UpdateLayout();
        view.Resized += size =>
        {
            if (_terminal is null) return;
            Dimensions.Text = $"{size.Columns} × {size.Rows}";
            _shell?.Resize(size);
        };
        view.Error += message => ShellHint.Text = message;
        view.Input += _ => { if (_terminal is not null) ShellHint.Text = ShellHelp; };
        return view;
    }

    async Task OpenShellAsync(SshTerminal terminal, string label)
    {
        var view = CreateScreen();
        var shell = await terminal.OpenShellAsync(view.GridSize, _closed.Token);
        if (_terminal != terminal)
        {
            shell.Dispose();
            return;
        }
        _shell = shell;
        view.Input += shell.Send;
        shell.Resize(view.GridSize);
        ShowScreen(view, $"SSH · {label}");
        _ = ReceiveAsync(shell, view);
    }

    void ShowScreen(TerminalView view, string status)
    {
        Dimensions.Text = $"{view.GridSize.Columns} × {view.GridSize.Rows}";
        StatusText.Text = status;
        StatusDot.Fill = new SolidColorBrush(Color.Parse("#4ADE80"));
        UserButton.IsVisible = _shell is not null;
        Chips.IsEnabled = true;
        view.Focus();
    }

    async Task ReceiveAsync(InteractiveShell shell, TerminalView view)
    {
        string? error = null;
        try
        {
            await shell.RunAsync(async data => await Dispatcher.UIThread.InvokeAsync(() => view.Feed(data)));
        }
        catch (Exception ex) { error = ex.Message; }
        if (shell == _shell) SessionEnded(error);
    }

    void SessionEnded(string? error)
    {
        // Keep the screen selectable after logout. No more keystrokes are sent until a new connection is made.
        if (_screen is { } view && _shell is { } shell) view.Input -= shell.Send;
        _demo?.Dispose();
        _demo = null;
        _shell = null;
        var terminal = _terminal;
        _terminal = null;
        if (terminal is not null) _ = Task.Run(terminal.Dispose);
        StatusText.Text = L.T("сеанс завершён");
        StatusDot.Fill = new SolidColorBrush(Color.Parse("#F59E0B"));
        Chips.IsEnabled = false;
        ShellBar.IsVisible = ReconnectButton.IsVisible = true;
        Dimensions.Text = "";
        ShellHint.Text = error ?? (terminal is DemoTerminal ? L.T("сеанс завершён") : L.T("Сервер закрыл сеанс."));
    }

    void Connected(ITerminal terminal, string status)
    {
        _terminal = terminal;
        LoginPanel.IsVisible = false;
        StatusDot.Fill = new SolidColorBrush(Color.Parse("#4ADE80"));
        StatusText.Text = status;
        PromptText.Text = terminal.Prompt;
        UserButton.IsVisible = terminal is SshTerminal;
        Chips.IsEnabled = true;
        Input.IsEnabled = true;
        Input.Focus();
    }

    /// <summary>The server's welcome text as the first card of the session, without a command line.</summary>
    async Task GreetAsync(ITerminal terminal)
    {
        var at = _blocks.Count; // below what an earlier login in this window left
        try
        {
            var r = await terminal.RunAsync(terminal is SshTerminal { IsWindows: true } ? "hostname" : Shell.Greeting, default);
            // cat answers 1 when one of the files is missing; anything else is pct or qm failing, not a greeting.
            if (terminal == _terminal && r.ExitCode is 0 or 1 && r.Output.Trim() is { Length: > 0 } text)
                _blocks.Insert(Math.Min(at, _blocks.Count), new TerminalBlock("") { Output = text, Footer = "" });
        }
        catch (Exception)
        {
            // No greeting is not worth a message: the first real command reports a broken connection.
        }
    }

    /// <summary>Back to the login form to connect as someone else; a login that works replaces the saved one.</summary>
    void ChangeUser_Click(object? sender, RoutedEventArgs e)
    {
        Disconnect();
        HostKeyPanel.IsVisible = false;
        TrustBox.IsChecked = false;
        _seenHostKey = null;
        PasswordBox.Text = LoginError.Text = "";
        ShowLogin();
        Dispatcher.UIThread.Post(() => { UserBox.Focus(); UserBox.SelectAll(); });
    }

    async void Login_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm?.ConfigOf(_row!) is { } cfg) await ConnectAsync(cfg);
    }

    void Password_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Login_Click(sender, e);
    }

    // ---- running commands ----

    async Task RunAsync(string command)
    {
        command = command.Trim();
        if (_terminal is null || _running is not null || command.Length == 0) return;
        if (command == "clear")
        {
            _blocks.Clear();
            return;
        }
        if (_history.LastOrDefault() != command) _history.Add(command);
        _historyPos = _history.Count;
        if (command == "top" && _terminal is not SshTerminal { IsWindows: true }) command = "top -bn1";

        var block = new TerminalBlock(command);
        _blocks.Add(block);
        Input.Text = "";
        if (Shell.FullScreen(command) is { } program)
        {
            block.Output = _terminal is DemoTerminal ? L.T("В интерактивном демо доступна команда top.")
                : L.F("Для запуска {0} переключитесь в режим «Интерактивный SSH». Нужен прямой доступ к машине.", program);
            (block.Footer, block.Failed) = (L.T("не запущено"), true);
            ScrollDown();
            return;
        }
        StopButton.IsVisible = true;
        using var running = _running = new CancellationTokenSource();
        ScrollDown();
        try
        {
            var r = await _terminal.RunAsync(command, running.Token);
            block.Output = r.Output;
            block.Failed = r.ExitCode != 0;
            block.Footer = L.F(r.ExitCode == 0 ? "готово · {1:0.00} с" : "код {0} · {1:0.00} с", r.ExitCode, r.Duration.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            (block.Footer, block.Failed) = (L.T("прервано"), true);
        }
        catch (Exception e)
        {
            (block.Output, block.Footer, block.Failed) = (e.Message, L.T("ошибка"), true);
        }
        finally
        {
            if (running == _running)
            {
                _running = null;
                StopButton.IsVisible = false;
                PromptText.Text = _terminal?.Prompt;
                Input.Focus();
                ScrollDown();
            }
        }
    }

    void ScrollDown() => Avalonia.Threading.Dispatcher.UIThread.Post(Scroll.ScrollToEnd, Avalonia.Threading.DispatcherPriority.Background);

    async void Input_KeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                await RunAsync(Input.Text ?? "");
                break;
            case Key.Up when _history.Count > 0:
                e.Handled = true;
                _historyPos = Math.Max(0, _historyPos - 1);
                SetInput(_history[_historyPos]);
                break;
            case Key.Down when _history.Count > 0:
                e.Handled = true;
                _historyPos = Math.Min(_history.Count, _historyPos + 1);
                SetInput(_historyPos < _history.Count ? _history[_historyPos] : "");
                break;
            case Key.L when ctrl:
                e.Handled = true;
                _blocks.Clear();
                break;
            case Key.C when ctrl && _running is not null && string.IsNullOrEmpty(Input.SelectedText):
                e.Handled = true;
                _running.Cancel();
                break;
        }
    }

    void SetInput(string text)
    {
        Input.Text = text;
        Input.CaretIndex = text.Length;
    }

    async void Chip_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Content is not string command) return;
        if (_screen is { } view && (_shell is not null || _demo is not null))
        {
            view.Send(command); // the user reviews it and presses Enter
            view.Focus();
        }
        else await RunAsync(command);
    }

    void Clear_Click(object? sender, RoutedEventArgs e) => _blocks.Clear();

    void Stop_Click(object? sender, RoutedEventArgs e) => _running?.Cancel();
}
