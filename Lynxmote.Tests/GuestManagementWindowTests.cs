using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Lynxmote.App;
using Lynxmote.Core;
using static Lynxmote.Tests.VmCreationWindowTests;

namespace Lynxmote.Tests;

public class GuestManagementWindowTests
{
    internal static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 100 && !done(); i++) await Task.Delay(40);
        Assert.True(done());
    }

    internal static GuestActionWindow OpenAction(MainWindow main, string name)
    {
        var grid = main.FindControl<DataGrid>("ResourceGrid")!;
        var menu = grid.ContextMenu!;
        menu.Open(grid);
        main.UpdateLayout();
        var item = menu.Items.OfType<MenuItem>().Single(i => i.Name == name);
        Assert.True(item.IsVisible);
        menu.Close();
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        return main.OwnedWindows.OfType<GuestActionWindow>().Single();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Create_edit_expand_clone_delete_and_reuse_id_from_the_main_window(bool lxc)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            L.English = !lxc;
            var settings = AppSettings.OfflineDemo();
            using var vm = new MainViewModel(settings);
            var main = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1250, Height = 840 };
            main.Show();
            try
            {
                await Until(() => vm.Nodes.Count == 3);
                var cluster = (IGuestManager)vm.Sources[0].Source;
                var local = lxc ? "lxc/" : "qemu/";
                Click(main, lxc ? "CreateLxcItem" : "CreateVmItem");
                var create = main.OwnedWindows.OfType<CreateVmWindow>().Single();
                Assert.Equal(lxc, create.FindControl<Grid>("LxcTemplatePanel")!.IsVisible);
                Assert.False(create.FindControl<StackPanel>("AccessPanel")!.IsVisible);
                Assert.Equal(lxc ? "ct-112" : "vm-112", create.FindControl<TextBox>("NameBox")!.Text);
                if (lxc)
                {
                    Assert.Equal(2, create.FindControl<ComboBox>("TemplateBox")!.ItemCount);
                    create.FindControl<TextBox>("IpBox")!.Text = "10.0.10.3";
                    Click(create, "SubmitButton");
                    Assert.Contains("IPv4", create.FindControl<SelectableTextBlock>("ErrorText")!.Text);
                    create.FindControl<TextBox>("IpBox")!.Text = "10.0.10.3/24";
                    create.FindControl<TextBox>("GatewayBox")!.Text = "10.0.10.1";
                }
                Click(create, "SubmitButton");
                await Until(() => vm.Selected?.LocalId == local + "112");
                var row = vm.Selected!;
                var target = row.GuestTarget!;
                var edit = OpenAction(main, "EditItem");
                if (lxc) Assert.Equal("10.0.10.3/24", edit.FindControl<TextBox>("IpBox")!.Text);
                edit.FindControl<TextBox>("NameBox")!.Text = "edited-guest";
                edit.FindControl<TextBox>("CoresBox")!.Text = "4";
                edit.FindControl<TextBox>("MemoryBox")!.Text = "4096";
                edit.FindControl<CheckBox>("BootBox")!.IsChecked = true;
                edit.FindControl<ComboBox>("BridgeBox")!.SelectedItem = "vmbr1";
                edit.FindControl<TextBox>("VlanBox")!.Text = "11";
                Click(edit, "SubmitButton");
                await Until(() => !edit.IsVisible);
                Assert.Equal("112 · edited-guest", row.Name);
                var updated = await cluster.GetGuestConfigAsync(target, default);
                Assert.Equal(4, updated.Cores);
                Assert.True(updated.OnBoot);
                Assert.Equal(4096, updated.MemoryMiB);
                Assert.Equal("vmbr1", updated.Networks[0].Get("bridge"));
                Assert.Equal("11", updated.Networks[0].Get("tag"));
                if (lxc) Assert.Equal("10.0.10.1", updated.Networks[0].Get("gw"));

                var resize = OpenAction(main, "ResizeItem");
                resize.FindControl<TextBox>("SizeBox")!.Text = "1";
                Assert.False(resize.FindControl<Button>("SubmitButton")!.IsEnabled);
                resize.FindControl<TextBox>("SizeBox")!.Text = "64";
                Click(resize, "SubmitButton");
                await Until(() => !resize.IsVisible);
                Assert.Equal(64, (await cluster.GetGuestConfigAsync(target, default)).Disks[0].SizeGiB);

                var clone = OpenAction(main, "CloneItem");
                Assert.False(clone.FindControl<CheckBox>("LinkedBox")!.IsVisible);
                clone.FindControl<ComboBox>("StorageBox")!.SelectedIndex = 2;
                Click(clone, "SubmitButton");
                await Until(() => vm.Selected?.LocalId == local + "113");
                var copy = vm.Selected!;
                Assert.False(copy.Running);
                var copied = await cluster.GetGuestConfigAsync(copy.GuestTarget!, default);
                Assert.Equal("shared-ssd", copied.Disks[0].Storage);
                Assert.Equal("edited-guest-copy", copied.Name);
                Assert.Equal(64, copied.Disks[0].SizeGiB);
                vm.AddWidget(new WidgetConfig { Kind = WidgetKind.Command, Keys = [copy.Key], Command = "uptime" });
                vm.AddWidget(new WidgetConfig { Kind = WidgetKind.Group, Keys = [copy.Key, row.Key] });
                var delete = OpenAction(main, "DeleteGuestItem");
                var confirmation = delete.FindControl<TextBox>("ConfirmBox")!;
                confirmation.Text = "112";
                Assert.False(delete.FindControl<Button>("SubmitButton")!.IsEnabled);
                Click(delete, "SubmitButton");
                Assert.Same(copy, vm.RowOf(copy.Key));
                confirmation.Text = "113";
                Assert.True(delete.FindControl<Button>("SubmitButton")!.IsEnabled);
                Click(delete, "SubmitButton");
                await Until(() => !delete.IsVisible);
                Assert.Null(vm.RowOf(copy.Key));
                Assert.Same(row, vm.RowOf(row.Key));
                Assert.DoesNotContain(vm.Events, e => e.Id == copy.Key && e.Severity == Severity.Critical);
                Assert.Equal(row.Key, Assert.Single(Assert.Single(settings.Widgets).Keys));
                Click(main, lxc ? "CreateLxcItem" : "CreateVmItem");
                var next = main.OwnedWindows.OfType<CreateVmWindow>().Single();
                Assert.Equal("113", next.FindControl<TextBox>("VmIdBox")!.Text);
                Click(next, "SubmitButton");
                await Until(() => vm.Selected?.LocalId == local + "113");
                Assert.NotSame(copy, vm.Selected);
                Assert.Equal(17, vm.Rows.Count);
            }
            finally
            {
                main.Close();
                L.English = false;
            }
            return true;
        }, default);
    }

    [Fact]
    public async Task Extra_network_fields_do_not_push_the_dialog_footer_below_the_work_area()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            using var vm = new MainViewModel(AppSettings.OfflineDemo());
            var main = new MainWindow { DataContext = vm, WindowState = WindowState.Normal };
            main.Show();
            try
            {
                await Until(() => vm.Nodes.Count == 3);
                Click(main, "CreateLxcItem");
                var dialog = main.OwnedWindows.OfType<CreateVmWindow>().Single();
                var bridge = dialog.FindControl<ComboBox>("BridgeBox")!;
                bridge.SelectedIndex = 0;
                dialog.UpdateLayout();
                var screen = dialog.Screens.ScreenFromWindow(dialog)!;
                var shortHeight = dialog.Bounds.Height;
                var y = screen.WorkingArea.Bottom - (int)Math.Ceiling(shortHeight * screen.Scaling);
                dialog.Position = new(dialog.Position.X, y);
                bridge.SelectedIndex = 1;
                dialog.UpdateLayout();
                await Until(() => dialog.Bounds.Height > shortHeight);
                Assert.True(dialog.Position.Y + dialog.Bounds.Height * screen.Scaling <= screen.WorkingArea.Bottom);
                Assert.True(dialog.Position.Y >= screen.WorkingArea.Y);
                Click(dialog, "CancelButton");
            }
            finally { main.Close(); }
            return true;
        }, default);
    }

    [Fact]
    public async Task Template_clone_and_running_container_snapshot_are_available_without_exposing_templates_as_running_rows()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            using var vm = new MainViewModel(AppSettings.OfflineDemo());
            var main = new MainWindow { DataContext = vm, WindowState = WindowState.Normal };
            main.Show();
            try
            {
                await Until(() => vm.Nodes.Count == 3);
                Click(main, "CreateTemplateItem");
                var dialog = main.OwnedWindows.OfType<GuestActionWindow>().Single();
                var templates = dialog.FindControl<ComboBox>("SourceBox")!;
                Assert.Equal(3, templates.ItemCount);
                templates.SelectedIndex = 1;
                dialog.FindControl<CheckBox>("LinkedBox")!.IsChecked = true;
                Assert.False(dialog.FindControl<ComboBox>("StorageBox")!.IsEnabled);
                Click(dialog, "SubmitButton");
                await Until(() => vm.Selected?.LocalId == "lxc/112");
                Assert.Equal("pve-02", vm.Selected!.Node);
                Assert.Equal("112 · ubuntu-web-copy", vm.Selected.Name);
                Assert.DoesNotContain(vm.Rows, r => r.LocalId == "lxc/9001");
                var active = vm.Rows.First(r => r.LocalId.StartsWith("lxc/") && r.Running);
                main.FindControl<DataGrid>("ResourceGrid")!.SelectedItem = active;
                var delete = OpenAction(main, "DeleteGuestItem");
                Assert.False(delete.FindControl<Button>("SubmitButton")!.IsEnabled);
                Assert.False(delete.FindControl<TextBox>("ConfirmBox")!.IsEnabled);
                Click(delete, "CancelButton");
                var clone = OpenAction(main, "CloneItem");
                Click(clone, "SubmitButton");
                Assert.True(clone.IsVisible);
                Assert.Contains("снапшот", clone.FindControl<SelectableTextBlock>("ErrorText")!.Text);
                clone.FindControl<ComboBox>("SnapshotBox")!.SelectedIndex = 1;
                Click(clone, "SubmitButton");
                await Until(() => vm.Selected?.LocalId == "lxc/113");
            }
            finally { main.Close(); }
            return true;
        }, default);
    }
}
