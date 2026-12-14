using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Lynxmote.Core;

/// <summary>Read-only requests for a Windows VM already accepting OpenSSH logins. The caller supplies no script text.</summary>
public static class WindowsGuest
{
    const string PowerShell = "powershell.exe -NoLogo -NoProfile -NonInteractive -Command \""
        + "[Console]::OutputEncoding=[Text.UTF8Encoding]::new(); ";
    const string Drives = "Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' ";
    const string Json = " | ConvertTo-Json -Compress";

    public const string Command = PowerShell + Drives + "| Select-Object DeviceID,Size,FreeSpace" + Json
        + "; Get-NetIPAddress -AddressFamily IPv4 -AddressState Preferred | Select-Object IPAddress" + Json + "\"";
    public const string Connections = PowerShell + "Get-NetTCPConnection -ErrorAction Stop | Where-Object State -eq Established "
        + "| Select-Object LocalAddress,LocalPort,RemoteAddress,RemotePort,OwningProcess" + Json + "\"";
    public const string ListDrives = PowerShell + Drives + "-ErrorAction Stop | Select-Object DeviceID" + Json + "\"";
    public const string ListFolder = PowerShell + "[Console]::InputEncoding=[Text.UTF8Encoding]::new(); "
        + "Get-ChildItem -LiteralPath ([Console]::ReadLine()) -Force -ErrorAction Stop | Select-Object Name,PSIsContainer" + Json + "\"";

    // PowerShell emits one object for a single item, an array for several items and nothing for an empty list.
    static IEnumerable<JsonElement> Items(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonElement value;
            try { value = JsonSerializer.Deserialize<JsonElement>(line.TrimStart('\uFEFF')); }
            catch (JsonException) { continue; } // a banner or a warning is not a measurement
            if (value.ValueKind == JsonValueKind.Object) yield return value;
            if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object) yield return item;
        }
    }

    static string? Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static long? Number(JsonElement item, string key) =>
        item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : null;

    public static GuestReading Parse(string output)
    {
        long total = 0, used = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ips = new List<string>();
        foreach (var item in Items(output))
        {
            if (Text(item, "DeviceID") is { Length: > 0 } disk && Number(item, "Size") is long t and > 0
                && Number(item, "FreeSpace") is long f && f <= t && t <= long.MaxValue - total && seen.Add(disk))
            {
                total += t;
                used += t - f;
            }
            if (IPAddress.TryParse(Text(item, "IPAddress"), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
                && !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ips.Contains(ip.ToString()))
                ips.Add(ip.ToString());
        }
        return new(used, total, ips.Count == 0 ? null : string.Join(", ", ips), default);
    }

    public static List<NetConnection> ParseConnections(string output)
    {
        static string Address(string host, long port) => host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        var list = new List<NetConnection>();
        foreach (var item in Items(output))
            if (Text(item, "LocalAddress") is { } local && Number(item, "LocalPort") is long localPort
                && Text(item, "RemoteAddress") is { } peer && Number(item, "RemotePort") is long peerPort)
                list.Add(new("tcp", Address(local, localPort), Address(peer, peerPort),
                    Number(item, "OwningProcess") is long pid ? $"PID {pid}" : ""));
        return list;
    }

    public static IReadOnlyList<(string Name, bool IsFolder)> ParseFiles(string output)
    {
        var list = new List<(string Name, bool IsFolder)>();
        foreach (var item in Items(output))
        {
            if (Text(item, "DeviceID") is { Length: 2 } drive && char.IsAsciiLetter(drive[0]) && drive[1] == ':')
                list.Add((drive, true));
            else if (Text(item, "Name") is { Length: > 0 } name && name is not ("." or "..")
                     && name.IndexOfAny(['/', '\\', '\r', '\n', ':', '\0']) == -1)
                list.Add((name, item.TryGetProperty("PSIsContainer", out var d) && d.ValueKind == JsonValueKind.True));
        }
        return list.OrderByDescending(f => f.IsFolder).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
