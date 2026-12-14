using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Lynxmote.Core;

public sealed record CommandResult(string Output, int ExitCode, TimeSpan Duration);

/// <summary>
/// Runs one command at a time on a server. Commands are independent; only the working folder carries over,
/// so interactive programs (top, nano) don't work: use their batch forms (top -bn1).
/// </summary>
public interface ITerminal : IDisposable
{
    string Prompt { get; }
    Task<CommandResult> RunAsync(string command, CancellationToken ct);
}

public enum TerminalTarget { Node, Container, Vm, DirectWindows }

public static class Shell
{
    public static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    public static bool IsCd(string command) => command == "cd" || command.StartsWith("cd ");

    public static bool UsesSudo(string command) => Regex.IsMatch(command, @"\bsudo\b");

    /// <summary>Full-screen programs require a PTY instead of the single-command mode.</summary>
    public static string? FullScreen(string command) =>
        Regex.Match(command, @"^(sudo\s+)?(nano|vi|vim|htop|mc|tmux|screen|watch)\b") is { Success: true } m ? m.Groups[2].Value : null;

    /// <summary>The line sent to the node: keeps the working folder and reaches into guests via pct/qm.</summary>
    /// <param name="root">Logged in as root (always so inside a guest reached with pct/qm).</param>
    /// <param name="sudoPassword">The caller writes the user's password to stdin, for sudo to check once.</param>
    public static string Compose(string command, string cwd, TerminalTarget target, int vmid, bool root = true, bool sudoPassword = false)
    {
        if (target == TerminalTarget.DirectWindows) return command;
        var inner = cwd == "~" ? command : $"cd {Quote(cwd)} && {command}";
        // root needs no sudo, and a Proxmox node or a bare container doesn't even have it installed.
        if (root && UsesSudo(command)) inner = "command -v sudo >/dev/null || sudo() { \"$@\"; }; " + inner;
        // fdisk, service, reboot live in sbin, which a plain user's PATH lacks without a login shell.
        if (!root) inner = "PATH=\"$PATH:/usr/local/sbin:/usr/sbin:/sbin\"; " + inner;
        // stdin is closed everywhere: a command that asks a question fails at once instead of hanging forever.
        return target switch
        {
            // sudo has no terminal to ask on: it checks the password from stdin once and remembers it for this line.
            TerminalTarget.Node when sudoPassword => $"{{ sudo -S -p '' -v && {{ {inner}\n}} </dev/null; }} 2>&1",
            TerminalTarget.Node => $"{{ {inner}\n}} </dev/null 2>&1",
            TerminalTarget.Container => $"pct exec {vmid} -- bash -lc {Quote(inner + " 2>&1")} </dev/null",
            _ => $"qm guest exec {vmid} -- bash -lc {Quote(inner + " 2>&1")}",
        };
    }

    /// <summary>
    /// What a login shell prints before the first prompt (Ubuntu's welcome, Debian's notice). Commands here run
    /// without a login shell, so the server never sends it by itself: read the files it is made of.
    /// </summary>
    public const string Greeting = "cat /run/motd.dynamic /etc/motd 2>/dev/null";

    /// <summary>Lists a folder for the file tree: one name per line, folders end with "/", links are followed.</summary>
    public static string ListCommand(string path) => $"ls -1ApL -- {Quote(path)} 2>/dev/null";

