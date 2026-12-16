namespace Lynxmote.Core;

/// <summary>Fake 3-node cluster with random incidents, for showing the app without a real Proxmox.</summary>
public sealed partial class DemoSource : IGuestManager
{
    sealed class Item
    {
        public required string Id { get; init; }
        public required string Name { get; set; }
        public required string Node { get; init; }
        public ResourceKind Kind { get; init; }
        public long MemTotal { get; set; }
        public long DiskTotal { get; set; }
        public GuestConfig? Config;
        public Dictionary<string, GuestConfig> Snapshots { get; } = [];
        public bool Running = true;
        public bool Created;
        public double Cpu, Mem, Disk, Net, Temp;
        public int Conn;
        public int Hot; // ticks left of an incident: CPU spike for guests, overheat for nodes
        public int Flip; // ticks left until a start or stop command takes effect, as on a real server
        public TimeSpan Uptime;
    }

    const long GB = 1L << 30;
    readonly Random _rnd;
    readonly List<Item> _items = [];
    DateTime? _lastFetch;

    public string Key => "demo";
    public string Title => L.T("Демо-кластер");
    public TimeSpan Interval => TimeSpan.FromMilliseconds(500);

    public DemoSource(int seed = 7)
    {
        _rnd = new Random(seed);
        string[] nodes = ["pve-01", "pve-02", "pve-03"];
        foreach (var n in nodes)
            _items.Add(new Item
            {
                Id = "node/" + n, Name = n, Node = n, Kind = ResourceKind.Node,
                MemTotal = 128 * GB, DiskTotal = 2000 * GB,
                Disk = 0.3 + _rnd.NextDouble() * 0.3, Uptime = TimeSpan.FromDays(_rnd.Next(5, 90)),
            });

        (string Name, ResourceKind Kind, int MemGb, int DiskGb)[] guests =
        [
            ("web-frontend", ResourceKind.Vm, 8, 80), ("db-postgres", ResourceKind.Vm, 32, 500),
            ("gitlab", ResourceKind.Vm, 16, 300), ("nextcloud", ResourceKind.Container, 8, 1000),
            ("dns-01", ResourceKind.Container, 1, 8), ("monitoring", ResourceKind.Container, 4, 100),
            ("win-srv-2022", ResourceKind.Vm, 16, 200), ("k8s-master", ResourceKind.Vm, 8, 100),
            ("k8s-worker-1", ResourceKind.Vm, 16, 200), ("k8s-worker-2", ResourceKind.Vm, 16, 200),
            ("backup", ResourceKind.Container, 4, 4000), ("mail", ResourceKind.Container, 4, 150),
        ];
        var vmid = 100;
        foreach (var g in guests)
        {
            _items.Add(new Item
            {
                Id = (g.Kind == ResourceKind.Vm ? "qemu/" : "lxc/") + vmid,
                Name = $"{vmid} · {g.Name}", Node = nodes[vmid % nodes.Length], Kind = g.Kind,
                MemTotal = g.MemGb * GB, DiskTotal = g.DiskGb * GB,
                Cpu = _rnd.NextDouble() * 0.4, Mem = 0.3 + _rnd.NextDouble() * 0.4, Disk = 0.2 + _rnd.NextDouble() * 0.5,
                Conn = _rnd.Next(5, 120), Uptime = TimeSpan.FromHours(_rnd.Next(1, 2000)),
            });
            vmid++;
        }
        _items.Single(i => i.Name.EndsWith("backup")).Disk = 0.895; // crosses the 90% disk alert a few minutes into a demo
        _items.Single(i => i.Name.EndsWith("win-srv-2022")).Running = false;
        foreach (var item in _items.Where(i => i.Kind != ResourceKind.Node))
        {
            var target = new GuestTarget(item.Node, item.Kind, int.Parse(item.Id.Split('/')[1]));
            item.Config = NewConfig(target, item.Name.Split(" · ")[1], 2, (int)(item.MemTotal >> 20),
                target.Container ? 512 : 0, (int)(item.DiskTotal / GB), "local-lvm", "vmbr0", null);
            item.Snapshots["baseline"] = item.Config;
        }
    }

