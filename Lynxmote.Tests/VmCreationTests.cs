using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Lynxmote.Core;

namespace Lynxmote.Tests;

public class VmCreationTests
{
    static readonly VmCreateRequest Blank = new("pve", 112, "my-vm.test", 2, 2048, 32, "fast-ssd");

    [Fact]
    public void Only_valid_numbers_dns_names_and_single_proxmox_values_are_accepted()
    {
        Assert.Null(Blank.Problem());
        Assert.Null((Blank with { Name = "vm9", Id = 999999999, Bridge = "br.10", Vlan = 4094 }).Problem());
        VmCreateRequest[] invalid =
        [
            Blank with { Id = 99 }, Blank with { Id = 1000000000 }, Blank with { Name = "" },
            Blank with { Name = "x..y" }, Blank with { Name = " name" }, Blank with { Name = "-web" },
            Blank with { Name = "vm\n9" }, Blank with { Name = new string('a', 64) },
            Blank with { Cores = 0 }, Blank with { MemoryMiB = 15 }, Blank with { DiskGiB = -1 },
            Blank with { Node = "../x" }, Blank with { Storage = "fast-ssd:10,cache=unsafe" },
            Blank with { Iso = "local:iso/x.iso,media=disk" }, Blank with { Iso = "/tmp/x.iso" },
            Blank with { Iso = "local:iso/../x.iso" }, Blank with { Bridge = "vmbr0,tag=5" },
            Blank with { Vlan = 7 }, Blank with { Bridge = "vmbr0", Vlan = 4095 }, Blank with { Os = (VmGuestOs)1234 }
        ];
        Assert.All(invalid, x => Assert.NotNull(x.Problem()));
    }

    [Fact]
    public async Task Demo_remembers_disk_memory_and_power_state_and_shares_an_id_space_with_containers()
    {
        var demo = new DemoSource();
        var options = await demo.GetVmOptionsAsync("pve-02", default);
        var request = Blank with { Node = "pve-02", Id = options.NextId, Storage = options.Disks[0].Id };
        await demo.CreateVmAsync(request, default);
        var row = demo.Next(TimeSpan.FromSeconds(1)).Single(r => r.Id == request.LocalId);
        Assert.Equal(ResourceKind.Vm, row.Kind);
        Assert.Equal(request.Node, row.Node);
        Assert.Equal("112 · my-vm.test", row.Name);
        Assert.False(row.Running);
        Assert.Equal(2L << 30, row.MemTotal);
        Assert.Equal(32L << 30, row.DiskTotal);
        Assert.Equal(113, (await demo.GetVmOptionsAsync("pve-03", default)).NextId);
        await Assert.ThrowsAsync<ProxmoxException>(() => demo.CreateVmAsync(request with { Node = "pve-03" }, default));
        await Assert.ThrowsAsync<ProxmoxException>(() => demo.CreateVmAsync(request with { Id = 103 }, default));
        await Assert.ThrowsAsync<ProxmoxException>(() => demo.CreateVmAsync(request with { Id = 114, Storage = "invalid" }, default));
        Assert.DoesNotContain(new DemoSource().Next(TimeSpan.Zero), r => r.Id == request.LocalId);
    }

    const string TaskId = "UPID:pve:00004D68:002EB57A:654321AF:qmcreate:112:root@pam!monitor:";

    sealed class Api
    {
        public ConcurrentQueue<IFormCollection> Posts { get; } = new();
        public ConcurrentQueue<string> Checked { get; } = new();
        public Func<IResult> Create { get; set; } = () => Results.Json(new { data = TaskId });
        public Func<IResult> Status { get; set; } = () => Done("OK");
        public bool Restricted, NoStorage;
        public int Reads;

