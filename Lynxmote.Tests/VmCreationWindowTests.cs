using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Lynxmote.App;
using Lynxmote.Core;

namespace Lynxmote.Tests;

public class VmCreationWindowTests
{
    static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 100 && !done(); i++) await Task.Delay(50);
        Assert.True(done());
    }

    internal static void Click(Window window, string name)
    {
        if (name is "CreateVmItem" or "CreateLxcItem" or "CreateTemplateItem")
        {
            var button = window.FindControl<Button>("CreateButton")!;
            var menu = Assert.IsType<MenuFlyout>(button.Flyout);
            menu.ShowAt(button);
            window.UpdateLayout();
            var item = menu.Items.OfType<MenuItem>().Single(i => i.Name == name);
            menu.Hide();
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            return;
        }
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Toolbar_creates_and_reveals_a_demo_vm_on_the_chosen_node(bool english)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            L.English = english;
            using var vm = new MainViewModel(AppSettings.OfflineDemo());
            var main = new MainWindow
            {
                DataContext = vm, Width = 960, WindowState = WindowState.Normal,
                RequestedThemeVariant = english ? ThemeVariant.Light : ThemeVariant.Dark
            };
            main.Show();
            try
            {
                await Until(() => vm.Nodes.Count == 3);
                vm.ToggleNodeFilter(vm.Nodes[1]);
                vm.Search = "no matches";
                Click(main, "CreateVmItem");
                var dialog = main.OwnedWindows.OfType<CreateVmWindow>().Single();
                var id = dialog.FindControl<TextBox>("VmIdBox")!;
                var name = dialog.FindControl<TextBox>("NameBox")!;
                var node = dialog.FindControl<ComboBox>("NodeBox")!;
                var start = dialog.FindControl<CheckBox>("StartBox")!;
                var vlan = dialog.FindControl<TextBox>("VlanBox")!;
                var error = dialog.FindControl<SelectableTextBlock>("ErrorText")!;
                await Until(() => id.Text == "112");
                Assert.Equal(1, node.SelectedIndex);
                Assert.Equal("vm-112", name.Text);
                Assert.False(start.IsChecked);
                Assert.Equal(0, dialog.FindControl<ComboBox>("IsoBox")!.SelectedIndex);
                Assert.Equal(english ? "New virtual machine" : "Новая виртуальная машина", dialog.Title);

                id.Text = "103"; // Existing LXC, even though no resources match the current filter.
                Click(dialog, "SubmitButton");
                Assert.Contains("103", error.Text);
                Assert.Equal(15, vm.Rows.Count);
                Click(dialog, "RefreshButton");
                Assert.Equal("112", id.Text);
                name.Text = "test-host";
                node.SelectedIndex = 2;
                Assert.Equal("test-host", name.Text);
                dialog.FindControl<ComboBox>("OsBox")!.SelectedIndex = 1;
                dialog.FindControl<ComboBox>("IsoBox")!.SelectedIndex = 3;
                Assert.Equal("4096", dialog.FindControl<TextBox>("MemoryBox")!.Text);
                Assert.Equal("64", dialog.FindControl<TextBox>("DiskSizeBox")!.Text);
                vlan.Text = "123.4";
                Click(dialog, "SubmitButton");
                Assert.Contains("VLAN", error.Text);
                vlan.Text = "45";
                start.IsChecked = true;
                Click(dialog, "SubmitButton");
                await Until(() => vm.Selected?.Key == "demo:qemu/112");
                Assert.Empty(main.OwnedWindows);
                Assert.Equal("", vm.Search);
                Assert.Null(vm.NodeFilter);
                Assert.Equal("112 · test-host", vm.Selected!.Name);
                Assert.Equal("pve-03", vm.Selected.Node);
                Assert.True(vm.Selected.Running);
                var created = Assert.Single(vm.Events, e => e.Id == vm.Selected.Key && e.Severity == Severity.Info);
                Assert.Contains("pve-03", created.Message);
                Assert.Equal(vm.Sources[0].Title, created.SourceName);
                Click(main, "CreateVmItem");
                var next = main.OwnedWindows.OfType<CreateVmWindow>().Single();
                Assert.Equal("113", next.FindControl<TextBox>("VmIdBox")!.Text);
                Click(next, "CancelButton");
                Assert.Equal(16, vm.Rows.Count);
            }
            finally
            {
                main.Close();
                L.English = false;
            }
            return true;
        }, default);
    }

    // Same node name on two different connections. Proxmox's task and resource list update independently.
    sealed class Cluster(string key) : IVmCreator
    {
        public string Key => key;
        public string Title => $"Lab {key}";
        public TimeSpan Interval => TimeSpan.FromMilliseconds(200);
        public TaskCompletionSource<VmOptions> Options { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Listed;
        public int Submissions;
        public CancellationToken OptionsToken;
        public VmCreateRequest? Request;
        public Task<VmOptions> GetVmOptionsAsync(string node, CancellationToken ct)
        {
            OptionsToken = ct;
            return Options.Task; // Even a server that ignores cancellation can't replace a later selection.
        }
        public async Task CreateVmAsync(VmCreateRequest request, CancellationToken ct)
        {
            Submissions++;
            Request = request;
            try { await Finish.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { throw new GuestTaskUncertainException("Check the task"); }
        }
        public Task<IReadOnlyList<ResourceSnapshot>> FetchAsync(CancellationToken ct)
        {
            var node = new ResourceSnapshot("node/pve", "pve", ResourceKind.Node, "pve", true, 0,
                0, 100, 0, 100, null, null, null, null, TimeSpan.FromDays(1));
            return Task.FromResult<IReadOnlyList<ResourceSnapshot>>(Listed && Request is { } vm
                ? [node, node with { Id = vm.LocalId, Name = vm.DisplayName, Kind = ResourceKind.Vm, Running = false }]
                : [node]);
        }
        public Task<string?> Address { get; set; } = Task.FromResult<string?>(null);
        public Task<string?> AddressAsync(string id, string node, CancellationToken ct) => Address;
        public Task<string> ApplyAsync(string id, PowerAction action, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_late_ip_reply_cannot_override_a_new_network_configuration()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            using var vm = new MainViewModel(new AppSettings());
            var source = new Cluster("A");
            vm.Sources.Add(new SourceState(source, _ => new()));
            var row = new ResourceRow("A:qemu/112", "A", "qemu/112");
            var node = (await source.FetchAsync(default))[0];
            row.Update(node with { Id = row.LocalId, Kind = ResourceKind.Vm }, new());
            var old = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fresh = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            source.Address = old.Task;
            var first = vm.LoadAddressAsync(row);
            row.ResetAddress();
            source.Address = fresh.Task;
            var second = vm.LoadAddressAsync(row);
            old.SetResult("10.0.0.1");
            await first;
            Assert.Null(row.Address);
            Assert.True(row.LoadingAddress);
            fresh.SetResult("10.0.0.2");
            await second;
            Assert.Equal("10.0.0.2", row.AddressText);
            Assert.False(row.LoadingAddress);
            return true;
        }, default);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Old_options_and_repeated_clicks_cannot_target_the_wrong_cluster_or_duplicate_the_request(bool stopWaiting, bool changedFilter)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            var a = new Cluster("A");
            var b = new Cluster("B");
            using var vm = new MainViewModel(new AppSettings());
            vm.Sources.Add(new SourceState(a, _ => new()));
            vm.Sources.Add(new SourceState(b, _ => new()));
            var main = new MainWindow { DataContext = vm, WindowState = WindowState.Normal };
            main.Show();
            try
            {
                await Until(() => vm.Nodes.Count == 2);
                Click(main, "CreateVmItem");
                var dialog = main.OwnedWindows.OfType<CreateVmWindow>().Single();
                var nodes = dialog.FindControl<ComboBox>("NodeBox")!;
                var id = dialog.FindControl<TextBox>("VmIdBox")!;
                var submit = dialog.FindControl<Button>("SubmitButton")!;
                Assert.Equal(-1, nodes.SelectedIndex);
                Assert.False(submit.IsEnabled);
                nodes.SelectedIndex = 0;
                Assert.True(a.OptionsToken.CanBeCanceled);
                nodes.SelectedIndex = 1;
                Assert.True(a.OptionsToken.IsCancellationRequested);
                b.Options.SetResult(new(200, [new("disk-b", null)], [], []));
                await Until(() => submit.IsEnabled);
                a.Options.SetResult(new(300, [new("disk-a", null)], [], []));
                await Task.Yield();
                Assert.Equal("200", id.Text);
                Assert.False(dialog.FindControl<TextBox>("VlanBox")!.IsEnabled);
                Click(dialog, "SubmitButton");
                Assert.False(submit.IsEnabled);
                Click(dialog, "SubmitButton");
                Assert.Equal(0, a.Submissions);
                Assert.Equal(1, b.Submissions);
                Assert.Equal("disk-b", b.Request?.Storage);
                if (stopWaiting)
                {
                    Click(dialog, "CancelButton");
                    await Until(() => dialog.FindControl<SelectableTextBlock>("ErrorText")!.Text == "Check the task");
                    Assert.False(submit.IsEnabled);
                    Click(dialog, "SubmitButton");
                    Assert.Equal(1, b.Submissions);
                    Click(dialog, "CancelButton");
                    Assert.DoesNotContain(vm.Events, e => e.Severity == Severity.Info);
                }
                else
                {
                    b.Finish.SetResult();
                    await Until(() => !dialog.IsVisible);
                    Assert.Null(vm.Selected);
                    if (changedFilter) vm.Search = "new search";
                    b.Listed = true;
                    await Until(() => vm.Rows.Any(r => r.Key == "B:qemu/200"));
                    if (changedFilter)
                    {
                        await Task.Yield();
                        Assert.Equal("new search", vm.Search);
                        Assert.Null(vm.Selected);
                    }
                    else await Until(() => vm.Selected?.Key == "B:qemu/200");
                    Assert.Single(vm.Events, e => e.Id == "B:qemu/200");
                }
            }
            finally { main.Close(); }
            return true;
        }, default);
    }
}
