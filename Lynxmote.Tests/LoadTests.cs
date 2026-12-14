using System.Text.Json;
using Lynxmote.App;
using Lynxmote.Core;

namespace Lynxmote.Tests;

public class LoadTests
{
    [Fact]
    public void Cpu_is_a_delta_and_guest_time_is_not_counted_twice()
    {
        var a = NodeSensors.Parse("cpu  100 0 50 850 0 0 0 0 40 0\nM|8192|6144").Load;
        var b = GuestProbe.Parse("cpu  110 2 55 910 10 1 2 10 50 2\nM|8192|0").Load;
        Assert.Null(a.Cpu!.Value.FractionSince(null));
        Assert.Equal(0.20, b.Cpu!.Value.FractionSince(a.Cpu));
        Assert.Equal(2048 * 1024, a.MemUsed);
        Assert.Equal(b.MemTotal, b.MemUsed);
        Assert.Null(a.Cpu.Value.FractionSince(b.Cpu)); // reboot
        Assert.Null(b.Cpu.Value.FractionSince(b.Cpu));
    }

    [Theory]
    [InlineData("cpu  1 2 3\nM|0|0")]
    [InlineData("cpu  1 0 broken 0 0 0 0 0\nM|1024|1025")]
    [InlineData("cpu0  1 0 0 0 0 0 0 0\nM|1024|-1")]
    public void Missing_or_inconsistent_proc_values_allow_api_fallback(string output) =>
        Assert.Equal(default, LinuxLoad.Parse(output));

    [Fact]
    public void Network_rate_follows_server_samples_even_when_traffic_stops()
    {
        var m = new TrafficMeter();
        Assert.Null(m.Read(0, 0, 100).In);
        Assert.Equal((100L, 50L), m.Read(1000, 500, 110));
        Assert.Equal((100L, 50L), m.Read(1000, 500, 110)); // repeated HTTP poll
        Assert.Equal((0L, 0L), m.Read(1000, 500, 120));
        Assert.Equal((200L, 50L), m.Read(3000, 1000, 130));
        Assert.Null(m.Read(1, 1, 140).In); // counter reset
        Assert.Null(m.Read(2, 2, 5).Out); // uptime reset
    }

    [Fact]
    public void Node_traffic_uses_fractional_uptime_even_on_a_Russian_PC()
    {
        var a = NodeSensors.Parse("U|305.25\nN|100|100");
        var b = NodeSensors.Parse("U|315.75\nN|1150|625");
        Assert.Equal(305.25, a.UptimeSeconds);
        Assert.Null(NodeSensors.Parse("U|NaN\nN|-1|50").UptimeSeconds);
        var meter = new TrafficMeter();
        meter.Read(a.RxBytes!.Value, a.TxBytes!.Value, a.UptimeSeconds!.Value);
        Assert.Equal((100L, 50L), meter.Read(b.RxBytes!.Value, b.TxBytes!.Value, b.UptimeSeconds!.Value));
    }

    [Fact]
    public void Agent_disk_with_no_usage_does_not_count_as_free_space()
    {
        using var sample = JsonDocument.Parse("""
            [{"name":"sda","total-bytes":1000},
             {"name":"sda","total-bytes":1000,"used-bytes":500},
             {"name":"sdb","total-bytes":1000,"used-bytes":null},
             {"name":"sdc","total-bytes":500,"used-bytes":0}]
            """);
        Assert.Equal((500L, 1500L), ProxmoxSource.GuestFsUsage(sample.RootElement));
    }

    [Fact]
    public async Task Stopped_container_does_not_report_placeholder_zero_percent_disk()
    {
        await using var pve = await FakeProxmox.StartAsync();
        using var source = new ProxmoxSource(pve.Config(true), FakeProxmox.Secret);
        var stopped = (await source.FetchAsync(default)).Single(s => s.Kind == ResourceKind.Container);
        var row = new ResourceRow("one", "lab", stopped.Id);
        row.Update(stopped, new());
        Assert.False(row.Running);
        Assert.Equal("—", row.DiskPctText);
        Assert.Equal("—", row.CpuText);
        Assert.Equal("—", row.MemPctText);
    }

