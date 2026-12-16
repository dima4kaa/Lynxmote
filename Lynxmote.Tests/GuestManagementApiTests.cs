using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Headless;
using Lynxmote.App;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Lynxmote.Core;
using static Lynxmote.Tests.GuestManagementWindowTests;
using static Lynxmote.Tests.VmCreationWindowTests;

namespace Lynxmote.Tests;

public class GuestManagementApiTests
{
    const string Template = "local:vztmpl/debian-13-standard_13.0-1_amd64.tar.zst";
    const string Job = "UPID:pve:00004D68:002EB57A:654321AF:task:120:root@pam!monitor:";
    static GuestTarget Vm => new("pve", ResourceKind.Vm, 120);
    static GuestTarget Lxc => new("pve", ResourceKind.Container, 121);
    static ContainerCreateRequest Request => new("pve", 122, "web-dev", 2, 1024, 512, 16, "fast",
        Template, "vmbr0", 22, "192.168.10.8/24", "192.168.10.1", true, "Demo-Test+Only&123");

    sealed record Write(string Method, string Path, string Query, IFormCollection? Form);

    sealed class Api
    {
        public ConcurrentQueue<Write> Writes { get; } = new();
        public bool Running, Protected, IsTemplate, Busy, MissingTemplates;
        public string Digest = "abc123";
        public string Result = "OK";
        public string ContainerNetwork = "name=eth0,bridge=vmbr0,ip=dhcp,ip6=auto,hwaddr=BC:24:11:01:02:05,type=veth";
        public int StatusReads;
        public Func<IResult>? Reject;

        public void Map(WebApplication app)
        {
            const string root = "/api2/json/nodes/pve";
            app.MapGet("/api2/json/cluster/nextid", (HttpContext ctx) => Results.Json(new
            {
                data = ctx.Request.Query["vmid"].FirstOrDefault() ?? "122"
            }));
            app.MapGet(root + "/storage", () => Results.Text("""
                {"data":[{"storage":"fast","active":1,"enabled":1,"content":"rootdir,images","avail":34359738368},
                         {"storage":"vm-store","active":1,"content":"vm-vol"},
                         {"storage":"state-only","active":1,"content":"vm-state"},
                         {"storage":"ct-store","active":1,"content":"ct-vol"},
                         {"storage":"offline","active":0,"content":"rootdir,vztmpl"},
                         {"storage":"local","active":1,"content":"vztmpl,iso"}]}
                """, "application/json"));
            app.MapGet(root + "/network", () => Results.Json(new { data = new[] { new { iface = "vmbr0" }, new { iface = "vmbr1" } } }));
            app.MapGet(root + "/storage/local/content", (HttpContext ctx) =>
                ctx.Request.Query["content"] != "vztmpl" ? Results.BadRequest() : MissingTemplates
                    ? Results.Json(new { data = Array.Empty<object>() })
                    : Results.Json(new { data = new[] { new { volid = Template }, new { volid = "foreign:vztmpl/os.tar.zst" },
                        new { volid = "local:iso/extras.iso" }, new { volid = "local:vztmpl/../test.tar.zst" } } }));
            app.MapGet(root + "/{kind}/{id:int}/config", (string kind, int id) =>
            {
                var values = new Dictionary<string, object>
                {
                    ["digest"] = Digest, ["protection"] = Protected ? 1 : 0, ["template"] = IsTemplate || id == 9000 ? 1 : 0,
                    ["onboot"] = 1, ["description"] = "untouched",
                };
                if (Busy) values["lock"] = "backup";
                if (kind == "qemu")
                {
                    values["name"] = "vm-test";
                    values["memory"] = "current=4096,max=8192";
                    values["cores"] = 4;
                    values["sockets"] = 2;
                    values["net0"] = "virtio=BC:24:11:01:02:03,bridge=vmbr0,firewall=1,queues=4,tag=7";
                    values["net1"] = "e1000=BC:24:11:01:02:04,bridge=vmbr0,rate=24";
                    values["scsi0"] = "fast:vm-120-disk-0,discard=on,size=32G,ssd=1";
                    values["sata1"] = "fast:vm-120-disk-1,size=1536M";
                    values["ide0"] = "local:iso/test.iso,media=cdrom,size=1024M";
                    values["ide2"] = "fast:vm-120-cloudinit,size=4M";
                    values["scsi2"] = "/dev/device,size=512G";
                    values["efidisk0"] = "fast:vm-120-efi,size=4M";
                }
                else
                {
                    values["hostname"] = "container";
                    values["memory"] = 1024;
                    values["swap"] = 256;
                    values["rootfs"] = "fast:subvol-121-disk-0,size=8G";
                    values["mp0"] = "/share,mp=/data,size=100G";
                    values["net0"] = ContainerNetwork;
                }
                return Results.Json(new { data = values });
            });
            app.MapGet(root + "/{kind}/{id:int}/status/current", () =>
                Results.Json(new { data = new { status = Running ? "running" : "stopped" } }));
            app.MapGet(root + "/{kind}/{id:int}/snapshot", () => Results.Text("""
                {"data":[{"name":"current"},{"name":"partial","snapstate":"prepare"},{"name":"before","snaptime":123}]}
                """, "application/json"));
            app.MapGet(root + "/tasks/{upid}/status", (string upid) =>
            {
                if (upid != Job) return Results.BadRequest();
                Interlocked.Increment(ref StatusReads);
                return Results.Json(new { data = new { status = "stopped", exitstatus = Result } });
            });
            async Task Save(HttpContext context)
            {
                var req = context.Request;
                var form = req.HasFormContentType ? await req.ReadFormAsync() : null;
                Writes.Enqueue(new(req.Method, req.Path.ToString(), req.QueryString.ToString(), form));
                var result = Reject?.Invoke() ?? Results.Json(new { data = req.Path.Value!.EndsWith("/config") ? null : Job });
                await result.ExecuteAsync(context);
            }
            app.MapPost(root + "/lxc", Save);
            app.MapPost(root + "/{kind}/{id:int}/clone", Save);
            app.MapPut(root + "/{kind}/{id:int}/config", Save);
            app.MapPut(root + "/{kind}/{id:int}/resize", Save);
            app.MapDelete(root + "/{kind}/{id:int}", Save);
        }
    }