    /// <summary>Folders first, then files, each by name.</summary>
    public static IReadOnlyList<(string Name, bool IsFolder)> ParseList(string output) => output
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(line => (Name: line.TrimEnd('/'), IsFolder: line.EndsWith('/')))
        .Where(e => e.Name.Length > 0)
        .OrderBy(e => !e.IsFolder).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>qm guest exec answers with JSON; anything else is qm's own error (e.g. no guest agent).</summary>
    public static (string Output, int ExitCode) ParseGuestExec(string text, int exitCode)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            var output = (r.TryGetProperty("out-data", out var o) ? o.GetString() : "") +
                         (r.TryGetProperty("err-data", out var e) ? e.GetString() : "");
            return (output, r.TryGetProperty("exitcode", out var c) ? c.GetInt32() : exitCode);
        }
        catch (JsonException)
        {
            return (text, exitCode);
        }
    }

    /// <summary>
    /// pct and qm complain on their own stderr, outside the guest's "2>&amp;1": without it a stopped guest
    /// or a missing agent looks like every command silently failing with code 255.
    /// </summary>
    public static string Merge(string output, string error) =>
        error.Length == 0 ? output : output.Length == 0 ? error : output.TrimEnd('\n') + "\n" + error;

    /// <summary>qm guest exec failed with "No QEMU guest agent configured" or "QEMU guest agent is not running".</summary>
    public static bool NoAgent(string output) => output.Contains("guest agent", StringComparison.OrdinalIgnoreCase);
}

public sealed record SshConnectResult(SshTerminal? Terminal, string? UnknownHostKey = null, string? Error = null);

/// <summary>SSH to a Proxmox node; containers and VMs are reached from the node with pct exec / qm guest exec.</summary>
public sealed class SshTerminal : ITerminal
{
    readonly SshClient _ssh;
    readonly string _user, _label;
    readonly string? _password; // for sudo, which can't ask without a real terminal
    readonly TerminalTarget _target;
    readonly Func<bool>? _agentAllowed;
    readonly int _vmid;
    string _cwd = "~";

    SshTerminal(SshClient ssh, string user, string? password, string label, TerminalTarget target, int vmid, Func<bool>? agentAllowed) =>
        (_ssh, _user, _password, _label, _target, _vmid, _agentAllowed) = (ssh, user, password, label, target, vmid, agentAllowed);

    static string AgentDisabled => L.T("Режим без агента включён. Откройте окно заново и войдите по SSH в саму VM.");

    public bool IsWindows => _target == TerminalTarget.DirectWindows;
    public string Prompt => IsWindows ? $"{_user}@{_label}>" : $"{_user}@{_label}:{_cwd}{(_user == "root" ? "#" : "$")}";

    /// <summary>A PTY must connect directly to its target. A shell on a VM's parent node would control the wrong machine.</summary>
    public Task<InteractiveShell> OpenShellAsync(TerminalSize size, CancellationToken ct)
    {
        if (_target is not (TerminalTarget.Node or TerminalTarget.DirectWindows)) throw new InvalidOperationException("Interactive SSH requires a direct connection.");
        _ssh.KeepAliveInterval = TimeSpan.FromSeconds(30);
        return Task.Run(() => new InteractiveShell(_ssh, size), ct);
    }

    /// <param name="password">Empty or null: only this Windows user's SSH key is tried.</param>
    /// <param name="pinnedHostKey">SHA-256 fingerprint the user confirmed for this host; null on first contact.</param>
    public static async Task<SshConnectResult> ConnectAsync(
        string host, string user, string? password, string? pinnedHostKey,
        string label, TerminalTarget target, int vmid, CancellationToken ct, Func<bool>? agentAllowed = null)
    {
        if (target == TerminalTarget.Vm && agentAllowed?.Invoke() == false) return new(null, Error: AgentDisabled);
        SshClient client;
        try
        {
            if (SshLogin.Info(host, user, password) is not { } info)
                return new(null, Error: L.T("Введите пароль: SSH-ключа на этом компьютере нет"));
            client = new SshClient(info);
        }
        catch (ArgumentException e) // empty address or user
        {
            return new(null, Error: e.Message);
        }
        string? seen = null;
        client.HostKeyReceived += (_, e) =>
        {
            seen = e.FingerPrintSHA256;
            e.CanTrust = pinnedHostKey is not null && seen == pinnedHostKey;
        };
        try
        {
            await client.ConnectAsync(ct);
            return new(new SshTerminal(client, user, password, label, target, vmid, agentAllowed));
        }
        catch (Exception e)
        {
            client.Dispose();
            Log.Write($"ssh {user}@{host}", "connect failed: " + e);
            if (seen is not null && seen != pinnedHostKey) return new(null, UnknownHostKey: seen);
            return new(null, Error: e is SshAuthenticationException ? L.T("Неверный логин или пароль") : e.Message);
        }
    }

