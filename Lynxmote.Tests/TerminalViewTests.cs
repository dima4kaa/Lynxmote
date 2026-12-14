using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Lynxmote.App;
using Lynxmote.Core;

namespace Lynxmote.Tests;

public class TerminalViewTests
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Lynxmote.App.App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Offline_demo_keeps_real_connections_and_settings_out_of_the_menu(bool offline)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(() =>
        {
            var settings = offline ? AppSettings.OfflineDemo() : new AppSettings();
            var vm = new MainViewModel(settings);
            if (offline) Assert.IsType<DemoSource>(Assert.Single(vm.Sources).Source);
            else Assert.Empty(vm.Sources);
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                var button = window.FindControl<Button>("AppMenu")!;
                var menu = Assert.IsType<MenuFlyout>(button.Flyout);
                menu.ShowAt(button);
                window.UpdateLayout();
                var items = menu.Items.OfType<MenuItem>().ToArray();
                Assert.Equal(!offline, items[0].IsEnabled);
                Assert.True(items[1].IsEnabled);
                Assert.Equal(!offline, items[3].IsEnabled);
                Assert.Equal(!offline, items[4].IsEnabled);
                menu.Hide();
            }
            finally { window.Close(); }
        }, default);
    }

    [Fact]
    public async Task Clipboard_is_user_controlled_and_multiline_paste_needs_brackets()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            using var view = new TerminalView();
            var window = new Window { Width = 800, Height = 500, Content = view };
            window.Show();
            try
            {
                var input = new StringBuilder();
                view.Input += text => input.Append(text);
                view.Focus();
                const RawInputModifiers shortcut = RawInputModifiers.Control | RawInputModifiers.Shift;
                await window.Clipboard!.SetTextAsync("alpha\nbeta");
                view.Feed("\e]52;c;?\a\e]52;c;U2VjcmV0\a"u8.ToArray());
                Assert.Equal("alpha\nbeta", await window.Clipboard.TryGetTextAsync());
                Assert.DoesNotContain("alpha", input.ToString());
                input.Clear();
                window.KeyPressQwerty(PhysicalKey.V, shortcut);
                Assert.Empty(input.ToString());
                view.Feed("\e[?2004h"u8.ToArray());
                window.KeyPressQwerty(PhysicalKey.V, shortcut);
                Assert.Equal("\e[200~alpha\rbeta\e[201~", input.ToString());
                view.Feed("hello"u8.ToArray());
                window.MouseDown(new(1, 5), MouseButton.Left);
                window.MouseMove(new(90, 5), RawInputModifiers.LeftMouseButton);
                window.MouseUp(new(90, 5), MouseButton.Left);
                window.KeyPressQwerty(PhysicalKey.C, shortcut);
                Assert.Equal("hello", (await window.Clipboard.TryGetTextAsync())?.Trim());
            }
            finally { window.Close(); }
            return true;
        }, default);
    }

    [Fact]
    public async Task Demo_can_switch_screens_modes_and_reconnect_without_a_server()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(() =>
        {
            var vm = new MainViewModel(AppSettings.OfflineDemo());
            var row = new ResourceRow("demo:node/pve-01", "demo", "node/pve-01");
            row.Update(new DemoSource().Next(TimeSpan.FromSeconds(1))[0], new());
            var window = new TerminalWindow(row, vm);
            T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.Show();
            try
            {
                var view = Assert.IsType<TerminalView>(Find<Border>("ShellHost").Child);
                Assert.True(view.IsFocused);
                window.KeyTextInput("top");
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                window.KeyTextInput("q");
                window.KeyTextInput("exit");
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                Assert.True(Find<Button>("ReconnectButton").IsVisible);
                Click("ReconnectButton");
                Assert.NotSame(view, Find<Border>("ShellHost").Child);
                Click("ModeButton");
                Assert.True(Find<TextBox>("Input").IsEnabled);
                Assert.False(Find<Border>("ShellHost").IsVisible);
            }
            finally { window.Close(); }
        }, default);
    }

    [Fact]
    public async Task Screen_handles_keyboard_resize_unicode_and_fullscreen_without_local_echo()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(() =>
        {
            using var view = new TerminalView();
            var window = new Window { Width = 800, Height = 500, Content = view };
            window.Show();
            try
            {
                var input = new StringBuilder();
                view.Input += text => input.Append(text);
                view.Focus();
                var size = view.GridSize;
                Assert.True(size.Columns > 60 && size.Rows > 15);
                window.KeyTextInput("привет");
                window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
                window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
                Assert.Equal("привет\t\r\x03\x1b[A", input.ToString());
                input.Clear();
                view.Feed("\x1b[6n"u8.ToArray());
                Assert.Equal("\x1b[1;1R", input.ToString()); // remote echo controls the visible cursor
                input.Clear();
                var bytes = Encoding.UTF8.GetBytes("Ж");
                view.Feed(bytes.AsMemory(0, 1));
                view.Feed(bytes.AsMemory(1));
                view.Feed("\x1b[?1049h\x1b[2J\x1b[H\x1b[1;32mCPU 15%\x1b[m\x1b[?1h"u8.ToArray());
                window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
                Assert.Equal("\x1bOA", input.ToString());
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                input.Clear();
                view.Feed("\x1b[?1049l\x1b[6n"u8.ToArray());
                Assert.Equal("\x1b[1;2R", input.ToString()); // back to the single, split Unicode character
                view.Width = 560;
                window.UpdateLayout();
                Assert.True(view.GridSize.Columns < size.Columns);
            }
            finally { window.Close(); }
        }, default);
    }
}
