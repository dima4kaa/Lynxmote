using System.Runtime.Versioning;

namespace Lynxmote.App;

/// <summary>Two activation signals, local to the current Windows user and login session. No server data is exchanged.</summary>
internal sealed class DesktopInstance : IDisposable
{
    readonly EventWaitHandle _open, _demo;
    RegisteredWaitHandle? _onOpen, _onDemo;
    public bool IsFirst { get; }

    [SupportedOSPlatform("windows")]
    public DesktopInstance(string name)
    {
        var scope = new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true };
        _demo = new(false, EventResetMode.AutoReset, name + ".OpenDemo", scope);
        _open = new(false, EventResetMode.AutoReset, name + ".Open", scope, out var created);
        IsFirst = created;
    }

    public void Activate(bool openDemo) => (openDemo ? _demo : _open).Set();

    public void Listen(Action<bool> activate)
    {
        _onOpen = ThreadPool.RegisterWaitForSingleObject(_open, (_, _) => activate(false), null, Timeout.Infinite, false);
        _onDemo = ThreadPool.RegisterWaitForSingleObject(_demo, (_, _) => activate(true), null, Timeout.Infinite, false);
    }

    public void Dispose()
    {
        _onOpen?.Unregister(null);
        _onDemo?.Unregister(null);
        _open.Dispose();
        _demo.Dispose();
    }
}
