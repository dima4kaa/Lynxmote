using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lynxmote.Core;

public sealed partial class ProxmoxSource
{
    public IReadOnlyList<GuestTemplate> Templates { get; private set; } = [];

    static GuestTemplate[] ReadTemplates(IEnumerable<JsonElement> resources) => resources
        .Where(r => Flag(r, "template") && Str(r, "type") is "qemu" or "lxc" &&
            Num(r, "vmid") is >= 100 and <= 999999999 && VmCreateRequest.ValidId(Str(r, "node")))
        .Select(r => new GuestTemplate(new(Str(r, "node"), Str(r, "type") == "lxc" ? ResourceKind.Container : ResourceKind.Vm,
            (int)Num(r, "vmid")), Str(r, "name"))).OrderBy(t => t.Target.Id).ToArray();

    static string GuestPath(GuestTarget target)
    {
        target.Validate();
        return $"{NodePath(target.Node)}/{target.LocalId}";
    }

    static GuestDiskInfo? DiskInfo(string key, string spec, bool lxc)
    {
        if (!Regex.IsMatch(key, lxc ? @"\A(?:rootfs|mp\d+)\z" : @"\A(?:scsi|sata|virtio|ide)\d+\z")) return null;
        var volume = spec.Split(',')[0];
        var storage = volume.Split(':')[0];
        // Bind mounts, host devices, cloud-init and removable media are not resizable guest volumes.
        if (!volume.Contains(':') || !VmCreateRequest.ValidId(storage) ||
            volume.Contains("cloudinit", StringComparison.OrdinalIgnoreCase) || spec.Contains("media=cdrom")) return null;
        var size = Regex.Match(spec, @"(?:^|,)size=(\d+(?:\.\d+)?)([KMGTPE]?)(?:,|$)");
        if (!size.Success || !decimal.TryParse(size.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var amount) || amount is <= 0 or > long.MaxValue) return null;
        var gib = size.Groups[2].Value switch
        {
            "K" => amount / (1 << 20), "M" => amount / 1024, "G" => amount, "T" => amount * 1024,
            "P" => amount * (1 << 20), "E" => amount * (1 << 30), _ => amount / (1 << 30)
        };
        return new(key, storage, gib);
    }

    public async Task<GuestConfig> GetGuestConfigAsync(GuestTarget target, CancellationToken ct)
    {
        var path = GuestPath(target);
        using var doc = await GetAsync($"{path}/config", ct);
        var config = doc.RootElement.GetProperty("data");
        using var status = await GetAsync($"{path}/status/current", ct);
        var state = Str(status.RootElement.GetProperty("data"), "status");
        bool lxc = target.Container;
        int? Integer(string name) => config.TryGetProperty(name, out var v) && int.TryParse(v.ToString(), out var n) ? n : null;
        var memory = config.TryGetProperty("memory", out var mem) ? mem.ToString() : "512";
        var current = Regex.Match(memory, @"(?:^|,)current=(\d+)(?:,|$)");
        int.TryParse(current.Success ? current.Groups[1].Value : memory.Split(',')[0], out var mib);
        var disks = new List<GuestDiskInfo>();
        var adapters = new List<GuestNetwork>();
        foreach (var item in config.EnumerateObject())
        {
            if (item.Value.ValueKind != JsonValueKind.String) continue;
            var value = item.Value.GetString()!;
            if (Regex.IsMatch(item.Name, @"\Anet\d+\z")) adapters.Add(new(item.Name, value));
            else if (DiskInfo(item.Name, value, lxc) is { } disk) disks.Add(disk);
        }
        return new(target, Str(config, lxc ? "hostname" : "name"), Str(config, "digest"),
            Integer("cores") ?? (lxc ? null : 1), mib, lxc ? Integer("swap") ?? 512 : 0, Flag(config, "onboot"), state != "stopped",
            disks.OrderByDescending(d => d.Key == "rootfs").ThenBy(d => d.Key).ToArray(),
            adapters.OrderBy(n => n.Key).ToArray(), Flag(config, "template"), Flag(config, "protection"), Str(config, "lock"), memory);
    }

