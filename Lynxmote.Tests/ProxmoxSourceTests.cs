using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Lynxmote.Core;

namespace Lynxmote.Tests;

/// <summary>HTTPS server with a self-signed cert that answers like the Proxmox VE API.</summary>
sealed class FakeProxmox : IAsyncDisposable
{
    public const string TokenId = "root@pam!monitor";
    public const string Secret = "11111111-2222-3333-4444-555555555555";

    // Trimmed from a real /cluster/resources answer: a template and a storage entry must be skipped.
    const string Resources = """
        {"data":[
          {"id":"node/pve","type":"node","node":"pve","status":"online","cpu":0.12,"maxcpu":8,"mem":4294967296,"maxmem":17179869184,"disk":10737418240,"maxdisk":107374182400,"uptime":3600,"level":""},
          {"id":"qemu/100","type":"qemu","vmid":100,"name":"web","node":"pve","status":"running","cpu":0.5,"maxcpu":2,"mem":1073741824,"maxmem":2147483648,"disk":0,"maxdisk":34359738368,"netin":1000,"netout":500,"uptime":120,"template":0},
          {"id":"qemu/9000","type":"qemu","vmid":9000,"name":"tpl","node":"pve","status":"stopped","cpu":0,"mem":0,"maxmem":2147483648,"disk":0,"maxdisk":34359738368,"uptime":0,"template":1},
          {"id":"lxc/101","type":"lxc","vmid":101,"name":"dns","node":"pve","status":"stopped","cpu":0,"mem":0,"maxmem":536870912,"disk":0,"maxdisk":8589934592,"uptime":0},
          {"id":"storage/pve/local","type":"storage","node":"pve","storage":"local","status":"available"}
        ]}
        """;

    // What a token with "Privilege Separation" and no permissions gets: the node without stats, no guests.
    const string ResourcesWithoutRights = """
        {"data":[{"id":"node/pve","type":"node","node":"pve","status":"online","level":""}]}
        """;

    readonly WebApplication _app;
    public X509Certificate2 Cert { get; }
    public string Url { get; }
    /// <summary>POSTs the server got, as "node/type/vmid/action[?snapname]".</summary>
    public IReadOnlyList<string> Received { get; }
    public ConcurrentQueue<string> Requests { get; private init; } = new();

    FakeProxmox(WebApplication app, X509Certificate2 cert, string url, List<string> received) =>
        (_app, Cert, Url, Received) = (app, cert, url, received);

    // Trimmed from a real get-fsinfo: /boot/efi and a bind mount of sda1 that must count once.
    const string FsInfo = """
        {"data":{"result":[
          {"name":"sda1","mountpoint":"/","type":"ext4","total-bytes":20000000000,"used-bytes":5000000000},
          {"name":"sda1","mountpoint":"/var/lib/docker","type":"ext4","total-bytes":20000000000,"used-bytes":5000000000},
          {"name":"sda15","mountpoint":"/boot/efi","type":"vfat","total-bytes":100000000,"used-bytes":10000000},
          {"name":"sr0","mountpoint":"/media/cdrom","type":"iso9660"}
        ]}}
        """;

    /// <param name="agent">Whether VM 100 runs qemu-guest-agent; without it Proxmox answers 500.</param>
    public static async Task<FakeProxmox> StartAsync(bool rights = true, bool agent = true, string ostype = "l26",
        string ipconfig = "ip=dhcp", bool allowConfig = true, Action<WebApplication>? extraRoutes = null,
        Func<string>? resourceJson = null)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=pve", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var ephemeral = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        var cert = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null); // SChannel needs a persisted key

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert)));
        var app = builder.Build();
        var posts = new List<string>();
        var requests = new ConcurrentQueue<string>();

        app.Use(async (ctx, next) =>
        {
            requests.Enqueue(ctx.Request.Path.ToString());
            if (ctx.Request.Headers.Authorization != $"PVEAPIToken={TokenId}={Secret}")
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            await next();
        });
        app.MapGet("/api2/json/cluster/resources", () =>
            Results.Text(resourceJson?.Invoke() ?? (rights ? Resources : ResourcesWithoutRights), "application/json"));
        app.MapGet("/api2/json/nodes/pve/qemu/100/agent/get-fsinfo", () => agent
            ? Results.Text(FsInfo, "application/json")
            : Results.Problem("No QEMU guest agent configured", statusCode: 500));
        app.MapGet("/api2/json/nodes/pve/qemu/100/config", () => allowConfig
            ? Results.Json(new { data = new { ostype, net0 = "virtio=BC:24:11:AA:BB:CC,bridge=vmbr0", ipconfig0 = ipconfig } })
            : Results.StatusCode(403));
        app.MapGet("/api2/json/nodes/pve/qemu/100/agent/network-get-interfaces", () => agent
            ? Results.Text(
                """{"data":{"result":[{"name":"lo","ip-addresses":[{"ip-address":"127.0.0.1","ip-address-type":"ipv4"}]},{"name":"ens18","ip-addresses":[{"ip-address":"10.0.0.20","ip-address-type":"ipv4","prefix":24},{"ip-address":"fe80::1","ip-address-type":"ipv6"}]}]}}""", "application/json")
            : Results.Problem("No QEMU guest agent configured", statusCode: 500));
        app.MapGet("/api2/json/cluster/status", () => Results.Text(
            """{"data":[{"type":"cluster","name":"lab"},{"type":"node","name":"pve","ip":"10.0.0.5","online":1}]}""", "application/json"));
        app.MapGet("/api2/json/nodes/pve/lxc/101/interfaces", () => Results.Text(
            """{"data":[{"name":"lo","inet":"127.0.0.1/8"},{"name":"eth0","inet":"10.0.0.21/24","hwaddr":"bc:24:11:00:00:01"}]}""", "application/json"));
        app.MapPost("/api2/json/nodes/{node}/{type}/{vmid}/{**action}", async (HttpContext ctx, string node, string type, string vmid, string action) =>
        {
            var form = ctx.Request.HasFormContentType ? await ctx.Request.ReadFormAsync() : null;
            posts.Add($"{node}/{type}/{vmid}/{action}{(form?["snapname"] is { Count: > 0 } s ? "?" + s : "")}");
            return Results.Json(new { data = "UPID:pve:00001234:task" });
        });

        extraRoutes?.Invoke(app);
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new FakeProxmox(app, cert, url, posts) { Requests = requests };
    }

    public ServerConfig Config(bool pinned) => new()
    {
        Name = "fake", Url = Url, TokenId = TokenId,
        PinnedCert = pinned ? Cert.GetCertHashString(HashAlgorithmName.SHA256) : null,
    };

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        Cert.Dispose();
    }
}