    public Task<IReadOnlyList<ResourceSnapshot>> FetchAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var elapsed = _lastFetch is { } last ? now - last : Interval;
        _lastFetch = now;
        return Task.FromResult(Next(elapsed));
    }

    public Task<string> ApplyAsync(string id, PowerAction action, CancellationToken ct) =>
        Task.FromResult(Apply(id, action));

    bool InUse(int id) => _items.Any(i => i.Id == $"qemu/{id}" || i.Id == $"lxc/{id}") || Templates.Any(t => t.Target.Id == id);

    public Task<VmOptions> GetVmOptionsAsync(string node, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_items.Any(i => i.Kind == ResourceKind.Node && i.Node == node && i.Running))
            throw new ProxmoxException(L.T("Нода недоступна."));
        var id = 100;
        while (InUse(id)) id++;
        return Task.FromResult(new VmOptions(id,
            [new("local-lvm", 512 * GB), new("shared-ssd", 1280 * GB)],
            ["local:iso/debian-13-amd64-netinst.iso", "local:iso/ubuntu-24.04-live-server-amd64.iso", "local:iso/Win11.iso"],
            ["vmbr0", "vmbr1"]));
    }

    public async Task CreateVmAsync(VmCreateRequest request, CancellationToken ct)
    {
        if (request.Problem() is { } problem) throw new ProxmoxException(problem);
        var options = await GetVmOptionsAsync(request.Node, ct);
        if (InUse(request.Id)) throw new ProxmoxException(L.F("VM ID {0} уже занят.", request.Id));
        if (!options.Disks.Any(s => s.Id == request.Storage) ||
            request.Iso is not null && !options.Isos.Contains(request.Iso) ||
            request.Bridge is not null && !options.Bridges.Contains(request.Bridge))
            throw new ProxmoxException(L.T("Параметры ноды изменились. Обновите список."));
        AddGuest(NewConfig(new(request.Node, ResourceKind.Vm, request.Id), request.Name, request.Cores, request.MemoryMiB,
            0, request.DiskGiB, request.Storage, request.Bridge, request.Vlan, sata: request.Os != VmGuestOs.Linux), request.Start);
    }

    public Task<string?> AddressAsync(string id, string node, CancellationToken ct)
    {
        if (id.StartsWith("node/")) return Task.FromResult<string?>($"10.0.10.1{node[^1]}");
        var adapter = _items.FirstOrDefault(i => i.Id == id)?.Config?.Networks.FirstOrDefault();
        if (adapter is null) return Task.FromResult<string?>(null);
        var ip = adapter.Get("ip");
        return Task.FromResult<string?>(ip?.Contains('/') == true ? ip.Split('/')[0] : $"10.0.20.{(int.Parse(id.Split('/')[1]) - 100) % 244 + 10}");
    }

    public IReadOnlyList<ResourceSnapshot> Next(TimeSpan elapsed)
    {
        if (_rnd.NextDouble() < 0.04) Incident();
        foreach (var g in _items.Where(i => i.Kind != ResourceKind.Node)) StepGuest(g, elapsed);
        foreach (var n in _items.Where(i => i.Kind == ResourceKind.Node)) StepNode(n, elapsed);
        return _items.Select(ToSnapshot).ToList();
    }

    string Apply(string id, PowerAction action)
    {
        var item = _items.Single(i => i.Id == id);
        if (item.Kind == ResourceKind.Node) return L.T("В демо-режиме действия с нодами отключены");
        switch (action)
        {
            case PowerAction.Start:
                if (item.Running) return L.T("Уже запущен");
                item.Flip = 5;
                return L.T("Отправлена команда запуска");
            case PowerAction.Stop:
                if (!item.Running) return L.T("Уже остановлен");
                item.Flip = 5;
                return L.T("Отправлена команда остановки");
            case PowerAction.Reboot:
                if (!item.Running) return L.T("Не запущен");
                item.Uptime = TimeSpan.Zero;
                item.Cpu = 0.6;
                return L.T("Перезагружается");
            default:
                var name = $"pm{DateTime.Now:yyyyMMdd_HHmmss}";
                if (item.Config is { } config) item.Snapshots[name] = config;
                return L.F("Создан снапшот {0}", name);
        }
    }

    void Incident()
    {
        // A simulated incident must not power on an empty VM the user just created.
        var guests = _items.Where(i => i.Kind != ResourceKind.Node && !i.Created).ToList();
        switch (_rnd.Next(5))
        {
            case 0:
                if (Pick(guests.Where(g => g.Running)) is { } victim) victim.Running = false;
                break;
            case 1:
                if (Pick(guests.Where(g => !g.Running)) is { } back) Start(back);
                break;
            case 2:
                if (Pick(guests.Where(g => g.Running)) is { } busy) busy.Hot = 8; // 4 s spike: alerts
                break;
            case 3:
                if (Pick(guests.Where(g => g.Running)) is { } blip) blip.Hot = 1; // 0.5 s blip: alerts only if it repeats within a minute
                break;
            default:
                if (Pick(_items.Where(i => i.Kind == ResourceKind.Node)) is { } node) node.Hot = 6;
                break;
        }
    }

    void StepGuest(Item g, TimeSpan elapsed)
    {
        if (g.Flip > 0 && --g.Flip == 0)
        {
            if (g.Running) g.Running = false;
            else Start(g);
        }
        if (!g.Running)
        {
            g.Cpu = g.Mem = g.Net = 0;
            g.Conn = 0;
            g.Uptime = TimeSpan.Zero;
            return;
        }
        g.Cpu = g.Hot > 0 ? 0.92 + _rnd.NextDouble() * 0.07 : Math.Clamp(g.Cpu + Jitter(0.05), 0.02, 0.7);
        if (g.Hot > 0) g.Hot--;
        g.Mem = Math.Clamp(g.Mem + Jitter(0.015), 0.15, 0.95);
        g.Disk = Math.Min(0.99, g.Disk + _rnd.NextDouble() * 0.0003);
        g.Net = g.Cpu * 8_000_000 * (0.5 + _rnd.NextDouble());
        g.Conn = Math.Max(0, g.Conn + _rnd.Next(-2, 3));
        g.Uptime += elapsed;
    }

    void StepNode(Item n, TimeSpan elapsed)
    {
        var guests = _items.Where(i => i.Node == n.Node && i.Kind != ResourceKind.Node && i.Running).ToList();
        n.Cpu = Math.Clamp(0.04 + guests.Sum(g => g.Cpu) / 5 + Jitter(0.02), 0, 1);
        n.Mem = Math.Clamp(0.05 + guests.Sum(g => g.Mem * g.MemTotal) / n.MemTotal, 0, 1);
        n.Net = guests.Sum(g => g.Net);
        n.Conn = guests.Sum(g => g.Conn);
        n.Disk = Math.Min(0.99, n.Disk + _rnd.NextDouble() * 0.00005);
        n.Temp = 40 + n.Cpu * 35 + (n.Hot > 0 ? 38 : 0) + Jitter(1.5);
        if (n.Hot > 0) n.Hot--;
        n.Uptime += elapsed;
    }

    void Start(Item g)
    {
        g.Running = true;
        g.Cpu = 0.1;
        g.Mem = 0.3;
    }

    Item? Pick(IEnumerable<Item> items)
    {
        var list = items.ToList();
        return list.Count == 0 ? null : list[_rnd.Next(list.Count)];
    }

    double Jitter(double amplitude) => (_rnd.NextDouble() - 0.5) * 2 * amplitude;

    static ResourceSnapshot ToSnapshot(Item i) => new(
        i.Id, i.Name, i.Kind, i.Node, i.Running, i.Cpu,
        (long)(i.Mem * i.MemTotal), i.MemTotal, (long)(i.Disk * i.DiskTotal), i.DiskTotal,
        i.Kind == ResourceKind.Node ? i.Temp : null,
        (long)i.Net, (long)(i.Net * 0.4), i.Conn, i.Uptime);
}