        public void Map(WebApplication app)
        {
            app.MapGet("/api2/json/cluster/nextid", (HttpContext ctx) =>
            {
                if (ctx.Request.Query["vmid"].FirstOrDefault() is not { } id) return Results.Json(new { data = "112" });
                Checked.Enqueue(id);
                return id == "9000"
                    ? Results.Json(new { errors = new { vmid = "guest ID 9000 is already in use" } }, statusCode: 400)
                    : Results.Json(new { data = int.Parse(id) });
            });
            app.MapGet("/api2/json/nodes/pve/storage", (HttpContext ctx) =>
                ctx.Request.Query["enabled"] != "1" ? Results.BadRequest() : NoStorage ? Results.Json(new { data = Array.Empty<object>() })
                : Results.Text("""
                    {"data":[
                      {"storage":"fast-ssd","content":"images,rootdir","enabled":1,"active":1,"avail":34359738368},
                      {"storage":"local","content":"iso,vztmpl,backup","enabled":true,"active":true},
                      {"storage":"old","content":"images","enabled":0,"active":1},
                      {"storage":"backup","content":"images,iso","enabled":1,"active":0}]}
                    """, "application/json"));
            app.MapGet("/api2/json/nodes/pve/storage/local/content", (HttpContext ctx) =>
                Restricted ? Results.StatusCode(403) : ctx.Request.Query["content"] != "iso" ? Results.BadRequest()
                : Results.Text("""
                    {"data":[{"volid":"local:iso/setup 1.iso"},{"volid":"local:iso/os.ISO"},
                             {"volid":"other:iso/wrong.iso"},{"volid":"local:iso/bad,x.iso"},{"volid":"local:109/root.raw"}]}
                    """, "application/json"));
            app.MapGet("/api2/json/nodes/pve/network", (HttpContext ctx) =>
                Restricted ? Results.StatusCode(403) : ctx.Request.Query["type"] != "any_bridge" ? Results.BadRequest()
                : Results.Text("""{"data":[{"iface":"vmbr1"},{"iface":"vmbr0"},{"iface":"bad,key=0"}]}""", "application/json"));
            app.MapPost("/api2/json/nodes/pve/qemu", async (HttpContext ctx) =>
            {
                Posts.Enqueue(await ctx.Request.ReadFormAsync());
                return Create();
            });
            app.MapGet("/api2/json/nodes/pve/tasks/{upid}/status", (string upid) =>
            {
                if (upid != TaskId) return Results.BadRequest();
                Interlocked.Increment(ref Reads);
                return Status();
            });
        }
    }

    static IResult Done(string result) => Results.Json(new { data = new { status = "stopped", exitstatus = result } });

    [Fact]
    public async Task Choices_only_include_active_compatible_node_resources_and_tolerate_restricted_optional_lists()
    {
        var api = new Api();
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        var options = await source.GetVmOptionsAsync("pve", default);
        Assert.Equal(112, options.NextId);
        Assert.Equal(new VmStorage("fast-ssd", 32L << 30), Assert.Single(options.Disks));
        Assert.Equal(["vmbr0", "vmbr1"], options.Bridges);
        Assert.Equal(["local:iso/os.ISO", "local:iso/setup 1.iso"], options.Isos);
        Assert.Null(options.Warning);
        Assert.DoesNotContain(server.Requests, r => r.Contains("backup"));
        api.Restricted = true;
        var limited = await source.GetVmOptionsAsync("pve", default);
        Assert.Single(limited.Disks);
        Assert.Empty(limited.Bridges);
        Assert.Empty(limited.Isos);
        Assert.Contains("ISO", limited.Warning);
        api.NoStorage = true;
        await Assert.ThrowsAsync<ProxmoxException>(() => source.GetVmOptionsAsync("pve", default));
        Assert.Empty(api.Posts);
    }

    [Fact]
    public async Task Linux_creation_checks_the_id_posts_once_and_waits_for_the_task_to_finish()
    {
        var api = new Api();
        api.Status = () => api.Reads == 1 ? Results.Json(new { data = new { status = "running" } }) : Done("OK");
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        await source.CreateVmAsync(Blank with { Iso = "local:iso/setup 1.iso", Bridge = "vmbr0", Vlan = 99, Start = true, GuestAgent = true }, default);
        Assert.Equal("112", Assert.Single(api.Checked));
        var form = Assert.Single(api.Posts);
        Assert.Equal(2, api.Reads);
        Assert.Equal("112", form["vmid"]);
        Assert.Equal("my-vm.test", form["name"]);
        Assert.Equal("2", form["cores"]);
        Assert.Equal("2048", form["memory"]);
        Assert.Equal("l26", form["ostype"]);
        Assert.Equal("fast-ssd:32", form["scsi0"]);
        Assert.Equal("virtio-scsi-single", form["scsihw"]);
        Assert.Equal("local:iso/setup 1.iso,media=cdrom", form["ide2"]);
        Assert.Equal("order=scsi0;ide2", form["boot"]);
        Assert.Equal("virtio,bridge=vmbr0,tag=99", form["net0"]);
        Assert.Equal("1", form["start"]);
        Assert.Equal("1", form["agent"]);
        Assert.False(form.ContainsKey("force"));
    }