public class ProxmoxSourceTests
{
    [Fact]
    public async Task Unknown_self_signed_cert_is_reported_with_its_fingerprint()
    {
        await using var pve = await FakeProxmox.StartAsync();
        var result = await ProxmoxSource.TestAsync(pve.Config(pinned: false), FakeProxmox.Secret);
        Assert.False(result.Ok);
        Assert.Equal(pve.Cert.GetCertHashString(HashAlgorithmName.SHA256), result.UntrustedCert);
    }

    [Fact]
    public async Task Pinned_cert_and_valid_token_connect()
    {
        await using var pve = await FakeProxmox.StartAsync();
        Assert.True((await ProxmoxSource.TestAsync(pve.Config(pinned: true), FakeProxmox.Secret)).Ok);
    }

    [Fact]
    public async Task Wrong_token_is_explained()
    {
        await using var pve = await FakeProxmox.StartAsync();
        var result = await ProxmoxSource.TestAsync(pve.Config(pinned: true), "wrong");
        Assert.Equal("Неверный токен", result.Message);
    }

    [Fact]
    public async Task Token_without_rights_is_explained()
    {
        await using var pve = await FakeProxmox.StartAsync(rights: false);
        var result = await ProxmoxSource.TestAsync(pve.Config(pinned: true), FakeProxmox.Secret);
        Assert.False(result.Ok);
        Assert.Contains("PVEAuditor", result.Message);

        using var source = new ProxmoxSource(pve.Config(pinned: true), FakeProxmox.Secret);
        await source.FetchAsync(default);
        Assert.Contains("PVEAuditor", source.Problem);
    }

