using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Lynxmote.App;
using Lynxmote.Core;

namespace Lynxmote.Tests;

public class AgentlessTests
{
    const string Id = "qemu/100", Node = "pve";

    [Fact]
    public async Task Explicit_mode_skips_every_agent_endpoint_and_can_switch_back()
    {
        await using var pve = await FakeProxmox.StartAsync(ipconfig: "gw=10.0.0.1,ip=10.0.0.49/24");
        var cfg = pve.Config(true);
        cfg.SkipGuestAgent = true;
        using var source = new ProxmoxSource(cfg, FakeProxmox.Secret);
        Assert.True(await source.DirectGuestAsync(Id, Node, default));
        Assert.Equal("10.0.0.49", await source.AddressAsync(Id, Node, default));
        var guest = (await source.FetchAsync(default)).Single(r => r.Id == Id);
        Assert.True(guest.Agentless);
        Assert.True(guest.NeedsLogin);
        Assert.Equal(0.5, guest.Cpu);
        Assert.Equal(1L << 30, guest.MemUsed);
        Assert.Equal(0, guest.DiskTotal);
        var row = new ResourceRow("one", "lab", Id);
        row.Update(guest, new());
        Assert.Equal("10.0.0.49", row.AddressText);
        Assert.Equal("Адрес для SSH", row.AddressLabel);
        Assert.Equal("—", row.DiskPctText);
        Assert.False(await source.DirectGuestAsync("lxc/101", Node, default));
        Assert.Equal("10.0.0.21", await source.AddressAsync("lxc/101", Node, default));
        await source.ApplyAsync(Id, PowerAction.Snapshot, default);
        Assert.StartsWith("pve/qemu/100/snapshot", Assert.Single(pve.Received));
        Assert.Single(pve.Requests, p => p.EndsWith("/config"));
        Assert.DoesNotContain(pve.Requests, path => path.Contains("/agent/"));

        source.SkipGuestAgent = false;
        Assert.False(cfg.SkipGuestAgent);
        Assert.False(await source.DirectGuestAsync(Id, Node, default));
        Assert.Equal("10.0.0.20", await source.AddressAsync(Id, Node, default));
        var restored = (await source.FetchAsync(default)).Single(r => r.Id == Id);
        Assert.False(restored.Agentless);
        Assert.True(restored.DiskTotal > 0);
        row.Update(restored, new());
        Assert.Null(row.Address);
        Assert.False(row.Agentless);
    }

    [Fact]
    public async Task Automatic_mode_checks_once_then_address_and_early_commands_avoid_the_missing_agent()
    {
        await using var pve = await FakeProxmox.StartAsync(agent: false, ipconfig: "ip=10.0.0.48/24");
        using var source = new ProxmoxSource(pve.Config(true), FakeProxmox.Secret);
        await source.FetchAsync(default);
        Assert.True(await source.DirectGuestAsync(Id, Node, default));
        Assert.Equal("10.0.0.48", await source.AddressAsync(Id, Node, default));
        Assert.Equal("10.0.0.48", await source.AddressAsync(Id, Node, default));
        Assert.Single(pve.Requests, p => p.Contains("/agent/"));
        Assert.DoesNotContain(pve.Requests, p => p.Contains("/network-get-interfaces"));
    }

    [Fact]
    public async Task No_config_permission_still_allows_manual_ssh_and_keeps_api_metrics()
    {
        await using var pve = await FakeProxmox.StartAsync(allowConfig: false);
        var config = pve.Config(true);
        config.SkipGuestAgent = true;
        using var source = new ProxmoxSource(config, FakeProxmox.Secret);
        Assert.Null(await source.AddressAsync(Id, Node, default));
        var row = (await source.FetchAsync(default)).Single(r => r.Id == Id);
        Assert.True(row.NeedsLogin);
        Assert.Equal(0.5, row.Cpu);
        config.GuestLogins[Id] = new("vm.local:2201", "demo", null);
        Assert.Equal("vm.local:2201", await source.AddressAsync(Id, Node, default));
        Assert.DoesNotContain(pve.Requests, p => p.Contains("/agent/"));
    }