    public Task<CommandResult> RunAsync(string command, CancellationToken ct) => ExecuteAsync(command, null, ct);

    /// <summary>A folder name is data sent to ReadLine, never part of a PowerShell command.</summary>
    public Task<CommandResult> ListWindowsAsync(string path, CancellationToken ct)
    {
        if (!IsWindows) throw new InvalidOperationException();
        return path == "/" ? ExecuteAsync(WindowsGuest.ListDrives, null, ct)
            : ExecuteAsync(WindowsGuest.ListFolder, path.Trim('/').Replace('/', '\\') + "\\", ct);
    }

    async Task<CommandResult> ExecuteAsync(string command, string? input, CancellationToken ct)
    {
        // A terminal or a file tree can outlive a change of mode in the main window.
        if (_target == TerminalTarget.Vm && _agentAllowed?.Invoke() == false)
            throw new InvalidOperationException(AgentDisabled);
        var sw = Stopwatch.StartNew();
        var isCd = !IsWindows && Shell.IsCd(command);
        var root = _user == "root";
        var sudo = !root && _target == TerminalTarget.Node && !string.IsNullOrEmpty(_password) && Shell.UsesSudo(command);
        // Inside a guest pct/qm make everyone root (and need root on the node themselves).
        using var cmd = _ssh.CreateCommand(Shell.Compose(isCd ? command + " && pwd" : command, _cwd, _target, _vmid,
            root || _target != TerminalTarget.Node, sudo));
        var run = cmd.ExecuteAsync(ct);
        if (sudo || input is not null)
        {
            using var stdin = cmd.CreateInputStream();
            stdin.Write(Encoding.UTF8.GetBytes((sudo ? _password : input) + "\n"));
        }
        await run;
        var output = cmd.Result;
        var code = cmd.ExitStatus ?? -1;
        if (_target == TerminalTarget.Vm) (output, code) = Shell.ParseGuestExec(output, code);
        output = Shell.Merge(output, cmd.Error);
        if (isCd && code == 0)
        {
            _cwd = output.Trim().Split('\n')[^1];
            output = "";
        }
        return new(output.TrimEnd(), code, sw.Elapsed);
    }

    public void Dispose() => _ssh.Dispose();
}

/// <summary>Pretend shell for the demo cluster, answers a handful of common admin commands.</summary>
public sealed class DemoTerminal(string host, Func<string, string?>? reading = null) : ITerminal
{
    // What the folder tree shows in the demo; folders missing here are empty.
    static readonly Dictionary<string, string> Folders = new()
    {
        ["/"] = "bin/\nboot/\netc/\nhome/\nroot/\ntmp/\nusr/\nvar/",
        ["/etc"] = "network/\npve/\nfstab\nhostname\nhosts",
        ["/etc/network"] = "interfaces",
        ["/etc/pve"] = "lxc/\nnodes/\nqemu-server/\nstorage.cfg\nuser.cfg",
        ["/root"] = "backup/\nscripts/\nnotes.txt",
        ["/root/scripts"] = "backup.sh\nupdate.sh",
        ["/var"] = "lib/\nlog/",
        ["/var/lib"] = "vz/",
        ["/var/lib/vz"] = "dump/\nimages/\ntemplate/",
        ["/var/log"] = "pve/\nauth.log\nsyslog",
    };

    string _cwd = "~";

    public string Prompt => $"root@{host}:{_cwd}#";

