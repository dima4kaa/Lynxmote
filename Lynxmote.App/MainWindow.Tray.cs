using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Lynxmote.Core;

namespace Lynxmote.App;

internal readonly record struct TrayMessage(string Title, string Body, Severity Severity)
{
    // NOTIFYICONDATAW includes the trailing zero in its 64/256 UTF-16 character buffers.
    static string Fit(string value, int limit)
    {
        value = value.Replace('\0', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (value.Length <= limit) return value;
        var end = limit - 1;
        if (char.IsHighSurrogate(value[end - 1])) end--;
        return value[..end] + "…";
    }

    public static TrayMessage From(AlertEvent alert, int count)
    {
        var title = Fit("Lynxmote · " + alert.ResourceName, 63);
        var source = string.IsNullOrWhiteSpace(alert.SourceName) ? "" : Fit(alert.SourceName, 60) + " · ";
        var more = count > 1 ? "\n" + L.F("Ещё событий в журнале — {0}", count - 1) : "";
        return new(title, Fit(source + alert.Message, 255 - more.Length) + more, alert.Severity);
    }

    public static TrayMessage Test => new("Lynxmote", L.T("Проверка уведомлений Windows. Нажмите, чтобы открыть журнал событий."), Severity.Info);
}

public partial class MainWindow
{
    readonly List<(Window Owner, Window Child)> _hiddenWindows = [];
    ISystemTray? _tray;
    WindowState _restoreState = WindowState.Normal;
    IDisposable? _pendingNotification;
    AlertEvent? _topAlert;
    int _alertCount;
    bool _exiting;

    internal void AttachTray(ISystemTray tray)
    {
        _tray = tray;
        _tray.Invoked += OnTrayAction;
        _tray.EnsureIcon();
        ToTrayItem.IsVisible = true;
    }

    void OnTrayAction(TrayAction action)
    {
        switch (action)
        {
            case TrayAction.Open: RestoreWindow(); break;
            case TrayAction.Journal: RestoreWindow(); Vm.IsLogOpen = true; break;
            case TrayAction.Test: NotifyWindows(TrayMessage.Test); break;
            case TrayAction.Exit: ExitApplication(); break;
        }
    }

    void ExitApplication()
    {
        _exiting = true;
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
        else Close();
    }

    // Hide() detaches owned windows. Keep their order so a terminal launched from Properties
    // returns to that window and its existing SSH connection is not replaced.
    static IEnumerable<(Window Owner, Window Child)> DescendantsOf(Window owner)
    {
        foreach (var child in owner.OwnedWindows)
        {
            yield return (owner, child);
            foreach (var nested in DescendantsOf(child)) yield return nested;
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && !_exiting && e.CloseReason == WindowCloseReason.WindowClosing && Vm.CloseToTray)
            e.Cancel = TryHideToTray();
    }

    bool TryHideToTray()
    {
        if (_tray?.EnsureIcon() != true) return false;
        if (!IsVisible) return true;
        var children = DescendantsOf(this).ToList();
        if (children.LastOrDefault(pair => pair.Child.IsDialog).Child is { } modal)
        {
            // Hiding a modal window would break its pending ShowDialog task.
            modal.Activate();
            return true;
        }
        _hiddenWindows.AddRange(children);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Hide();
        return true;
    }

    internal void RestoreWindow()
    {
        if (_exiting) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = _restoreState;
        foreach (var (owner, child) in _hiddenWindows)
        {
            child.WindowStartupLocation = WindowStartupLocation.Manual;
            child.Show(owner);
        }
        _hiddenWindows.Clear();
        var dialog = DescendantsOf(this).LastOrDefault(pair => pair.Child.IsDialog).Child;
        (dialog ?? this).Activate();
    }

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && WindowState != WindowState.Minimized)
            _restoreState = WindowState;
        if (change.Property == IconProperty && _tray is not null)
            Dispatcher.UIThread.Post(() => _tray?.EnsureIcon());
    }

    bool IsInBackground => !IsVisible || WindowState == WindowState.Minimized;

    void OnAlert(AlertEvent alert)
    {
        if (alert.Severity == Severity.Info) return;
        if (!IsInBackground)
        {
            ShowToast(alert);
            return;
        }
        if (_tray is null || !Vm.DesktopNotifications) return;

        // A whole node can go down at once. Show one native banner, keeping every event in the journal.
        if (_topAlert is null || alert.Severity > _topAlert.Severity) _topAlert = alert;
        _alertCount++;
        _pendingNotification ??= DispatcherTimer.RunOnce(FlushAlert, TimeSpan.FromSeconds(1));
    }

    void FlushAlert()
    {
        var alert = _topAlert;
        var count = _alertCount;
        _pendingNotification = null;
        _topAlert = null;
        _alertCount = 0;
        if (_exiting || alert is null) return;
        if (!IsInBackground) ShowToast(alert);
        else if (Vm.DesktopNotifications) NotifyWindows(TrayMessage.From(alert, count));
    }

    void NotifyWindows(TrayMessage message)
    {
        if (_tray?.Notify(message) == true) return;
        Log.Write("tray", "Windows could not accept a notification.");
        if (!IsVisible && _tray?.EnsureIcon() != true) RestoreWindow();
    }

    protected override void OnClosed(EventArgs e)
    {
        _exiting = true;
        _pendingNotification?.Dispose();
        if (_tray is not null)
        {
            _tray.Invoked -= OnTrayAction;
            _tray.Dispose();
        }
        if (DataContext is MainViewModel vm) vm.Alert -= OnAlert;
        base.OnClosed(e);
    }
}
