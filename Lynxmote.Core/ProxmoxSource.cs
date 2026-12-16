using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lynxmote.Core;

public sealed record ConnectResult(bool Ok, string Message, string? UntrustedCert = null);

public sealed class ProxmoxException(string message) : Exception(message);

/// <summary>Proxmox VE REST API with an API token; node temperature, connections and traffic come over SSH.</summary>
public sealed partial class ProxmoxSource : IGuestManager, IDisposable
{
    readonly HttpClient _http;
    readonly ServerConfig _cfg;
    readonly Dictionary<string, TrafficMeter> _counters = [];
    readonly Dictionary<string, string> _nodeOf = [];
    readonly Dictionary<string, SshProbe<NodeReading>> _sensors = [];
    readonly Dictionary<string, GuestDisk> _disks = [];
    string? _seenCert, _shape;

    public ProxmoxSource(ServerConfig cfg, string secret)
    {
        _cfg = cfg; // the same object the terminal saves the SSH login into
        Key = cfg.Key;
        Title = cfg.Name;
        var handler = new HttpClientHandler
        {
            // A 307/308 can otherwise resend a write (including a new container's password) to another endpoint.
            AllowAutoRedirect = false,
            // Proxmox ships a self-signed cert: accept it only if its SHA-256 matches the one the user confirmed.
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            {
                _seenCert = cert?.GetCertHashString(HashAlgorithmName.SHA256);
                return errors == SslPolicyErrors.None || (cfg.PinnedCert is not null && _seenCert == cfg.PinnedCert);
            },
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri(cfg.Url.TrimEnd('/') + "/api2/json/"),
            Timeout = TimeSpan.FromSeconds(5),
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"PVEAPIToken={cfg.TokenId}={secret}");
        Log.Write(Title, $"server {cfg.Url}, token {cfg.TokenId}, cert pinned: {cfg.PinnedCert is not null}, ssh login: {cfg.SshUser ?? "none"}");
    }

    public string Key { get; }
    public string Title { get; }
    public bool SkipGuestAgent
    {
        get => _cfg.SkipGuestAgent;
        set
        {
            if (_cfg.SkipGuestAgent == value) return;
            _cfg.SkipGuestAgent = value;
            // In-flight requests can only update their detached entries, never the new mode.
            foreach (var disk in _disks.Values) disk.Guest?.Dispose();
            _disks.Clear();
        }
    }

    /// <summary>Commands must use the guest's own credentials if the node cannot reach it via an agent.</summary>
    public bool DirectGuest(string id) =>
        _cfg.GuestLogins.ContainsKey(id) || id.StartsWith("qemu/") &&
        (SkipGuestAgent || _disks.GetValueOrDefault(id) is { NoAgent: true });

    public bool IsWindows(string id) => _disks.GetValueOrDefault(id) is { Windows: true };

    /// <summary>An early click should use the first agent check already in progress, not race it via qm.</summary>
    public async Task<bool> DirectGuestAsync(string id, string node, CancellationToken ct)
    {
        if (id.StartsWith("qemu/"))
        {
            var disk = DiskOf(id, node);
            if (!disk.ConfigChecked && (disk.ReadAt is null || _cfg.GuestLogins.ContainsKey(id)))
                await disk.Pending.WaitAsync(ct);
        }
        return DirectGuest(id);
    }
    public TimeSpan Interval => TimeSpan.FromSeconds(2); // Proxmox itself refreshes these stats about every 10 s

    /// <summary>What is wrong with the server's answers right now, for the event log; null when all is fine.</summary>
    public string? Problem { get; private set; }

    /// <summary>
    /// A token made with "Privilege Separation" (on by default) has no rights of its own: Proxmox still lists the nodes,
    /// but without any load figures (no Sys.Audit) and hides every VM (no VM.Audit).
    /// </summary>
    static bool LacksRights(IEnumerable<JsonElement> nodes) =>
        nodes.Any() && nodes.All(n => !n.TryGetProperty("maxcpu", out _));

