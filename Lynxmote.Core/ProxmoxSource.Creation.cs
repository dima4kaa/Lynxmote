using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Lynxmote.Core;

public sealed partial class ProxmoxSource
{
    public string ApiHost => _http.BaseAddress!.Authority;

    static bool Available(JsonElement item) => Flag(item, "active") &&
        (!item.TryGetProperty("enabled", out _) || Flag(item, "enabled"));

    static string NodePath(string node)
    {
        if (!VmCreateRequest.ValidId(node)) throw new ProxmoxException(L.T("Выберите ноду."));
        return $"nodes/{Uri.EscapeDataString(node)}";
    }

    sealed record StorageInfo(VmStorage Disk, string[] Content)
    {
        public bool AcceptsDisk(bool container) => container
            ? Content.Contains("rootdir") || Content.Contains("ct-vol")
            : Content.Contains("images") || Content.Contains("vm-vol");
    }

    async Task<StorageInfo[]> StorageAsync(string node, CancellationToken ct)
    {
        using var doc = await GetAsync($"{NodePath(node)}/storage?enabled=1", ct);
        return doc.RootElement.GetProperty("data").EnumerateArray()
            .Where(item => Available(item) && VmCreateRequest.ValidId(Str(item, "storage")))
            .Select(item => new StorageInfo(new(Str(item, "storage"), Bytes(item, "avail")),
                Str(item, "content").Split(',', StringSplitOptions.TrimEntries)))
            .OrderBy(item => item.Disk.Id).ToArray();
    }

    public async Task<IReadOnlyList<string>> GetBridgesAsync(string node, CancellationToken ct)
    {
        using var doc = await GetAsync($"{NodePath(node)}/network?type=any_bridge", ct);
        return doc.RootElement.GetProperty("data").EnumerateArray()
            .Select(entry => Str(entry, "iface")).Where(VmCreateRequest.ValidId).Distinct().Order().ToArray();
    }

    public Task<VmOptions> GetVmOptionsAsync(string node, CancellationToken ct) => OptionsAsync(node, false, ct);
    public Task<VmOptions> GetContainerOptionsAsync(string node, CancellationToken ct) => OptionsAsync(node, true, ct);

    async Task<VmOptions> OptionsAsync(string node, bool lxc, CancellationToken ct)
    {
        var path = NodePath(node);
        var stores = await StorageAsync(node, ct);
        var disks = stores.Where(s => s.AcceptsDisk(lxc)).Select(s => s.Disk).ToArray();
        if (disks.Length == 0)
            throw new ProxmoxException(L.T(lxc
                ? "Нет хранилища для LXC. Проверьте тип содержимого Container и права токена."
                : "Нет доступного хранилища для дисков VM. Проверьте тип содержимого Disk image и права токена."));

        var media = lxc ? "vztmpl" : "iso";
        async Task<string[]?> MediaAsync(string store)
        {
            var endpoint = $"{path}/storage/{Uri.EscapeDataString(store)}/content?content={media}";
            try
            {
                using var doc = await GetAsync(endpoint, ct);
                return doc.RootElement.GetProperty("data").EnumerateArray()
                    .Select(entry => Str(entry, "volid"))
                    .Where(id => id.StartsWith(store + ":" + media + "/", StringComparison.Ordinal) &&
                        (lxc ? ContainerCreateRequest.ValidTemplate(id) : VmCreateRequest.ValidIso(id))).ToArray();
            }
            catch (Exception e) when (OptionalListFailed(e, ct))
            {
                Log.Write(Title, $"{endpoint}: {Describe(e)}");
                return null;
            }
        }

        // ISO stores and network devices can have narrower permissions than the disk storage.
        var next = FreeIdAsync(null, ct);
        var network = OptionalBridgesAsync(node, ct);
        var images = Task.WhenAll(stores.Where(s => s.Content.Contains(media)).Select(s => MediaAsync(s.Disk.Id)));
        await Task.WhenAll(next, network, images);
        var warnings = new List<string>();
        if (network.Result is null) warnings.Add(L.T("Не удалось получить список сетевых мостов."));
        if (images.Result.Any(list => list is null)) warnings.Add(L.T(lxc
            ? "Не все хранилища шаблонов доступны." : "Не все хранилища ISO доступны."));
        var files = images.Result.SelectMany(list => list ?? []).Distinct().Order().ToArray();
        if (lxc && files.Length == 0)
            throw new ProxmoxException(L.T("Нет доступных шаблонов LXC. Загрузите шаблон в Proxmox и проверьте доступ к хранилищу."));
        return new(next.Result, disks, lxc ? [] : files, network.Result ?? [],
            warnings.Count == 0 ? null : string.Join(" ", warnings)) { Templates = lxc ? files : [] };
    }