    [Fact]
    public async Task Blank_vm_has_no_unrequested_network_cd_or_power_command_and_windows_uses_sata()
    {
        var api = new Api();
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        await source.CreateVmAsync(Blank, default);
        Assert.True(api.Posts.TryDequeue(out var diskOnly));
        Assert.Equal("order=scsi0", diskOnly["boot"]);
        Assert.False(diskOnly.ContainsKey("ide2"));
        Assert.False(diskOnly.ContainsKey("net0"));
        Assert.False(diskOnly.ContainsKey("start"));
        Assert.False(diskOnly.ContainsKey("agent"));

        await source.CreateVmAsync(Blank with { Id = 113, Os = VmGuestOs.Windows11, DiskGiB = 64,
            MemoryMiB = 4096, Bridge = "vmbr1", Iso = "local:iso/win.iso" }, default);
        var win = Assert.Single(api.Posts);
        Assert.Equal("fast-ssd:64", win["sata0"]);
        Assert.Equal("win11", win["ostype"]);
        Assert.Equal("ovmf", win["bios"]);
        Assert.Equal("q35", win["machine"]);
        Assert.Equal("fast-ssd:1,efitype=4m,pre-enrolled-keys=1", win["efidisk0"]);
        Assert.Equal("fast-ssd:1,version=v2.0", win["tpmstate0"]);
        Assert.Equal("order=sata0;ide2", win["boot"]);
        Assert.Equal("e1000,bridge=vmbr1", win["net0"]);
        Assert.False(win.ContainsKey("scsi0"));
    }

    [Fact]
    public async Task Invalid_input_occupied_template_id_and_access_errors_never_trigger_a_second_request()
    {
        var api = new Api();
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        await Assert.ThrowsAsync<ProxmoxException>(() => source.CreateVmAsync(Blank with { Storage = "bad,s" }, default));
        Assert.Empty(api.Checked);
        var reserved = await Assert.ThrowsAsync<ProxmoxException>(() => source.CreateVmAsync(Blank with { Id = 9000 }, default));
        Assert.Contains("9000", reserved.Message);
        Assert.Empty(api.Posts);
        api.Create = () => Results.StatusCode(403);
        var denied = await Assert.ThrowsAsync<ProxmoxException>(() => source.CreateVmAsync(Blank, default));
        Assert.Contains("Недостаточно прав", denied.Message);
        Assert.Single(api.Posts);
        Assert.Equal(0, api.Reads);
    }

    [Fact]
    public async Task Worker_errors_missing_task_and_lost_response_are_not_success_or_grounds_for_an_automatic_retry()
    {
        var api = new Api { Status = () => Done("no free space") };
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        var failed = await Assert.ThrowsAsync<ProxmoxException>(() => source.CreateVmAsync(Blank, default));
        Assert.Contains("no free space", failed.Message);
        Assert.Single(api.Posts);

        api.Status = () => Results.StatusCode(403);
        var lost = await Assert.ThrowsAsync<GuestTaskUncertainException>(() => source.CreateVmAsync(Blank, default));
        Assert.Contains("112", lost.Message);
        Assert.Contains("pve", lost.Message);
        api.Create = () => Results.Json(new { data = (string?)null });
        await Assert.ThrowsAsync<GuestTaskUncertainException>(() => source.CreateVmAsync(Blank, default));
        api.Create = () => Results.StatusCode(504);
        await Assert.ThrowsAsync<GuestTaskUncertainException>(() => source.CreateVmAsync(Blank, default));
        Assert.Equal(4, api.Posts.Count);
        Assert.Equal(2, api.Reads);
    }

    [Fact]
    public async Task Cancelling_after_the_task_started_only_stops_waiting()
    {
        var firstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Api
        {
            Status = () =>
            {
                firstPoll.TrySetResult();
                return Results.Json(new { data = new { status = "running" } });
            }
        };
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        using var cancel = new CancellationTokenSource();
        var creation = source.CreateVmAsync(Blank, cancel.Token);
        await firstPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAsync<GuestTaskUncertainException>(() => creation);
        Assert.Single(api.Posts);
        Assert.Equal(3, server.Requests.Count);
    }
}