    [Fact]
    public void Tiny_cpu_values_and_sub_gigabyte_allocations_keep_their_precision()
    {
        var row = new ResourceRow("one", "lab", "qemu/1");
        var snapshot = new ResourceSnapshot("qemu/1", "tiny", ResourceKind.Vm, "pve", true, 0.0002,
            64 << 20, 512 << 20, 100 << 10, 400 << 10, null, null, null, null, TimeSpan.FromSeconds(60));
        row.Update(snapshot, new());
        Assert.StartsWith("<", row.CpuText);
        Assert.Equal(12.5, row.MemPct);
        Assert.StartsWith("64 / 512 ", row.MemText);
        Assert.StartsWith("100 / 400 ", row.DiskText);
        Assert.Equal("—", row.NetText);
        row.Update(snapshot with { Cpu = 0, NetIn = 0, NetOut = 0 }, new());
        Assert.Equal("0%", row.CpuText);
        Assert.Contains("↓ 0 ", row.NetText);
    }

    [Fact]
    public void Duplicate_ssh_reading_cannot_cause_an_alert_on_the_next_api_update()
    {
        var engine = new AlertEngine(_ => new());
        var now = DateTime.UtcNow;
        var a = new ResourceSnapshot("node/pve", "pve", ResourceKind.Node, "pve", true, 0.99,
            1, 2, 1, 2, 95, 10, 10, 1, TimeSpan.FromSeconds(10), CpuFromSsh: true, SshReadAt: now);
        Assert.Empty(engine.Observe([a], now));
        var b = a with { Uptime = TimeSpan.FromSeconds(20) };
        Assert.Empty(engine.Observe([b], now.AddSeconds(2)));
        Assert.Equal(2, engine.Observe([b with { SshReadAt = now.AddSeconds(10) }], now.AddSeconds(10)).Count);
    }

    [Fact]
    public void A_new_ssh_reading_cannot_trigger_alerts_for_cached_api_and_agent_values()
    {
        var engine = new AlertEngine(_ => new());
        var now = DateTime.UtcNow;
        var a = new ResourceSnapshot("qemu/1", "vm", ResourceKind.Vm, "pve", true, 0.99,
            1, 2, 95, 100, null, 10, 10, null, TimeSpan.FromSeconds(10), SshReadAt: now, DiskReadAt: now);
        Assert.Empty(engine.Observe([a], now));
        var b = a with { SshReadAt = now.AddSeconds(2) };
        Assert.Empty(engine.Observe([b], now.AddSeconds(2)));
        var c = b with { Uptime = TimeSpan.FromSeconds(20) };
        Assert.Single(engine.Observe([c], now.AddSeconds(10)));
        Assert.Single(engine.Observe([c with { DiskReadAt = now.AddSeconds(30) }], now.AddSeconds(30)));
    }

    [Fact]
    public async Task Missing_rights_are_not_zero_load_and_do_not_skew_widgets()
    {
        await using var pve = await FakeProxmox.StartAsync(rights: false);
        using var source = new ProxmoxSource(pve.Config(true), FakeProxmox.Secret);
        var snapshot = Assert.Single(await source.FetchAsync(default));
        var missing = new ResourceRow("one", "lab", snapshot.Id);
        missing.Update(snapshot, new());
        Assert.Equal("—", missing.CpuText);
        Assert.Equal("—", missing.MemPctText);
        Assert.Empty(missing.CpuHistory);
        Assert.Equal(Health.Unknown, missing.Health);
        var live = new ResourceRow("two", "lab", "node/pve2");
        live.Update(snapshot with { Cpu = 0.5, MemTotal = 100, MemUsed = 20, CpuFromSsh = true }, new());
        Assert.Contains("SSH", live.CpuSource);
        Assert.Equal("Proxmox VE", live.MemSource);
        var rows = new Dictionary<string, ResourceRow> { ["one"] = missing, ["two"] = live };
        var widget = new WidgetVm(new() { Kind = WidgetKind.Summary, Keys = ["one", "two"] });
        widget.Refresh(rows);
        Assert.Equal("50%", widget.SummaryCpu);
        live.MarkStale();
        widget.Refresh(rows);
        Assert.Equal("—", widget.SummaryCpu);
    }
}
