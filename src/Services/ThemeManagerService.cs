using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Appearance;

namespace LiteBrowser.Services;

public static class ThemeManagerService
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static bool IsDarkActive { get; private set; }
    public static string CurrentMode { get; private set; } = "Light";
    public static event Action<bool>? ThemeChanged;

    private static bool _systemListenerHooked;

    public static void ApplyWindowTitleBarTheme(Window? window, bool isDark)
    {
        if (window == null) return;
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int darkVal = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));
        }
        catch { }
    }

    public static void ApplyTheme(string mode)
    {
        CurrentMode = string.IsNullOrWhiteSpace(mode) ? "Light" : mode;
        bool useDark = CurrentMode switch
        {
            "Dark" => true,
            "System" => IsWindowsSystemDark(),
            _ => false // Default: Light (nền trắng sạch sẽ)
        };

        EnsureSystemListener();
        ApplyPalette(useDark);
    }

    public static bool IsWindowsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
            {
                return val == 0; // 0 = Dark, 1 = Light
            }
        }
        catch { }
        return false;
    }

    private static void EnsureSystemListener()
    {
        if (_systemListenerHooked) return;
        _systemListenerHooked = true;
        SystemEvents.UserPreferenceChanged += (_, args) =>
        {
            if (args.Category == UserPreferenceCategory.General &&
                string.Equals(CurrentMode, "System", StringComparison.OrdinalIgnoreCase))
            {
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    bool sysDark = IsWindowsSystemDark();
                    if (sysDark != IsDarkActive)
                    {
                        ApplyPalette(sysDark);
                    }
                });
            }
        };
    }

    private static void ApplyPalette(bool dark)
    {
        IsDarkActive = dark;
        ApplicationThemeManager.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light);

        var res = Application.Current?.Resources;
        if (res == null) return;

        if (dark)
        {
            SetBrush(res, "LbBgBase", "#0C0E14");
            SetBrush(res, "LbBgTitleBar", "#0A0C12");
            SetBrush(res, "LbBgToolbar", "#0F121A");
            SetBrush(res, "LbBgSidebar", "#0E1118");
            SetBrush(res, "LbBgCanvas", "#111520");
            SetBrush(res, "LbBgCard", "#161B28");
            SetBrush(res, "LbBgCardAlt", "#131723");
            SetBrush(res, "LbBgInput", "#0D1018");
            SetBrush(res, "LbBgHover", "#22283A");
            SetBrush(res, "LbBgPressed", "#2F3750");
            SetBrush(res, "LbBgSelected", "#232A42");
            SetBrush(res, "LbBgPopup", "#141824");
            SetBrush(res, "LbBgBadge", "#28314E");
            SetBrush(res, "LbBgIncognito", "#1E1830");
            SetBrush(res, "LbBorder", "#242C42");
            SetBrush(res, "LbBorderSubtle", "#1E2434");
            SetBrush(res, "LbTextPrimary", "#F1F5F9");
            SetBrush(res, "LbTextSecondary", "#94A3B8");
            SetBrush(res, "LbTextMuted", "#64748B");
            SetBrush(res, "LbAccent", "#6366F1");
            SetBrush(res, "LbAccentText", "#A5B4FC");
            SetBrush(res, "LbToastBg", "#1A2236");
            SetBrush(res, "LbToastText", "#E0F2FE");
            SetBrush(res, "LbDangerBg", "#2D1B28");
            SetBrush(res, "LbDangerText", "#FCA5A5");
        }
        else
        {
            // Clean, crisp Arc/Windows 11 Fluent Light Palette (nền trắng hiện đại)
            SetBrush(res, "LbBgBase", "#FFFFFF");
            SetBrush(res, "LbBgTitleBar", "#F3F5F9");
            SetBrush(res, "LbBgToolbar", "#F8FAFC");
            SetBrush(res, "LbBgSidebar", "#F1F5F9");
            SetBrush(res, "LbBgCanvas", "#FFFFFF");
            SetBrush(res, "LbBgCard", "#FFFFFF");
            SetBrush(res, "LbBgCardAlt", "#E9EEF6");
            SetBrush(res, "LbBgInput", "#FFFFFF");
            SetBrush(res, "LbBgHover", "#E2E8F0");
            SetBrush(res, "LbBgPressed", "#CBD5E1");
            SetBrush(res, "LbBgSelected", "#E0E7FF");
            SetBrush(res, "LbBgPopup", "#FFFFFF");
            SetBrush(res, "LbBgBadge", "#E0E7FF");
            SetBrush(res, "LbBgIncognito", "#F3E8FF");
            SetBrush(res, "LbBorder", "#CBD5E1");
            SetBrush(res, "LbBorderSubtle", "#E2E8F0");
            SetBrush(res, "LbTextPrimary", "#0F172A");
            SetBrush(res, "LbTextSecondary", "#475569");
            SetBrush(res, "LbTextMuted", "#64748B");
            SetBrush(res, "LbAccent", "#4F46E5");
            SetBrush(res, "LbAccentText", "#4338CA");
            SetBrush(res, "LbToastBg", "#EEF2FF");
            SetBrush(res, "LbToastText", "#1E1B4B");
            SetBrush(res, "LbDangerBg", "#FEE2E2");
            SetBrush(res, "LbDangerText", "#B91C1C");
        }

        // Sync native Windows 11 titlebar Dark/Light color on all open windows
        if (Application.Current != null)
        {
            foreach (Window w in Application.Current.Windows)
            {
                ApplyWindowTitleBarTheme(w, dark);
            }
        }

        ThemeChanged?.Invoke(dark);
    }

    private static void SetBrush(ResourceDictionary res, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex)!;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        res[key] = brush;
    }
}
