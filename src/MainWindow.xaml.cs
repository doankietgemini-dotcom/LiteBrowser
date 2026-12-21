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
using System.Windows.Threading;
using LiteBrowser.Helpers;
using LiteBrowser.Models;
using LiteBrowser.Services;
using LiteBrowser.Views;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Wpf.Ui.Controls;

namespace LiteBrowser;

public partial class MainWindow : Window
{
    private readonly StorageService _storage = new();
    private readonly ProfileManagerService _profileManager = new();
    private readonly PasswordVaultService _passwordVault = new();
    private readonly AdBlockService _adBlock = new();
    private readonly WebViewEnvironmentService _webEnv = new();
    private readonly ScriptInjectorService _scripts = new();
    private readonly VideoDownloaderService _videoDownloader = new();

    private BrowserProfile? _activeProfile;
    private readonly bool _isGuestMode;
    private readonly string? _initialUrl;
    private readonly CancellationTokenSource _urlBridgeCts = new();

    private readonly List<BrowserTabItem> _allTabs = new();
    private readonly ObservableCollection<BrowserTabItem> _visibleSpaceTabs = new();
    private readonly ObservableCollection<FavoriteTile> _favorites = new();
    private readonly ObservableCollection<DownloadTaskItem> _downloads = new();
    private readonly ObservableCollection<UserScriptRule> _userScriptsObservable = new();
    private readonly Stack<(string Title, string Url, string SpaceId)> _recentlyClosed = new();

    private string _activeSpaceId = "personal";
    private BrowserTabItem? _activeTab;
    private BrowserTabItem? _splitTab;
    private bool _isSplitViewActive;
    private bool _isUserF11FullScreen;
    private BrowserTabItem? _htmlFullScreenTab;
    private bool _isFullScreenActive;
    private WindowState _preFullScreenState = WindowState.Normal;
    private WindowStyle _preFullScreenStyle = WindowStyle.SingleBorderWindow;
    private ResizeMode _preFullScreenResizeMode = ResizeMode.CanResize;
    private Rect _preFullScreenRestoreBounds = Rect.Empty;
    private WIN32_WINDOWPLACEMENT _preFullScreenPlacement;
    private bool _hasPreFullScreenPlacement;
    private string _preFullScreenDrawerMode = "";
    private Window? _fullScreenHintWindow;
    private DispatcherTimer? _fullScreenHintTimer;
    private string _activeDrawerMode = "";
    private bool _isLibraryShowingBookmarks = true;
    private bool _isSuppressingSettingEvents;
    private bool _isBossHidden;
    private bool _isPinLocked;
    private bool _vaultPinUnlockedThisSession;
    private (string Url, string Domain, string Username, string Password)? _pendingSaveCredential;
    private (string PopupUrl, string SourceDomain, bool IsIncognito, string SpaceId)? _lastBlockedPopup;
    private readonly Dictionary<string, bool> _preLockMuteStates = new();
    private readonly Dictionary<string, (string Username, DateTime SeenUtc)> _recentLoginUserByDomain = new(StringComparer.OrdinalIgnoreCase);

    private WebView2? _sidePanelWebView;
    private TrayIconHelper? _trayHelper;
    private readonly DispatcherTimer _maintenanceTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _popupBarTimer;
    private readonly DispatcherTimer _notesSaveDebounce;

