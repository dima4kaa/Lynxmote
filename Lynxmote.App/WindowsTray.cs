using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using Lynxmote.Core;

namespace Lynxmote.App;

internal enum TrayAction { Open = 1, Journal, Test, Exit }

internal interface ISystemTray : IDisposable
{
    event Action<TrayAction>? Invoked;
    bool EnsureIcon();
    bool Notify(TrayMessage message);
}

/// <summary>One icon for both tray actions and native notifications, using the existing Avalonia HWND.</summary>
internal sealed class WindowsTray : ISystemTray
{
    const uint Callback = 0x8000 + 0x561; // WM_APP + private ID
    const uint Add = 0, Modify = 1, Delete = 2, SetFocus = 3, SetVersion = 4;
    const uint Message = 1, Icon = 2, Tip = 4, Info = 16, ShowTip = 128;
    const uint WmGetIcon = 0x7f, WmContextMenu = 0x7b, WmLeftUp = 0x202, WmRightUp = 0x205;
    const uint Select = 0x400, KeySelect = 0x401, BalloonClick = 0x405;
    const uint InfoIcon = 1, WarningIcon = 2, ErrorIcon = 3, RespectQuietTime = 0x80;

    readonly Window _window;
    readonly nint _handle;
    readonly uint _taskbarCreated;
    readonly MainViewModel _vm;
    readonly string _name;
    bool _installed, _version4, _disposed;

    public event Action<TrayAction>? Invoked;

    public WindowsTray(Window window, nint handle, MainViewModel vm)
    {
        _window = window;
        _handle = handle;
        _vm = vm;
        _name = vm.DemoOnly ? L.T("Lynxmote · демо") : "Lynxmote";
        _vm.PropertyChanged += SummaryChanged;
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        Win32Properties.AddWndProcHookCallback(window, WndProc);
    }

    NotifyIconData Data(uint flags = 0) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = _handle, Id = 1, Flags = flags,
        CallbackMessage = Callback, Tooltip = _vm.TraySummary.Length == 0 ? _name : _name + "\n" + _vm.TraySummary
    };

    void SummaryChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_installed || e.PropertyName != nameof(MainViewModel.TraySummary)) return;
        var data = Data(Tip | ShowTip);
        if (!Shell_NotifyIconW(Modify, ref data)) RecoverIcon();
    }

    void RecoverIcon()
    {
        // Explorer may have restarted while the app was hidden. Never strand an invisible process.
        if (!_disposed && !EnsureIcon() && !_window.IsVisible) Invoked?.Invoke(TrayAction.Open);
    }

    // Check that Explorer still has the icon before hiding the last visible window.
    public bool EnsureIcon()
    {
        if (_disposed) return false;
        var data = Data(Message | Icon | Tip | ShowTip);
        // Borrow the application's own icon. Its lifetime belongs to the window.
        data.Icon = SendMessageW(_handle, WmGetIcon, 2, 0);
        if (data.Icon == 0) data.Icon = SendMessageW(_handle, WmGetIcon, 1, 0);
        if (data.Icon == 0) data.Icon = LoadIconW(0, 32512);
        if (_installed && Shell_NotifyIconW(Modify, ref data)) return true;

        _installed = Shell_NotifyIconW(Add, ref data);
        if (!_installed)
        {
            Log.Write("tray", "Could not register the icon with Windows.");
            return false;
        }
        data.Version = 4;
        _version4 = Shell_NotifyIconW(SetVersion, ref data);
        return true;
    }

    public bool Notify(TrayMessage message)
    {
        if (_disposed || (!_installed && !EnsureIcon())) return false;
        var data = Data(Info);
        data.Title = message.Title;
        data.Body = message.Body;
        data.InfoFlags = RespectQuietTime | (message.Severity switch
        {
            Severity.Critical => ErrorIcon,
            Severity.Warning => WarningIcon,
            _ => InfoIcon
        });
        if (Shell_NotifyIconW(Modify, ref data)) return true;
        return EnsureIcon() && Shell_NotifyIconW(Modify, ref data);
    }

    nint WndProc(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (_disposed) return 0;
        if (_taskbarCreated != 0 && message == _taskbarCreated)
            Dispatcher.UIThread.Post(RecoverIcon);
        if (message != Callback) return 0;
        handled = true;
        var code = (uint)lParam & 0xffff;
        if (code == BalloonClick) InvokeLater(TrayAction.Journal);
        else if (code is Select or KeySelect || (!_version4 && code == WmLeftUp)) InvokeLater(TrayAction.Open);
        else if (code == WmContextMenu || (!_version4 && code == WmRightUp)) OpenMenu();
        return 0;
    }

    void InvokeLater(TrayAction action) => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed) Invoked?.Invoke(action);
    });

    void OpenMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            AppendMenuW(menu, 0, (nuint)TrayAction.Open, L.T("Открыть Lynxmote"));
            AppendMenuW(menu, 0, (nuint)TrayAction.Journal, L.T("Журнал событий"));
            AppendMenuW(menu, 0, (nuint)TrayAction.Test, L.T("Проверить уведомления"));
            AppendMenuW(menu, 0x800, 0, null); // MF_SEPARATOR
            AppendMenuW(menu, 0, (nuint)TrayAction.Exit, L.T("Выход"));
            GetCursorPos(out var cursor);
            SetForegroundWindow(_handle);
            // TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON. Windows handles edge clamping and keyboard navigation.
            var result = TrackPopupMenuEx(menu, 0x100 | 0x80 | 2, cursor.X, cursor.Y, _handle, 0);
            PostMessageW(_handle, 0, 0, 0); // WM_NULL, required for subsequent shortcut menus
            if (result != 0) InvokeLater((TrayAction)result);
            else
            {
                var data = Data();
                Shell_NotifyIconW(SetFocus, ref data);
            }
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _vm.PropertyChanged -= SummaryChanged;
        Win32Properties.RemoveWndProcHookCallback(_window, WndProc);
        if (!_installed) return;
        var data = Data();
        Shell_NotifyIconW(Delete, ref data);
        _installed = false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Tooltip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Body;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? Title;
        public uint InfoFlags;
        public Guid GuidItem;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Point { public int X, Y; }

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern bool Shell_NotifyIconW(uint action, [In] ref NotifyIconData data);

    const string User32 = "user32.dll";
    [DllImport(User32, ExactSpelling = true, CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessageW(string name);
    [DllImport(User32)] static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport(User32)] static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport(User32)] static extern nint LoadIconW(nint instance, nint name);
    [DllImport(User32)] static extern nint CreatePopupMenu();
    [DllImport(User32, ExactSpelling = true, CharSet = CharSet.Unicode)] static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? text);
    [DllImport(User32)] static extern bool DestroyMenu(nint menu);
    [DllImport(User32)] static extern bool GetCursorPos(out Point point);
    [DllImport(User32)] static extern bool SetForegroundWindow(nint window);
    [DllImport(User32)] static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
}