    static string NoRights(string tokenId) => L.F(
        "Токену {0} не хватает прав, поэтому не видно нагрузку и VM. Выдайте роль PVEAuditor на путь /: Datacenter → Permissions → Add → API Token Permission.",
        tokenId);

    public static async Task<ConnectResult> TestAsync(ServerConfig cfg, string secret)
    {
        using var source = new ProxmoxSource(cfg, secret);
        try
        {
            using var doc = await source.GetAsync("cluster/resources?type=node", default);
            Log.Write(cfg.Name, "connect test: " + doc.RootElement.GetRawText());
            var nodes = doc.RootElement.GetProperty("data").EnumerateArray().ToList();
            return LacksRights(nodes)
                ? new(false, NoRights(cfg.TokenId))
                : new(true, L.F("Подключено, нод: {0}", nodes.Count));
        }
        catch (HttpRequestException e) when (e.InnerException is AuthenticationException && source._seenCert is { } cert)
        {
            Log.Write(cfg.Name, "connect test: certificate not confirmed yet, SHA-256 " + cert);
            return new(false, L.T("Сертификат сервера не подтверждён"), cert);
        }
        catch (Exception e)
        {
            Log.Write(cfg.Name, "connect test failed: " + e);
            return new(false, Describe(e));
        }
    }

    public static string Describe(Exception e) => e switch
    {
        ProxmoxException => e.Message,
        TaskCanceledException => L.T("Сервер не отвечает"),
        HttpRequestException { InnerException: AuthenticationException } => L.T("Сертификат сервера изменился или не подтверждён"),
        _ => e.Message,
    };

    public async Task<IReadOnlyList<ResourceSnapshot>> FetchAsync(CancellationToken ct)
    {
        using var doc = await GetAsync("cluster/resources", ct);
        var list = new List<ResourceSnapshot>();
        var all = doc.RootElement.GetProperty("data").EnumerateArray().ToList();
        Templates = ReadTemplates(all);
        Problem = LacksRights(all.Where(r => Str(r, "type") == "node")) ? NoRights(_cfg.TokenId) : null;
        // The full answer only when its make-up changes, not every 2 s; Proxmox shuffles the order on every call.
        var shape = string.Join(" ", all.Select(r => Str(r, "id")).Order()) + Problem;
        if (shape != _shape) Log.Write(Title, "cluster/resources changed: " + doc.RootElement.GetRawText());
        _shape = shape;
        foreach (var r in all)
        {
            ResourceKind? kind = Str(r, "type") switch
            {
                "node" => ResourceKind.Node,
                "qemu" => ResourceKind.Vm,
                "lxc" => ResourceKind.Container,
                _ => null,
            };
            if (kind is not { } k || Flag(r, "template")) continue;

            var id = Str(r, "id");
            var node = Str(r, "node");
            var running = Str(r, "status") is "running" or "online";
            if (!running || _nodeOf.TryGetValue(id, out var previousNode) && node != previousNode)
                ForgetSamples(id);
            _nodeOf[id] = node;
            var uptime = TimeSpan.FromSeconds(Num(r, "uptime"));
            var sensors = k == ResourceKind.Node && running ? SensorsOf(node) : null;
            var reading = sensors?.Reading;
            var (netIn, netOut) = Traffic(id, r, running, uptime, sensors);
            // /cluster/resources does not report filesystem usage inside QEMU guests.
            var disk = k == ResourceKind.Vm && running ? DiskOf(id, node) : null;
            // Do not guess the OS while the initial configuration read is still in flight.
            var guest = disk is { ConfigChecked: true } && (_cfg.GuestLogins.ContainsKey(id)
                || disk.NoAgent && (!disk.Windows || SkipGuestAgent)) ? GuestOf(disk, id) : null;
            var sshDisk = disk is { Total: 0 } ? guest?.Reading : null;
            // Stopped containers may return a configured capacity and a placeholder zero.
            var (used, total) = !running ? (0L, 0L) : k == ResourceKind.Vm
                ? (sshDisk?.DiskUsed ?? disk?.Used ?? 0, sshDisk?.DiskTotal ?? disk?.Total ?? 0)
                : Usage(r, "disk", "maxdisk");
            var load = reading?.Load ?? guest?.Reading?.Load;
            var sshCpu = load?.Cpu?.FractionSince(sensors?.Previous?.Load.Cpu ?? guest?.Previous?.Load.Cpu);
            var cpu = sshCpu ?? (running && Number(r, "cpu") is double c and >= 0 ? Math.Min(1, c) : (double?)null);
            var (mem, maxMem) = load is { MemTotal: > 0 } m ? (m.MemUsed, m.MemTotal) : Usage(r, "mem", "maxmem");
            list.Add(new ResourceSnapshot(
                id, k == ResourceKind.Node ? node : $"{Num(r, "vmid")} · {Str(r, "name")}", k, node,
                running, cpu, mem, maxMem, used, total,
                reading?.TempC, netIn, netOut, reading?.Connections, uptime,
                sensors is not null ? sensors.Note ?? (reading is { TempC: null } ? L.T("нет датчика") : null)
                : guest is not null && disk is { NoAgent: true } ? guest.Note ?? (total == 0 ? L.T("Нет данных о дисках по SSH") : null) : disk?.Note,
                sensors?.NeedsLogin ?? guest?.NeedsLogin ?? false,
                sshCpu.HasValue, load?.MemTotal > 0, sensors?.ReadAt ?? guest?.ReadAt,
                sshDisk is not null ? guest!.ReadAt : disk?.ReadAt, sshDisk?.Ips,
                disk is { NoAgent: true }, disk is { NoAgent: true } ? GuestAddress(id) : null,
                guest?.Reading is not null));
        }
        foreach (var id in _nodeOf.Keys.Except(list.Select(s => s.Id)).ToList())
        {
            ForgetSamples(id);
            _nodeOf.Remove(id);
        }
        return list;
    }

