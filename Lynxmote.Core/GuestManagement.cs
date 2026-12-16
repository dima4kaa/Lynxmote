using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Lynxmote.Core;

public interface IGuestManager : IVmCreator
{
    IReadOnlyList<GuestTemplate> Templates { get; }
    Task<VmOptions> GetContainerOptionsAsync(string node, CancellationToken ct);
    Task CreateContainerAsync(ContainerCreateRequest request, CancellationToken ct);
    Task<GuestConfig> GetGuestConfigAsync(GuestTarget target, CancellationToken ct);
    Task<IReadOnlyList<string>> GetBridgesAsync(string node, CancellationToken ct);
    Task<CloneOptions> GetCloneOptionsAsync(GuestTarget target, CancellationToken ct);
    Task UpdateGuestAsync(GuestUpdate request, CancellationToken ct);
    Task ResizeDiskAsync(DiskResize request, CancellationToken ct);
    Task CloneGuestAsync(GuestClone request, CancellationToken ct);
    Task DeleteGuestAsync(GuestConfig guest, string confirmation, CancellationToken ct);
}

public sealed record GuestTarget(string Node, ResourceKind Kind, int Id)
{
    public bool Container => Kind == ResourceKind.Container;
    public string Type => Container ? "LXC" : "VM";
    public string LocalId => (Container ? "lxc/" : "qemu/") + Id;
    public void Validate()
    {
        if (Kind is not (ResourceKind.Vm or ResourceKind.Container) || Id is < 100 or > 999999999 || !VmCreateRequest.ValidId(Node))
            throw new ProxmoxException(L.T("Выберите VM или контейнер на доступной ноде."));
    }
}

public sealed record GuestTemplate(GuestTarget Target, string Name);
public sealed record GuestDiskInfo(string Key, string Storage, decimal SizeGiB);
public sealed record GuestNetwork(string Key, string Value)
{
    public string? Get(string name) => Value.Split(',').FirstOrDefault(p => p.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    // Keep the address, NIC model, firewall, IPv6 and vendor-specific flags exactly as received.
    internal static string Change(string value, string name, string? replacement)
    {
        var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        var index = parts.FindIndex(p => p.StartsWith(name + "=", StringComparison.Ordinal));
        if (replacement is null)
        {
            if (index >= 0) parts.RemoveAt(index);
        }
        else if (index >= 0) parts[index] = name + "=" + replacement;
        else parts.Add(name + "=" + replacement);
        return string.Join(',', parts);
    }
}

public sealed record GuestConfig(GuestTarget Target, string Name, string Digest, int? Cores, int MemoryMiB,
    int SwapMiB, bool OnBoot, bool Running, IReadOnlyList<GuestDiskInfo> Disks, IReadOnlyList<GuestNetwork> Networks,
    bool IsTemplate = false, bool Protected = false, string? Lock = null, string? MemorySpec = null)
{
    public string DisplayName => $"{Target.Id} · {Name}";
    public string? ModificationProblem()
    {
        if (IsTemplate) return L.T("Из шаблона можно создать копию. Изменение самого шаблона недоступно.");
        if (!string.IsNullOrEmpty(Lock)) return L.F("Ресурс заблокирован задачей Proxmox ({0}).", Lock);
        if (string.IsNullOrEmpty(Digest)) return L.T("Нет версии конфигурации. Обновите данные перед изменением.");
        return null;
    }

    public string? DeletionProblem()
    {
        if (ModificationProblem() is { } problem) return problem;
        if (Protected) return L.T("В Proxmox включена защита от удаления.");
        if (Running) return L.T("Сначала штатно завершите работу гостевой системы.");
        return null;
    }

    public void CheckDelete(string confirmation)
    {
        Target.Validate();
        if (DeletionProblem() is { } problem) throw new ProxmoxException(problem);
        if (confirmation != Target.Id.ToString(CultureInfo.InvariantCulture))
            throw new ProxmoxException(L.F("Для удаления введите ID {0}.", Target.Id));
    }
}

public sealed record ContainerCreateRequest(string Node, int Id, string Name, int Cores, int MemoryMiB,
    int SwapMiB, int DiskGiB, string Storage, string Template, string? Bridge = null, int? Vlan = null,
    string? IPv4 = null, string? Gateway = null, bool Start = false, string? Password = null, string? PublicKey = null)
{
    public GuestTarget Target => new(Node, ResourceKind.Container, Id);
    public override string ToString() => $"{Node} · {Id} · {Name}";

    internal static bool ValidTemplate(string value) =>
        Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*:vztmpl/[A-Za-z0-9][A-Za-z0-9_.+~-]*\.tar(?:\.(?:gz|xz|zst|bz2))?\z");

    public string? Problem(bool demo = false)
    {
        if (VmCreateRequest.IdentityProblem(Node, Id, Name) is { } problem) return problem;
        if (!ValidTemplate(Template)) return L.T("Выберите шаблон контейнера из хранилища ноды.");
        if (Cores < 1) return L.T("Укажите число ядер от 1.");
        if (MemoryMiB < 16) return L.T("Укажите объём памяти от 16 МиБ.");
        if (SwapMiB < 0) return L.T("Укажите подкачку в МиБ или 0.");
        if (DiskGiB < 1) return L.T("Укажите размер диска от 1 ГиБ.");
        if (!VmCreateRequest.ValidId(Storage)) return L.T("Выберите хранилище для диска.");
        if (GuestNetworkChange.Problem(Bridge, Vlan, IPv4, Gateway) is { } network) return network;
        if (demo) return null;
        if (string.IsNullOrEmpty(Password) && string.IsNullOrWhiteSpace(PublicKey))
            return L.T("Укажите пароль root или открытый ключ SSH.");
        if (Password is { Length: > 0 and < 5 } || Password is not null && Password.Any(char.IsControl))
            return L.T("Пароль должен содержать не менее 5 символов без переносов строк.");
        if (!string.IsNullOrEmpty(PublicKey) && !Regex.IsMatch(PublicKey,
            @"\A(?:ssh-(?:rsa|ed25519)|ecdsa-sha2-nistp(?:256|384|521)|sk-[\w-]+@openssh\.com) [A-Za-z0-9+/]+={0,2}(?: [^\r\n]*)?\z"))
            return L.T("Вставьте одну строку открытого ключа OpenSSH из файла .pub.");
        return null;
    }
}

public sealed record GuestNetworkChange(string Key, string? Bridge, int? Vlan, string? IPv4 = null, string? Gateway = null)
{
    static bool IsIPv4(string s) => Regex.IsMatch(s, @"\A(?:[0-9]{1,3}\.){3}[0-9]{1,3}\z")
        && IPAddress.TryParse(s, out var address) && address.ToString() == s;

