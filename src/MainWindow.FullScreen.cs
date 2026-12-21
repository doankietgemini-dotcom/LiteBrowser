using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shell;
using System.Windows.Threading;
using LiteBrowser.Helpers;
using LiteBrowser.Models;
using LiteBrowser.Services;
using LiteBrowser.Views;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Wpf.Ui.Controls;

namespace LiteBrowser;

public partial class MainWindow
{
    // =========================================================================
    // CHROME-STYLE CUSTOM TITLEBAR & WINDOW CONTROLS
    // =========================================================================

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeRestoreWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_isFullScreenActive)
        {
            ToggleUserFullScreen();
            return;
        }
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseWindow_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void SyncWindowChromeAndMaximizedMargin()
    {
        if (RootGrid == null) return;

        if (_isFullScreenActive)
        {
            RootGrid.Margin = new Thickness(0);
            WindowChrome.SetWindowChrome(this, null);
            return;
        }

        if (WindowChrome.GetWindowChrome(this) == null)
        {
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 40,
                CornerRadius = new CornerRadius(0),
                GlassFrameThickness = new Thickness(0),
                ResizeBorderThickness = new Thickness(6),
                UseAeroCaptionButtons = false
            });
        }

        bool isMax = WindowState == WindowState.Maximized;
        // Compensate for Windows' standard invisible maximized frame overhang (~7px)
        RootGrid.Margin = isMax ? new Thickness(7) : new Thickness(0);

        if (MaximizeIconView != null && RestoreIconView != null)
        {
            MaximizeIconView.Visibility = isMax ? Visibility.Collapsed : Visibility.Visible;
            RestoreIconView.Visibility = isMax ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // =========================================================================
    // TRUE IMMERSIVE FULLSCREEN (100% EDGE-TO-EDGE — F11 & HTML5 VIDEO)
    // =========================================================================

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_DEFAULT = 0;
    private const int DWMWCP_DONOTROUND = 1;
    private const int SW_SHOWNORMAL = 1;
    private const int SW_SHOWMINIMIZED = 2;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_MONITORINFO
    {
        public int cbSize;
        public WIN32_RECT rcMonitor;
        public WIN32_RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public WIN32_POINT ptMinPosition;
        public WIN32_POINT ptMaxPosition;
        public WIN32_RECT rcNormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref WIN32_MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WIN32_WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(IntPtr hWnd, ref WIN32_WINDOWPLACEMENT lpwndpl);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static IntPtr GetWindowExStyle(IntPtr hwnd) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, GWL_EXSTYLE) : new IntPtr(GetWindowLong32(hwnd, GWL_EXSTYLE));

    private static void SetWindowExStyle(IntPtr hwnd, IntPtr value)
    {
        if (IntPtr.Size == 8) SetWindowLongPtr64(hwnd, GWL_EXSTYLE, value);
        else SetWindowLong32(hwnd, GWL_EXSTYLE, value.ToInt32());
    }

    private void ToggleUserFullScreen()
    {
        if (_isFullScreenActive)
        {
            _isUserF11FullScreen = false;
            if (_htmlFullScreenTab != null)
            {
                var fsTab = _htmlFullScreenTab;
                _htmlFullScreenTab = null;
                ExitHtmlFullScreenInTab(fsTab);
            }
            SyncFullScreenState();
        }
        else
        {
            _isUserF11FullScreen = true;
            SyncFullScreenState();
        }
    }

    private static void ExitHtmlFullScreenInTab(BrowserTabItem? tab)
    {
        try
        {
            var core = tab?.WebView?.CoreWebView2;
            if (core != null && core.ContainsFullScreenElement)
            {
                _ = core.ExecuteScriptAsync(
                    "try { if (document.fullscreenElement) { document.exitFullscreen().catch(()=>{}); } else if (document.webkitFullscreenElement) { document.webkitExitFullscreen(); } } catch {}");
            }
        }
        catch { }
    }

    private void SyncFullScreenState()
    {
        bool shouldBeFullScreen = _isUserF11FullScreen || _htmlFullScreenTab != null;
        if (shouldBeFullScreen)
        {
            if (!_isFullScreenActive)
            {
                EnterTrueFullScreen();
            }
            else
            {
                ApplyFullScreenSplitLayout();
            }
        }
        else if (_isFullScreenActive)
        {
            ExitTrueFullScreen();
        }
    }

    private void EnterTrueFullScreen()
    {
        _isFullScreenActive = true;

        var hwnd = new WindowInteropHelper(this).Handle;
        _preFullScreenState = WindowState;
        _preFullScreenStyle = WindowStyle;
        _preFullScreenResizeMode = ResizeMode;
        _preFullScreenRestoreBounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        _preFullScreenPlacement = new WIN32_WINDOWPLACEMENT { length = Marshal.SizeOf<WIN32_WINDOWPLACEMENT>() };
        _hasPreFullScreenPlacement = hwnd != IntPtr.Zero && GetWindowPlacement(hwnd, ref _preFullScreenPlacement);

        // Capture exact monitor bounds BEFORE changing WindowState so multi-monitor fullscreen lands on the same display
        WIN32_RECT monitorRect = default;
        bool hasMonitor = false;
        if (hwnd != IntPtr.Zero)
        {
            IntPtr hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new WIN32_MONITORINFO { cbSize = Marshal.SizeOf<WIN32_MONITORINFO>() };
            if (GetMonitorInfo(hMonitor, ref mi))
            {
                monitorRect = mi.rcMonitor;
                hasMonitor = true;
            }
        }

        // Collapse 100% of browser chrome (Tab strip, Address bar, Bookmarks bar, Prompt bars, Bottom toast)
        TabStripRow.Height = new GridLength(0);
        TabStripBorder.Visibility = Visibility.Collapsed;
        ToolbarRow.Height = new GridLength(0);
        ToolbarBorder.Visibility = Visibility.Collapsed;
        BookmarksBarRow.Height = new GridLength(0);
        BookmarksBarBorder.Visibility = Visibility.Collapsed;
        PromptBarsPanel.Visibility = Visibility.Collapsed;

        _toastTimer.Stop();
        ToastBar.Visibility = Visibility.Collapsed;

        // Temporarily hide Right Drawer if open so fullscreen fills 100% of monitor width
        if (RightDrawerBorder.Visibility == Visibility.Visible && !string.IsNullOrEmpty(_activeDrawerMode))
        {
            _preFullScreenDrawerMode = _activeDrawerMode;
            RightDrawerBorder.Visibility = Visibility.Collapsed;
            RightDrawerCol.Width = new GridLength(0);
        }
        else
        {
            _preFullScreenDrawerMode = "";
        }

        ApplyFullScreenSplitLayout();

        // Transition window to borderless true fullscreen covering the entire monitor including Windows Taskbar
        SyncWindowChromeAndMaximizedMargin();
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
        }
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;

        if (hwnd != IntPtr.Zero)
        {
            try
            {
                int cornerPref = DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
            }
            catch { }

            if (hasMonitor)
            {
                IntPtr insertAfter = Topmost ? HWND_TOPMOST : HWND_TOP;
                SetWindowPos(
                    hwnd,
                    insertAfter,
                    monitorRect.Left,
                    monitorRect.Top,
                    monitorRect.Right - monitorRect.Left,
                    monitorRect.Bottom - monitorRect.Top,
                    SWP_FRAMECHANGED | SWP_SHOWWINDOW);
            }
            else
            {
                WindowState = WindowState.Maximized;
            }
        }
        else
        {
            WindowState = WindowState.Maximized;
        }

        string hint = _htmlFullScreenTab != null
            ? "Bấm Esc hoặc F11 để thoát toàn màn hình"
            : "Đang ở Toàn màn hình — Bấm F11 để thoát";
        ShowFullScreenOverlayHint(hint, hasMonitor ? monitorRect : null);
    }

    private void ExitTrueFullScreen()
    {
        if (!_isFullScreenActive) return;
        _isFullScreenActive = false;
        CloseFullScreenOverlayHint();

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            try
            {
                int cornerPref = DWMWCP_DEFAULT;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
            }
            catch { }
        }

        WindowStyle = _preFullScreenStyle;
        ResizeMode = _preFullScreenResizeMode;

        if (hwnd != IntPtr.Zero)
        {
            ThemeManagerService.ApplyWindowTitleBarTheme(this, ThemeManagerService.IsDarkActive);

            if (_hasPreFullScreenPlacement)
            {
                var wp = _preFullScreenPlacement;
                if (wp.showCmd == SW_SHOWMINIMIZED) wp.showCmd = SW_SHOWNORMAL;
                SetWindowPlacement(hwnd, ref wp);
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
            }
            else
            {
                RestorePreFullScreenBoundsFallback();
            }
        }
        else
        {
            RestorePreFullScreenBoundsFallback();
        }

        WindowState = _preFullScreenState == WindowState.Minimized ? WindowState.Normal : _preFullScreenState;
        Topmost = _storage.Settings.AlwaysOnTop;
        SyncWindowChromeAndMaximizedMargin();

        // Restore all browser chrome rows
        TabStripRow.Height = new GridLength(40);
        TabStripBorder.Visibility = Visibility.Visible;
        ToolbarRow.Height = new GridLength(46);
        ToolbarBorder.Visibility = Visibility.Visible;
        ApplySidebarCompactVisual(_storage.Settings.SidebarCompact);
        PromptBarsPanel.Visibility = Visibility.Visible;

        RestoreSplitViewLayoutAfterFullScreen();

        if (!string.IsNullOrEmpty(_preFullScreenDrawerMode) && RightDrawerBorder.Visibility != Visibility.Visible)
        {
            var drawerToRestore = _preFullScreenDrawerMode;
            _preFullScreenDrawerMode = "";
            OpenRightDrawer(drawerToRestore);
        }
        else
        {
            _preFullScreenDrawerMode = "";
        }

        InvalidateVisual();
    }

    private void RestorePreFullScreenBoundsFallback()
    {
        if (!_preFullScreenRestoreBounds.IsEmpty &&
            _preFullScreenRestoreBounds.Width > 200 &&
            _preFullScreenRestoreBounds.Height > 200)
        {
            Left = _preFullScreenRestoreBounds.Left;
            Top = _preFullScreenRestoreBounds.Top;
            Width = _preFullScreenRestoreBounds.Width;
            Height = _preFullScreenRestoreBounds.Height;
        }
    }

    private void ApplyFullScreenSplitLayout()
    {
        if (!_isSplitViewActive) return;

        if (_htmlFullScreenTab != null && _htmlFullScreenTab == _splitTab)
        {
            PrimaryWebCol.Width = new GridLength(0);
            SplitterCol.Width = new GridLength(0);
            SecondarySplitCol.Width = new GridLength(1, GridUnitType.Star);
            SplitDivider.Visibility = Visibility.Collapsed;
            SecondarySplitContainer.Visibility = Visibility.Visible;
            SplitHeaderRow.Height = new GridLength(0);
            SplitHeaderBorder.Visibility = Visibility.Collapsed;
        }
        else if (_htmlFullScreenTab != null && _htmlFullScreenTab == _activeTab)
        {
            PrimaryWebCol.Width = new GridLength(1, GridUnitType.Star);
            SplitterCol.Width = new GridLength(0);
            SecondarySplitCol.Width = new GridLength(0);
            SplitDivider.Visibility = Visibility.Collapsed;
            SecondarySplitContainer.Visibility = Visibility.Collapsed;
        }
        else
        {
            // F11 browser fullscreen with Split View open: show both panes edge-to-edge
            RestoreSplitViewLayoutAfterFullScreen();
        }
    }

    private void RestoreSplitViewLayoutAfterFullScreen()
    {
        PrimaryWebCol.Width = new GridLength(1, GridUnitType.Star);
        if (_isSplitViewActive)
        {
            SplitterCol.Width = new GridLength(6);
            SecondarySplitCol.Width = new GridLength(1, GridUnitType.Star);
            SplitDivider.Visibility = Visibility.Visible;
            SecondarySplitContainer.Visibility = Visibility.Visible;
            SplitHeaderRow.Height = new GridLength(32);
            SplitHeaderBorder.Visibility = Visibility.Visible;
        }
        else
        {
            SplitterCol.Width = new GridLength(0);
            SecondarySplitCol.Width = new GridLength(0);
            SplitDivider.Visibility = Visibility.Collapsed;
            SecondarySplitContainer.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowFullScreenOverlayHint(string message, WIN32_RECT? monitorRectPx = null)
    {
        CloseFullScreenOverlayHint();
        try
        {
            var pill = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(14, 6, 14, 16),
                Background = new SolidColorBrush(Color.FromArgb(220, 15, 23, 42)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(75, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(16, 7, 16, 7),
                Effect = new DropShadowEffect
                {
                    BlurRadius = 14,
                    ShadowDepth = 3,
                    Opacity = 0.45,
                    Color = Colors.Black
                },
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = message,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    TextWrapping = TextWrapping.NoWrap,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            var hintWin = new Window
            {
                Style = null,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false,
                Focusable = false,
                IsHitTestVisible = false,
                Topmost = true,
                Opacity = 0,
                MinWidth = 0,
                MinHeight = 0,
                MaxHeight = 64,
                Width = double.NaN,
                Height = double.NaN,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight,
                Content = pill
            };

            hintWin.SourceInitialized += (_, _) =>
            {
                try
                {
                    var h = new WindowInteropHelper(hintWin).Handle;
                    if (h != IntPtr.Zero)
                    {
                        long exStyle = GetWindowExStyle(h).ToInt64();
                        SetWindowExStyle(h, new IntPtr(exStyle | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
                    }
                }
                catch { }
            };

            hintWin.Loaded += (_, _) =>
            {
                try
                {
                    double leftDip = Left;
                    double topDip = Top;
                    double widthDip = ActualWidth;

                    if (monitorRectPx.HasValue)
                    {
                        var src = PresentationSource.FromVisual(this);
                        if (src?.CompositionTarget != null)
                        {
                            var toDip = src.CompositionTarget.TransformFromDevice;
                            var tl = toDip.Transform(new Point(monitorRectPx.Value.Left, monitorRectPx.Value.Top));
                            var br = toDip.Transform(new Point(monitorRectPx.Value.Right, monitorRectPx.Value.Bottom));
                            leftDip = tl.X;
                            topDip = tl.Y;
                            widthDip = br.X - tl.X;
                        }
                    }

                    hintWin.Left = leftDip + Math.Max(0, (widthDip - hintWin.ActualWidth) / 2.0);
                    hintWin.Top = topDip + 20;
                    hintWin.Opacity = 1;
                }
                catch { }
            };

            _fullScreenHintWindow = hintWin;
            hintWin.Show();

            _fullScreenHintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.3) };
            _fullScreenHintTimer.Tick += (_, _) => CloseFullScreenOverlayHint();
            _fullScreenHintTimer.Start();
        }
        catch
        {
            CloseFullScreenOverlayHint();
        }
    }

    private void CloseFullScreenOverlayHint()
    {
        try { _fullScreenHintTimer?.Stop(); } catch { }
        _fullScreenHintTimer = null;

        if (_fullScreenHintWindow != null)
        {
            try { _fullScreenHintWindow.Close(); } catch { }
            _fullScreenHintWindow = null;
        }
    }

}