    [Fact]
    public async Task Real_source_form_submits_once_and_keeps_secret_out_of_the_journal_even_when_server_echoes_it()
    {
        var api = new Api();
        const string password = "Local demo%+&only";
        var encoded = Uri.EscapeDataString(password);
        api.Reject = () => Results.Json(new { message = "invalid " + encoded + " or " + password }, statusCode: 400);
        const string node = """{"id":"node/pve","node":"pve","type":"node","status":"online","maxcpu":4}""";
        const string container = """{"id":"lxc/122","node":"pve","type":"lxc","vmid":122,"name":"ct-122","status":"stopped"}""";
        string Resources() => "{\"data\":[" + node + (api.StatusReads > 0 ? "," + container : "") + "]}";
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map, resourceJson: Resources);
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            using var vm = new MainViewModel(AppSettings.OfflineDemo());
            vm.Sources.Clear();
            var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
            vm.Sources.Add(new SourceState(source, _ => new()));
            var main = new MainWindow { DataContext = vm, WindowState = WindowState.Normal };
            main.Show();
            try
            {
                await Until(() => vm.Nodes.Count == 1);
                Click(main, "CreateLxcItem");
                var dialog = main.OwnedWindows.OfType<CreateVmWindow>().Single();
                var submit = dialog.FindControl<Button>("SubmitButton")!;
                await Until(() => submit.IsEnabled);
                Assert.True(dialog.FindControl<StackPanel>("AccessPanel")!.IsVisible);
                var secret = dialog.FindControl<TextBox>("PasswordBox")!;
                Assert.NotEqual('\0', secret.PasswordChar);
                Click(dialog, "SubmitButton");
                Assert.Empty(api.Writes);
                Assert.Contains("root", dialog.FindControl<SelectableTextBlock>("ErrorText")!.Text);
                secret.Text = password;
                Click(dialog, "SubmitButton");
                Click(dialog, "SubmitButton");
                await Until(() => submit.IsEnabled);
                Assert.Single(api.Writes);
                var failure = Assert.Single(vm.Events, e => e.Severity == Severity.Warning);
                Assert.DoesNotContain(password, failure.Message);
                Assert.DoesNotContain(encoded, failure.Message);
                Assert.Contains("***", failure.Message);
                api.Reject = null;
                Click(dialog, "SubmitButton");
                await Until(() => vm.Selected?.LocalId == "lxc/122");
                Assert.True(string.IsNullOrEmpty(secret.Text));
                Assert.Equal(2, api.Writes.Count);
                Assert.Equal("name=eth0,bridge=vmbr0,ip=dhcp", api.Writes.Last().Form!["net0"]);
                Assert.Single(vm.Events, e => e.Id == vm.Selected!.Key && e.Severity == Severity.Info);
            }
            finally { main.Close(); }
            return true;
        }, default);
    }

    [Fact]
    public async Task Redirect_does_not_forward_or_replay_a_container_creation_request()
    {
        const string other = "/api2/json/nodes/pve/lxc/121/clone";
        var api = new Api { Reject = () => Results.Redirect(other, preserveMethod: true) };
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        var error = await Assert.ThrowsAsync<ProxmoxException>(() => source.CreateContainerAsync(Request, default));
        Assert.Contains("307", error.Message);
        Assert.DoesNotContain(other, server.Requests);
        Assert.Single(api.Writes);
    }

    [Fact]
    public async Task Memory_only_edit_excludes_untouched_networks_and_bridge_change_preserves_manual_addressing()
    {
        var api = new Api { ContainerNetwork = "name=eth0,bridge=vmbr0,ip=manual,gw=10.0.0.1,ip6=auto,firewall=1" };
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            using var vm = new MainViewModel(AppSettings.OfflineDemo());
            vm.Sources.Clear();
            var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
            vm.Sources.Add(new SourceState(source, _ => new()));
            var main = new MainWindow { DataContext = vm, WindowState = WindowState.Normal };
            main.Show();
            try
            {
                await Until(() => vm.Rows.Any(r => r.LocalId == "lxc/101"));
                main.FindControl<DataGrid>("ResourceGrid")!.SelectedItem = vm.Rows.Single(r => r.LocalId == "lxc/101");
                var edit = OpenAction(main, "EditItem");
                await Until(() => edit.FindControl<Button>("SubmitButton")!.IsEnabled);
                edit.FindControl<TextBox>("MemoryBox")!.Text = "2048";
                Click(edit, "SubmitButton");
                await Until(() => !edit.IsVisible);
                var form = Assert.Single(api.Writes).Form!;
                Assert.Equal(["digest", "memory"], form.Keys.Order());
                Assert.Equal("2048", form["memory"]);

                edit = OpenAction(main, "EditItem");
                await Until(() => edit.FindControl<Button>("SubmitButton")!.IsEnabled);
                edit.FindControl<ComboBox>("BridgeBox")!.SelectedItem = "vmbr1";
                Click(edit, "SubmitButton");
                await Until(() => !edit.IsVisible);
                Assert.Equal(2, api.Writes.Count);
                Assert.Equal(api.ContainerNetwork.Replace("vmbr0", "vmbr1"), api.Writes.Last().Form!["net0"]);
            }
            finally { main.Close(); }
            return true;
        }, default);
    }

    [Fact]
    public async Task Container_creation_uses_only_node_templates_and_posts_unprivileged_rootfs_and_network()
    {
        var api = new Api();
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        var options = await source.GetContainerOptionsAsync("pve", default);
        Assert.Equal(["ct-store", "fast"], options.Disks.Select(d => d.Id));
        Assert.Equal(Template, Assert.Single(options.Templates));
        Assert.Empty(options.Isos);
        Assert.DoesNotContain(server.Requests, path => path.Contains("offline"));
        await source.CreateContainerAsync(Request, default);
        var write = Assert.Single(api.Writes);
        Assert.Equal("/api2/json/nodes/pve/lxc", write.Path);
        Assert.Equal("POST", write.Method);
        var form = write.Form!;
        Assert.Equal("122", form["vmid"]);
        Assert.Equal("web-dev", form["hostname"]);
        Assert.Equal("2", form["cores"]);
        Assert.Equal("1024", form["memory"]);
        Assert.Equal("512", form["swap"]);
        Assert.Equal("1", form["unprivileged"]);
        Assert.Equal("fast:16", form["rootfs"]);
        Assert.Equal(Template, form["ostemplate"]);
        Assert.Equal("name=eth0,bridge=vmbr0,ip=192.168.10.8/24,gw=192.168.10.1,tag=22", form["net0"]);
        Assert.Equal("1", form["start"]);
        Assert.Equal(Request.Password, form["password"]);
        Assert.Equal(1, api.StatusReads);
        Assert.DoesNotContain(Request.Password!, Request.ToString());
        api.MissingTemplates = true;
        await Assert.ThrowsAsync<ProxmoxException>(() => source.GetContainerOptionsAsync("pve", default));
    }

    [Fact]
    public async Task Password_is_optional_for_a_public_key_and_never_appears_in_a_server_error()
    {
        var api = new Api();
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        const string key = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIARQciup2Q4XcfIFzr1xly3nJ1FCZ6EPvTlh/VCXQrtp test@demo";
        await source.CreateContainerAsync(Request with
        {
            Password = null, PublicKey = key, Bridge = null, Vlan = null, IPv4 = null, Gateway = null, Start = false,
        }, default);
        var form = Assert.Single(api.Writes).Form!;
        Assert.Equal(key, form["ssh-public-keys"]);
        Assert.False(form.ContainsKey("password"));
        Assert.False(form.ContainsKey("net0"));
        Assert.False(form.ContainsKey("start"));
        api.Reject = () => Results.Json(new { errors = new { password = "invalid " + Request.Password } }, statusCode: 400);
        var ex = await Assert.ThrowsAsync<ProxmoxException>(() => source.CreateContainerAsync(Request, default));
        Assert.DoesNotContain(Request.Password!, ex.ToString());
    }

    [Fact]
    public async Task Invalid_container_requests_do_not_contact_the_server()
    {
        var api = new Api();
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        ContainerCreateRequest[] bad =
        [
            Request with { Password = null }, Request with { Password = "abc" }, Request with { Password = null, PublicKey = "private material" },
            Request with { IPv4 = "192.168.10.8" }, Request with { IPv4 = "anything" }, Request with { IPv4 = "192.168.1.1/33" },
            Request with { IPv4 = "dhcp", Gateway = "123.4.5.6" }, Request with { Gateway = "123.4.5.666" },
            Request with { Vlan = 4095 }, Request with { SwapMiB = -1 }, Request with { Storage = "bad:5" },
            Request with { Template = "local:vztmpl/../invalid.tar.gz" }, Request with { Template = "local:iso/custom.iso" },
            Request with { Bridge = "br0,tag=99" }, Request with { Node = "../../x" },
        ];
        foreach (var request in bad)
            await Assert.ThrowsAsync<ProxmoxException>(() => source.CreateContainerAsync(request, default));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Vm_update_keeps_existing_network_flags_and_writes_only_changed_fields_with_digest()
    {
        var api = new Api();
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        var cfg = await source.GetGuestConfigAsync(Vm, default);
        Assert.Equal(4096, cfg.MemoryMiB);
        Assert.Equal(2, cfg.Networks.Count);
        Assert.Equal(2, cfg.Disks.Count);
        Assert.Equal("sata1", cfg.Disks[0].Key);
        Assert.Equal(1.5m, cfg.Disks[0].SizeGiB);
        var update = new GuestUpdate(cfg, "updated", 6, 6144, 0, true,
            [new("net0", "vmbr1", null), new("net1", "vmbr0", 25)]);
        await source.UpdateGuestAsync(update, default);
        var write = Assert.Single(api.Writes);
        Assert.Equal("PUT", write.Method);
        Assert.Equal("/api2/json/nodes/pve/qemu/120/config", write.Path);
        var form = write.Form!;
        Assert.Equal(6, form.Count);
        Assert.Equal("abc123", form["digest"]);
        Assert.Equal("updated", form["name"]);
        Assert.Equal("6", form["cores"]);
        Assert.Equal("current=6144,max=8192", form["memory"]);
        Assert.Equal("virtio=BC:24:11:01:02:03,bridge=vmbr1,firewall=1,queues=4", form["net0"]);
        Assert.Equal("e1000=BC:24:11:01:02:04,bridge=vmbr0,rate=24,tag=25", form["net1"]);
        Assert.Equal(0, api.StatusReads);
        var unchanged = new GuestUpdate(cfg, cfg.Name, cfg.Cores, cfg.MemoryMiB, 0, true, [new("net0", "vmbr0", 7)]);
        await Assert.ThrowsAsync<ProxmoxException>(() => source.UpdateGuestAsync(unchanged, default));
        await Assert.ThrowsAsync<ProxmoxException>(() => source.UpdateGuestAsync(update with { Networks = [new("other", "vmbr0", 3)] }, default));
        Assert.Single(api.Writes);
    }

    [Fact]
    public async Task Container_update_preserves_unlimited_cores_and_ipv6_when_changing_ipv4()
    {
        var api = new Api();
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        var cfg = await source.GetGuestConfigAsync(Lxc, default);
        Assert.Null(cfg.Cores);
        Assert.Equal("rootfs", Assert.Single(cfg.Disks).Key);
        await source.UpdateGuestAsync(new(cfg, "lab", null, 1024, 0, false,
            [new("net0", "vmbr0", 81, "10.0.0.8/24", "10.0.0.1")]), default);
        var write = Assert.Single(api.Writes);
        Assert.Equal("/api2/json/nodes/pve/lxc/121/config", write.Path);
        var form = write.Form!;
        Assert.Equal("lab", form["hostname"]);
        Assert.False(form.ContainsKey("name"));
        Assert.False(form.ContainsKey("cores"));
        Assert.False(form.ContainsKey("memory"));
        Assert.Equal("0", form["swap"]);
        Assert.Equal("0", form["onboot"]);
        Assert.Equal("name=eth0,bridge=vmbr0,ip=10.0.0.8/24,ip6=auto,hwaddr=BC:24:11:01:02:05,type=veth,tag=81,gw=10.0.0.1", form["net0"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resizing_sets_an_absolute_larger_size_for_only_the_selected_virtual_disk(bool lxc)
    {
        var api = new Api();
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        var target = lxc ? Lxc : Vm;
        var cfg = await source.GetGuestConfigAsync(target, default);
        var disk = lxc ? "rootfs" : "scsi0";
        await Assert.ThrowsAsync<ProxmoxException>(() => source.ResizeDiskAsync(new(cfg, disk, 4), default));
        await Assert.ThrowsAsync<ProxmoxException>(() => source.ResizeDiskAsync(new(cfg, "ide0", 124), default));
        await source.ResizeDiskAsync(new(cfg, disk, 50), default);
        var write = Assert.Single(api.Writes);
        Assert.Equal("PUT", write.Method);
        Assert.Equal($"/api2/json/nodes/pve/{target.LocalId}/resize", write.Path);
        Assert.Equal("50G", write.Form!["size"]);
        Assert.Equal(disk, write.Form["disk"]);
        Assert.Equal(cfg.Digest, write.Form["digest"]);
        Assert.Equal(1, api.StatusReads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Full_clone_uses_appropriate_name_and_requires_a_snapshot_for_live_lxc(bool lxc)
    {
        var api = new Api { Running = true };
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        var target = lxc ? Lxc : Vm;
        var cfg = await source.GetGuestConfigAsync(target, default);
        var options = await source.GetCloneOptionsAsync(target, default);
        Assert.Equal("before", Assert.Single(options.Snapshots));
        Assert.Contains(options.Disks, d => d.Id == (lxc ? "ct-store" : "vm-store"));
        Assert.DoesNotContain(options.Disks, d => d.Id == (lxc ? "vm-store" : "ct-store"));
        Assert.DoesNotContain(options.Disks, d => d.Id == "state-only");
        var request = new GuestClone(cfg, options.NextId, "stage-copy", false, "fast");
        await Assert.ThrowsAsync<ProxmoxException>(() => source.CloneGuestAsync(request with { Linked = true, Storage = null }, default));
        if (lxc)
        {
            await Assert.ThrowsAsync<ProxmoxException>(() => source.CloneGuestAsync(request, default));
            request = request with { Snapshot = "before" };
        }
        await source.CloneGuestAsync(request, default);
        var write = Assert.Single(api.Writes);
        Assert.Equal("POST", write.Method);
        Assert.Equal($"/api2/json/nodes/pve/{target.LocalId}/clone", write.Path);
        var form = write.Form!;
        Assert.Equal("1", form["full"]);
        Assert.Equal("122", form["newid"]);
        Assert.Equal("fast", form["storage"]);
        Assert.Equal("stage-copy", form[lxc ? "hostname" : "name"]);
        Assert.Equal(lxc, form.ContainsKey("snapname"));
        if (lxc) Assert.Equal("before", form["snapname"]);
        Assert.False(form.ContainsKey("start"));
        Assert.Equal(1, api.StatusReads);
    }

    [Fact]
    public async Task Templates_are_discovered_separately_and_linked_copies_are_created_on_the_original_storage()
    {
        var api = new Api();
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        using var source = new ProxmoxSource(server.Config(true), FakeProxmox.Secret);
        var rows = await source.FetchAsync(default);
        var template = Assert.Single(source.Templates);
        Assert.Equal("tpl", template.Name);
        Assert.Equal("qemu/9000", template.Target.LocalId);
        Assert.DoesNotContain(rows, r => r.Id == template.Target.LocalId);
        var cfg = await source.GetGuestConfigAsync(template.Target, default);
        var request = new GuestClone(cfg, 122, "test-linked", Linked: true);
        await Assert.ThrowsAsync<ProxmoxException>(() => source.CloneGuestAsync(request with { Storage = "fast" }, default));
        await source.CloneGuestAsync(request, default);
        var form = Assert.Single(api.Writes).Form!;
        Assert.Equal("0", form["full"]);
        Assert.False(form.ContainsKey("storage"));
        Assert.False(form.ContainsKey("snapname"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_rechecks_identity_power_protection_and_lock_and_never_uses_force_or_purge(bool lxc)
    {
        var api = new Api();
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        var config = server.Config(true);
        var target = lxc ? Lxc : Vm;
        config.GuestLogins[target.LocalId] = new GuestLogin("example.invalid", "guest", null);
        using var source = new ProxmoxSource(config, FakeProxmox.Secret);
        var guest = await source.GetGuestConfigAsync(target, default);
        var id = target.Id.ToString();
        await Assert.ThrowsAsync<ProxmoxException>(() => source.DeleteGuestAsync(guest, " " + id, default));
        api.Running = true;
        await Assert.ThrowsAsync<ProxmoxException>(() => source.DeleteGuestAsync(guest, id, default));
        api.Running = false;
        api.Protected = true;
        await Assert.ThrowsAsync<ProxmoxException>(() => source.DeleteGuestAsync(guest, id, default));
        api.Protected = false;
        api.IsTemplate = true;
        await Assert.ThrowsAsync<ProxmoxException>(() => source.DeleteGuestAsync(guest, id, default));
        api.IsTemplate = false;
        api.Busy = true;
        await Assert.ThrowsAsync<ProxmoxException>(() => source.DeleteGuestAsync(guest, id, default));
        api.Busy = false;
        api.Digest = "new-digest";
        await Assert.ThrowsAsync<ProxmoxException>(() => source.DeleteGuestAsync(guest, id, default));
        Assert.Empty(api.Writes);
        Assert.True(config.GuestLogins.ContainsKey(target.LocalId));

        var fresh = await source.GetGuestConfigAsync(target, default);
        await source.DeleteGuestAsync(fresh, id, default);
        var write = Assert.Single(api.Writes);
        Assert.Equal("DELETE", write.Method);
        Assert.Equal($"/api2/json/nodes/pve/{target.LocalId}", write.Path);
        Assert.Empty(write.Query);
        Assert.Null(write.Form);
        Assert.Equal(1, api.StatusReads);
        Assert.False(config.GuestLogins.ContainsKey(target.LocalId));
    }

    [Fact]
    public async Task An_unsuccessful_delete_keeps_the_saved_login_and_does_not_retry()
    {
        var api = new Api { Result = "unable to delete volume" };
        await using var server = await FakeProxmox.StartAsync(extraRoutes: api.Map);
        var cfg = server.Config(true);
        cfg.GuestLogins[Vm.LocalId] = new GuestLogin("example.invalid", "guest", null);
        using var source = new ProxmoxSource(cfg, FakeProxmox.Secret);
        var guest = await source.GetGuestConfigAsync(Vm, default);
        var failure = await Assert.ThrowsAsync<ProxmoxException>(() => source.DeleteGuestAsync(guest, "120", default));
        Assert.Contains(api.Result, failure.Message);
        Assert.Single(api.Writes);
        Assert.True(cfg.GuestLogins.ContainsKey(Vm.LocalId));
    }
}