    void ForgetSamples(string id)
    {
        _counters.Remove(id);
        if (_disks.Remove(id, out var disk)) disk.Guest?.Dispose();
        if (id.StartsWith("node/") && _sensors.Remove(_nodeOf.GetValueOrDefault(id, ""), out var node)) node.Dispose();
    }

    sealed class GuestDisk
    {
        public long Used, Total;
        public DateTime? ReadAt;
        public string? Note;
        public DateTime Next;
        public Task Pending = Task.CompletedTask;
        public bool NoAgent, Windows, ConfigChecked;
        public SshProbe<GuestReading>? Guest;
        public string[] Macs = [];
        public string? ConfiguredIp;
    }

    GuestDisk DiskOf(string id, string node)
    {
        if (!_disks.TryGetValue(id, out var d)) _disks[id] = d = new();
        if (d.Pending.IsCompleted)
        {
            if (DateTime.UtcNow >= d.Next) d.Pending = ReadDiskAsync(d, id, node);
            else if (!d.ConfigChecked && _cfg.GuestLogins.ContainsKey(id)) d.Pending = ReadConfigAsync(d, id, node);
        }
        return d;
    }

    async Task ReadDiskAsync(GuestDisk d, string id, string node)
    {
        if (SkipGuestAgent)
        {
            d.NoAgent = true;
            await ReadConfigAsync(d, id, node);
            d.Next = DateTime.UtcNow.AddMinutes(5);
            return;
        }
        try
        {
            using var doc = await GetAsync($"nodes/{Uri.EscapeDataString(node)}/{id}/agent/get-fsinfo", default);
            (d.Used, d.Total) = GuestFsUsage(doc.RootElement.GetProperty("data").GetProperty("result"));
            d.ReadAt = DateTime.UtcNow;
            d.Note = null;
            d.NoAgent = false;
            d.Next = DateTime.UtcNow.AddSeconds(30);
            if (!d.ConfigChecked && _cfg.GuestLogins.ContainsKey(id)) await ReadConfigAsync(d, id, node);
        }
        catch (Exception e) when (e is ProxmoxException or HttpRequestException or TaskCanceledException
                                      or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            if (d.Note is null) Log.Write(Title, $"disk of {id} from the guest agent: {e.Message}");
            d.Used = d.Total = 0;
            d.ReadAt = null;
            d.Note = "…";
            d.Next = DateTime.UtcNow.AddMinutes(1); // the user may install the agent meanwhile
            d.NoAgent = true;
            await ReadConfigAsync(d, id, node);
        }
    }

