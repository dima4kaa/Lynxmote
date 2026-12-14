using Avalonia.Controls;
using Avalonia.Headless;
using Lynxmote.App;
using Lynxmote.Core;

namespace Lynxmote.Tests;

public class TrayTests
{
    sealed class Tray : ISystemTray
    {
        public event Action<TrayAction>? Invoked;
        public bool Available = true;
        public bool Disposed;
        public readonly List<TrayMessage> Notices = [];

        public void Click(TrayAction action) => Invoked?.Invoke(action);
        public bool EnsureIcon() => Available && !Disposed;
        public bool Notify(TrayMessage message)
        {
            if (!EnsureIcon()) return false;
            Notices.Add(message);
            return true;
        }
        public void Dispose() => Disposed = true;
    }

    sealed class TestCluster : IResourceSource
    {
        public string Key => "test";
        public string Title => "Cluster";
        public TimeSpan Interval => TimeSpan.Zero;
        public bool Running = true;
        public int Reads;
        public Task<IReadOnlyList<ResourceSnapshot>> FetchAsync(CancellationToken ct)
        {
            Reads++;
            ResourceSnapshot Guest(int id) => new($"qemu/{id}", $"VM {id}", ResourceKind.Vm, "pve", Running,
                .25, 1, 2, 1, 2, null, null, null, null, TimeSpan.FromSeconds(Reads));
            return Task.FromResult<IReadOnlyList<ResourceSnapshot>>([Guest(100), Guest(101)]);
        }
        public Task<string?> AddressAsync(string id, string node, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string> ApplyAsync(string id, PowerAction action, CancellationToken ct) => throw new NotSupportedException();
    }