    public MainWindow(BrowserProfile? activeProfile = null, bool isGuest = false, string? initialUrl = null)
    {
        InitializeComponent();
        _activeProfile = activeProfile;
        _isGuestMode = isGuest;
        _initialUrl = initialUrl;

        TabsListBox.ItemsSource = _visibleSpaceTabs;
        FavoritesGrid.ItemsSource = _favorites;
        DownloadsListBox.ItemsSource = _downloads;
        UserScriptsList.ItemsSource = _userScriptsObservable;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.0) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBar.Visibility = Visibility.Collapsed;
        };

        _popupBarTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7.0) };
        _popupBarTimer.Tick += (_, _) =>
        {
            _popupBarTimer.Stop();
            PopupBlockedBar.Visibility = Visibility.Collapsed;
        };

        _notesSaveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _notesSaveDebounce.Tick += (_, _) =>
        {
            _notesSaveDebounce.Stop();
            _storage.SaveNotes(NotesEditorBox.Text);
        };

        // Runs every 5 seconds for live RAM meter & background tab auto-freeze check
        _maintenanceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _maintenanceTimer.Tick += async (_, _) => await OnMaintenanceTickAsync();

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        SourceInitialized += (_, _) => ThemeManagerService.ApplyWindowTitleBarTheme(this, ThemeManagerService.IsDarkActive);
        StateChanged += (_, _) =>
        {
            SyncWindowChromeAndMaximizedMargin();
            InvalidateVisual();
        };
        Activated += (_, _) => UpdateDefaultBrowserStatusUi();
        Deactivated += (_, _) => CloseFullScreenOverlayHint();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _profileManager.Load();
        if (!_isGuestMode && _activeProfile == null)
        {
            _activeProfile = _profileManager.GetByIdOrDefault(PortablePaths.ActiveProfileId);
        }
        UpdateProfilePillVisual();

        _storage.LoadAll();
        ApplySmartWindowFit();
        SyncWindowChromeAndMaximizedMargin();
        _passwordVault.Load();
        _adBlock.Initialize();

        _trayHelper = new TrayIconHelper(
            this,
            onRestoreRequested: RestoreFromBossTray,
            onBossKeyToggle: ToggleBossKeyTray);

        foreach (var rule in _storage.UserScripts)
            _userScriptsObservable.Add(rule);

        NotesEditorBox.Text = _storage.LoadNotes();
        ThemeManagerService.ThemeChanged += OnAppThemeChanged;
        ThemeManagerService.ApplyTheme(_storage.Settings.ThemeMode);
        SyncSettingsToUi();
        ApplySidebarCompactVisual(_storage.Settings.SidebarCompact);
        ApplyAlwaysOnTopVisual(_storage.Settings.AlwaysOnTop);

        // Restore session or create initial tab
        var session = _storage.LoadSession();
        foreach (var fav in session.Favorites.Count > 0 ? session.Favorites : StorageService.CreateDefaultFavorites())
            _favorites.Add(fav);

        _activeSpaceId = string.IsNullOrWhiteSpace(session.ActiveSpaceId) ? "personal" : session.ActiveSpaceId;

        if (!_isGuestMode && _storage.Settings.RestoreSessionOnStartup && session.Tabs.Count > 0)
        {
            foreach (var saved in session.Tabs)
            {
                // Lazy Load! Do NOT create WebView2 instances yet => 0 MB RAM for background tabs!
                var tab = new BrowserTabItem
                {
                    Title = saved.Title,
                    Url = saved.Url,
                    SpaceId = string.IsNullOrWhiteSpace(saved.SpaceId) ? "personal" : saved.SpaceId,
                    IsPinned = saved.IsPinned,
                    SleepState = TabSleepState.Unloaded
                };
                _allTabs.Add(tab);
            }
        }

        if (!_allTabs.Any(t => t.SpaceId == _activeSpaceId))
        {
            _allTabs.Add(new BrowserTabItem
            {
                Title = _isGuestMode ? "Tab Khách" : "Tab mới",
                Url = _storage.Settings.HomePage,
                SpaceId = _activeSpaceId,
                IsIncognito = _isGuestMode,
                SleepState = TabSleepState.Unloaded
            });
        }

        RefreshSpaceVisuals();

        int idxToSelect = Math.Clamp(session.SelectedTabIndex, 0, Math.Max(0, _visibleSpaceTabs.Count - 1));
        if (_visibleSpaceTabs.Count > 0)
        {
            TabsListBox.SelectedIndex = idxToSelect;
        }

        // Start external URL bridge so clicking links in Zalo/Discord opens a tab in this Velok window
        DefaultBrowserService.StartUrlBridgeServer(OnExternalUrlReceived, _urlBridgeCts.Token);
        UpdateDefaultBrowserStatusUi();

        if (!string.IsNullOrWhiteSpace(_initialUrl))
        {
            CreateAndSelectTab(_initialUrl, isIncognito: _isGuestMode, spaceId: _activeSpaceId, selectImmediately: true, playSound: false);
        }

        // Pre-warm shared environment in background
        _ = _webEnv.GetEnvironmentAsync();

        // Check if PIN lock is configured on startup? Only lock when user triggers Lock or restores from Boss Key if PIN set
        _maintenanceTimer.Start();
        UpdateRamMeter();
        UpdateAdBlockBadge();

        // Silent background Auto-Update check (runs 4s after startup -> 0ms startup impact)
        if (_storage.Settings.CheckUpdateOnStartup && !string.IsNullOrWhiteSpace(_storage.Settings.UpdateGitHubRepo))
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(4000);
                await Dispatcher.InvokeAsync(async () => await RunUpdateCheckAsync(silentIfNoUpdate: true));
            });
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        CloseFullScreenOverlayHint();
        try { _urlBridgeCts.Cancel(); } catch { }
        ThemeManagerService.ThemeChanged -= OnAppThemeChanged;
        _maintenanceTimer.Stop();
        SaveCurrentSession();

        try { _trayHelper?.Dispose(); } catch { }
        try { _sidePanelWebView?.Dispose(); } catch { }

        foreach (var tab in _allTabs)
        {
            try { tab.WebView?.Dispose(); } catch { }
        }

        if (_isGuestMode)
        {
            PortablePaths.CleanupGuestDirectory();
        }
    }

    private void SaveCurrentSession()
    {
        if (_isGuestMode) return;
        if (_isFullScreenActive)
        {
            _storage.Settings.WindowMaximized = _preFullScreenState == WindowState.Maximized;
            if (!_preFullScreenRestoreBounds.IsEmpty && _preFullScreenRestoreBounds.Width > 200 && _preFullScreenRestoreBounds.Height > 200)
            {
                _storage.Settings.WindowWidth = _preFullScreenRestoreBounds.Width;
                _storage.Settings.WindowHeight = _preFullScreenRestoreBounds.Height;
            }
        }
        else
        {
            _storage.Settings.WindowMaximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal)
            {
                _storage.Settings.WindowWidth = Width;
                _storage.Settings.WindowHeight = Height;
            }
        }
        var session = new SessionData
        {
            ActiveSpaceId = _activeSpaceId,
            SelectedTabIndex = Math.Max(0, TabsListBox.SelectedIndex),
            Favorites = _favorites.ToList(),
            Tabs = _allTabs
                .Where(t => !t.IsIncognito) // Never persist Incognito tabs to disk!
                .Select(t => new SavedTabState
                {
                    Title = t.Title,
                    Url = t.Url,
                    SpaceId = t.SpaceId,
                    IsPinned = t.IsPinned
                })
                .ToList()
        };
        _storage.SaveSession(session);
        _storage.SaveSettings();
    }


    // =========================================================================
    // GLOBAL KEYBOARD SHORTCUTS (CHROME / ARC MUSCLE MEMORY)
    // =========================================================================

    private async void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_isPinLocked) return;

        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) == ModifierKeys.Control;
        bool shift = (mods & ModifierKeys.Shift) == ModifierKeys.Shift;
        bool alt = (mods & ModifierKeys.Alt) == ModifierKeys.Alt;

        // F11: True Immersive Fullscreen
        if (e.Key == Key.F11)
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                ToggleUserFullScreen();
            }
            return;
        }

        // F5: Reload
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            Reload_Click(this, new RoutedEventArgs());
            return;
        }

        // F12: DevTools
        if (e.Key == Key.F12)
        {
            e.Handled = true;
            _activeTab?.WebView?.CoreWebView2?.OpenDevToolsWindow();
            return;
        }

        // Alt + Left / Right / D
        if (alt && !ctrl && !shift)
        {
            var sysKey = e.Key == Key.System ? e.SystemKey : e.Key;
            if (sysKey == Key.Left) { e.Handled = true; Back_Click(this, new RoutedEventArgs()); return; }
            if (sysKey == Key.Right) { e.Handled = true; Forward_Click(this, new RoutedEventArgs()); return; }
            if (sysKey == Key.D) { e.Handled = true; UrlTextBox.Focus(); UrlTextBox.SelectAll(); return; }
        }

        if (!ctrl) return;

        // Ctrl + Shift combinations
        if (shift)
        {
            switch (e.Key)
            {
                case Key.N:
                    e.Handled = true;
                    NewIncognitoTab_Click(this, new RoutedEventArgs());
                    return;
                case Key.T:
                    e.Handled = true;
                    if (_recentlyClosed.TryPop(out var last))
                    {
                        if (last.SpaceId != _activeSpaceId) SwitchToSpace(last.SpaceId);
                        CreateAndSelectTab(last.Url, isIncognito: false, spaceId: last.SpaceId);
                        ShowToast($"↺ Đã mở lại tab: {last.Title}");
                    }
                    return;
                case Key.C:
                    e.Handled = true;
                    CopyCleanUrl_Click(this, new RoutedEventArgs());
                    return;
                case Key.S:
                    e.Handled = true;
                    await RunScreenshotAsync(fullPage: false);
                    return;
                case Key.M:
                    e.Handled = true;
                    ToggleDrawer("notes");
                    return;
                case Key.L:
                    e.Handled = true;
                    LockBrowserWithPin();
                    return;
                case Key.Tab:
                    e.Handled = true;
                    CycleTab(-1);
                    return;
            }
            return;
        }

        // Pure Ctrl combinations
        switch (e.Key)
        {
            case Key.T:
                e.Handled = true;
                NewTab_Click(this, new RoutedEventArgs());
                break;
            case Key.W:
                e.Handled = true;
                if (_activeTab != null) CloseTab(_activeTab);
                break;
            case Key.L:
                e.Handled = true;
                UrlTextBox.Focus();
                UrlTextBox.SelectAll();
                break;
            case Key.K:
                e.Handled = true;
                ShowCommandPalette();
                break;
            case Key.B:
                e.Handled = true;
                ToggleSidebar_Click(this, new RoutedEventArgs());
                break;
            case Key.R:
                e.Handled = true;
                Reload_Click(this, new RoutedEventArgs());
                break;
            case Key.D:
                e.Handled = true;
                ToggleBookmark_Click(this, new RoutedEventArgs());
                break;
            case Key.J:
                e.Handled = true;
                ToggleDrawer("downloads");
                break;
            case Key.Tab:
                e.Handled = true;
                CycleTab(+1);
                break;
            case Key.D0:
            case Key.NumPad0:
                e.Handled = true;
                ZoomBadgeBtn_Click(this, new RoutedEventArgs());
                break;
            case Key.D1: case Key.D2: case Key.D3: case Key.D4: case Key.D5:
            case Key.D6: case Key.D7: case Key.D8: case Key.D9:
                e.Handled = true;
                int targetIdx = e.Key == Key.D9
                    ? _visibleSpaceTabs.Count - 1
                    : (e.Key - Key.D1);
                if (targetIdx >= 0 && targetIdx < _visibleSpaceTabs.Count)
                    TabsListBox.SelectedIndex = targetIdx;
                break;
        }
    }

    private void CycleTab(int delta)
    {
        if (_visibleSpaceTabs.Count <= 1) return;
        int cur = Math.Max(0, TabsListBox.SelectedIndex);
        int next = (cur + delta + _visibleSpaceTabs.Count) % _visibleSpaceTabs.Count;
        TabsListBox.SelectedIndex = next;
    }


    // =========================================================================
    // HELPERS
    // =========================================================================

    private void ShowToast(string message)
    {
        if (_isFullScreenActive)
        {
            ShowFullScreenOverlayHint(message);
            return;
        }
        ToastMessageText.Text = message;
        ToastBar.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static void OpenFileOrFolderWithExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private static string GetUniquePath(string fullPath)
    {
        if (!File.Exists(fullPath)) return fullPath;
        var dir = Path.GetDirectoryName(fullPath) ?? "";
        var stem = Path.GetFileNameWithoutExtension(fullPath);
        var ext = Path.GetExtension(fullPath);
        int idx = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{stem} ({idx++}){ext}");
        } while (File.Exists(candidate));
        return candidate;
    }

    // =========================================================================
    // DEFAULT BROWSER REGISTRATION & EXTERNAL URL RECEIVER
    // =========================================================================

    private void OnExternalUrlReceived(string url)
    {
        Dispatcher.Invoke(() =>
        {
            try
            {
                if (_isBossHidden) RestoreFromBossTray();
                if (!IsVisible) Show();
                if (WindowState == WindowState.Minimized)
                    WindowState = WindowState.Maximized;
                Activate();
                Topmost = true;
                Topmost = _storage.Settings.AlwaysOnTop;
                CreateAndSelectTab(url, isIncognito: _isGuestMode, spaceId: _activeSpaceId, selectImmediately: true);
            }
            catch { }
        });
    }

    private void UpdateDefaultBrowserStatusUi()
    {
        if (DefaultBrowserStatusText == null || SetDefaultBrowserBtn == null) return;
        bool isDef = DefaultBrowserService.IsDefaultBrowser();
        if (isDef)
        {
            DefaultBrowserStatusText.Text = "✅ Velok đang là trình duyệt mặc định của Windows!";
            DefaultBrowserStatusText.Foreground = new SolidColorBrush(ThemeManagerService.IsDarkActive
                ? Color.FromRgb(52, 211, 153)
                : Color.FromRgb(5, 150, 105));
            SetDefaultBrowserBtn.Content = "⚙ Mở Cài đặt Default Apps";
        }
        else
        {
            DefaultBrowserStatusText.Text = "Velok chưa được đặt làm trình duyệt mặc định";
            DefaultBrowserStatusText.Foreground = (Brush)(Application.Current.TryFindResource("LbTextPrimary") ?? Brushes.Black);
            SetDefaultBrowserBtn.Content = "🌐 Đặt Velok làm trình duyệt mặc định";
        }
    }

    private void SetDefaultBrowser_Click(object sender, RoutedEventArgs e)
    {
        bool ok = DefaultBrowserService.RegisterInWindowsRegistry();
        DefaultBrowserService.OpenWindowsDefaultAppsSettings();
        UpdateDefaultBrowserStatusUi();
        ShowToast(ok
            ? "🌐 Đã đăng ký Velok! Bấm 'Set default' trong cửa sổ Windows vừa mở là xong."
            : "Đã mở Cài đặt Default Apps của Windows — hãy chọn Velok.");
    }
}
