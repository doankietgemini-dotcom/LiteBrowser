using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LiteBrowser.Helpers;

/// <summary>
/// Zero-dependency Win32 System Tray icon for Boss Key (hide window instantly to tray and click to restore).
/// </summary>
public sealed class TrayIconHelper : IDisposable
{
    private const int WM_USER = 0x0400;
    private const int WM_TRAYCALLBACK = WM_USER + 2026;
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID_BOSS = 9001;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_SHIFT = 0x0004;
    private const uint VK_X = 0x58; // Alt + Shift + X global Boss Key
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const int IDI_APPLICATION = 32512;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _isVisible;
    private bool _hotkeyRegistered;
    private readonly Action _onRestoreRequested;
    private readonly Action? _onBossKeyToggle;

    public TrayIconHelper(Window ownerWindow, Action onRestoreRequested, Action? onBossKeyToggle = null)
    {
        _onRestoreRequested = onRestoreRequested;
        _onBossKeyToggle = onBossKeyToggle;
        var helper = new WindowInteropHelper(ownerWindow);
        _hwnd = helper.EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        if (_hwnd != IntPtr.Zero && _onBossKeyToggle != null)
        {
            _hotkeyRegistered = RegisterHotKey(_hwnd, HOTKEY_ID_BOSS, MOD_ALT | MOD_SHIFT, VK_X);
        }
    }

    public void ShowInTray(string tooltip = "LiteBrowser (Bấm để mở lại)")
    {
        if (_isVisible || _hwnd == IntPtr.Zero) return;

        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYCALLBACK,
            hIcon = LoadIconW(IntPtr.Zero, new IntPtr(IDI_APPLICATION)),
            szTip = tooltip
        };

        if (Shell_NotifyIconW(NIM_ADD, ref data))
        {
            _isVisible = true;
        }
    }

    public void HideFromTray()
    {
        if (!_isVisible || _hwnd == IntPtr.Zero) return;

        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1
        };
        Shell_NotifyIconW(NIM_DELETE, ref data);
        _isVisible = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID_BOSS)
        {
            handled = true;
            _onBossKeyToggle?.Invoke();
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYCALLBACK)
        {
            int mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WM_LBUTTONUP || mouseMsg == WM_LBUTTONDBLCLK || mouseMsg == WM_RBUTTONUP)
            {
                handled = true;
                _onRestoreRequested?.Invoke();
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_hotkeyRegistered && _hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, HOTKEY_ID_BOSS);
            _hotkeyRegistered = false;
        }
        HideFromTray();
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }
}
