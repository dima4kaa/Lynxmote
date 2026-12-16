using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Lynxmote.App;
using Lynxmote.Core;
using static Lynxmote.Tests.GuestManagementWindowTests;
using static Lynxmote.Tests.VmCreationWindowTests;

namespace Lynxmote.Tests;

public class AppearanceTests
{
    static Lynxmote.App.App AppInstance => (Lynxmote.App.App)Application.Current!;
    static Color Ink(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
    static void Choose(Window w, string id) => w.FindControl<RadioButton>(id + "Choice")!.IsChecked = true;

    [Fact]
    public async Task All_designs_recolour_open_windows_and_cancel_restores_the_original_even_in_offline_demo()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            var app = AppInstance;
            app.RequestedThemeVariant = ThemeVariant.Dark;
            using var vm = new MainViewModel(AppSettings.OfflineDemo());
            var main = new MainWindow { DataContext = vm, WindowState = WindowState.Normal };
            main.Show();
            try
            {
                await Until(() => vm.Nodes.Count == 3);
                main.UpdateLayout();
                var menu = (MenuFlyout)main.FindControl<Button>("AppMenu")!.Flyout!;
                var item = menu.Items.OfType<MenuItem>().Single(i => i.Name == "SettingsItem");
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var dialog = main.OwnedWindows.OfType<SettingsWindow>().Single();
                Assert.True(dialog.FindControl<TextBlock>("DemoHint")!.IsVisible);
                Assert.False(dialog.FindControl<StackPanel>("ConnectionsSection")!.IsVisible);
                Assert.False(dialog.FindControl<StackPanel>("LanguageSection")!.IsVisible);
                var oldIcon = main.Icon;
                Assert.NotNull(oldIcon);
                var node = main.GetVisualDescendants().OfType<Border>().First(c => c.Classes.Contains("node"));
                var bar = node.GetVisualDescendants().OfType<ProgressBar>()
                    .First(b => b.Classes.Contains("thin") && !b.Classes.Contains("memory") && !b.Classes.Contains("disk"));
                foreach (var (id, dark, light, height, radius) in new[]
                {
                    ("Mint", "#0B1016", "#E8F0ED", 3, 5),
                    ("Pixel", "#0E0F13", "#EFEAE0", 4, 10),
                    ("Graphite", "#0E121C", "#EAEAF0", 5, 13),
                    ("Mint", "#0B1016", "#E8F0ED", 3, 5)
                })
                {
                    Choose(dialog, id);
                    Assert.Equal(id, app.CurrentDesign.Id);
                    foreach (var mode in new[] { "Dark", "Light", "Dark", "Light" })
                    {
                        Choose(dialog, mode);
                        main.UpdateLayout();
                        Assert.Equal(Color.Parse(mode == "Light" ? light : dark), Ink(main.Background));
                        Assert.Equal(height, bar.Height);
                        Assert.Equal(new CornerRadius(radius), node.CornerRadius);
                        Assert.Equal(id == "Graphite", ReferenceEquals(oldIcon, main.Icon));
                        Assert.Same(main.Icon, dialog.Icon);
                        Assert.Equal("Dark", vm.Theme);
                        Assert.Equal("Graphite", vm.Appearance);
                    }
                }
                Click(dialog, "CancelButton");
                Assert.Equal(ThemeVariant.Dark, main.ActualThemeVariant);
                Assert.Equal(Color.Parse("#0E121C"), Ink(main.Background));
                Assert.Equal(5, bar.Height);
                Assert.Same(oldIcon, main.Icon);
            }
            finally { main.Close(); }
            return true;
        }, default);
    }

    [Fact]
    public async Task Saving_preserves_other_settings_and_the_title_bar_toggles_only_the_light_mode()
    {
        var dir = Directory.CreateTempSubdirectory("Lynxmote-Look-");
        try
        {
            var path = Path.Combine(dir.FullName, "settings.json");
            var old = """{"Theme":"Light","Tabs":["home"]}""";
            File.WriteAllText(path, old);
            using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
            await session.Dispatch(() =>
            {
                var app = AppInstance;
                using var vm = new MainViewModel(AppSettings.Load(path));
                app.RequestedThemeVariant = ThemeVariant.Light;
                var main = new MainWindow { DataContext = vm, WindowState = WindowState.Normal };
                main.Show();
                try
                {
                    var cancel = new SettingsWindow(vm);
                    _ = cancel.ShowDialog(main);
                    Assert.True(cancel.FindControl<RadioButton>("GraphiteChoice")!.IsChecked);
                    Assert.True(cancel.FindControl<RadioButton>("LightChoice")!.IsChecked);
                    Choose(cancel, "Pixel");
                    Choose(cancel, "Dark");
                    cancel.FindControl<ComboBox>("LanguageBox")!.SelectedIndex = 1;
                    cancel.Close();
                    Assert.Equal(old, File.ReadAllText(path));
                    Assert.Equal("ru", vm.Language);
                    Assert.Equal("Graphite", app.CurrentDesign.Id);
                    Assert.Equal(ThemeVariant.Light, app.RequestedThemeVariant);
                    var save = new SettingsWindow(vm);
                    _ = save.ShowDialog(main);
                    Choose(save, "Mint");
                    Choose(save, "Dark");
                    Click(save, "SaveButton");
                    Assert.Equal("Mint", AppSettings.Load(path).Appearance);
                    Assert.Equal("Dark", AppSettings.Load(path).Theme);
                    Click(main, "ThemeButton");
                    var restored = AppSettings.Load(path);
                    Assert.Equal("Light", restored.Theme);
                    Assert.Equal("Mint", restored.Appearance);
                    Assert.Equal("home", Assert.Single(restored.Tabs));
                    Assert.Equal("Mint", app.CurrentDesign.Id);
                    app.SetDesign("unrecognized");
                    Assert.Equal("Graphite", app.CurrentDesign.Id);
                    app.SetDesign(restored.Appearance);
                    var again = new SettingsWindow(vm);
                    _ = again.ShowDialog(main);
                    Assert.True(again.FindControl<RadioButton>("MintChoice")!.IsChecked);
                    Assert.True(again.FindControl<RadioButton>("LightChoice")!.IsChecked);
                    Click(again, "CancelButton");
                }
                finally { main.Close(); }
            }, default);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Failed_write_keeps_the_last_saved_preferences_and_the_dialog_can_be_cancelled()
    {
        var dir = Directory.CreateTempSubdirectory("Lynxmote-Look-");
        try
        {
            var path = Path.Combine(dir.FullName, "settings.json");
            const string original = """{"Appearance":"Graphite","Theme":"Dark","Language":"ru"}""";
            File.WriteAllText(path, original);
            Directory.CreateDirectory(path + ".tmp"); // Keep atomic writes from opening the temporary file.
            using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
            await session.Dispatch(() =>
            {
                var app = AppInstance;
                app.RequestedThemeVariant = ThemeVariant.Dark;
                using var vm = new MainViewModel(AppSettings.Load(path));
                var main = new MainWindow { DataContext = vm, WindowState = WindowState.Normal };
                main.Show();
                try
                {
                    Click(main, "ThemeButton");
                    Assert.Equal("Dark", vm.Theme);
                    Assert.Equal(ThemeVariant.Dark, app.RequestedThemeVariant);
                    var dialog = new SettingsWindow(vm);
                    _ = dialog.ShowDialog(main);
                    Choose(dialog, "Pixel");
                    Choose(dialog, "Light");
                    dialog.FindControl<ComboBox>("LanguageBox")!.SelectedIndex = 1;
                    Click(dialog, "SaveButton");
                    Assert.True(dialog.IsVisible);
                    Assert.True(dialog.FindControl<TextBlock>("SaveError")!.IsVisible);
                    Assert.Equal(("Graphite", "Dark", "ru"), (vm.Appearance, vm.Theme, vm.Language));
                    Assert.Equal("Pixel", app.CurrentDesign.Id);
                    Click(dialog, "CancelButton");
                    Assert.Equal("Graphite", app.CurrentDesign.Id);
                    Assert.Equal(ThemeVariant.Dark, app.RequestedThemeVariant);
                    Assert.Equal(original, File.ReadAllText(path));
                }
                finally { main.Close(); }
            }, default);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Terminal_buffer_input_mode_and_selection_survive_a_live_design_change()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            using var view = new TerminalView();
            var terminal = new Window { Content = view, Width = 640, Height = 410, RequestedThemeVariant = ThemeVariant.Dark };
            terminal.Show();
            try
            {
                view.Focus();
                var input = new StringBuilder();
                view.Input += s => input.Append(s);
                view.Feed("\e[?2004hhello"u8.ToArray());
                var size = view.GridSize;
                terminal.MouseDown(new(1, 5), MouseButton.Left);
                terminal.MouseMove(new(90, 5), RawInputModifiers.LeftMouseButton);
                terminal.MouseUp(new(90, 5), MouseButton.Left);
                foreach (var design in new[] { "Mint", "Pixel", "Graphite" })
                {
                    AppInstance.SetDesign(design);
                    using var frame = terminal.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    Assert.Equal(size, view.GridSize);
                }
                Assert.Empty(input.ToString());
                const RawInputModifiers shortcut = RawInputModifiers.Control | RawInputModifiers.Shift;
                terminal.KeyPressQwerty(PhysicalKey.C, shortcut);
                Assert.Equal("hello", (await terminal.Clipboard!.TryGetTextAsync())?.Trim());
                await terminal.Clipboard!.SetTextAsync("alpha\nbeta");
                terminal.KeyPressQwerty(PhysicalKey.V, shortcut);
                Assert.Equal("\e[200~alpha\rbeta\e[201~", input.ToString());
            }
            finally { terminal.Close(); }
            return true;
        }, default);
    }
}
