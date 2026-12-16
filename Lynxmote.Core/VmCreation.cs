using System.Text.RegularExpressions;

namespace Lynxmote.Core;

public interface IVmCreator : IResourceSource
{
    Task<VmOptions> GetVmOptionsAsync(string node, CancellationToken ct);

    /// <summary>Completes only after the server reports a successful creation task.</summary>
    Task CreateVmAsync(VmCreateRequest request, CancellationToken ct);
}

public sealed record VmStorage(string Id, long? FreeBytes);
public sealed record VmOptions(int NextId, IReadOnlyList<VmStorage> Disks, IReadOnlyList<string> Isos,
    IReadOnlyList<string> Bridges, string? Warning = null)
{
    public IReadOnlyList<string> Templates { get; init; } = [];
}

public enum VmGuestOs { Linux, Windows11, Windows10, Other }

/// <summary>There may be a VM or an active task. Never repeat the POST on a lost response.</summary>
public sealed class GuestTaskUncertainException(string message, Exception? inner = null) : Exception(message, inner);

public sealed record VmCreateRequest(
    string Node, int Id, string Name, int Cores, int MemoryMiB, int DiskGiB, string Storage,
    VmGuestOs Os = VmGuestOs.Linux, string? Iso = null, string? Bridge = null, int? Vlan = null,
    bool Start = false, bool GuestAgent = false)
{
    public string LocalId => $"qemu/{Id}";
    public string DisplayName => $"{Id} · {Name}";

    // These values go into Proxmox property strings. Never interpret commas or extra keys as options.
    internal static bool ValidId(string value) =>
        Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*\z");
    internal static bool ValidIso(string value) =>
        Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*:iso/[^/,=\\\x00-\x1f]+[.][iI][sS][oO]\z");

    internal static string? IdentityProblem(string node, int id, string name)
    {
        if (!ValidId(node)) return L.T("Выберите ноду.");
        if (id is < 100 or > 999999999) return L.T("Укажите VM ID от 100 до 999999999.");
        if (name.Length is 0 or > 253 || name.Split('.').Any(part => part.Length is 0 or > 63 ||
            !Regex.IsMatch(part, @"\A[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?\z")))
            return L.T("Укажите имя в формате vm-112 или vm-112.example.org. Допустимы латинские буквы, цифры и дефисы внутри частей имени.");
        return null;
    }

    public string? Problem()
    {
        if (IdentityProblem(Node, Id, Name) is { } problem) return problem;
        if (!Enum.IsDefined(Os)) return L.T("Выберите гостевую ОС.");
        if (Cores < 1) return L.T("Укажите число ядер от 1.");
        if (MemoryMiB < 16) return L.T("Укажите объём памяти от 16 МиБ.");
        if (DiskGiB < 1) return L.T("Укажите размер диска от 1 ГиБ.");
        if (!ValidId(Storage)) return L.T("Выберите хранилище для диска.");
        if (Iso is not null && !ValidIso(Iso)) return L.T("Выберите ISO-образ на ноде.");
        if (Bridge is not null && !ValidId(Bridge)) return L.T("Выберите сетевой мост.");
        if (Vlan is not null && (Vlan is < 1 or > 4094 || Bridge is null))
            return L.T("Для VLAN выберите мост и укажите тег от 1 до 4094.");
        return null;
    }
}