    /// <summary>What Proxmox itself knows about a VM without the agent: its OS family and network cards.</summary>
    async Task ReadConfigAsync(GuestDisk d, string id, string node)
    {
        try
        {
            using var doc = await GetAsync($"nodes/{Uri.EscapeDataString(node)}/{id}/config", default);
            var config = doc.RootElement.GetProperty("data");
            var windows = Str(config, "ostype").StartsWith('w'); // win10, win11, w2k19…
            if (d.Windows != windows)
            {
                d.Guest?.Dispose();
                d.Guest = null;
                d.Windows = windows;
            }
            d.Macs = MacsOf(config);
            d.ConfiguredIp = ConfiguredIpOf(config);
        }
        catch (Exception e) when (e is ProxmoxException or HttpRequestException or TaskCanceledException
                                      or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Write(Title, $"config of {id}: {e.Message}");
        }
        finally
        {
            d.ConfigChecked = true;
            if (d.NoAgent && d.Windows) d.Note = L.T("Windows · SSH или агент");
        }
    }

    /// <summary>MAC addresses from net0, net1…, e.g. "virtio=BC:24:11:AA:BB:CC,bridge=vmbr0".</summary>
    public static string[] MacsOf(JsonElement config) => config.EnumerateObject()
        .Where(p => p.Name.StartsWith("net") && p.Value.ValueKind == JsonValueKind.String)
        .Select(p => Regex.Match(p.Value.GetString()!, "[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){5}"))
        .Where(m => m.Success)
        .Select(m => m.Value.ToLowerInvariant())
        .ToArray();

