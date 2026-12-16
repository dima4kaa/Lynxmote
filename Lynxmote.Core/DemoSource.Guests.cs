namespace Lynxmote.Core;

public sealed partial class DemoSource
{
    public IReadOnlyList<GuestTemplate> Templates { get; } =
    [
        new(new("pve-01", ResourceKind.Vm, 9000), "debian-base"),
        new(new("pve-02", ResourceKind.Container, 9001), "ubuntu-web"),
        new(new("pve-03", ResourceKind.Vm, 9002), "linux-dev"),
    ];

    static string Version() => Guid.NewGuid().ToString("N");

    static GuestConfig NewConfig(GuestTarget target, string name, int cores, int memory, int swap, int size,
        string storage, string? bridge, int? tag, string? ip = null, string? gateway = null, bool sata = false)
    {
        var nic = target.Container ? $"name=eth0,ip={ip ?? "dhcp"}" : sata ? "e1000" : "virtio";
        nic += $",bridge={bridge}" + (tag.HasValue ? $",tag={tag}" : "") + (gateway is null ? "" : $",gw={gateway}");
        return new(target, name, Version(), cores, memory, swap, false, false,
            [new(target.Container ? "rootfs" : sata ? "sata0" : "scsi0", storage, size)],
            bridge is null ? [] : [new("net0", nic)]);
    }

    void AddGuest(GuestConfig guest, bool running)
    {
        if (InUse(guest.Target.Id)) throw new ProxmoxException(L.F("VM ID {0} уже занят.", guest.Target.Id));
        _items.Add(new Item
        {
            Id = guest.Target.LocalId, Name = guest.DisplayName, Node = guest.Target.Node, Kind = guest.Target.Kind,
            Running = running, Created = true, Config = guest,
            MemTotal = (long)guest.MemoryMiB << 20, DiskTotal = (long)guest.Disks.Sum(d => d.SizeGiB) * GB,
        });
    }

    public async Task<VmOptions> GetContainerOptionsAsync(string node, CancellationToken ct) =>
        await GetVmOptionsAsync(node, ct) with
        {
            Isos = [],
            Templates = ["local:vztmpl/debian-13-standard_13.0-1_amd64.tar.zst", "local:vztmpl/ubuntu-24.04-standard_24.04-2_amd64.tar.zst"],
        };

    public async Task CreateContainerAsync(ContainerCreateRequest request, CancellationToken ct)
    {
        if (request.Problem(demo: true) is { } problem) throw new ProxmoxException(problem);
        var options = await GetContainerOptionsAsync(request.Node, ct);
        if (!options.Disks.Any(s => s.Id == request.Storage) || !options.Templates.Contains(request.Template) ||
            request.Bridge is not null && !options.Bridges.Contains(request.Bridge))
            throw new ProxmoxException(L.T("Параметры ноды изменились. Обновите список."));
        AddGuest(NewConfig(request.Target, request.Name, request.Cores, request.MemoryMiB, request.SwapMiB,
            request.DiskGiB, request.Storage, request.Bridge, request.Vlan, request.IPv4, request.Gateway), request.Start);
    }

    public async Task<IReadOnlyList<string>> GetBridgesAsync(string node, CancellationToken ct) =>
        (await GetVmOptionsAsync(node, ct)).Bridges;

    Item ItemFor(GuestTarget target) => _items.SingleOrDefault(i => i.Config?.Target == target)
        ?? throw new ProxmoxException(L.T("Гостевая система не найдена."));

    public Task<GuestConfig> GetGuestConfigAsync(GuestTarget target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        target.Validate();
        if (Templates.FirstOrDefault(t => t.Target == target) is { } template)
        {
            var config = NewConfig(target, template.Name, 2, 2048, target.Container ? 512 : 0, 16, "local-lvm", "vmbr0", null);
            return Task.FromResult(config with { IsTemplate = true, Digest = template.Name });
        }
        var item = ItemFor(target);
        return Task.FromResult(item.Config! with { Running = item.Running, Lock = item.Flip > 0 ? "power" : null });
    }

    async Task<GuestConfig> CurrentAsync(GuestConfig before, CancellationToken ct)
    {
        var now = await GetGuestConfigAsync(before.Target, ct);
        if (now.Digest != before.Digest || now.Lock is not null)
            throw new ProxmoxException(L.T("Конфигурация изменилась или занята. Обновите данные и проверьте параметры."));
        return now;
    }

    public async Task<CloneOptions> GetCloneOptionsAsync(GuestTarget target, CancellationToken ct)
    {
        var options = await GetVmOptionsAsync(target.Node, ct);
        return new(options.NextId, options.Disks, Templates.Any(t => t.Target == target)
            ? [] : ItemFor(target).Snapshots.Keys.Reverse().ToArray());
    }

    public async Task CloneGuestAsync(GuestClone request, CancellationToken ct)
    {
        var source = await CurrentAsync(request.Original, ct);
        (request with { Original = source }).Validate();
        if (request.Snapshot is not null)
            source = ItemFor(source.Target).Snapshots.GetValueOrDefault(request.Snapshot)
                ?? throw new ProxmoxException(L.T("Выберите снапшот."));
        if (request.Storage is not null && !(await GetVmOptionsAsync(source.Target.Node, ct)).Disks.Any(s => s.Id == request.Storage))
            throw new ProxmoxException(L.T("Выберите хранилище для диска."));
        AddGuest(source with
        {
            Target = request.Target, Name = request.Name, Digest = Version(), Running = false, IsTemplate = false,
            Disks = source.Disks.Select(d => d with { Storage = request.Storage ?? d.Storage }).ToArray(),
        }, running: false);
    }

    public async Task UpdateGuestAsync(GuestUpdate request, CancellationToken ct)
    {
        var changes = request.Changes();
        var original = await CurrentAsync(request.Original, ct);
        var networks = original.Networks.ToList();
        foreach (var net in request.Networks ?? [])
        {
            if (!changes.TryGetValue(net.Key, out var updated)) continue;
            networks.RemoveAll(n => n.Key == net.Key);
            networks.Add(new(net.Key, updated));
        }
        var item = ItemFor(original.Target);
        item.Config = original with
        {
            Name = request.Name, Cores = request.Cores, MemoryMiB = request.MemoryMiB,
            SwapMiB = request.SwapMiB, OnBoot = request.OnBoot, Networks = networks, Digest = Version(),
        };
        item.Name = item.Config.DisplayName;
        item.MemTotal = (long)request.MemoryMiB << 20;
    }

    public async Task ResizeDiskAsync(DiskResize request, CancellationToken ct)
    {
        request.Validate();
        var original = await CurrentAsync(request.Original, ct);
        var item = ItemFor(original.Target);
        item.Config = original with
        {
            Disks = original.Disks.Select(d => d.Key == request.Disk ? d with { SizeGiB = request.SizeGiB } : d).ToArray(),
            Digest = Version(),
        };
        var used = item.Disk * item.DiskTotal;
        item.DiskTotal = (long)item.Config.Disks.Sum(d => d.SizeGiB) * GB;
        item.Disk = used / item.DiskTotal;
    }

    public async Task DeleteGuestAsync(GuestConfig guest, string confirmation, CancellationToken ct)
    {
        guest.CheckDelete(confirmation);
        var current = await CurrentAsync(guest, ct);
        current.CheckDelete(confirmation);
        _items.Remove(ItemFor(guest.Target));
    }
}