    [Fact]
    public async Task Missing_guest_login_never_falls_back_to_the_node_even_when_it_has_a_login()
    {
        await using var pve = await FakeProxmox.StartAsync();
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            var cfg = pve.Config(true);
            cfg.SkipGuestAgent = true;
            cfg.SshUser = "node-only";
            cfg.ProtectedSecret = Secrets.Protect(FakeProxmox.Secret);
            var vm = new MainViewModel(new AppSettings { Servers = [cfg] });
            vm.Sources[0].LastPoll = DateTime.UtcNow; // isolate clicks from the regular resource poll
            var row = new ResourceRow(cfg.Key + ":" + Id, cfg.Key, Id);
            row.Update(new ResourceSnapshot(Id, "100 · web", ResourceKind.Vm, Node, true,
                0.1, 1, 2, 0, 0, null, null, null, null, TimeSpan.Zero, Agentless: true, SuggestedAddress: "vm.local:2222"), new());
            var result = await TerminalWindow.ConnectSavedAsync(row, vm);
            Assert.Null(result.Terminal);
            Assert.Contains("SSH", result.Problem);
            var terminal = new TerminalWindow(row, vm);
            terminal.Show();
            try
            {
                Assert.True(terminal.FindControl<TextBox>("AddressBox")!.IsVisible);
                Assert.Equal("vm.local:2222", terminal.FindControl<TextBox>("AddressBox")!.Text);
                Assert.NotEqual(cfg.SshUser, terminal.FindControl<TextBox>("UserBox")!.Text);
                Assert.True(string.IsNullOrEmpty(terminal.FindControl<TextBox>("PasswordBox")!.Text));
                Assert.Equal("По одной команде", terminal.FindControl<Button>("ModeButton")!.Content);
            }
            finally
            {
                terminal.Close();
                ((ProxmoxSource)vm.SourceOf(row)!).Dispose();
            }
            // Only the VM configuration is needed to choose the OS, never cluster/status (SSH to the node) or the agent.
            Assert.Equal("/api2/json/nodes/pve/qemu/100/config", Assert.Single(pve.Requests));
            return true;
        }, default);
    }

    [Fact]
    public async Task Changing_mode_while_a_node_login_form_is_open_blocks_the_agent_before_connection()
    {
        var config = new ServerConfig();
        bool Allowed() => !config.SkipGuestAgent;
        config.SkipGuestAgent = true;
        var result = await SshTerminal.ConnectAsync("", "node", null, null, "guest", TerminalTarget.Vm,
            100, default, agentAllowed: Allowed);
        Assert.Null(result.Terminal);
        Assert.Contains("без агента", result.Error);
    }

    [Fact]
    public async Task Windows_without_agent_can_use_an_explicit_ssh_login()
    {
        await using var pve = await FakeProxmox.StartAsync(ostype: "win11");
        var cfg = pve.Config(true);
        cfg.SkipGuestAgent = true;
        using var source = new ProxmoxSource(cfg, FakeProxmox.Secret);
        Assert.True(await source.DirectGuestAsync(Id, Node, default));
        Assert.True(source.IsWindows(Id));
        var guest = (await source.FetchAsync(default)).Single(r => r.Id == Id);
        Assert.True(guest.Agentless && guest.NeedsLogin);
        Assert.Equal(0.5, guest.Cpu);
        Assert.DoesNotContain(pve.Requests, p => p.Contains("/agent/"));
    }

    [Fact]
    public void Server_mode_round_trips_without_exporting_guest_credentials()
    {
        var cfg = new ServerConfig { Name = "lab", Url = "https://pve:8006", TokenId = "test@pam!api", SkipGuestAgent = true };
        cfg.GuestLogins[Id] = new("vm.local:2022", "guest-user", "secret");
        var json = ServerList.Export([cfg]);
        Assert.True(Assert.Single(ServerList.Import(json)).SkipGuestAgent);
        Assert.DoesNotContain("vm.local", json);
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("guest-user", json);
        Assert.False(new ServerConfig().SkipGuestAgent);
    }

    [Theory]
    [InlineData("ip=dhcp,gw=10.0.0.1")]
    [InlineData("ip6=2001:db8::1/64")]
    [InlineData("ip=127.0.0.1/8")]
    [InlineData("ip=0.0.0.0/0")]
    [InlineData("ip=not-an-address")]
    public void Only_static_guest_addresses_can_be_suggested(string value)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { ipconfig0 = value, nameserver = "10.0.0.1", ipconfig = "ip=10.0.0.2" }));
        Assert.Null(ProxmoxSource.ConfiguredIpOf(doc.RootElement));
    }

    [Theory]
    [InlineData("vm.local:2022", "vm.local", 2022)]
    [InlineData("10.1.1.5", "10.1.1.5", 22)]
    [InlineData("[2001:db8::1]:2200", "2001:db8::1", 2200)]
    [InlineData("2001:db8::1", "2001:db8::1", 22)]
    public void Direct_address_understands_nonstandard_ports(string input, string host, int port) =>
        Assert.Equal(new SshEndpoint(host, port), SshEndpoint.Parse(input));

    [Theory]
    [InlineData("host:0")]
    [InlineData("host:65536")]
    [InlineData("host:port")]
    [InlineData("root@host:2222")]
    [InlineData("http://host")]
    [InlineData("")]
    public void Invalid_endpoints_are_rejected_without_connecting(string invalid) =>
        Assert.Throws<ArgumentException>(() => SshEndpoint.Parse(invalid));
}