    static bool OptionalListFailed(Exception e, CancellationToken ct) => !ct.IsCancellationRequested &&
        e is ProxmoxException or HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException;

    async Task<IReadOnlyList<string>?> OptionalBridgesAsync(string node, CancellationToken ct)
    {
        try { return await GetBridgesAsync(node, ct); }
        catch (Exception e) when (OptionalListFailed(e, ct))
        {
            Log.Write(Title, $"{node} network: {Describe(e)}");
            return null;
        }
    }

    async Task<int> FreeIdAsync(int? requested, CancellationToken ct)
    {
        var path = requested.HasValue ? $"cluster/nextid?vmid={requested}" : "cluster/nextid";
        using var response = await _http.GetAsync(path, ct);
        await CheckVmResponseAsync(response, ct);
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (!int.TryParse(doc.RootElement.GetProperty("data").ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || id is < 100 or > 999999999)
            throw new ProxmoxException(L.T("Proxmox не вернул свободный VM ID."));
        if (requested is { } value && id != value) throw new ProxmoxException(L.F("VM ID {0} уже занят.", value));
        return id;
    }

    static async Task CheckVmResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.Unauthorized) EnsureOk(response);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new ProxmoxException(L.F("Недостаточно прав: {0}", response.ReasonPhrase) + ". " +
                L.T("Проверьте права токена на выбранную операцию и хранилище."));
        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
                {
                    var detail = string.Join(" · ", errors.EnumerateObject().Select(x => $"{x.Name}: {x.Value}"));
                    if (detail.Length > 0) throw new ProxmoxException(detail);
                }
                if (Str(doc.RootElement, "message") is { Length: > 0 } message) throw new ProxmoxException(message);
            }
        }
        catch (JsonException) { /* A proxy can return a plain-text error page. */ }
        EnsureOk(response);
    }

    static Dictionary<string, string> VmForm(VmCreateRequest vm)
    {
        // SATA + E1000 lets a Windows installer use the disk and NIC without a second driver ISO.
        var linux = vm.Os == VmGuestOs.Linux;
        var disk = linux ? "scsi0" : "sata0";
        var form = new Dictionary<string, string>
        {
            ["vmid"] = vm.Id.ToString(CultureInfo.InvariantCulture),
            ["name"] = vm.Name,
            ["cores"] = vm.Cores.ToString(CultureInfo.InvariantCulture),
            ["memory"] = vm.MemoryMiB.ToString(CultureInfo.InvariantCulture),
            ["ostype"] = vm.Os switch
            {
                VmGuestOs.Linux => "l26", VmGuestOs.Windows11 => "win11",
                VmGuestOs.Windows10 => "win10", _ => "other",
            },
            [disk] = $"{vm.Storage}:{vm.DiskGiB}",
            // Try the empty disk first so reboots after installation don't return to the installer.
            ["boot"] = vm.Iso is null ? $"order={disk}" : $"order={disk};ide2",
        };
        if (linux) form["scsihw"] = "virtio-scsi-single";
        if (vm.Os == VmGuestOs.Windows11)
        {
            form["machine"] = "q35";
            form["bios"] = "ovmf";
            form["efidisk0"] = $"{vm.Storage}:1,efitype=4m,pre-enrolled-keys=1";
            form["tpmstate0"] = $"{vm.Storage}:1,version=v2.0";
        }
        if (vm.Iso is not null) form["ide2"] = $"{vm.Iso},media=cdrom";
        if (vm.Bridge is not null)
            form["net0"] = (linux ? "virtio" : "e1000") + ",bridge=" + vm.Bridge
                + (vm.Vlan is { } tag ? $",tag={tag}" : "");
        if (vm.GuestAgent) form["agent"] = "1";
        if (vm.Start) form["start"] = "1";
        return form;
    }

    public async Task CreateVmAsync(VmCreateRequest request, CancellationToken ct)
    {
        if (request.Problem() is { } problem) throw new ProxmoxException(problem);
        await FreeIdAsync(request.Id, ct);
        var target = new GuestTarget(request.Node, ResourceKind.Vm, request.Id);
        await SendGuestAsync(target, HttpMethod.Post, $"{NodePath(request.Node)}/qemu", VmForm(request), ct);
    }

    public async Task CreateContainerAsync(ContainerCreateRequest request, CancellationToken ct)
    {
        if (request.Problem() is { } problem) throw new ProxmoxException(problem);
        await FreeIdAsync(request.Id, ct);
        var form = new Dictionary<string, string>
        {
            ["vmid"] = request.Id.ToString(CultureInfo.InvariantCulture),
            ["hostname"] = request.Name,
            ["ostemplate"] = request.Template,
            ["unprivileged"] = "1",
            ["cores"] = request.Cores.ToString(CultureInfo.InvariantCulture),
            ["memory"] = request.MemoryMiB.ToString(CultureInfo.InvariantCulture),
            ["swap"] = request.SwapMiB.ToString(CultureInfo.InvariantCulture),
            ["rootfs"] = $"{request.Storage}:{request.DiskGiB}",
        };
        if (request.Bridge is not null)
        {
            form["net0"] = $"name=eth0,bridge={request.Bridge},ip={request.IPv4 ?? "dhcp"}"
                + (request.Gateway is { } gw ? $",gw={gw}" : "")
                + (request.Vlan is { } tag ? $",tag={tag}" : "");
        }
        if (request.Start) form["start"] = "1";
        if (!string.IsNullOrEmpty(request.PublicKey)) form["ssh-public-keys"] = request.PublicKey;
        if (!string.IsNullOrEmpty(request.Password)) form["password"] = request.Password;
        await SendGuestAsync(request.Target, HttpMethod.Post, $"{NodePath(request.Node)}/lxc", form, ct);
    }

    // Only configuration PUT returns null. All other writes must return a task ID and finish with OK.
    async Task SendGuestAsync(GuestTarget target, HttpMethod method, string url,
        Dictionary<string, string>? form, CancellationToken ct, bool synchronous = false)
    {
        target.Validate();
        using var request = new HttpRequestMessage(method, url);
        if (form is not null) request.Content = new FormUrlEncodedContent(form);
        ct.ThrowIfCancellationRequested();
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout
                or HttpStatusCode.ServiceUnavailable or HttpStatusCode.RequestTimeout)
                throw new HttpRequestException(response.ReasonPhrase);
            await CheckVmResponseAsync(response, ct);
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (synchronous && doc.RootElement.GetProperty("data").ValueKind == JsonValueKind.Null) return;
            var upid = Str(doc.RootElement, "data");
            if (!upid.StartsWith("UPID:", StringComparison.Ordinal)) throw new JsonException();
            await WaitForGuestTaskAsync($"{NodePath(target.Node)}/tasks/{Uri.EscapeDataString(upid)}/status", ct);
        }
        catch (ProxmoxException e) when (form is not null && (form.ContainsKey("password") || form.ContainsKey("ssh-public-keys")))
        {
            // Validation errors can echo either a literal value or the URL-encoded form.
            var message = e.Message;
            foreach (var field in new[] { "password", "ssh-public-keys" })
            {
                if (!form.TryGetValue(field, out var value)) continue;
                var escaped = Uri.EscapeDataString(value);
                message = message.Replace(escaped, "***", StringComparison.OrdinalIgnoreCase)
                    .Replace(escaped.Replace("%20", "+"), "***", StringComparison.OrdinalIgnoreCase)
                    .Replace(value, "***", StringComparison.Ordinal);
            }
            throw new ProxmoxException(message);
        }
        catch (Exception e) when (e is not ProxmoxException)
        {
            throw new GuestTaskUncertainException(
                L.F("Нет подтверждения от Proxmox. Перед повтором проверьте {0} {1} и задачи на ноде {2}.",
                    target.Type, target.Id, target.Node), e);
        }
    }

    async Task WaitForGuestTaskAsync(string path, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(60)); // A full disk copy can take much longer than VM creation.
        var retries = 0;
        while (true)
        {
            string status, exit;
            try
            {
                using var doc = await GetAsync(path, timeout.Token);
                var task = doc.RootElement.GetProperty("data");
                status = Str(task, "status");
                exit = Str(task, "exitstatus");
                retries = 0;
            }
            catch (ProxmoxException e) { throw new HttpRequestException(e.Message, e); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !timeout.IsCancellationRequested && retries++ < 2)
            {
                await Task.Delay(1000, timeout.Token);
                continue; // Only the status GET, never the creation POST.
            }
            if (status == "stopped")
            {
                if (exit == "OK") return;
                if (exit.Length == 0) throw new JsonException();
                throw new ProxmoxException(L.F("Задача Proxmox завершилась с ошибкой. {0}", exit));
            }
            if (status != "running") throw new JsonException();
            await Task.Delay(750, timeout.Token);
        }
    }
}
