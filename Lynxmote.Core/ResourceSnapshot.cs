namespace Lynxmote.Core;

public enum ResourceKind { Node, Vm, Container }

public enum PowerAction { Start, Stop, Reboot, Snapshot }

/// <summary>One node, VM or container at a moment in time. Shape follows Proxmox /cluster/resources.</summary>
public sealed record ResourceSnapshot(
    string Id,
    string Name,
    ResourceKind Kind,
    string Node,
    bool Running,
    double? Cpu, // 0..1, null if no reading
    long MemUsed,
    long MemTotal,
    long DiskUsed,
    long DiskTotal,
    double? TempC, // read over SSH on real nodes
    long? NetIn, // bytes/s, unknown until the second counter sample
    long? NetOut,
    int? Connections, // needs SSH on real nodes
    TimeSpan Uptime,
    string? Note = null, // why a real node's SSH figures or a VM's disk are missing, e.g. no saved SSH login
    bool NeedsLogin = false,
    bool CpuFromSsh = false,
    bool MemoryFromSsh = false,
    DateTime? SshReadAt = null,
    DateTime? DiskReadAt = null,
    string? GuestIps = null, // measured inside the guest
    bool Agentless = false,
    string? SuggestedAddress = null,
    bool GuestSshOnline = false);

/// <summary>Where snapshots come from: the demo cluster or a real Proxmox server.</summary>
public interface IResourceSource
{
    /// <summary>Stable id, used to remember which tab a resource belongs to.</summary>
    string Key { get; }
    string Title { get; }
    TimeSpan Interval { get; }
    Task<IReadOnlyList<ResourceSnapshot>> FetchAsync(CancellationToken ct);
    Task<string> ApplyAsync(string id, PowerAction action, CancellationToken ct);

    /// <summary>IPv4 addresses of a node, container or VM, comma-separated; null when the server can't tell.</summary>
    Task<string?> AddressAsync(string id, string node, CancellationToken ct);
}