    internal static string? Problem(string? bridge, int? vlan, string? ip, string? gateway)
    {
        if (bridge is not null && !VmCreateRequest.ValidId(bridge)) return L.T("Выберите сетевой мост.");
        if (vlan is not null && (vlan is < 1 or > 4094 || bridge is null))
            return L.T("Для VLAN выберите мост и укажите тег от 1 до 4094.");
        if (ip is not (null or "dhcp" or "manual"))
        {
            var parts = ip.Split('/');
            if (parts.Length != 2 || !IsIPv4(parts[0]) || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var mask) ||
                mask > 32 || parts[1].Length > 2)
                return L.T("Укажите IPv4 с длиной префикса, например 192.168.1.25/24.");
        }
        if (gateway is not null && (!IsIPv4(gateway) || ip is null or "dhcp" or "manual"))
            return L.T("Шлюз доступен для статического IPv4. Пример адреса шлюза — 192.168.1.1.");
        return null;
    }

    internal string? Updated(GuestConfig guest)
    {
        var original = guest.Networks.FirstOrDefault(n => n.Key == Key);
        if (!Regex.IsMatch(Key, @"\Anet[0-9]+\z") || original is null && (Key != "net0" || guest.Networks.Count > 0))
            throw new ProxmoxException(L.T("Сетевой адаптер изменился. Обновите данные."));
        if (original is null && Bridge is null) return null;
        var addressChanged = guest.Target.Container && (original?.Get("ip") != IPv4 || original?.Get("gw") != Gateway);
        if (Problem(Bridge, Vlan, addressChanged ? IPv4 : null, addressChanged ? Gateway : null) is { } problem)
            throw new ProxmoxException(problem);
        var value = original?.Value ?? (guest.Target.Container ? "name=eth0" : "virtio");
        if (original?.Get("bridge") != Bridge) value = GuestNetwork.Change(value, "bridge", Bridge);
        if (original?.Get("tag") != Vlan?.ToString()) value = GuestNetwork.Change(value, "tag", Vlan?.ToString());
        if (addressChanged)
        {
            if (original?.Get("ip") != IPv4) value = GuestNetwork.Change(value, "ip", IPv4);
            if (original?.Get("gw") != Gateway) value = GuestNetwork.Change(value, "gw", Gateway);
        }
        return value != original?.Value ? value : null;
    }
}