    public async Task<CommandResult> RunAsync(string command, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        await Task.Delay(120 + Random.Shared.Next(200), ct); // feels like a network round trip
        var parts = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (reading?.Invoke(parts[0]) is { } live) return new(live, 0, sw.Elapsed);
        var arg = parts.Length > 1 ? parts[1].Trim() : "";
        var (output, code) = parts[0] switch
        {
            "cd" => Cd(arg),
            "pwd" => (_cwd == "~" ? "/root" : _cwd, 0),
            "whoami" => ("root", 0),
            "hostname" => (host, 0),
            "echo" => (arg, 0),
            "ls" when arg.StartsWith("-1ApL -- '") => (Folders.GetValueOrDefault(arg.Split('\'')[1], ""), 0),
            "ls" => ("backup  scripts  notes.txt", 0),
            "cat" when command == Shell.Greeting => ($"Linux {host} 6.8.12-10-pve #1 SMP PREEMPT_DYNAMIC PMX 6.8.12-10 x86_64\n\nThe programs included with the Debian GNU/Linux system are free software;\nthe exact distribution terms for each program are described in the\nindividual files in /usr/share/doc/*/copyright.", 0),
            "uptime" => ($" {DateTime.Now:HH:mm:ss} up 79 days,  3:12,  1 user,  load average: 0.42, 0.37, 0.35", 0),
            "df" => ("""
                Filesystem            Size  Used Avail Use% Mounted on
                /dev/mapper/pve-root   94G   38G   52G  43% /
                /dev/nvme0n1p2        1.0G   12M 1012M   2% /boot/efi
                local-lvm             1.8T  812G  1.0T  45% /var/lib/vz
                """, 0),
            "free" => ("""
                               total        used        free      shared  buff/cache   available
                Mem:           125Gi        25Gi        88Gi       1.1Gi        13Gi        99Gi
                Swap:          8.0Gi          0B       8.0Gi
                """, 0),
            "pveversion" => ("pve-manager/8.4.1 (running kernel: 6.8.12-10-pve)", 0),
            "qm" => ("""
                      VMID NAME                 STATUS     MEM(MB)    BOOTDISK(GB) PID
                       100 web-frontend         running    8192              80.00 2211
                       101 db-postgres          running    32768            500.00 2304
                       106 win-srv-2022         stopped    16384            200.00 0
                """, 0),
            "pct" => ("""
                VMID       Status     Lock         Name
                103        running                 nextcloud
                104        running                 dns-01
                110        running                 backup
                """, 0),
            "ss" => ("""
                tcp   0      0      10.0.10.11:8006    10.0.10.50:51234   users:(("pveproxy worker",pid=2231,fd=12))
                tcp   0      0      10.0.10.11:22      10.0.10.50:50122   users:(("sshd",pid=1904,fd=4))
                tcp   0      0      10.0.10.11:5432    10.0.10.21:40418   users:(("postgres",pid=3310,fd=9))
                tcp   0      0      10.0.10.11:443     10.0.20.7:61002    users:(("nginx",pid=1288,fd=17))
                udp   0      0      10.0.10.11:123     10.0.0.1:123       users:(("chronyd",pid=812,fd=6))
                """, 0),
            "systemctl" => ("""
                ● pveproxy.service - PVE API Proxy Server
                     Loaded: loaded (/lib/systemd/system/pveproxy.service; enabled)
                     Active: active (running) since Mon 2026-08-10 09:14:02 MSK; 2 months 18 days ago
                """, 0),
            _ => (L.F("bash: {0}: команда недоступна в демо-режиме\nПопробуйте: uptime, df -h, free -h, qm list, pct list, pveversion, ls, cd, pwd", parts[0]), 127),
        };
        return new(output, code, sw.Elapsed);
    }

    (string, int) Cd(string arg)
    {
        _cwd = arg is "" or "~" ? "~" : arg.StartsWith('/') ? arg : (_cwd == "~" ? "/root/" : _cwd + "/") + arg;
        return ("", 0);
    }

    public void Dispose() { }
}