    [Fact]
    public async Task Log_keeps_server_answers_but_never_the_secret()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pm-log-{Guid.NewGuid():N}.log");
        Log.Start(path);
        try
        {
            await using var pve = await FakeProxmox.StartAsync(rights: false);
            await ProxmoxSource.TestAsync(pve.Config(pinned: true), FakeProxmox.Secret);
            using var source = new ProxmoxSource(pve.Config(pinned: true), FakeProxmox.Secret);
            await source.FetchAsync(default);
            await source.FetchAsync(default); // unchanged answer: not logged twice

            var log = File.ReadAllText(path);
            Assert.Contains("\"node/pve\"", log);
            Assert.Contains("нужен вход: no SSH login saved yet", log);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(log, "cluster/resources changed"));
            Assert.DoesNotContain(FakeProxmox.Secret, log);
        }
        finally
        {
            Log.FilePath = null;
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Vm_disk_comes_from_the_guest_agent()
    {
        await using var pve = await FakeProxmox.StartAsync();
        using var source = new ProxmoxSource(pve.Config(pinned: true), FakeProxmox.Secret);
        var vm = await PollUntil(source, "qemu/100", s => s.DiskTotal > 0);
        Assert.Equal(20_100_000_000, vm.DiskTotal);
        Assert.Equal(5_010_000_000, vm.DiskUsed);
        Assert.Null(vm.Note);
    }

    [Fact]
    public async Task Vm_without_guest_agent_has_unknown_disk_not_zero()
    {
        await using var pve = await FakeProxmox.StartAsync(agent: false);
        using var source = new ProxmoxSource(pve.Config(pinned: true), FakeProxmox.Secret);
        var vm = await PollUntil(source, "qemu/100", s => s.NeedsLogin);
        Assert.Equal(0, vm.DiskTotal); // Proxmox says disk 0 of 32 GB, which would read as an empty disk
        Assert.Equal("нужен вход", vm.Note); // no agent: the disk can still come over SSH once a login is saved
    }

    [Fact]
    public async Task Windows_vm_without_guest_agent_is_not_asked_for_an_ssh_login()
    {
        await using var pve = await FakeProxmox.StartAsync(agent: false, ostype: "win11");
        using var source = new ProxmoxSource(pve.Config(pinned: true), FakeProxmox.Secret);
        var vm = await PollUntil(source, "qemu/100", s => s.Note == "Windows · SSH или агент");
        Assert.False(vm.NeedsLogin);
        Assert.Equal("Windows · SSH или агент", vm.Note);
    }

    [Fact]
    public async Task Vm_address_without_agent_is_the_saved_ssh_host()
    {
        await using var pve = await FakeProxmox.StartAsync(agent: false);
        var cfg = pve.Config(pinned: true);
        cfg.GuestLogins["qemu/100"] = new("10.0.0.77", "root", null);
        using var source = new ProxmoxSource(cfg, FakeProxmox.Secret);
        Assert.Equal("10.0.0.77", await source.AddressAsync("qemu/100", "pve", default));
    }

    [Fact]
    public void Mac_addresses_are_read_from_the_vm_config()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(
            """{"ostype":"l26","net0":"virtio=BC:24:11:AA:BB:CC,bridge=vmbr0,firewall=1","net1":"e1000=de:ad:be:ef:00:01,bridge=vmbr1","name":"network-test"}""");
        Assert.Equal(["bc:24:11:aa:bb:cc", "de:ad:be:ef:00:01"], ProxmoxSource.MacsOf(doc.RootElement));
    }

    /// <summary>The agent is asked in the background, so its answer shows up on a later poll.</summary>
    static async Task<ResourceSnapshot> PollUntil(ProxmoxSource source, string id, Func<ResourceSnapshot, bool> done)
    {
        for (var i = 0; ; i++)
        {
            var snap = (await source.FetchAsync(default)).Single(s => s.Id == id);
            if (done(snap) || i == 50) return snap;
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task Real_nodes_without_ssh_say_why_temperature_is_missing()
    {
        await using var pve = await FakeProxmox.StartAsync();
        using var source = new ProxmoxSource(pve.Config(pinned: true), FakeProxmox.Secret);
        var node = (await source.FetchAsync(default))[0];
        Assert.Null(source.Problem);
        Assert.Null(node.TempC);
        Assert.Equal("нужен вход", node.Note);
        Assert.True(node.NeedsLogin);
    }

    [Fact]
    public async Task Resources_are_parsed_and_templates_skipped()
    {
        await using var pve = await FakeProxmox.StartAsync();
        using var source = new ProxmoxSource(pve.Config(pinned: true), FakeProxmox.Secret);
        var list = await source.FetchAsync(default);

        Assert.Equal(["node/pve", "qemu/100", "lxc/101"], list.Select(r => r.Id));
        var vm = list[1];
        Assert.Equal("100 · web", vm.Name);
        Assert.True(vm.Running);
        Assert.Equal(0.5, vm.Cpu);
        Assert.Equal(ResourceKind.Container, list[2].Kind);
        Assert.False(list[2].Running);
    }

    [Fact]
    public async Task Addresses_come_from_cluster_status_lxc_interfaces_and_guest_agent()
    {
        await using var pve = await FakeProxmox.StartAsync();
        using var source = new ProxmoxSource(pve.Config(pinned: true), FakeProxmox.Secret);

        Assert.Equal("10.0.0.5", await source.AddressAsync("node/pve", "pve", default));
        Assert.Equal("10.0.0.21", await source.AddressAsync("lxc/101", "pve", default));
        Assert.Equal("10.0.0.20", await source.AddressAsync("qemu/100", "pve", default));
        Assert.Null(await source.AddressAsync("qemu/999", "pve", default)); // no guest agent answer
    }

    [Fact]
    public async Task Actions_post_to_the_right_endpoints()
    {
        await using var pve = await FakeProxmox.StartAsync();
        using var source = new ProxmoxSource(pve.Config(pinned: true), FakeProxmox.Secret);
        await source.FetchAsync(default); // learns which node each guest lives on

        await source.ApplyAsync("qemu/100", PowerAction.Stop, default);
        await source.ApplyAsync("lxc/101", PowerAction.Start, default);
        await source.ApplyAsync("qemu/100", PowerAction.Snapshot, default);

        Assert.Equal("pve/qemu/100/status/stop", pve.Received[0]);
        Assert.Equal("pve/lxc/101/status/start", pve.Received[1]);
        Assert.StartsWith("pve/qemu/100/snapshot?pm", pve.Received[2]);
    }
}
