using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Lynxmote.App;
using Lynxmote.Core;

namespace Lynxmote.Tests;

public class GraphiteTests
{
    [Fact]
    public async Task Theme_switch_recolours_existing_bars_and_preserves_high_load_warnings()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(() =>
        {
            using var vm = new MainViewModel(AppSettings.OfflineDemo());
            var snap = new DemoSource().Next(TimeSpan.FromSeconds(1))[0] with
            {
                MemTotal = 100, MemUsed = 50, DiskTotal = 100, DiskUsed = 40
            };
            var node = new ResourceRow("demo:" + snap.Id, "demo", snap.Id);
            node.Update(snap, new());
            node.Update(snap, new());
            vm.Nodes.Add(node);
            var window = new MainWindow { DataContext = vm, RequestedThemeVariant = ThemeVariant.Dark };
            window.Show();
            try
            {
                var bars = window.GetVisualDescendants().OfType<ProgressBar>().Where(b => b.DataContext == node);
                var ram = bars.Single(b => b.Classes.Contains("memory"));
                var disk = bars.Single(b => b.Classes.Contains("disk"));
                var cpu = bars.Single(b => b != ram && b != disk);
                ToolTip.SetIsOpen(cpu, true);
                var history = Assert.IsType<Sparkline>(ToolTip.GetTip(cpu));
                Assert.Same(node.CpuRecent, history.Values);
                ToolTip.SetIsOpen(cpu, false);
                var temperature = window.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.DataContext == node && t.Classes.Contains("temperature"));
                Assert.Equal(node.TempText, temperature.Text);
                var darkTemperature = temperature.Foreground;
                static Color Ink(ProgressBar bar) => Assert.IsAssignableFrom<ISolidColorBrush>(bar.Foreground).Color;
                var dark = (Ram: Ink(ram), Disk: Ink(disk));
                Assert.NotEqual(dark.Ram, dark.Disk);
                Assert.DoesNotContain(Ink(cpu), new[] { dark.Ram, dark.Disk });
                window.RequestedThemeVariant = ThemeVariant.Light;
                Assert.NotEqual(darkTemperature, temperature.Foreground);
                var light = (Ram: Ink(ram), Disk: Ink(disk));
                Assert.NotEqual(dark.Ram, light.Ram);
                Assert.NotEqual(dark.Disk, light.Disk);
                Assert.NotEqual(light.Ram, light.Disk);

                node.Update(snap with { MemUsed = 70, DiskUsed = 90 }, new());
                var warning = Ink(ram);
                var critical = Ink(disk);
                Assert.NotEqual(light.Ram, warning);
                Assert.NotEqual(light.Disk, critical);
                Assert.NotEqual(warning, critical);
                node.Update(snap with { MemUsed = 90, DiskUsed = 70 }, new());
                Assert.Equal((critical, warning), (Ink(ram), Ink(disk)));
                node.Update(snap, new());
                Assert.Equal(light, (Ink(ram), Ink(disk)));
                window.RequestedThemeVariant = ThemeVariant.Dark;
                Assert.Equal(dark, (Ink(ram), Ink(disk)));
            }
            finally { window.Close(); }
        }, default);
    }

    [Fact]
    public async Task Narrow_header_keeps_the_actions_clear_and_restores_the_summary_on_resize()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(() =>
        {
            using var vm = new MainViewModel(AppSettings.OfflineDemo());
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 960 };
            window.Show();
            try
            {
                var stats = window.FindControl<StackPanel>("HeaderStats")!;
                var load = window.FindControl<StackPanel>("HeaderLoad")!;
                var slot = window.FindControl<Panel>("SummarySlot")!;
                Assert.False(load.IsEffectivelyVisible);
                foreach (var width in new[] { 1050, 1440, 960 })
                {
                    window.Width = width;
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    Assert.Equal(width, window.Bounds.Width);
                    Assert.True(!stats.IsEffectivelyVisible || stats.Bounds.Width <= slot.Bounds.Width);
                    Assert.Equal(width == 1440, load.IsEffectivelyVisible);
                }
            }
            finally { window.Close(); }
        }, default);
    }

    [Fact]
    public async Task Title_bar_opens_the_terminal_for_the_selected_guest_only()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(() =>
        {
            using var vm = new MainViewModel(AppSettings.OfflineDemo());
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                var shortcut = window.FindControl<Button>("TitleTerminal")!;
                Assert.False(shortcut.IsEnabled);
                var snap = new DemoSource().Next(TimeSpan.FromSeconds(1)).First(s => s.Kind == ResourceKind.Vm && s.Running);
                var guest = new ResourceRow("demo:" + snap.Id, "demo", snap.Id);
                guest.Update(snap, new());
                vm.Selected = guest;
                Assert.True(shortcut.IsEnabled);
                shortcut.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var terminal = Assert.Single(window.OwnedWindows.OfType<TerminalWindow>());
                Assert.Contains(guest.Name, terminal.Title);
                Assert.IsType<TerminalView>(terminal.FindControl<Border>("ShellHost")!.Child);
                terminal.Close();
                vm.Selected = null;
                Assert.False(shortcut.IsEnabled);
            }
            finally { window.Close(); }
        }, default);
    }
}