public sealed record GuestUpdate(GuestConfig Original, string Name, int? Cores, int MemoryMiB, int SwapMiB,
    bool OnBoot, IReadOnlyList<GuestNetworkChange>? Networks = null)
{
    public Dictionary<string, string> Changes()
    {
        var old = Original;
        old.Target.Validate();
        if (old.ModificationProblem() is { } problem) throw new ProxmoxException(problem);
        bool lxc = old.Target.Container;
        var changes = new Dictionary<string, string>();
        if (Name != old.Name)
        {
            if (VmCreateRequest.IdentityProblem(old.Target.Node, old.Target.Id, Name) is { } invalid) throw new ProxmoxException(invalid);
            changes[lxc ? "hostname" : "name"] = Name;
        }
        if (Cores != old.Cores)
        {
            if (Cores is null && lxc) changes["delete"] = "cores";
            else if (Cores is null or < 1) throw new ProxmoxException(L.T("Укажите число ядер от 1."));
            else changes["cores"] = Cores.Value.ToString(CultureInfo.InvariantCulture);
        }
        if (MemoryMiB != old.MemoryMiB)
        {
            if (MemoryMiB < 16) throw new ProxmoxException(L.T("Укажите объём памяти от 16 МиБ."));
            var value = MemoryMiB.ToString(CultureInfo.InvariantCulture);
            var spec = old.MemorySpec;
            var comma = spec?.IndexOf(',') ?? -1;
            changes["memory"] = spec?.Contains("current=") == true ? GuestNetwork.Change(spec, "current", value)
                : comma >= 0 ? value + spec![comma..] : value;
        }
        if (lxc && SwapMiB != old.SwapMiB)
        {
            if (SwapMiB < 0) throw new ProxmoxException(L.T("Укажите подкачку в МиБ или 0."));
            changes["swap"] = SwapMiB.ToString(CultureInfo.InvariantCulture);
        }
        if (OnBoot != old.OnBoot) changes["onboot"] = OnBoot ? "1" : "0";
        foreach (var network in Networks ?? [])
            if (network.Updated(old) is { } adapter) changes[network.Key] = adapter;
        if (changes.Count == 0) throw new ProxmoxException(L.T("Параметры не изменились."));
        return changes;
    }
}

public sealed record DiskResize(GuestConfig Original, string Disk, int SizeGiB)
{
    public void Validate()
    {
        Original.Target.Validate();
        if (Original.ModificationProblem() is { } problem) throw new ProxmoxException(problem);
        var drive = Original.Disks.SingleOrDefault(d => d.Key == Disk);
        if (drive is null || drive.SizeGiB <= 0 || SizeGiB <= drive.SizeGiB)
            throw new ProxmoxException(L.T("Новый размер диска должен быть больше текущего."));
    }
}

public sealed record CloneOptions(int NextId, IReadOnlyList<VmStorage> Disks, IReadOnlyList<string> Snapshots);

public sealed record GuestClone(GuestConfig Original, int Id, string Name, bool Linked = false,
    string? Storage = null, string? Snapshot = null)
{
    public GuestTarget Target => Original.Target with { Id = Id };
    public void Validate()
    {
        Original.Target.Validate();
        if (VmCreateRequest.IdentityProblem(Target.Node, Id, Name) is { } problem) throw new ProxmoxException(problem);
        if (Original.Target.Id == Id) throw new ProxmoxException(L.F("VM ID {0} уже занят.", Id));
        if (!string.IsNullOrEmpty(Original.Lock)) throw new ProxmoxException(L.F("Ресурс заблокирован задачей Proxmox ({0}).", Original.Lock));
        if (Linked && (!Original.IsTemplate || Storage is not null || Snapshot is not null))
            throw new ProxmoxException(L.T("Связанную копию можно создать только из шаблона на исходном хранилище."));
        if (Storage is not null && !VmCreateRequest.ValidId(Storage)) throw new ProxmoxException(L.T("Выберите хранилище для диска."));
        if (Snapshot is not null && (!VmCreateRequest.ValidId(Snapshot) || Snapshot == "current"))
            throw new ProxmoxException(L.T("Выберите снапшот."));
        if (Target.Container && Original.Running && Snapshot is null)
            throw new ProxmoxException(L.T("Для работающего LXC выберите снапшот или сначала завершите работу контейнера."));
    }
}