    public async Task<CloneOptions> GetCloneOptionsAsync(GuestTarget target, CancellationToken ct)
    {
        var path = GuestPath(target);
        var next = await FreeIdAsync(null, ct);
        var disks = (await StorageAsync(target.Node, ct)).Where(s => s.AcceptsDisk(target.Container))
            .Select(s => s.Disk).ToArray();
        using var snapshots = await GetAsync($"{path}/snapshot", ct);
        var names = snapshots.RootElement.GetProperty("data").EnumerateArray()
            .Where(s => Str(s, "snapstate") == "").OrderByDescending(s => Num(s, "snaptime"))
            .Select(s => Str(s, "name")).Where(n => n != "current" && VmCreateRequest.ValidId(n)).ToArray();
        return new(next, disks, names);
    }

    public async Task UpdateGuestAsync(GuestUpdate request, CancellationToken ct)
    {
        var form = request.Changes();
        var guest = request.Original;
        form["digest"] = guest.Digest;
        await SendGuestAsync(guest.Target, HttpMethod.Put, $"{GuestPath(guest.Target)}/config", form, ct, synchronous: true);
        ForgetSamples(guest.Target.LocalId);
    }

    public async Task ResizeDiskAsync(DiskResize request, CancellationToken ct)
    {
        request.Validate();
        var guest = request.Original;
        var form = new Dictionary<string, string>
        {
            ["digest"] = guest.Digest, ["disk"] = request.Disk,
            ["size"] = request.SizeGiB.ToString(CultureInfo.InvariantCulture) + "G",
        };
        await SendGuestAsync(guest.Target, HttpMethod.Put, $"{GuestPath(guest.Target)}/resize", form, ct);
    }

    // Clone and delete have no digest parameter. Check identity and state again immediately before the write.
    async Task<GuestConfig> RecheckAsync(GuestConfig before, CancellationToken ct)
    {
        var now = await GetGuestConfigAsync(before.Target, ct);
        if (string.IsNullOrEmpty(now.Digest) || before.Digest != now.Digest || before.Name != now.Name ||
            before.IsTemplate != now.IsTemplate || !string.IsNullOrEmpty(now.Lock))
            throw new ProxmoxException(L.T("Конфигурация изменилась или занята. Обновите данные и проверьте параметры."));
        return now;
    }

    public async Task CloneGuestAsync(GuestClone request, CancellationToken ct)
    {
        request.Validate();
        await FreeIdAsync(request.Id, ct);
        var source = await RecheckAsync(request.Original, ct);
        (request with { Original = source }).Validate();
        var form = new Dictionary<string, string>
        {
            ["newid"] = request.Id.ToString(CultureInfo.InvariantCulture),
            [request.Target.Container ? "hostname" : "name"] = request.Name,
            ["full"] = request.Linked ? "0" : "1",
        };
        if (request.Storage is not null) form["storage"] = request.Storage;
        if (request.Snapshot is not null) form["snapname"] = request.Snapshot;
        await SendGuestAsync(request.Target, HttpMethod.Post, $"{GuestPath(source.Target)}/clone", form, ct);
    }

    public async Task DeleteGuestAsync(GuestConfig guest, string confirmation, CancellationToken ct)
    {
        guest.CheckDelete(confirmation);
        var latest = await RecheckAsync(guest, ct);
        latest.CheckDelete(confirmation);
        // No force, lock override, purge or request to destroy unreferenced volumes.
        await SendGuestAsync(guest.Target, HttpMethod.Delete, GuestPath(guest.Target), null, ct);
        ForgetSamples(guest.Target.LocalId);
        _nodeOf.Remove(guest.Target.LocalId);
        _cfg.GuestLogins.Remove(guest.Target.LocalId);
    }
}
