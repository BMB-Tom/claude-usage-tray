using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static ClaudeUsageTray.Interop.Native;

namespace ClaudeUsageTray.Interop;

/// <summary>
/// Notification-area icon implemented directly on Shell_NotifyIcon. Callbacks are received by
/// subclassing an existing (hidden) window, so no extra message window or library is needed.
/// </summary>
internal sealed unsafe class TrayIcon : IDisposable
{
    private const uint IconId = 1;
    private static TrayIcon? s_current;

    private readonly nint _hwnd;
    private readonly uint _taskbarCreated;
    private nint _hIcon;
    private string _tooltip = "Claude Usage";
    private bool _added;

    public event Action? Invoked;
    public event Action<int, int>? ContextMenuRequested;
    public event Action? BalloonClicked;

    public TrayIcon(nint hwnd)
    {
        _hwnd = hwnd;
        s_current = this;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        SetWindowSubclass(hwnd, &SubclassProc, 0xC1A0, 0);
    }

    public void Show(nint hIcon, string tooltip)
    {
        _hIcon = hIcon;
        _tooltip = tooltip;
        var data = Build(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        _added = Shell_NotifyIcon(NIM_ADD, &data) != 0;
        data.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIcon(NIM_SETVERSION, &data);
    }

    /// <summary>Swaps the icon (the previous HICON is destroyed) and tooltip.</summary>
    public void Update(nint hIcon, string tooltip)
    {
        nint old = _hIcon;
        _hIcon = hIcon;
        _tooltip = tooltip;
        if (!_added) { Show(hIcon, tooltip); }
        else
        {
            var data = Build(NIF_ICON | NIF_TIP | NIF_SHOWTIP);
            Shell_NotifyIcon(NIM_MODIFY, &data);
        }
        if (old != 0 && old != hIcon) DestroyIcon(old);
    }

    public void ShowBalloon(string title, string text, bool warning)
    {
        if (!_added) return;
        var data = Build(NIF_INFO);
        CopyTo(title, data.szInfoTitle, 64);
        CopyTo(text, data.szInfo, 256);
        data.dwInfoFlags = (warning ? NIIF_WARNING : NIIF_INFO) | NIIF_NOSOUND;
        Shell_NotifyIcon(NIM_MODIFY, &data);
    }

    /// <summary>Screen rectangle of the icon (physical pixels), if the shell can report it.</summary>
    public RECT? GetIconRect()
    {
        var id = new NOTIFYICONIDENTIFIER { cbSize = (uint)sizeof(NOTIFYICONIDENTIFIER), hWnd = _hwnd, uID = IconId };
        RECT r;
        return Shell_NotifyIconGetRect(&id, &r) == 0 ? r : null;
    }

    private NOTIFYICONDATAW Build(uint flags)
    {
        var d = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = _hwnd,
            uID = IconId,
            uFlags = flags,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _hIcon,
        };
        CopyTo(_tooltip, d.szTip, 128);
        return d;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint SubclassProc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint refData)
    {
        var self = s_current;
        try
        {
            if (self is not null)
            {
                if (msg == WM_TRAYICON)
                {
                    uint evt = (uint)LoWord(lParam);
                    switch (evt)
                    {
                        case NIN_SELECT:
                        case NIN_KEYSELECT:
                            self.Invoked?.Invoke();
                            return 0;
                        case WM_CONTEXTMENU:
                            self.ContextMenuRequested?.Invoke(LoWord(wParam), HiWord(wParam));
                            return 0;
                        case NIN_BALLOONUSERCLICK:
                            self.BalloonClicked?.Invoke();
                            return 0;
                    }
                    return 0;
                }
                if (msg == self._taskbarCreated && self._taskbarCreated != 0)
                {
                    // Explorer restarted: re-register the icon.
                    self._added = false;
                    self.Show(self._hIcon, self._tooltip);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_added)
        {
            var data = Build(0);
            Shell_NotifyIcon(NIM_DELETE, &data);
            _added = false;
        }
        RemoveWindowSubclass(_hwnd, &SubclassProc, 0xC1A0);
        if (_hIcon != 0) { DestroyIcon(_hIcon); _hIcon = 0; }
        if (ReferenceEquals(s_current, this)) s_current = null;
    }
}