    static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 100 && !done(); i++) await Task.Delay(50);
        Assert.True(done());
    }

    static (MainWindow Window, Tray Tray) Open(MainViewModel vm)
    {
        var window = new MainWindow { DataContext = vm };
        var tray = new Tray();
        window.AttachTray(tray);
        window.Show();
        return (window, tray);
    }

    [Fact]
    public async Task Hidden_window_keeps_polling_groups_incidents_and_does_not_duplicate_handlers()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            using var vm = new MainViewModel(new AppSettings());
            var source = new TestCluster();
            vm.Sources.Add(new(source, _ => new()));
            var (window, tray) = Open(vm);
            await Until(() => vm.Rows.Count == 2);
            for (int i = 0; i < 3; i++)
            {
                window.Close();
                Assert.False(window.IsVisible);
                Assert.False(tray.Disposed);
                tray.Click(TrayAction.Open);
                Assert.True(window.IsVisible);
            }

            window.Close();
            var before = source.Reads;
            source.Running = false;
            await Until(() => tray.Notices.Count > 0);
            Assert.True(source.Reads > before);
            Assert.False(window.IsVisible);
            Assert.Equal(2, vm.Events.Count);
            Assert.Contains("0/2", vm.TraySummary);
            var alert = Assert.Single(tray.Notices);
            Assert.Equal(Severity.Critical, alert.Severity);
            Assert.Contains("Cluster", alert.Body);
            Assert.Contains("Остановлен", alert.Body);
            Assert.Contains("журнале — 1", alert.Body);

            tray.Click(TrayAction.Journal);
            Assert.True(window.IsVisible && vm.IsLogOpen);
            window.Close();
            source.Running = true;
            await Until(() => vm.Events.Count == 4);
            await Task.Delay(1150);
            Assert.Single(tray.Notices); // start messages are informational
            tray.Click(TrayAction.Exit);
            Assert.True(tray.Disposed);
            tray.Click(TrayAction.Open);
            Assert.False(window.IsVisible);
            return true;
        }, default);
    }

    [Fact]
    public async Task Menu_can_hide_the_window_independently_of_the_close_preference()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(() =>
        {
            using var vm = new MainViewModel(new AppSettings { CloseToTray = false });
            var (window, tray) = Open(vm);
            var menu = Assert.IsType<MenuFlyout>(window.FindControl<Button>("AppMenu")!.Flyout);
            var items = menu.Items.OfType<MenuItem>().ToArray();
            var hide = items.Single(item => item.Name == "ToTrayItem");
            Assert.True(hide.IsVisible);
            hide.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Assert.False(window.IsVisible || tray.Disposed);
            tray.Click(TrayAction.Open);
            Assert.True(window.IsVisible);
            items.Last().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Assert.True(tray.Disposed);
        }, default);
    }

    [Fact]
    public async Task If_the_icon_disappears_during_an_alert_the_monitor_can_be_reached_again()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            using var vm = new MainViewModel(new AppSettings());
            var source = new TestCluster();
            vm.Sources.Add(new(source, _ => new()));
            var (window, tray) = Open(vm);
            await Until(() => vm.Rows.Count == 2);
            window.Close();
            Assert.False(window.IsVisible);
            tray.Available = false;
            source.Running = false;
            await Until(() => window.IsVisible);
            Assert.Empty(tray.Notices);
            Assert.Equal(2, vm.Events.Count);
            window.Close();
            Assert.True(tray.Disposed);
            return true;
        }, default);
    }

    [Fact]
    public async Task Restores_owned_windows_and_the_same_terminal_session_and_never_orphans_a_dialog()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            using var vm = new MainViewModel(AppSettings.OfflineDemo());
            var (window, tray) = Open(vm);
            await Until(() => vm.Rows.Count > 0);
            var owner = new Window();
            owner.Show(window);
            var terminal = new TerminalWindow(vm.Rows.First(r => r.Running), vm);
            terminal.Show(owner);
            var shell = terminal.FindControl<Border>("ShellHost")!;
            var first = Assert.IsType<TerminalView>(shell.Child);

            var dialog = new Window();
            var result = dialog.ShowDialog<bool>(terminal);
            window.Close();
            Assert.True(window.IsVisible && dialog.IsVisible && !result.IsCompleted);
            dialog.Close(true);
            Assert.True(await result);

            window.Close();
            Assert.False(window.IsVisible || owner.IsVisible || terminal.IsVisible);
            tray.Click(TrayAction.Open);
            Assert.True(window.IsVisible && owner.IsVisible && terminal.IsVisible);
            Assert.Same(owner, terminal.Owner);
            Assert.Same(window, owner.Owner);
            Assert.Same(first, shell.Child);
            tray.Click(TrayAction.Exit);
            Assert.True(tray.Disposed);
            Assert.False(window.IsVisible || owner.IsVisible || terminal.IsVisible);
            return true;
        }, default);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Unavailable_tray_or_disabled_preference_really_closes(bool closeToTray, bool available)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(() =>
        {
            using var vm = new MainViewModel(new AppSettings { CloseToTray = closeToTray });
            var (window, tray) = Open(vm);
            tray.Available = available;
            window.Close();
            Assert.False(window.IsVisible);
            Assert.True(tray.Disposed);
        }, default);
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    public async Task Only_background_alerts_with_notifications_enabled_reach_windows(bool minimized, bool enabled, int expected)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            using var vm = new MainViewModel(new AppSettings { DesktopNotifications = enabled });
            var source = new TestCluster();
            vm.Sources.Add(new(source, _ => new()));
            var (window, tray) = Open(vm);
            await Until(() => vm.Rows.Count == 2);
            window.WindowState = WindowState.Maximized;
            if (minimized) window.WindowState = WindowState.Minimized;
            source.Running = false;
            await Until(() => vm.Events.Count == 2);
            await Task.Delay(1200);
            Assert.Equal(expected, tray.Notices.Count);
            tray.Click(TrayAction.Open);
            Assert.Equal(WindowState.Maximized, window.WindowState);
            tray.Click(TrayAction.Test);
            Assert.Equal(TrayMessage.Test, tray.Notices.Last());
            Assert.Equal(2, vm.Events.Count);
            tray.Click(TrayAction.Exit);
            return true;
        }, default);
    }

    [Fact]
    public async Task Saving_or_cancelling_preferences_works_for_profiles_created_before_the_tray()
    {
        var dir = Directory.CreateTempSubdirectory("Lynxmote-Tray-");
        try
        {
            var path = Path.Combine(dir.FullName, "settings.json");
            File.WriteAllText(path, """{"Theme":"Light","Tabs":["school"]}""");
            using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
            await session.Dispatch(() =>
            {
                using var vm = new MainViewModel(AppSettings.Load(path));
                Assert.True(vm.CloseToTray && vm.DesktopNotifications);
                var (window, tray) = Open(vm);
                var cancel = new SettingsWindow(vm);
                _ = cancel.ShowDialog(window);
                cancel.FindControl<CheckBox>("CloseToTrayBox")!.IsChecked = false;
                cancel.Close();
                Assert.True(vm.CloseToTray);

                var settings = new SettingsWindow(vm);
                _ = settings.ShowDialog(window);
                settings.FindControl<CheckBox>("CloseToTrayBox")!.IsChecked = false;
                settings.FindControl<CheckBox>("NotificationsBox")!.IsChecked = false;
                settings.FindControl<Button>("SaveButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.False(vm.CloseToTray || vm.DesktopNotifications);
                var restored = AppSettings.Load(path);
                Assert.False(restored.CloseToTray || restored.DesktopNotifications);
                Assert.Equal("Light", restored.Theme);
                Assert.Equal("school", Assert.Single(restored.Tabs));
                window.Close();
                Assert.True(tray.Disposed);
            }, default);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void Banner_is_bounded_even_for_multiline_unicode_names()
    {
        var alert = new AlertEvent(DateTime.Now, Severity.Warning, new string('a', 51) + "😀test",
            new string('b', 500) + "\n", SourceName: "node\0\r\nnext");
        var message = TrayMessage.From(alert, 3);
        Assert.True(message.Title.Length <= 63 && message.Body.Length <= 255);
        Assert.DoesNotContain('\0', message.Body);
        Assert.DoesNotContain('\r', message.Body);
        Assert.EndsWith("— 2", message.Body);
        Assert.DoesNotContain('\ufffd', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(message.Title)));
    }

    [Fact]
    public async Task Duplicate_launch_activates_the_existing_window_and_the_demo_has_a_separate_instance()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = "Lynxmote.Test." + Guid.NewGuid().ToString("N");
        using var first = new DesktopInstance(name);
        using var demo = new DesktopInstance(name + ".Demo");
        using var second = new DesktopInstance(name);
        Assert.True(first.IsFirst && demo.IsFirst);
        Assert.False(second.IsFirst);
        var activated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        second.Activate(false); // a very fast second click, before the first window has initialized
        first.Listen(openDemo => activated.TrySetResult(openDemo));
        Assert.False(await activated.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    }
}
