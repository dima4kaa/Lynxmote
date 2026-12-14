using Lynxmote.Core;

namespace Lynxmote.Tests;

public class WindowsGuestTests
{
    [Fact]
    public void One_disk_and_multiple_addresses_are_read_even_with_a_banner()
    {
        var reading = WindowsGuest.Parse("""
            Windows Server
            {"DeviceID":"C:","Size":214748364800,"FreeSpace":107374182400}
            [{"IPAddress":"127.0.0.1"},{"IPAddress":"192.168.10.11"},{"IPAddress":"192.168.10.12"}]
            """);
        Assert.Equal(200L << 30, reading.DiskTotal);
        Assert.Equal(100L << 30, reading.DiskUsed);
        Assert.Equal("192.168.10.11, 192.168.10.12", reading.Ips);
        Assert.Null(reading.Load.Cpu); // keep Proxmox CPU/RAM on Windows
        Assert.Equal(0, reading.Load.MemTotal);
    }

    [Fact]
    public void Multiple_drives_count_once_and_unknown_free_space_does_not_mean_full()
    {
        var reading = WindowsGuest.Parse("""
            [{"DeviceID":"c:","Size":4096,"FreeSpace":1024},{"DeviceID":"C:","Size":4096,"FreeSpace":1024},{"DeviceID":"D:","Size":512,"FreeSpace":0},{"DeviceID":"E:","Size":1000,"FreeSpace":null},{"DeviceID":"F:","Size":1000,"FreeSpace":1001}]
            {"IPAddress":"10.0.0.18"}
            """);
        Assert.Equal(4608, reading.DiskTotal);
        Assert.Equal(3584, reading.DiskUsed);
        Assert.Equal("10.0.0.18", reading.Ips);
        Assert.Equal(0, WindowsGuest.Parse("no permission").DiskTotal);
    }

    [Fact]
    public void Files_and_connections_handle_single_items_and_unicode()
    {
        var files = WindowsGuest.ParseFiles("""
            [{"Name":"test.txt","PSIsContainer":false},{"Name":"Материалы [1]","PSIsContainer":true},{"Name":"..","PSIsContainer":true}]
            """);
        Assert.Equal([("Материалы [1]", true), ("test.txt", false)], files);
        Assert.Equal(("C:", true), Assert.Single(WindowsGuest.ParseFiles("""{"DeviceID":"C:"}""")));
        var socket = Assert.Single(WindowsGuest.ParseConnections("""
            {"LocalAddress":"2001:db8::1","LocalPort":22,"RemoteAddress":"2001:db8::2","RemotePort":40555,"OwningProcess":215}
            """));
        Assert.Equal(new NetConnection("tcp", "[2001:db8::1]:22", "[2001:db8::2]:40555", "PID 215"), socket);
        Assert.Empty(WindowsGuest.ParseConnections(""));
    }

    [Fact]
    public void Direct_windows_commands_never_go_through_posix_shell_or_qm()
    {
        foreach (var command in new[] { WindowsGuest.Command, WindowsGuest.Connections, WindowsGuest.ListFolder, "hostname" })
            Assert.Equal(command, Shell.Compose(command, "/tmp", TerminalTarget.DirectWindows, 100, false, true));
    }
}