    /// <summary>Only a VM's own static IPv4 value, never a gateway, DNS server or DHCP placeholder.</summary>
    public static string? ConfiguredIpOf(JsonElement config)
    {
        foreach (var p in config.EnumerateObject())
        {
            if (!Regex.IsMatch(p.Name, @"^ipconfig[0-9]+$") || p.Value.ValueKind != JsonValueKind.String) continue;
            foreach (var part in p.Value.GetString()!.Split(',', StringSplitOptions.TrimEntries))
            {
                if (!part.StartsWith("ip=")) continue;
                var value = part[3..].Split('/')[0];
                if (IPAddress.TryParse(value, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                    && ip.ToString() == value && !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && ip.GetAddressBytes()[0] < 224)
                    return value;
            }
        }
        return null;
    }

    SshProbe<GuestReading> GuestOf(GuestDisk disk, string id)
    {
        disk.Guest ??= new(_cfg, id, disk.Windows ? WindowsGuest.Command : GuestProbe.Command,
            disk.Windows ? WindowsGuest.Parse : GuestProbe.Parse, _ => Task.FromResult(
                _cfg.GuestLogins.TryGetValue(id, out var g) ? new SshTarget(g.Host, g.User, Secrets.Unprotect(g.ProtectedPassword)) : null),
            intervalSeconds: disk.Windows ? 30 : 10);
        disk.Guest.Poll();
        return disk.Guest;
    }

    /// <summary>
    /// A VM's address as its node sees it: the neighbour entry of one of the VM's network cards.
    /// Null when the node has not talked to the VM lately or has no SSH login yet.
    /// </summary>
    public string? GuessAddress(string id)
    {
        if (!_disks.TryGetValue(id, out var d)) return null;
        if (_nodeOf.TryGetValue(id, out var node) && _sensors.TryGetValue(node, out var s) && s.Reading is { } r
            && d.Macs.Select(m => r.Neighbors.GetValueOrDefault(m)).FirstOrDefault(ip => ip is not null) is { } seen)
            return seen;
        return d.ConfiguredIp;
    }

    /// <summary>The user has just saved an SSH login for this node or VM: read it now instead of waiting.</summary>
    public void Relogin(string id)
    {
        _disks.GetValueOrDefault(id)?.Guest?.Retry();
        if (id.StartsWith("node/")) foreach (var s in _sensors.Values) s.Retry(); // one login serves every node of a server
    }

    /// <summary>Sum over the guest's filesystems; a device mounted twice (bind mounts, snaps) counts once.</summary>
    public static (long Used, long Total) GuestFsUsage(JsonElement fsinfo)
    {
        var seen = new HashSet<string>();
        long used = 0, total = 0;
        foreach (var fs in fsinfo.EnumerateArray())
        {
            var (u, t) = Usage(fs, "used-bytes", "total-bytes");
            if (t == 0 || !seen.Add(Str(fs, "name") is { Length: > 0 } n ? n : Str(fs, "mountpoint"))) continue;
            total += t;
            used += u;
        }
        return (used, total);
    }

    SshProbe<NodeReading> SensorsOf(string node)
    {
        if (!_sensors.TryGetValue(node, out var sensors))
            _sensors[node] = sensors = new(_cfg, node, NodeSensors.Command, NodeSensors.Parse, async ct => _cfg.SshUser is { } user
                ? new SshTarget(await NodeAddressAsync(node, ct), user, Secrets.Unprotect(_cfg.ProtectedSshPassword))
                : null);
        sensors.Poll();
        return sensors;
    }

    public async Task<string> ApplyAsync(string id, PowerAction action, CancellationToken ct)
    {
        if (!id.StartsWith("qemu/") && !id.StartsWith("lxc/")) return L.T("Действие доступно только для VM и контейнеров");
        if (!_nodeOf.TryGetValue(id, out var node)) return L.T("Ресурс ещё не загружен");

        var path = $"nodes/{Uri.EscapeDataString(node)}/{id}";
        var form = new Dictionary<string, string>();
        string url, done;
        switch (action)
        {
            case PowerAction.Start: (url, done) = ($"{path}/status/start", L.T("Команда запуска отправлена")); break;
            case PowerAction.Stop: (url, done) = ($"{path}/status/stop", L.T("Команда остановки отправлена")); break;
            case PowerAction.Reboot: (url, done) = ($"{path}/status/reboot", L.T("Команда перезагрузки отправлена")); break;
            default:
                var name = $"pm{DateTime.Now:yyyyMMdd_HHmmss}";
                form["snapname"] = name;
                (url, done) = ($"{path}/snapshot", L.F("Создаётся снапшот {0}", name));
                break;
        }
        using var resp = await _http.PostAsync(url, new FormUrlEncodedContent(form), ct);
        EnsureOk(resp);
        return done;
    }

    /// <summary>The node's own IP from /cluster/status, for SSH; falls back to the API host.</summary>
    public async Task<string> NodeAddressAsync(string node, CancellationToken ct)
    {
        try
        {
            using var doc = await GetAsync("cluster/status", ct);
            foreach (var e in doc.RootElement.GetProperty("data").EnumerateArray())
                if (Str(e, "type") == "node" && Str(e, "name") == node && Str(e, "ip") is { Length: > 0 } ip)
                    return ip;
        }
        catch (Exception e) when (e is ProxmoxException or HttpRequestException or JsonException)
        {
            Log.Write(Title, $"address of node {node} from cluster/status: {e.Message}, using the API host");
        }
        return _http.BaseAddress!.Host;
    }

    public async Task<string?> AddressAsync(string id, string node, CancellationToken ct)
    {
        try
        {
            if (id.StartsWith("node/")) return await NodeAddressAsync(node, ct);
            var path = $"nodes/{Uri.EscapeDataString(node)}/{id}";
            if (id.StartsWith("lxc/"))
            {
                using var doc = await GetAsync(path + "/interfaces", ct);
                return JoinIps(doc.RootElement.GetProperty("data").EnumerateArray()
                    .Where(i => Str(i, "name") != "lo")
                    .Select(i => Str(i, "inet").Split('/')[0]));
            }
            // When the agent is unavailable, wait for the pending configuration read, not another agent request.
            if (SkipGuestAgent || _disks.ContainsKey(id))
            {
                var d = DiskOf(id, node);
                if (d.ReadAt is null) await d.Pending.WaitAsync(ct);
                if (SkipGuestAgent || d.NoAgent) return GuestAddress(id);
            }
            using var agent = await GetAsync(path + "/agent/network-get-interfaces", ct);
            return JoinIps(agent.RootElement.GetProperty("data").GetProperty("result").EnumerateArray()
                .Where(i => Str(i, "name") != "lo" && i.TryGetProperty("ip-addresses", out _))
                .SelectMany(i => i.GetProperty("ip-addresses").EnumerateArray())
                .Where(a => Str(a, "ip-address-type") == "ipv4")
                .Select(a => Str(a, "ip-address"))) ?? GuestAddress(id);
        }
        catch (Exception e) when (e is ProxmoxException or HttpRequestException or TaskCanceledException
                                      or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Write(Title, $"address of {id}: {e.Message}");
            return id.StartsWith("qemu/") ? GuestAddress(id) : null;
        }
    }

    /// <summary>Without the agent: what the VM said over SSH, else the address the user logs in to, else the node's guess.</summary>
    string? GuestAddress(string id) =>
        _disks.GetValueOrDefault(id)?.Guest?.Reading?.Ips
        ?? (_cfg.GuestLogins.TryGetValue(id, out var login) ? login.Host : null)
        ?? GuessAddress(id);

    static string? JoinIps(IEnumerable<string> ips)
    {
        var text = string.Join(", ", ips.Where(ip => ip.Length > 0 && !ip.StartsWith("127.")).Distinct());
        return text.Length > 0 ? text : null;
    }

    public void Dispose()
    {
        _http.Dispose();
        foreach (var s in _sensors.Values) s.Dispose();
        foreach (var disk in _disks.Values) disk.Guest?.Dispose();
    }

    async Task<JsonDocument> GetAsync(string path, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(path, ct);
        EnsureOk(resp);
        return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    static void EnsureOk(HttpResponseMessage resp)
    {
        if (resp.IsSuccessStatusCode) return;
        throw new ProxmoxException(resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => L.T("Неверный токен"),
            HttpStatusCode.Forbidden => L.F("Недостаточно прав: {0}", resp.ReasonPhrase),
            _ => L.F("Ошибка {0}: {1}", (int)resp.StatusCode, resp.ReasonPhrase),
        });
    }

    // The guest uptime changes on a new Proxmox sample, even when both byte counters stayed still.
    (long?, long?) Traffic(string id, JsonElement r, bool running, TimeSpan uptime, SshProbe<NodeReading>? sensors)
    {
        TrafficMeter Meter() => _counters.TryGetValue(id, out var meter) ? meter : _counters[id] = new();
        // The node's clock is sampled alongside its byte counters. SSH latency and PC clock changes don't affect it.
        if (sensors?.Reading is { RxBytes: { } rx, TxBytes: { } tx, UptimeSeconds: { } at })
            return Meter().Read(rx, tx, at);
        if (running && sensors is null && uptime > TimeSpan.Zero
            && Bytes(r, "netin") is { } nIn && Bytes(r, "netout") is { } nOut)
            return Meter().Read(nIn, nOut, uptime.TotalSeconds);
        _counters.Remove(id);
        return (null, null);
    }

    static (long Used, long Total) Usage(JsonElement e, string used, string total) =>
        Bytes(e, used) is { } u && Bytes(e, total) is long t and > 0 ? (u, t) : (0, 0);

    static long? Bytes(JsonElement e, string name) =>
        Number(e, name) is double n and >= 0 and < long.MaxValue ? (long)n : null;

    static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var value) &&
        (value.ValueKind == JsonValueKind.True || value.ToString() == "1");

    static double? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    static double Num(JsonElement e, string name) => Number(e, name) ?? 0;
}
