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
        StateChanged += (_, _) => InvalidateVisual();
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
    // SPACES & TAB MANAGEMENT (LAZY LOAD + TRY-SUSPEND + UNLOAD 0 MB)
    // =========================================================================

    private void RefreshSpaceVisuals()
    {
        UpdateWindowTitle();

        _visibleSpaceTabs.Clear();
        foreach (var t in _allTabs.Where(t => t.SpaceId == _activeSpaceId))
        {
            _visibleSpaceTabs.Add(t);
        }
    }

    private void SpacesDropdownBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();

        var mSearch = new System.Windows.Controls.MenuItem { Header = "🔍 Tìm kiếm Tab & Lệnh nhanh (Ctrl+K)" };
        mSearch.Click += (_, _) => ShowCommandPalette();
        menu.Items.Add(mSearch);

        menu.Items.Add(new Separator());
        var mPersonal = new System.Windows.Controls.MenuItem { Header = "🏠 Không gian: Cá nhân", IsChecked = _activeSpaceId == "personal" };
        mPersonal.Click += (_, _) => SwitchToSpace("personal");
        var mWork = new System.Windows.Controls.MenuItem { Header = "💼 Không gian: Công việc", IsChecked = _activeSpaceId == "work" };
        mWork.Click += (_, _) => SwitchToSpace("work");
        var mStudy = new System.Windows.Controls.MenuItem { Header = "📚 Không gian: Học tập", IsChecked = _activeSpaceId == "study" };
        mStudy.Click += (_, _) => SwitchToSpace("study");

        menu.Items.Add(mPersonal);
        menu.Items.Add(mWork);
        menu.Items.Add(mStudy);

        menu.Items.Add(new Separator());
        var mBmBar = new System.Windows.Controls.MenuItem
        {
            Header = _storage.Settings.SidebarCompact ? "👁 Hiện thanh Dấu trang (Ctrl+B)" : "🙈 Ẩn thanh Dấu trang (Ctrl+B)"
        };
        mBmBar.Click += (_, _) => ToggleSidebar_Click(this, new RoutedEventArgs());
        menu.Items.Add(mBmBar);

        menu.PlacementTarget = SpacesDropdownBtn;
        menu.IsOpen = true;
    }

    private BrowserTabItem CreateAndSelectTab(string url, bool isIncognito = false, string? spaceId = null, bool selectImmediately = true, bool playSound = true)
    {
        if (_isGuestMode) isIncognito = true;
        var targetSpace = spaceId ?? _activeSpaceId;
        var tab = new BrowserTabItem
        {
            Title = isIncognito ? "Tab Ẩn danh" : "Tab mới",
            Url = string.IsNullOrWhiteSpace(url) ? _storage.Settings.HomePage : url,
            SpaceId = targetSpace,
            IsIncognito = isIncognito,
            SleepState = TabSleepState.Unloaded,
            LastActiveUtc = DateTime.UtcNow
        };

        _allTabs.Add(tab);
        if (targetSpace == _activeSpaceId)
        {
            _visibleSpaceTabs.Add(tab);
            if (selectImmediately)
            {
                TabsListBox.SelectedItem = tab;
                TabsListBox.ScrollIntoView(tab);
            }
        }

        if (playSound)
        {
            UiSoundService.PlayTabOpen(_storage.Settings.EnableTabSounds);
        }

        SaveCurrentSession();
        return tab;
    }

    private async Task ActivateTabInPrimaryHostAsync(BrowserTabItem tab)
    {
        if (_htmlFullScreenTab != null && _htmlFullScreenTab != tab)
        {
            var prevFsTab = _htmlFullScreenTab;
            _htmlFullScreenTab = null;
            ExitHtmlFullScreenInTab(prevFsTab);
            SyncFullScreenState();
        }

        _activeTab = tab;
        tab.LastActiveUtc = DateTime.UtcNow;

        // If this tab was currently sitting in Split View right side, detach it from right side first
        if (_isSplitViewActive && _splitTab == tab)
        {
            CloseSplitViewInternal();
        }

        // Hide all other WebViews in PrimaryWebHost so background tabs can suspend
        foreach (UIElement child in PrimaryWebHost.Children)
        {
            child.Visibility = Visibility.Collapsed;
        }

        UrlTextBox.Text = (tab.Url == "about:blank" || tab.Url == "lite://newtab") ? "" : tab.Url;
        UpdateBookmarkStarVisual();
        UpdatePasswordKeyBadge();
        UpdateNavigationButtonsState();
        UpdateAdBlockBadge();
        UpdateZoomBadgeVisual();

        if (tab.WebView == null || !tab.IsWebViewInitialized)
        {
            LoadingTabBanner.Visibility = Visibility.Visible;
            await EnsureTabWebViewCreatedAsync(tab, PrimaryWebHost);
            LoadingTabBanner.Visibility = Visibility.Collapsed;
        }
        else
        {
            AttachWebViewToHost(tab.WebView, PrimaryWebHost);
            tab.WebView.Visibility = Visibility.Visible;
            if (tab.WebView.CoreWebView2 != null && tab.WebView.CoreWebView2.IsSuspended)
            {
                tab.WebView.CoreWebView2.Resume();
            }
            tab.SleepState = TabSleepState.Active;
        }

        UpdateNavigationButtonsState();
    }

    private async Task EnsureTabWebViewCreatedAsync(BrowserTabItem tab, Grid targetHost)
    {
        if (tab.WebView != null && tab.IsWebViewInitialized)
        {
            AttachWebViewToHost(tab.WebView, targetHost);
            tab.WebView.Visibility = Visibility.Visible;
            tab.SleepState = TabSleepState.Active;
            return;
        }

        var wv = new WebView2
        {
            DefaultBackgroundColor = ThemeManagerService.IsDarkActive
                ? System.Drawing.Color.FromArgb(255, 17, 21, 32)
                : System.Drawing.Color.White,
            Visibility = Visibility.Visible
        };

        tab.WebView = wv;
        AttachWebViewToHost(wv, targetHost);

        try
        {
            await _webEnv.InitializeWebViewAsync(wv, tab.IsIncognito);
            var env = await _webEnv.GetEnvironmentAsync();
            tab.IsWebViewInitialized = true;
            tab.SleepState = TabSleepState.Active;

            var core = wv.CoreWebView2;
            ApplyWebViewPreferredColorScheme(core);

            wv.ZoomFactorChanged += (_, _) =>
            {
                if (tab == _activeTab) UpdateZoomBadgeVisual();
            };

            // Inject lightweight bridge script before every document runs
            await core.AddScriptToExecuteOnDocumentCreatedAsync(ScriptInjectorService.GetBootstrapBridgeScript());

            // Network-level Ad & Tracker Blocker (100% synchronous response assignment -> zero COM race!)
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, args) =>
            {
                if (!_storage.Settings.AdBlockEnabled) return;
                if (args.ResourceContext == CoreWebView2WebResourceContext.Document &&
                    string.Equals(args.Request.Uri, core.Source, StringComparison.OrdinalIgnoreCase))
                    return;

                if (_adBlock.ShouldBlock(args.Request.Uri, core.Source))
                {
                    args.Response = env.CreateWebResourceResponse(Stream.Null, 403, "Blocked", "Content-Type: text/plain");
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        tab.BlockedAdsCount++;
                        if (tab == _activeTab) UpdateAdBlockBadge();
                    });
                }
            };

            // Intercept target="_blank" & 3-Layer Strict Popup Blocker
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                var targetUri = args.Uri;
                if (string.IsNullOrWhiteSpace(targetUri)) return;

                var pageUri = core.Source ?? tab.Url;

                // Hard-block known ad/tracker domains silently
                if (_storage.Settings.AdBlockEnabled && _adBlock.ShouldBlock(targetUri, pageUri))
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        tab.BlockedAdsCount++;
                        if (tab == _activeTab) UpdateAdBlockBadge();
                        ShowToast("🛡 Đã chặn cửa sổ popup quảng cáo!");
                    });
                    return;
                }

                // Strict Popup Blocker (blocks unrequested or cross-domain popups on movie/streaming sites)
                if (ShouldBlockPopupWindow(targetUri, pageUri, args.IsUserInitiated))
                {
                    Dispatcher.InvokeAsync(() => ShowPopupBlockedNotice(targetUri, pageUri, tab));
                    return;
                }

                Dispatcher.InvokeAsync(() =>
                {
                    CreateAndSelectTab(targetUri, isIncognito: tab.IsIncognito, spaceId: tab.SpaceId, selectImmediately: true);
                });
            };

            // Native Download integration -> routes directly into system Downloads folder & Downloads Drawer!
            core.DownloadStarting += (_, args) =>
            {
                args.Handled = true;
                var op = args.DownloadOperation;
                var fileName = Path.GetFileName(args.ResultFilePath);
                var destDir = string.IsNullOrWhiteSpace(_storage.Settings.DownloadsDirectory)
                    ? PortablePaths.DefaultDownloadsDir
                    : _storage.Settings.DownloadsDirectory;
                Directory.CreateDirectory(destDir);

                var destPath = GetUniquePath(Path.Combine(destDir, fileName));
                args.ResultFilePath = destPath;

                var dlTask = new DownloadTaskItem
                {
                    FileName = Path.GetFileName(destPath),
                    SourceUrl = op.Uri,
                    TargetPath = destPath,
                    StatusText = "Đang tải tệp...",
                    CancelAction = () => { try { op.Cancel(); } catch { } }
                };

                _downloads.Insert(0, dlTask);
                ShowToast($"⬇ Bắt đầu tải: {dlTask.FileName}");

                op.BytesReceivedChanged += (_, _) =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        long rec = op.BytesReceived;
                        long tot = (long)(op.TotalBytesToReceive ?? 0);
                        if (tot > 0)
                        {
                            double pct = rec * 100.0 / tot;
                            dlTask.ProgressPercent = pct;
                            dlTask.StatusText = $"{rec / 1024} / {tot / 1024} KB ({pct:F0}%)";
                        }
                        else
                        {
                            dlTask.StatusText = $"Đã tải {rec / 1024} KB";
                        }
                    });
                };

                op.StateChanged += (_, _) =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (op.State == CoreWebView2DownloadState.Completed)
                        {
                            dlTask.ProgressPercent = 100;
                            dlTask.IsCompleted = true;
                            dlTask.StatusText = "Hoàn tất";
                            ShowToast($"✅ Đã tải xong: {dlTask.FileName}");
                        }
                        else if (op.State == CoreWebView2DownloadState.Interrupted)
                        {
                            dlTask.IsFailed = true;
                            dlTask.StatusText = $"Gián đoạn ({op.InterruptReason})";
                        }
                    });
                };
            };

            // Lifecycle & UI sync events
            core.NavigationStarting += (_, args) =>
            {
                tab.IsLoading = true;
                tab.IsReaderMode = false;
                if (tab == _activeTab)
                {
                    ReloadIconView.Visibility = Visibility.Collapsed;
                    StopIconView.Visibility = Visibility.Visible;
                    if (!UrlTextBox.IsKeyboardFocusWithin && !args.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && args.Uri != "about:blank")
                        UrlTextBox.Text = args.Uri;
                }
            };

            core.SourceChanged += (_, _) =>
            {
                var src = core.Source;
                if (!string.IsNullOrWhiteSpace(src))
                {
                    if (src == "about:blank")
                    {
                        tab.Url = "lite://newtab";
                        if (tab == _activeTab && !UrlTextBox.IsKeyboardFocusWithin)
                            UrlTextBox.Text = "";
                    }
                    else
                    {
                        tab.Url = src;
                        if (tab == _activeTab && !UrlTextBox.IsKeyboardFocusWithin)
                            UrlTextBox.Text = src;
                        if (tab == _splitTab && !SplitUrlBox.IsKeyboardFocusWithin)
                            SplitUrlBox.Text = src;
                    }
                    if (tab == _activeTab)
                    {
                        UpdateBookmarkStarVisual();
                        UpdatePasswordKeyBadge();
                    }
                    if (!tab.IsIncognito && !_isGuestMode && (tab == _activeTab || tab == _splitTab))
                    {
                        _ = RefreshCredentialSuggestionsForTabAsync(tab);
                    }
                }
                UpdateNavigationButtonsState();
            };

            core.FaviconChanged += async (_, _) =>
            {
                try
                {
                    if (string.IsNullOrEmpty(core.FaviconUri))
                    {
                        tab.Favicon = null;
                        return;
                    }
                    using var favStream = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
                    if (favStream == null) return;
                    using var ms = new MemoryStream();
                    await favStream.CopyToAsync(ms);
                    if (ms.Length == 0) return;
                    ms.Position = 0;
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    tab.Favicon = bmp;
                }
                catch { }
            };

            core.DocumentTitleChanged += (_, _) =>
            {
                tab.Title = core.DocumentTitle;
                if (tab == _activeTab)
                {
                    UpdateWindowTitle();
                }
                if (!tab.IsIncognito)
                {
                    _storage.AddHistory(tab.Title, tab.Url);
                }
            };

            core.IsDocumentPlayingAudioChanged += (_, _) =>
            {
                tab.IsPlayingAudio = core.IsDocumentPlayingAudio;
            };

            core.IsMutedChanged += (_, _) =>
            {
                tab.IsMuted = core.IsMuted;
            };

            core.NavigationCompleted += async (_, _) =>
            {
                tab.IsLoading = false;
                if (tab == _activeTab)
                {
                    ReloadIconView.Visibility = Visibility.Visible;
                    StopIconView.Visibility = Visibility.Collapsed;
                }
                UpdateNavigationButtonsState();

                bool isBg = tab != _activeTab && tab != _splitTab;
                await _scripts.ApplyPageEnhancementsAsync(
                    wv,
                    _storage.Settings,
                    _storage.UserScripts,
                    tab.VideoSpeed,
                    isBg,
                    tab.VolumeBoostPercent);

                if (tab == _activeTab) UpdatePasswordKeyBadge();

                // Inject in-page 1-click saved credential suggestion dropdown & key badge (non-incognito/non-guest)
                if (!tab.IsIncognito && !_isGuestMode && !isBg)
                {
                    await RefreshCredentialSuggestionsForTabAsync(tab);
                }
            };

            // Bridge messages from page JS (Shift+Click Peek & YouTube SponsorBlock/Dislike)
            core.WebMessageReceived += async (_, args) =>
            {
                try
                {
                    var raw = args.TryGetWebMessageAsString();
                    if (string.IsNullOrWhiteSpace(raw)) return;
                    using var doc = JsonDocument.Parse(raw);
                    var type = doc.RootElement.TryGetProperty("type", out var tp) ? tp.GetString() : "";

                    if (type == "peekUrl" && doc.RootElement.TryGetProperty("url", out var uProp))
                    {
                        var peekUrl = uProp.GetString();
                        if (!string.IsNullOrWhiteSpace(peekUrl))
                        {
                            OpenPeekPreview(peekUrl!);
                        }
                    }
                    else if (type == "ytVideo" && doc.RootElement.TryGetProperty("videoId", out var vProp))
                    {
                        var vid = vProp.GetString();
                        if (!string.IsNullOrWhiteSpace(vid))
                        {
                            await _scripts.HandleYouTubeEnhancementsAsync(wv, vid!, _storage.Settings);
                        }
                    }
                    else if (type == "newtabSearch" && doc.RootElement.TryGetProperty("query", out var qProp))
                    {
                        var query = qProp.GetString();
                        if (!string.IsNullOrWhiteSpace(query))
                        {
                            NavigateTab(tab, query!);
                        }
                    }
                    else if (type == "loginUserHint" && !tab.IsIncognito && !_isGuestMode)
                    {
                        var hUrl = doc.RootElement.TryGetProperty("url", out var hu) ? (hu.GetString() ?? core.Source) : core.Source;
                        var hUser = doc.RootElement.TryGetProperty("username", out var hus) ? (hus.GetString() ?? "").Trim() : "";
                        var hDomain = PasswordVaultService.NormalizeDomain(hUrl);
                        if (!string.IsNullOrEmpty(hDomain) && hUser.Length >= 3)
                        {
                            _recentLoginUserByDomain[hDomain] = (hUser, DateTime.UtcNow);
                        }
                    }
                    else if (type == "savePasswordPrompt" && !tab.IsIncognito && !_isGuestMode)
                    {
                        var pUrl = doc.RootElement.TryGetProperty("url", out var pu) ? (pu.GetString() ?? core.Source) : core.Source;
                        var pUser = doc.RootElement.TryGetProperty("username", out var pus) ? (pus.GetString() ?? "").Trim() : "";
                        var pPass = doc.RootElement.TryGetProperty("password", out var pp) ? (pp.GetString() ?? "") : "";
                        if (string.IsNullOrWhiteSpace(pUser))
                        {
                            var dom = PasswordVaultService.NormalizeDomain(pUrl);
                            if (!string.IsNullOrEmpty(dom) &&
                                _recentLoginUserByDomain.TryGetValue(dom, out var recent) &&
                                (DateTime.UtcNow - recent.SeenUtc).TotalMinutes <= 10)
                            {
                                pUser = recent.Username;
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(pUrl) && !string.IsNullOrWhiteSpace(pUser) && !string.IsNullOrWhiteSpace(pPass))
                        {
                            PromptToSaveCredential(pUrl, pUser, pPass);
                        }
                    }
                    else if (type == "requestCredentialFill" && !tab.IsIncognito && !_isGuestMode)
                    {
                        var reqUser = doc.RootElement.TryGetProperty("username", out var ru) ? (ru.GetString() ?? "") : "";
                        var reqDom = doc.RootElement.TryGetProperty("domain", out var rd) ? (rd.GetString() ?? "") : "";
                        // Always verify against WebView2's trusted core.Source to prevent cross-origin spoofing
                        var trustedMatches = _passwordVault.GetMatchesForUrl(core.Source);
                        var chosen = trustedMatches.FirstOrDefault(m =>
                                string.Equals(m.Username, reqUser, StringComparison.OrdinalIgnoreCase) &&
                                (string.IsNullOrEmpty(reqDom) || string.Equals(m.Domain, reqDom, StringComparison.OrdinalIgnoreCase)))
                            ?? trustedMatches.FirstOrDefault(m => string.Equals(m.Username, reqUser, StringComparison.OrdinalIgnoreCase));
                        if (chosen != null)
                        {
                            bool ok = await _scripts.AutofillCredentialAsync(wv, chosen.Username, chosen.Password, onlyIfEmpty: false);
                            if (ok)
                            {
                                ShowToast($"🔑 Đã tự điền tài khoản \"{chosen.Username}\"!");
                            }
                        }
                    }
                    else if (type == "quickTranslateText" && doc.RootElement.TryGetProperty("text", out var trProp))
                    {
                        var txt = trProp.GetString();
                        if (!string.IsNullOrWhiteSpace(txt))
                        {
                            var popup = QuickToolPopupWindow.CreateTranslatePopup(txt!, _storage.Settings.DownloadsDirectory);
                            popup.Owner = this;
                            popup.ShowDialog();
                        }
                    }
                    else if (type == "quickSearchText" && doc.RootElement.TryGetProperty("text", out var srProp))
                    {
                        var txt = srProp.GetString();
                        if (!string.IsNullOrWhiteSpace(txt))
                        {
                            var searchUrl = UrlHelper.NormalizeInputToUrl(txt!, _storage.Settings.SearchEngine);
                            CreateAndSelectTab(searchUrl, isIncognito: tab.IsIncognito, spaceId: tab.SpaceId);
                        }
                    }
                    else if (type == "popupBlocked" && doc.RootElement.TryGetProperty("url", out var pbProp))
                    {
                        var blockedUrl = pbProp.GetString();
                        if (!string.IsNullOrWhiteSpace(blockedUrl))
                        {
                            ShowPopupBlockedNotice(blockedUrl!, core.Source ?? tab.Url, tab);
                        }
                    }
                    else if (type == "clickjackBlocked")
                    {
                        tab.BlockedAdsCount++;
                        if (tab == _activeTab) UpdateAdBlockBadge();
                        ShowToast("🛡 Đã vô hiệu hóa lớp phủ tàng hình cướp click — hãy bấm Play lại!");
                    }
                }
                catch { }
            };

            // Fullscreen HTML5 Video support (e.g. YouTube fullscreen button!)
            core.ContainsFullScreenElementChanged += (_, _) =>
            {
                bool htmlFs = core.ContainsFullScreenElement;
                if (htmlFs)
                {
                    if (tab == _activeTab || (_isSplitViewActive && tab == _splitTab))
                    {
                        _htmlFullScreenTab = tab;
                        SyncFullScreenState();
                    }
                }
                else if (_htmlFullScreenTab == tab)
                {
                    _htmlFullScreenTab = null;
                    SyncFullScreenState();
                }
            };

            core.IsMuted = tab.IsMuted;
            NavigateCoreToTabUrl(core, tab);
        }
        catch (Exception ex)
        {
            ShowToast($"Lỗi khởi tạo WebView2: {ex.Message}");
        }
    }

    private static void AttachWebViewToHost(WebView2 wv, Grid targetHost)
    {
        if (wv.Parent is Panel oldParent)
        {
            if (ReferenceEquals(oldParent, targetHost)) return;
            oldParent.Children.Remove(wv);
        }
        targetHost.Children.Add(wv);
    }

    public async Task FreezeTabAsync(BrowserTabItem tab)
    {
        if (tab == _activeTab || tab == _splitTab) return;
        if (tab.WebView?.CoreWebView2 == null || !tab.IsWebViewInitialized) return;
        if (tab.SleepState == TabSleepState.Frozen) return;

        // Do not auto-freeze tabs actively playing music/podcast unless user muted them
        if (tab.WebView.CoreWebView2.IsDocumentPlayingAudio && !tab.IsMuted) return;

        try
        {
            tab.WebView.Visibility = Visibility.Collapsed;
            bool ok = await tab.WebView.CoreWebView2.TrySuspendAsync();
            if (ok)
            {
                tab.SleepState = TabSleepState.Frozen;
            }
        }
        catch { }
    }

    public void UnloadTabRam(BrowserTabItem tab)
    {
        if (tab == _activeTab)
        {
            ShowToast("Không thể xả tab đang xem trực tiếp — hãy chuyển sang tab khác trước.");
            return;
        }

        if (tab == _htmlFullScreenTab)
        {
            _htmlFullScreenTab = null;
            SyncFullScreenState();
        }

        if (tab == _splitTab)
        {
            CloseSplitViewInternal();
        }

        if (tab.WebView != null)
        {
            if (tab.WebView.Parent is Panel p) p.Children.Remove(tab.WebView);
            try { tab.WebView.Dispose(); } catch { }
            tab.WebView = null;
        }

        tab.IsWebViewInitialized = false;
        tab.IsLoading = false;
        tab.IsPlayingAudio = false;
        tab.SleepState = TabSleepState.Unloaded;
        UpdateRamMeter();
    }

    private void CloseTab(BrowserTabItem tab, bool playSound = true)
    {
        if (playSound)
        {
            UiSoundService.PlayTabClose(_storage.Settings.EnableTabSounds);
        }

        if (!tab.IsIncognito && !string.IsNullOrWhiteSpace(tab.Url) && tab.Url != "about:blank")
        {
            _recentlyClosed.Push((tab.Title, tab.Url, tab.SpaceId));
        }

        if (tab == _htmlFullScreenTab)
        {
            _htmlFullScreenTab = null;
            SyncFullScreenState();
        }

        if (tab == _splitTab)
        {
            CloseSplitViewInternal();
        }

        int removedIndex = _visibleSpaceTabs.IndexOf(tab);
        _visibleSpaceTabs.Remove(tab);
        _allTabs.Remove(tab);

        if (tab.WebView != null)
        {
            if (tab.WebView.Parent is Panel p) p.Children.Remove(tab.WebView);
            try { tab.WebView.Dispose(); } catch { }
            tab.WebView = null;
        }

        if (_visibleSpaceTabs.Count == 0)
        {
            CreateAndSelectTab(_storage.Settings.HomePage, isIncognito: false, spaceId: _activeSpaceId, selectImmediately: true, playSound: false);
        }
        else if (tab == _activeTab)
        {
            int nextIdx = Math.Clamp(removedIndex, 0, _visibleSpaceTabs.Count - 1);
            TabsListBox.SelectedIndex = nextIdx;
        }

        SaveCurrentSession();
        UpdateRamMeter();
    }

    // =========================================================================
    // PERIODIC MAINTENANCE: RAM METER & AUTO-FREEZE BACKGROUND TABS
    // =========================================================================

    private async Task OnMaintenanceTickAsync()
    {
        UpdateRamMeter();

        int autoMin = _storage.Settings.AutoSleepMinutes;
        if (autoMin <= 0) return;

        var cutoff = DateTime.UtcNow.AddMinutes(-autoMin);
        foreach (var tab in _allTabs)
        {
            if (tab == _activeTab || tab == _splitTab)
            {
                tab.LastActiveUtc = DateTime.UtcNow;
                continue;
            }

            if (tab.SleepState == TabSleepState.Active && tab.LastActiveUtc < cutoff)
            {
                await FreezeTabAsync(tab);
            }
        }
    }

    private void UpdateRamMeter()
    {
        var (totalMb, shellMb, childProcs) = RamMonitorService.GetMemoryUsage();
        int activeCount = _allTabs.Count(t => t.SleepState == TabSleepState.Active);
        int frozenCount = _allTabs.Count(t => t.SleepState == TabSleepState.Frozen);
        int unloadedCount = _allTabs.Count(t => t.SleepState == TabSleepState.Unloaded);

        RamUsageText.Text = $"⚡ {totalMb} MB";

        RamUsageText.ToolTip =
            $"Tổng RAM trình duyệt: {totalMb} MB\n" +
            $"• Vỏ Velok (.NET 10): {shellMb} MB\n" +
            $"• Tiến trình con WebView2 ({childProcs}): {Math.Max(0, totalMb - shellMb)} MB\n" +
            $"• Tab Sống: {activeCount}  |  Đóng băng (❄): {frozenCount}  |  Chưa nạp/Đã xả (○): {unloadedCount}";
    }

    // =========================================================================
    // NAVIGATION & OMNIBAR EVENTS
    // =========================================================================

    private void NavigateCoreToTabUrl(CoreWebView2 core, BrowserTabItem tab)
    {
        if (string.Equals(tab.Url, "lite://newtab", StringComparison.OrdinalIgnoreCase))
        {
            var html = ScriptInjectorService.BuildNewTabHtml(_storage.Settings.SearchEngine, _favorites, tab.IsIncognito, ThemeManagerService.IsDarkActive);
            core.NavigateToString(html);
        }
        else
        {
            core.Navigate(tab.Url);
        }
    }

    private async void NavigateTab(BrowserTabItem tab, string rawInput)
    {
        string finalUrl;
        if (string.Equals(rawInput?.Trim(), "lite://newtab", StringComparison.OrdinalIgnoreCase))
        {
            finalUrl = "lite://newtab";
        }
        else
        {
            finalUrl = UrlHelper.NormalizeInputToUrl(rawInput ?? "", _storage.Settings.SearchEngine);
            if (_storage.Settings.CleanTrackingUrls)
                finalUrl = UrlHelper.CleanTrackingUrl(finalUrl);
        }

        tab.Url = finalUrl;
        tab.Favicon = null;
        if (tab == _activeTab)
            UrlTextBox.Text = finalUrl == "lite://newtab" ? "" : finalUrl;

        if (tab.WebView?.CoreWebView2 == null || !tab.IsWebViewInitialized)
        {
            if (tab == _activeTab)
                await ActivateTabInPrimaryHostAsync(tab);
        }
        else
        {
            NavigateCoreToTabUrl(tab.WebView.CoreWebView2, tab);
            tab.WebView.Focus();
        }
    }

    private void NavigateActiveTab(string rawInput)
    {
        if (_activeTab == null)
        {
            var finalUrl = UrlHelper.NormalizeInputToUrl(rawInput, _storage.Settings.SearchEngine);
            CreateAndSelectTab(finalUrl);
            return;
        }
        NavigateTab(_activeTab, rawInput);
    }

    private void UrlTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            var text = UrlTextBox.Text.Trim();
            if (string.IsNullOrEmpty(text)) return;

            if ((Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt)
            {
                var url = UrlHelper.NormalizeInputToUrl(text, _storage.Settings.SearchEngine);
                CreateAndSelectTab(url);
            }
            else
            {
                NavigateActiveTab(text);
            }
        }
        else if (e.Key == Key.Escape && _activeTab != null)
        {
            UrlTextBox.Text = _activeTab.Url;
            _activeTab.WebView?.Focus();
        }
    }

    private void UrlTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        UrlTextBox.SelectAll();
    }

    private void UrlTextBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!UrlTextBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            UrlTextBox.Focus();
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.WebView?.CoreWebView2?.CanGoBack == true)
            _activeTab.WebView.CoreWebView2.GoBack();
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.WebView?.CoreWebView2?.CanGoForward == true)
            _activeTab.WebView.CoreWebView2.GoForward();
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.WebView?.CoreWebView2 == null) return;
        if (_activeTab.IsLoading)
            _activeTab.WebView.CoreWebView2.Stop();
        else if (string.Equals(_activeTab.Url, "lite://newtab", StringComparison.OrdinalIgnoreCase))
            NavigateCoreToTabUrl(_activeTab.WebView.CoreWebView2, _activeTab);
        else
            _activeTab.WebView.CoreWebView2.Reload();
    }

    private void UpdateNavigationButtonsState()
    {
        var core = _activeTab?.WebView?.CoreWebView2;
        BackBtn.IsEnabled = core?.CanGoBack == true;
        ForwardBtn.IsEnabled = core?.CanGoForward == true;
        bool isLoading = _activeTab?.IsLoading == true;
        ReloadIconView.Visibility = isLoading ? Visibility.Collapsed : Visibility.Visible;
        StopIconView.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchEngineBadge_Click(object sender, RoutedEventArgs e)
    {
        _storage.Settings.SearchEngine = _storage.Settings.SearchEngine == "Google" ? "DuckDuckGo" : "Google";
        _storage.SaveSettings();
        SyncSettingsToUi();
        ShowToast($"🔍 Đã chuyển công cụ tìm kiếm mặc định sang {_storage.Settings.SearchEngine}!");
    }

    private void CopyCleanUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab == null) return;
        var clean = UrlHelper.CleanTrackingUrl(_activeTab.Url);
        Clipboard.SetText(clean);
        ShowToast($"🧹 Đã copy Link sạch: {clean}");
    }

    private void ToggleBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab == null) return;
        bool added = _storage.ToggleBookmark(_activeTab.Title, _activeTab.Url);
        UpdateBookmarkStarVisual();
        RefreshLibraryList();
        ShowToast(added ? "★ Đã lưu vào Dấu trang!" : "☆ Đã xóa khỏi Dấu trang.");
    }

    private void UpdateBookmarkStarVisual()
    {
        bool starred = _storage.IsBookmarked(_activeTab?.Url);
        var goldBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
        BookmarkStarPath.Fill = starred ? goldBrush : Brushes.Transparent;
        BookmarkStarBtn.Foreground = starred
            ? goldBrush
            : (Brush)(Application.Current.TryFindResource("LbTextPrimary") ?? Brushes.Black);
    }

    private void ToggleAdBlockQuick_Click(object sender, RoutedEventArgs e)
    {
        _storage.Settings.AdBlockEnabled = !_storage.Settings.AdBlockEnabled;
        _storage.SaveSettings();
        SyncSettingsToUi();
        UpdateAdBlockBadge();
        ShowToast(_storage.Settings.AdBlockEnabled
            ? "🛡 Đã BẬT Chặn quảng cáo & tracker tầng Network!"
            : "⚪ Đã TẮT tạm thời Chặn quảng cáo.");
    }

    private void UpdateAdBlockBadge()
    {
        int tabCount = _activeTab?.BlockedAdsCount ?? 0;
        if (_storage.Settings.AdBlockEnabled)
        {
            AdBlockCountText.Text = tabCount.ToString();
            AdBlockBadgeBtn.Foreground = new SolidColorBrush(ThemeManagerService.IsDarkActive
                ? Color.FromRgb(52, 211, 153)
                : Color.FromRgb(5, 150, 105));
        }
        else
        {
            AdBlockCountText.Text = "Tắt";
            AdBlockBadgeBtn.Foreground = (Brush)(Application.Current.TryFindResource("LbTextSecondary") ?? Brushes.Gray);
        }
        AdBlockStatsLabel.Text = $"Đang nạp: {_adBlock.RuleCount:N0} domain  •  Đã chặn tổng: {_adBlock.TotalBlockedCount:N0}";
    }

    // =========================================================================
    // SIDEBAR, SPACES, FAVORITE TILES & TAB ACTIONS
    // =========================================================================

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _storage.Settings.SidebarCompact = !_storage.Settings.SidebarCompact;
        _storage.SaveSettings();
        ApplySidebarCompactVisual(_storage.Settings.SidebarCompact);
    }

    private void ApplySmartWindowFit()
    {
        var work = SystemParameters.WorkArea;
        double maxW = Math.Max(680, work.Width - 24);
        double maxH = Math.Max(460, work.Height - 24);

        double desiredW = _storage.Settings.WindowWidth > 0 ? _storage.Settings.WindowWidth : 1120;
        double desiredH = _storage.Settings.WindowHeight > 0 ? _storage.Settings.WindowHeight : 660;

        Width = Math.Min(desiredW, maxW);
        Height = Math.Min(desiredH, maxH);
        Left = work.Left + Math.Max(0, (work.Width - Width) / 2.0);
        Top = work.Top + Math.Max(0, (work.Height - Height) / 2.0);

        WindowState = _storage.Settings.WindowMaximized ? WindowState.Maximized : WindowState.Normal;
    }

    private void ApplySidebarCompactVisual(bool hideBookmarksBar)
    {
        if (_isFullScreenActive) return;
        BookmarksBarRow.Height = new GridLength(hideBookmarksBar ? 0 : 34);
        BookmarksBarBorder.Visibility = hideBookmarksBar ? Visibility.Collapsed : Visibility.Visible;
        UpdateRamMeter();
    }

    private void SwitchSpace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string spaceId } && spaceId != _activeSpaceId)
        {
            SwitchToSpace(spaceId);
        }
    }

    private void SwitchToSpace(string spaceId)
    {
        _activeSpaceId = spaceId;
        if (!_allTabs.Any(t => t.SpaceId == _activeSpaceId))
        {
            _allTabs.Add(new BrowserTabItem
            {
                Title = "Tab mới",
                Url = _storage.Settings.HomePage,
                SpaceId = _activeSpaceId,
                SleepState = TabSleepState.Unloaded
            });
        }

        RefreshSpaceVisuals();
        if (_visibleSpaceTabs.Count > 0)
        {
            TabsListBox.SelectedIndex = 0;
        }
        SaveCurrentSession();
    }

    private void FavoriteTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: FavoriteTile fav })
        {
            // If an existing tab in current Space already has this domain, jump straight to it!
            var favDomain = UrlHelper.ExtractDomain(fav.Url);
            var existing = _visibleSpaceTabs.FirstOrDefault(t =>
                !string.IsNullOrEmpty(favDomain) && UrlHelper.ExtractDomain(t.Url) == favDomain);

            if (existing != null)
            {
                TabsListBox.SelectedItem = existing;
            }
            else
            {
                CreateAndSelectTab(fav.Url);
            }
        }
    }

    private void FavoriteOpenNewTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: FavoriteTile fav })
            CreateAndSelectTab(fav.Url);
    }

    private async void FavoriteOpenSplit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: FavoriteTile fav })
        {
            var tab = CreateAndSelectTab(fav.Url, selectImmediately: false);
            await OpenTabInSplitViewAsync(tab);
        }
    }

    private void FavoriteRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: FavoriteTile fav })
        {
            _favorites.Remove(fav);
            SaveCurrentSession();
        }
    }

    private void NewTab_Click(object sender, RoutedEventArgs e)
    {
        CreateAndSelectTab(_storage.Settings.HomePage);
        UrlTextBox.Focus();
        UrlTextBox.SelectAll();
    }

    private void NewIncognitoTab_Click(object sender, RoutedEventArgs e)
    {
        CreateAndSelectTab(_storage.Settings.HomePage, isIncognito: true);
        UrlTextBox.Focus();
        UrlTextBox.SelectAll();
        ShowToast("🔒 Đã mở Tab Ẩn danh (Tách riêng Cookie, không lưu lịch sử hay Session)!");
    }

    private async void TabsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TabsListBox.SelectedItem is BrowserTabItem selected)
        {
            await ActivateTabInPrimaryHostAsync(selected);
        }
    }

    private void TabItemGrid_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // Middle-click anywhere on tab closes it!
        if (e.ChangedButton == MouseButton.Middle && sender is FrameworkElement { Tag: BrowserTabItem tab })
        {
            e.Handled = true;
            CloseTab(tab);
        }
    }

    private void TabAudioMuteBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: BrowserTabItem tab })
        {
            ToggleTabMute(tab);
        }
    }

    private void ToggleTabMute(BrowserTabItem tab)
    {
        tab.IsMuted = !tab.IsMuted;
        if (tab.WebView?.CoreWebView2 != null)
        {
            tab.WebView.CoreWebView2.IsMuted = tab.IsMuted;
        }
        ShowToast(tab.IsMuted ? $"🔇 Đã tắt tiếng: {tab.Title}" : $"🔊 Đã bật tiếng: {tab.Title}");
    }

    private void CloseTabBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: BrowserTabItem tab })
        {
            CloseTab(tab);
        }
    }

    // Tab ContextMenu Handlers
    private void TabCtxPinFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab })
        {
            if (_favorites.Any(f => string.Equals(f.Url, tab.Url, StringComparison.OrdinalIgnoreCase)))
            {
                ShowToast("Trang này đã có sẵn trên ô Yêu thích!");
                return;
            }
            _favorites.Add(new FavoriteTile { Title = tab.Title, Url = tab.Url });
            SaveCurrentSession();
            ShowToast($"📌 Đã ghim \"{tab.Title}\" lên ô Yêu thích!");
        }
    }

    private async void TabCtxOpenSplit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab })
        {
            await OpenTabInSplitViewAsync(tab);
        }
    }

    private void TabCtxToggleMute_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab })
            ToggleTabMute(tab);
    }

    private async void TabCtxVolumeBoost_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab, CommandParameter: string pctStr } &&
            int.TryParse(pctStr, out int pct))
        {
            await ApplyVolumeBoostToTabAsync(tab, pct);
        }
    }

    private async Task ApplyVolumeBoostToTabAsync(BrowserTabItem? tab, int percent)
    {
        if (tab?.WebView == null || !tab.IsWebViewInitialized)
        {
            ShowToast("Tab hiện tại chưa tải nội dung media.");
            return;
        }
        tab.VolumeBoostPercent = percent;
        await _scripts.SetVolumeBoostAsync(tab.WebView, percent, showToast: true);
        ShowToast(percent == 100
            ? "🔊 Đã đặt lại âm lượng Web về 100% (Chuẩn)."
            : $"🔊 Đã tăng âm lượng tab \"{tab.Title}\" lên {percent}% (kèm chống rè)!");
    }

    private async void TabCtxFreezeNow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab })
        {
            if (tab == _activeTab)
            {
                ShowToast("Hãy chuyển sang tab khác trước khi đóng băng tab này.");
                return;
            }
            await FreezeTabAsync(tab);
            UpdateRamMeter();
            ShowToast($"❄ Đã đóng băng nhẹ tab: {tab.Title}");
        }
    }

    private void TabCtxUnloadRam_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab })
        {
            UnloadTabRam(tab);
            ShowToast($"🧹 Đã xả sạch 100% RAM của tab: {tab.Title}");
        }
    }

    private void TabCtxDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab })
        {
            CreateAndSelectTab(tab.Url, isIncognito: tab.IsIncognito, spaceId: tab.SpaceId);
        }
    }

    private void MoveTabToSpace(BrowserTabItem tab, string targetSpaceId)
    {
        if (tab.SpaceId == targetSpaceId) return;
        tab.SpaceId = targetSpaceId;
        RefreshSpaceVisuals();
        if (_visibleSpaceTabs.Count == 0)
            CreateAndSelectTab(_storage.Settings.HomePage);
        else if (!_visibleSpaceTabs.Contains(_activeTab!))
            TabsListBox.SelectedIndex = 0;

        SaveCurrentSession();
        ShowToast("🔀 Đã chuyển tab sang không gian làm việc khác.");
    }

    private void TabCtxMovePersonal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab }) MoveTabToSpace(tab, "personal");
    }

    private void TabCtxMoveWork_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab }) MoveTabToSpace(tab, "work");
    }

    private void TabCtxMoveStudy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab }) MoveTabToSpace(tab, "study");
    }

    private void TabCtxCloseOthers_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem keep })
        {
            var others = _visibleSpaceTabs.Where(t => t != keep).ToList();
            foreach (var o in others) CloseTab(o, playSound: false);
            if (others.Count > 0) UiSoundService.PlayTabClose(_storage.Settings.EnableTabSounds);
            TabsListBox.SelectedItem = keep;
        }
    }

    private void TabCtxClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab }) CloseTab(tab);
    }

    private async void SleepAllBackground_Click(object sender, RoutedEventArgs e)
    {
        bool hardUnload = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        int count = 0;

        foreach (var tab in _allTabs.ToList())
        {
            if (tab == _activeTab || tab == _splitTab) continue;
            if (hardUnload)
            {
                if (tab.SleepState != TabSleepState.Unloaded)
                {
                    UnloadTabRam(tab);
                    count++;
                }
            }
            else
            {
                if (tab.SleepState == TabSleepState.Active)
                {
                    await FreezeTabAsync(tab);
                    count++;
                }
            }
        }

        UpdateRamMeter();
        ShowToast(hardUnload
            ? $"🧹 Đã xả sạch 100% RAM của {count} tab nền!"
            : $"❄ Đã đóng băng nhẹ {count} tab nền! (Mẹo: Giữ Shift+Click để xả sạch 0 MB)");
    }

    // =========================================================================
    // SPLIT VIEW (SIDE-BY-SIDE 2 TABS)
    // =========================================================================

    private async void ToggleSplitView_Click(object sender, RoutedEventArgs e)
    {
        if (_isSplitViewActive)
        {
            CloseSplitViewInternal();
            ShowToast("Đã đóng Split View.");
            return;
        }

        // Pick another tab in current space, or create a new tab for the right pane
        var candidate = _visibleSpaceTabs.FirstOrDefault(t => t != _activeTab)
                        ?? CreateAndSelectTab(_storage.Settings.HomePage, selectImmediately: false);

        await OpenTabInSplitViewAsync(candidate);
    }

    private async Task OpenTabInSplitViewAsync(BrowserTabItem rightTab)
    {
        if (rightTab == _activeTab)
        {
            rightTab = CreateAndSelectTab(rightTab.Url, selectImmediately: false);
        }

        _isSplitViewActive = true;
        _splitTab = rightTab;

        SplitterCol.Width = new GridLength(6);
        SecondarySplitCol.Width = new GridLength(1, GridUnitType.Star);
        SplitDivider.Visibility = Visibility.Visible;
        SecondarySplitContainer.Visibility = Visibility.Visible;

        foreach (UIElement child in SplitWebHost.Children)
            child.Visibility = Visibility.Collapsed;

        SplitUrlBox.Text = rightTab.Url;
        await EnsureTabWebViewCreatedAsync(rightTab, SplitWebHost);
        if (rightTab.WebView?.CoreWebView2?.IsSuspended == true)
        {
            rightTab.WebView.CoreWebView2.Resume();
        }
        rightTab.SleepState = TabSleepState.Active;
        ShowToast($"◫ Đang chia đôi màn hình với: {rightTab.Title}");
    }

    private void SplitUrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _splitTab != null)
        {
            e.Handled = true;
            var url = UrlHelper.NormalizeInputToUrl(SplitUrlBox.Text, _storage.Settings.SearchEngine);
            _splitTab.Url = url;
            SplitUrlBox.Text = url;
            _splitTab.WebView?.CoreWebView2?.Navigate(url);
        }
    }

    private void CloseSplitView_Click(object sender, RoutedEventArgs e) => CloseSplitViewInternal();

    private void CloseSplitViewInternal()
    {
        bool splitWasHtmlFs = _splitTab != null && _htmlFullScreenTab == _splitTab;
        if (_splitTab?.WebView != null)
        {
            _splitTab.WebView.Visibility = Visibility.Collapsed;
            AttachWebViewToHost(_splitTab.WebView, PrimaryWebHost);
            _splitTab.WebView.Visibility = Visibility.Collapsed;
        }

        _splitTab = null;
        _isSplitViewActive = false;
        PrimaryWebCol.Width = new GridLength(1, GridUnitType.Star);
        SplitterCol.Width = new GridLength(0);
        SecondarySplitCol.Width = new GridLength(0);
        SplitDivider.Visibility = Visibility.Collapsed;
        SecondarySplitContainer.Visibility = Visibility.Collapsed;
        SplitHeaderRow.Height = new GridLength(32);
        SplitHeaderBorder.Visibility = Visibility.Visible;

        if (splitWasHtmlFs)
        {
            _htmlFullScreenTab = null;
            SyncFullScreenState();
        }
    }

    // =========================================================================
    // SMART TOOLS: VIDEO DOWNLOAD, DARK WEB, READER, SPEED, TRANSLATE, CAPTURE
    // =========================================================================

    private async void OpenVideoDownloader_Click(object sender, RoutedEventArgs e)
    {
        var currentUrl = _activeTab?.Url ?? "";
        var detected = await _videoDownloader.DetectDirectVideosInPageAsync(_activeTab?.WebView);

        var dlg = new VideoDownloadWindow(
            currentUrl,
            detected,
            _videoDownloader,
            onStartYtDlp: (url, preset) =>
            {
                var presetLabel = preset switch
                {
                    VideoQualityPreset.AudioMp3 => "MP3 Audio",
                    VideoQualityPreset.Mp4_720p => "MP4 720p",
                    VideoQualityPreset.Mp4_1080p => "MP4 1080p",
                    _ => "MP4 Best"
                };

                var task = new DownloadTaskItem
                {
                    FileName = $"[{presetLabel}] {(_activeTab?.Title ?? url)}",
                    SourceUrl = url,
                    IsVideoDownload = true,
                    StatusText = "Đang khởi động yt-dlp..."
                };

                _downloads.Insert(0, task);
                OpenRightDrawer("downloads");

                var outDir = string.IsNullOrWhiteSpace(_storage.Settings.DownloadsDirectory)
                    ? PortablePaths.DefaultDownloadsDir
                    : _storage.Settings.DownloadsDirectory;

                _ = Task.Run(() => _videoDownloader.DownloadWithYtDlpAsync(
                    url,
                    preset,
                    outDir,
                    task,
                    action => Dispatcher.InvokeAsync(action)));
            },
            onStartDirect: mediaUrl =>
            {
                var task = new DownloadTaskItem
                {
                    FileName = "Video trực tiếp",
                    SourceUrl = mediaUrl,
                    IsVideoDownload = true,
                    StatusText = "Đang kết nối luồng media..."
                };

                _downloads.Insert(0, task);
                OpenRightDrawer("downloads");

                var outDir = string.IsNullOrWhiteSpace(_storage.Settings.DownloadsDirectory)
                    ? PortablePaths.DefaultDownloadsDir
                    : _storage.Settings.DownloadsDirectory;

                _ = Task.Run(() => _videoDownloader.DownloadDirectMediaAsync(
                    mediaUrl,
                    outDir,
                    task,
                    action => Dispatcher.InvokeAsync(action)));
            })
        {
            Owner = this
        };

        dlg.ShowDialog();
    }

    private async void ToggleForceDarkDomain_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.WebView == null) return;
        var domain = UrlHelper.ExtractDomain(_activeTab.Url);
        if (string.IsNullOrEmpty(domain)) return;

        bool currentlyDark = _scripts.ShouldApplyForceDark(domain, _storage.Settings);
        bool nextDark = !currentlyDark;

        if (nextDark)
        {
            _storage.Settings.DisabledDarkDomains.Remove(domain);
            _storage.Settings.ForceDarkDomains.Add(domain);
        }
        else
        {
            _storage.Settings.ForceDarkDomains.Remove(domain);
            _storage.Settings.DisabledDarkDomains.Add(domain);
        }

        _storage.SaveSettings();
        await _scripts.SetForceDarkOnPageAsync(_activeTab.WebView, nextDark);
        ShowToast(nextDark
            ? $"🌙 Đã bật Force Dark Web cho {domain}"
            : $"☀ Đã tắt Force Dark Web cho {domain}");
    }

    private async void ToggleReaderMode_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.WebView == null) return;
        bool isNowOpen = await _scripts.ToggleReaderModeAsync(_activeTab.WebView, ThemeManagerService.IsDarkActive);
        _activeTab.IsReaderMode = isNowOpen;
        ShowToast(isNowOpen
            ? "📖 Đã bật Chế độ Đọc sạch (Bấm Esc hoặc nút Đóng để thoát)"
            : "Đã thoát Chế độ Đọc sạch.");
    }

    private void UpdateZoomBadgeVisual()
    {
        if (_activeTab?.WebView == null || !_activeTab.IsWebViewInitialized)
        {
            ZoomBadgeBtn.Visibility = Visibility.Collapsed;
            return;
        }
        int pct = (int)Math.Round(_activeTab.WebView.ZoomFactor * 100.0);
        if (pct == 100)
        {
            ZoomBadgeBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            ZoomBadgeBtn.Content = $"{pct}%";
            ZoomBadgeBtn.Visibility = Visibility.Visible;
        }
    }

    private void ZoomBadgeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.WebView != null)
        {
            _activeTab.WebView.ZoomFactor = 1.0;
            UpdateZoomBadgeVisual();
            ShowToast("🔍 Đã đặt lại tỉ lệ phóng to về 100%.");
        }
    }

    private void ToolsHubBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();

        // ── NHÓM 1: MEDIA & ÂM THANH ──────────────────────────────────────────
        double curSpeed = _activeTab?.VideoSpeed ?? 1.0;
        int curVol = _activeTab?.VolumeBoostPercent ?? 100;
        var grpMedia = new System.Windows.Controls.MenuItem { Header = "🎬  Media & Âm thanh" };

        var mVideoSpeed = new System.Windows.Controls.MenuItem { Header = $"⚡ Tốc độ Video ({curSpeed:0.##}x)" };
        double[] speeds = { 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0, 4.0 };
        foreach (var sp in speeds)
        {
            var s = sp;
            var item = new System.Windows.Controls.MenuItem
            {
                Header = Math.Abs(s - 1.0) < 0.01 ? "1.0x (Chuẩn)" : $"{s:0.##}x",
                IsChecked = Math.Abs(curSpeed - s) < 0.01
            };
            item.Click += async (_, _) =>
            {
                if (_activeTab?.WebView == null) return;
                _activeTab.VideoSpeed = s;
                await _scripts.SetVideoSpeedAsync(_activeTab.WebView, s);
            };
            mVideoSpeed.Items.Add(item);
        }
        grpMedia.Items.Add(mVideoSpeed);

        var mVolBoost = new System.Windows.Controls.MenuItem { Header = $"🔊 Tăng âm lượng Web ({curVol}%)" };
        int[] volLevels = { 50, 100, 125, 150, 200, 250, 300 };
        foreach (var lv in volLevels)
        {
            var level = lv;
            var vItem = new System.Windows.Controls.MenuItem
            {
                Header = level switch
                {
                    100 => "100% (Chuẩn mặc định)",
                    300 => "300% (Tối đa — chống rè)",
                    _ => $"{level}%"
                },
                IsChecked = curVol == level
            };
            vItem.Click += async (_, _) => await ApplyVolumeBoostToTabAsync(_activeTab, level);
            mVolBoost.Items.Add(vItem);
        }
        grpMedia.Items.Add(mVolBoost);

        grpMedia.Items.Add(new Separator());
        var pipItem = new System.Windows.Controls.MenuItem { Header = "🖼 Bật / Tắt Video nổi (Picture-in-Picture)" };
        pipItem.Click += async (_, _) =>
        {
            if (_activeTab?.WebView == null) return;
            ShowToast(await _scripts.TogglePictureInPictureAsync(_activeTab.WebView));
        };
        grpMedia.Items.Add(pipItem);
        menu.Items.Add(grpMedia);

        // ── NHÓM 2: ĐỌC & DỊCH TRANG ──────────────────────────────────────────
        var grpRead = new System.Windows.Controls.MenuItem { Header = "📖  Đọc & Dịch trang" };

        var mReader = new System.Windows.Controls.MenuItem { Header = "📖 Chế độ Đọc sạch bài báo (Reader Mode)" };
        mReader.Click += (_, _) => ToggleReaderMode_Click(this, new RoutedEventArgs());
        grpRead.Items.Add(mReader);

        var curDomain = UrlHelper.ExtractDomain(_activeTab?.Url);
        bool isDomainDark = !string.IsNullOrEmpty(curDomain) && _scripts.ShouldApplyForceDark(curDomain, _storage.Settings);
        var mForceDark = new System.Windows.Controls.MenuItem
        {
            Header = "🌙 Ép nền tối cho trang web này (Force Dark)",
            IsChecked = isDomainDark
        };
        mForceDark.Click += (_, _) => ToggleForceDarkDomain_Click(this, new RoutedEventArgs());
        grpRead.Items.Add(mForceDark);

        var mTranslate = new System.Windows.Controls.MenuItem { Header = "🌐 Dịch nhanh đoạn chữ đang bôi đen" };
        mTranslate.Click += (_, _) => QuickTranslate_Click(this, new RoutedEventArgs());
        grpRead.Items.Add(mTranslate);
        menu.Items.Add(grpRead);

        // ── NHÓM 3: CHỤP ẢNH, PDF & CHIA SẺ ───────────────────────────────────
        var grpCapture = new System.Windows.Controls.MenuItem { Header = "📸  Chụp ảnh, PDF & Chia sẻ" };

        var mVisible = new System.Windows.Controls.MenuItem { Header = "📸 Chụp vùng đang xem → Copy Clipboard (Ctrl+Shift+S)" };
        mVisible.Click += async (_, _) => await RunScreenshotAsync(fullPage: false);
        grpCapture.Items.Add(mVisible);

        var mFull = new System.Windows.Controls.MenuItem { Header = "📜 Chụp Toàn trang dài (Full Page PNG)" };
        mFull.Click += async (_, _) => await RunScreenshotAsync(fullPage: true);
        grpCapture.Items.Add(mFull);

        var mPdf = new System.Windows.Controls.MenuItem { Header = "📄 Xuất trang web ra file PDF (Khổ A4)" };
        mPdf.Click += async (_, _) => await RunExportPdfAsync();
        grpCapture.Items.Add(mPdf);

        grpCapture.Items.Add(new Separator());

        var mQr = new System.Windows.Controls.MenuItem { Header = "📱 Tạo mã QR mở trên điện thoại" };
        mQr.Click += (_, _) => OpenQrPopup();
        grpCapture.Items.Add(mQr);

        var mCleanUrl = new System.Windows.Controls.MenuItem { Header = "🧹 Copy Link sạch bỏ tracking (Ctrl+Shift+C)" };
        mCleanUrl.Click += (_, _) => CopyCleanUrl_Click(this, new RoutedEventArgs());
        grpCapture.Items.Add(mCleanUrl);
        menu.Items.Add(grpCapture);

        // ── NHÓM 4: CỬA SỔ & GIAO DIỆN ────────────────────────────────────────
        var grpUi = new System.Windows.Controls.MenuItem { Header = "🎨  Giao diện & Cửa sổ" };

        var tLight = new System.Windows.Controls.MenuItem { Header = "☀ Nền Sáng (Trắng — Mặc định)", IsChecked = _storage.Settings.ThemeMode == "Light" };
        tLight.Click += (_, _) => SetAppThemeMode("Light");
        var tDark = new System.Windows.Controls.MenuItem { Header = "🌙 Nền Tối (Dark Mode)", IsChecked = _storage.Settings.ThemeMode == "Dark" };
        tDark.Click += (_, _) => SetAppThemeMode("Dark");
        var tSys = new System.Windows.Controls.MenuItem { Header = "💻 Tự động theo hệ thống Windows", IsChecked = _storage.Settings.ThemeMode == "System" };
        tSys.Click += (_, _) => SetAppThemeMode("System");

        grpUi.Items.Add(tLight);
        grpUi.Items.Add(tDark);
        grpUi.Items.Add(tSys);
        grpUi.Items.Add(new Separator());

        var mTop = new System.Windows.Controls.MenuItem
        {
            Header = "📌 Ghim cửa sổ luôn nổi trên cùng (Always On Top)",
            IsChecked = _storage.Settings.AlwaysOnTop
        };
        mTop.Click += (_, _) => ToggleAlwaysOnTop_Click(this, new RoutedEventArgs());
        grpUi.Items.Add(mTop);

        var mFs = new System.Windows.Controls.MenuItem
        {
            Header = "⛶ Toàn màn hình hoàn toàn (F11)",
            IsChecked = _isFullScreenActive
        };
        mFs.Click += (_, _) => ToggleUserFullScreen();
        grpUi.Items.Add(mFs);

        if (!string.IsNullOrEmpty(curDomain))
        {
            bool isAllowed = _storage.Settings.PopupAllowedDomains.Contains(curDomain);
            var mPopSite = new System.Windows.Controls.MenuItem
            {
                Header = isAllowed ? $"🔓 Đang cho phép Popup trên {curDomain} (Bấm để chặn lại)" : $"🛡 Đang chặn Popup trên {curDomain} (Bấm để cho phép)",
                IsChecked = !isAllowed
            };
            mPopSite.Click += async (_, _) => await TogglePopupWhitelistForDomainAsync(curDomain);
            grpUi.Items.Add(mPopSite);
        }
        menu.Items.Add(grpUi);

        // ── NHÓM 5: ĐA NHIỆM & CÀI ĐẶT (KIỂU MENU 3 CHẤM CHROME) ───────────────
        menu.Items.Add(new Separator());

        var mSplit = new System.Windows.Controls.MenuItem { Header = _isSplitViewActive ? "◫  Đóng Split View (Chia đôi)" : "◫  Chia đôi màn hình (Split View)" };
        mSplit.Click += (_, _) => ToggleSplitView_Click(this, new RoutedEventArgs());
        menu.Items.Add(mSplit);

        var mNotes = new System.Windows.Controls.MenuItem { Header = "📝  Ghi chú nhanh Scratchpad (Ctrl+Shift+M)" };
        mNotes.Click += (_, _) => ToggleDrawer("notes");
        menu.Items.Add(mNotes);

        var mSideWeb = new System.Windows.Controls.MenuItem { Header = "🧩  Bảng Web phụ (ChatGPT / Dịch / Wiki)" };
        mSideWeb.Click += (_, _) => ToggleDrawer("sideweb");
        menu.Items.Add(mSideWeb);

        var mPasswords = new System.Windows.Controls.MenuItem { Header = $"🔑  Kho Mật khẩu ({_passwordVault.Credentials.Count} mục)" };
        mPasswords.Click += (_, _) => ToggleDrawer("passwords");
        menu.Items.Add(mPasswords);

        var mLibrary = new System.Windows.Controls.MenuItem { Header = "📚  Dấu trang & Lịch sử duyệt web" };
        mLibrary.Click += (_, _) => ToggleDrawer("library");
        menu.Items.Add(mLibrary);

        var mLock = new System.Windows.Controls.MenuItem { Header = "🔐  Khóa PIN (Ctrl+Shift+L) / Boss Key (Alt+Shift+X)" };
        mLock.Click += (_, _) => LockBrowserWithPin();
        menu.Items.Add(mLock);

        menu.Items.Add(new Separator());

        var mCmd = new System.Windows.Controls.MenuItem { Header = "⌘  Tìm nhanh mọi lệnh (Ctrl+K)" };
        mCmd.Click += (_, _) => ShowCommandPalette();
        menu.Items.Add(mCmd);

        var mSettings = new System.Windows.Controls.MenuItem { Header = "⚙  Cài đặt, AdBlock, YouTube & Cập nhật" };
        mSettings.Click += (_, _) => ToggleDrawer("settings");
        menu.Items.Add(mSettings);

        menu.PlacementTarget = ToolsHubBtn;
        menu.IsOpen = true;
    }

    private void VideoSpeedBtn_Click(object sender, RoutedEventArgs e)
    {
        ToolsHubBtn_Click(sender, e);
    }

    private void UpdateVideoSpeedButtonText() { }

    private async void QuickTranslate_Click(object sender, RoutedEventArgs e)
    {
        string selected = await _scripts.GetSelectedTextAsync(_activeTab?.WebView);
        var popup = QuickToolPopupWindow.CreateTranslatePopup(selected, _storage.Settings.DownloadsDirectory);
        popup.Owner = this;
        popup.ShowDialog();
    }

    private void CaptureToolsBtn_Click(object sender, RoutedEventArgs e) => ToolsHubBtn_Click(sender, e);

    private async Task RunScreenshotAsync(bool fullPage)
    {
        var (ok, savedPath, msg) = await PageToolsService.CaptureScreenshotAsync(
            _activeTab?.WebView,
            _storage.Settings.DownloadsDirectory,
            fullPage);
        if (ok && !string.IsNullOrEmpty(savedPath))
        {
            _downloads.Insert(0, new DownloadTaskItem
            {
                FileName = Path.GetFileName(savedPath),
                TargetPath = savedPath,
                ProgressPercent = 100,
                IsCompleted = true,
                StatusText = fullPage ? "Ảnh chụp Toàn trang" : "Ảnh chụp màn hình (Đã Copy)"
            });
        }
        ShowToast(msg);
    }

    private async Task RunExportPdfAsync()
    {
        ShowToast("⏳ Đang quét nạp ảnh lazy-load & xuất file PDF khổ A4...");
        var (ok, savedPath, msg) = await PageToolsService.ExportToPdfAsync(_activeTab?.WebView, _storage.Settings.DownloadsDirectory);
        if (ok && !string.IsNullOrEmpty(savedPath))
        {
            _downloads.Insert(0, new DownloadTaskItem
            {
                FileName = Path.GetFileName(savedPath),
                TargetPath = savedPath,
                ProgressPercent = 100,
                IsCompleted = true,
                StatusText = "Xuất PDF hoàn tất"
            });
            OpenRightDrawer("downloads");
        }
        ShowToast(msg);
    }

    private void OpenQrPopup()
    {
        var clean = UrlHelper.CleanTrackingUrl(_activeTab?.Url ?? "https://www.google.com");
        var popup = QuickToolPopupWindow.CreateQrPopup(clean, _storage.Settings.DownloadsDirectory);
        popup.Owner = this;
        popup.ShowDialog();
    }

    private void OpenPeekPreview(string url)
    {
        var peek = new PeekWindow(
            url,
            _webEnv,
            promoteToTabAction: promotedUrl => CreateAndSelectTab(promotedUrl))
        {
            Owner = this
        };
        peek.Show();
    }

    private void ToggleAlwaysOnTop_Click(object sender, RoutedEventArgs e)
    {
        _storage.Settings.AlwaysOnTop = !_storage.Settings.AlwaysOnTop;
        _storage.SaveSettings();
        ApplyAlwaysOnTopVisual(_storage.Settings.AlwaysOnTop);
        ShowToast(_storage.Settings.AlwaysOnTop
            ? "📌 Đã ghim cửa sổ luôn nổi trên mọi ứng dụng!"
            : "Đã tắt ghim cửa sổ nổi.");
    }

    private void ApplyAlwaysOnTopVisual(bool onTop)
    {
        Topmost = onTop;
        UpdateWindowTitle();
    }

    private void UpdateWindowTitle()
    {
        var tabTitle = string.IsNullOrWhiteSpace(_activeTab?.Title) ? "Velok" : _activeTab.Title;
        var profLabel = _isGuestMode ? "Khách" : (_activeProfile?.Name ?? "Hồ sơ");
        var pinLabel = _storage.Settings.AlwaysOnTop ? " [📌 Ghim nổi]" : "";
        Title = $"{tabTitle} — {profLabel} • Velok{pinLabel}";
    }

    // =========================================================================
    // COMMAND PALETTE (CTRL + K)
    // =========================================================================

    private void OpenCommandPalette_Click(object sender, RoutedEventArgs e) => ShowCommandPalette();

    private void ShowCommandPalette()
    {
        var entries = new List<PaletteEntry>();

        // 1. Open Tabs across all Spaces
        foreach (var tab in _allTabs)
        {
            var t = tab;
            string spaceName = t.SpaceId switch { "work" => "Công việc", "study" => "Học tập", _ => "Cá nhân" };
            entries.Add(new PaletteEntry
            {
                Icon = t.IsIncognito ? "🔒" : (t.SleepState == TabSleepState.Frozen ? "❄" : "🌐"),
                Title = t.Title,
                Subtitle = $"[{spaceName}] {t.Url}",
                Category = "Tab đang mở",
                Execute = () =>
                {
                    if (t.SpaceId != _activeSpaceId) SwitchToSpace(t.SpaceId);
                    TabsListBox.SelectedItem = t;
                }
            });
        }

        // 2. Quick Browser Commands
        entries.AddRange(new[]
        {
            new PaletteEntry { Icon = "❄", Title = "Ngủ hết tab nền (Đóng băng nhẹ TrySuspend)", Subtitle = "Giải phóng CPU/RAM mà vẫn giữ nguyên vị trí cuộn trang", Category = "Tối ưu RAM", Execute = () => SleepAllBackground_Click(this, new RoutedEventArgs()) },
            new PaletteEntry { Icon = "🧹", Title = "Xả sạch 100% RAM tất cả tab nền (Unload 0 MB)", Subtitle = "Đưa toàn bộ tab nền về 0 MB RAM ngay lập tức", Category = "Tối ưu RAM", Execute = () => { foreach (var tb in _allTabs.Where(x => x != _activeTab && x != _splitTab).ToList()) UnloadTabRam(tb); ShowToast("🧹 Đã xả sạch 100% RAM mọi tab nền!"); } },
            new PaletteEntry { Icon = "🔒", Title = "Mở Tab Ẩn danh mới (InPrivate)", Subtitle = "Tách riêng cookie, không lưu lịch sử (Ctrl+Shift+N)", Category = "Bảo mật", Execute = () => NewIncognitoTab_Click(this, new RoutedEventArgs()) },
            new PaletteEntry { Icon = "🎬", Title = "Tải Video & MP3 từ trang hiện tại", Subtitle = "Hỗ trợ YouTube, TikTok, Facebook, Reels, Web", Category = "Media", Execute = () => OpenVideoDownloader_Click(this, new RoutedEventArgs()) },
            new PaletteEntry { Icon = "🔊", Title = "Tăng âm lượng Web lên 200% (Volume Booster)", Subtitle = "Khuếch đại âm lượng video/phim bị nhỏ kèm chống rè", Category = "Media", Execute = async () => await ApplyVolumeBoostToTabAsync(_activeTab, 200) },
            new PaletteEntry { Icon = "📢", Title = "Tăng âm lượng Web tối đa 300% (Volume Booster)", Subtitle = "Khuếch đại âm lượng cực đại cho video rất nhỏ tiếng", Category = "Media", Execute = async () => await ApplyVolumeBoostToTabAsync(_activeTab, 300) },
            new PaletteEntry { Icon = "🔉", Title = "Đặt lại âm lượng Web về 100% (Chuẩn)", Subtitle = "Tắt khuếch đại âm lượng cho tab hiện tại", Category = "Media", Execute = async () => await ApplyVolumeBoostToTabAsync(_activeTab, 100) },
            new PaletteEntry { Icon = "◫", Title = "Bật / Tắt Split View (Chia đôi 2 tab)", Subtitle = "Xem song song 2 trang web trong cùng cửa sổ", Category = "Đa nhiệm", Execute = () => ToggleSplitView_Click(this, new RoutedEventArgs()) },
            new PaletteEntry { Icon = "🌙", Title = "Bật / Tắt Force Dark Web cho trang này", Subtitle = "Ép nền tối dịu mắt và tự nhớ theo tên miền", Category = "Giao diện", Execute = () => ToggleForceDarkDomain_Click(this, new RoutedEventArgs()) },
            new PaletteEntry { Icon = "📖", Title = "Bật / Tắt Reader Mode (Đọc sạch bài báo)", Subtitle = "Mozilla Readability lọc sạch quảng cáo và rác", Category = "Đọc", Execute = () => ToggleReaderMode_Click(this, new RoutedEventArgs()) },
            new PaletteEntry { Icon = "🌐", Title = "Dịch nhanh đoạn văn bản đang bôi đen", Subtitle = "Dịch ngay tại chỗ không cần mở tab mới", Category = "Tiện ích", Execute = () => QuickTranslate_Click(this, new RoutedEventArgs()) },
            new PaletteEntry { Icon = "📸", Title = "Chụp ảnh vùng đang xem → Copy vào Clipboard", Subtitle = "Phím tắt: Ctrl+Shift+S", Category = "Chụp & Xuất", Execute = async () => await RunScreenshotAsync(false) },
            new PaletteEntry { Icon = "📜", Title = "Chụp ảnh Toàn trang dài (Full Page PNG)", Subtitle = "Lưu toàn bộ chiều dài trang web vào Downloads", Category = "Chụp & Xuất", Execute = async () => await RunScreenshotAsync(true) },
            new PaletteEntry { Icon = "📄", Title = "Xuất trang web hiện tại ra PDF (Khổ A4 đầy đủ)", Subtitle = "Tự nạp ảnh lazy-load & lưu PDF vào thư mục Downloads của máy", Category = "Chụp & Xuất", Execute = async () => await RunExportPdfAsync() },
            new PaletteEntry { Icon = "☀", Title = "Giao diện: Chuyển sang Nền Sáng (Trắng)", Subtitle = "Nền trắng sáng sạch sẽ mặc định", Category = "Giao diện", Execute = () => SetAppThemeMode("Light") },
            new PaletteEntry { Icon = "🌙", Title = "Giao diện: Chuyển sang Nền Tối (Dark Mode)", Subtitle = "Nền tối dịu mắt ban đêm", Category = "Giao diện", Execute = () => SetAppThemeMode("Dark") },
            new PaletteEntry { Icon = "💻", Title = "Giao diện: Tự động theo hệ thống Windows", Subtitle = "Tự đổi Sáng/Tối theo cài đặt Windows", Category = "Giao diện", Execute = () => SetAppThemeMode("System") },
            new PaletteEntry { Icon = "📱", Title = "Tạo mã QR cho trang hiện tại", Subtitle = "Quét điện thoại để mở tiếp link sạch ngay", Category = "Tiện ích", Execute = OpenQrPopup },
            new PaletteEntry { Icon = "📝", Title = "Mở Ghi chú nhanh (Scratchpad)", Subtitle = "Tự động lưu vào Data\\notes.md (Ctrl+Shift+M)", Category = "Đa nhiệm", Execute = () => OpenRightDrawer("notes") },
            new PaletteEntry { Icon = "🧩", Title = "Mở Bảng Web phụ (Side Web Panel)", Subtitle = "Mở Google Dịch / ChatGPT / Wiki cạnh phải", Category = "Đa nhiệm", Execute = () => OpenRightDrawer("sideweb") },
            new PaletteEntry { Icon = "📌", Title = "Bật / Tắt Ghim cửa sổ nổi (Always On Top)", Subtitle = "Giữ trình duyệt luôn nổi trên các ứng dụng khác", Category = "Cửa sổ", Execute = () => ToggleAlwaysOnTop_Click(this, new RoutedEventArgs()) },
            new PaletteEntry { Icon = "⛶", Title = "Bật / Tắt Toàn màn hình hoàn toàn (F11)", Subtitle = "Ẩn toàn bộ thanh tiêu đề, tab, địa chỉ & taskbar", Category = "Cửa sổ", Execute = ToggleUserFullScreen },
            new PaletteEntry { Icon = "🕵️", Title = "Boss Key: Ẩn nhanh xuống khay hệ thống", Subtitle = "Tắt tiếng & ẩn cửa sổ tức thì (Phím toàn cục Alt+Shift+X)", Category = "Bảo mật", Execute = ToggleBossKeyTray },
            new PaletteEntry { Icon = "🔐", Title = "Khóa màn hình trình duyệt bằng mã PIN", Subtitle = "Che toàn bộ tab & tắt tiếng cho tới khi nhập đúng PIN", Category = "Bảo mật", Execute = LockBrowserWithPin },
            new PaletteEntry { Icon = "🔑", Title = "Mở Kho Mật khẩu (Xem / Thêm / Nhập CSV Chrome)", Subtitle = "Quản lý tài khoản & mật khẩu mã hóa chuẩn Windows DPAPI", Category = "Bảo mật", Execute = () => OpenRightDrawer("passwords") },
            new PaletteEntry { Icon = "👥", Title = "Mở màn hình Chọn tài khoản (Ai đang dùng Velok?)", Subtitle = "Chuyển đổi, thêm hoặc chỉnh sửa hồ sơ riêng biệt giống Chrome", Category = "Hồ sơ", Execute = OpenProfilePickerWindow },
            new PaletteEntry { Icon = "🌐", Title = "Đặt Velok làm trình duyệt mặc định (Windows)", Subtitle = "Đăng ký Registry và mở Windows Settings → Default apps", Category = "Hệ thống", Execute = () => SetDefaultBrowser_Click(this, new RoutedEventArgs()) },
            new PaletteEntry { Icon = "👤", Title = "Mở cửa sổ Chế độ Khách (Guest mode)", Subtitle = "Phiên duyệt tạm thời, đóng là xóa sạch 100% dữ liệu", Category = "Hồ sơ", Execute = () => SpawnProfileProcess("--guest") },
            new PaletteEntry { Icon = "🔄", Title = "Kiểm tra cập nhật LiteBrowser (Auto-Update)", Subtitle = "Tự động kiểm tra và cài đè bản mới nhất từ GitHub Releases", Category = "Hệ thống", Execute = async () => await RunUpdateCheckAsync(silentIfNoUpdate: false) },
            new PaletteEntry { Icon = "⚙", Title = "Mở Cài đặt, AdBlock & Custom CSS/JS", Subtitle = "Quản lý toàn bộ cấu hình Portable trên ổ D", Category = "Hệ thống", Execute = () => OpenRightDrawer("settings") }
        });

        // 3. Bookmarks
        foreach (var bm in _storage.Bookmarks)
        {
            var b = bm;
            entries.Add(new PaletteEntry
            {
                Icon = "★",
                Title = b.Title,
                Subtitle = b.Url,
                Category = "Dấu trang",
                Execute = () => CreateAndSelectTab(b.Url)
            });
        }

        var palette = new CommandPaletteWindow(entries, query => NavigateActiveTab(query))
        {
            Owner = this
        };
        palette.ShowDialog();
    }

    // =========================================================================
    // RIGHT SLIDING DRAWER (NOTES, DOWNLOADS, LIBRARY, SIDE WEB, SETTINGS)
    // =========================================================================

    private void ToggleDrawer(string mode)
    {
        if (_activeDrawerMode == mode && RightDrawerBorder.Visibility == Visibility.Visible)
        {
            CloseRightDrawer();
        }
        else
        {
            OpenRightDrawer(mode);
        }
    }

    private async void OpenRightDrawer(string mode)
    {
        _activeDrawerMode = mode;
        RightDrawerBorder.Visibility = Visibility.Visible;
        RightDrawerCol.Width = new GridLength(mode == "sideweb" ? 410 : 370);

        DrawerNotesPanel.Visibility = mode == "notes" ? Visibility.Visible : Visibility.Collapsed;
        DrawerDownloadsPanel.Visibility = mode == "downloads" ? Visibility.Visible : Visibility.Collapsed;
        DrawerLibraryPanel.Visibility = mode == "library" ? Visibility.Visible : Visibility.Collapsed;
        DrawerSideWebPanel.Visibility = mode == "sideweb" ? Visibility.Visible : Visibility.Collapsed;
        DrawerSettingsPanel.Visibility = mode == "settings" ? Visibility.Visible : Visibility.Collapsed;
        DrawerPasswordsPanel.Visibility = mode == "passwords" ? Visibility.Visible : Visibility.Collapsed;

        DrawerTitleText.Text = mode switch
        {
            "notes" => "📝 Ghi chú nhanh (Scratchpad)",
            "downloads" => "⬇ Quản lý Tải xuống (File & Video)",
            "library" => "📚 Dấu trang & Lịch sử",
            "sideweb" => "🧩 Bảng Web phụ (On-Demand)",
            "settings" => "⚙ Cài đặt & Tối ưu cá nhân",
            "passwords" => "🔑 Kho Mật khẩu (Mã hóa DPAPI)",
            _ => "Tiện ích"
        };

        if (mode == "library")
        {
            RefreshLibraryList();
        }
        else if (mode == "passwords")
        {
            RefreshPasswordsList();
        }
        else if (mode == "settings")
        {
            UpdateAdBlockBadge();
        }
        else if (mode == "sideweb")
        {
            await EnsureSideWebPanelLoadedAsync(_storage.Settings.SidePanelUrl);
        }
    }

    private void CloseRightDrawer()
    {
        _activeDrawerMode = "";
        RightDrawerBorder.Visibility = Visibility.Collapsed;
        RightDrawerCol.Width = new GridLength(0);
    }

    private void CloseRightDrawer_Click(object sender, RoutedEventArgs e) => CloseRightDrawer();
    private void ToggleNotesDrawer_Click(object sender, RoutedEventArgs e) => ToggleDrawer("notes");
    private void ToggleDownloadsDrawer_Click(object sender, RoutedEventArgs e) => ToggleDrawer("downloads");
    private void ToggleLibraryDrawer_Click(object sender, RoutedEventArgs e) => ToggleDrawer("library");
    private void ToggleSideWebDrawer_Click(object sender, RoutedEventArgs e) => ToggleDrawer("sideweb");
    private void ToggleSettingsDrawer_Click(object sender, RoutedEventArgs e) => ToggleDrawer("settings");

    // --- Scratchpad Notes ---
    private void NotesEditorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _notesSaveDebounce.Stop();
        _notesSaveDebounce.Start();
    }

    private void NotesInsertCurrentUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab == null) return;
        var clean = UrlHelper.CleanTrackingUrl(_activeTab.Url);
        var snippet = $"\n- [{_activeTab.Title}]({clean}) ({DateTime.Now:HH:mm dd/MM})\n";
        NotesEditorBox.AppendText(snippet);
        NotesEditorBox.CaretIndex = NotesEditorBox.Text.Length;
        NotesEditorBox.ScrollToEnd();
        _storage.SaveNotes(NotesEditorBox.Text);
    }

    private void NotesOpenFile_Click(object sender, RoutedEventArgs e)
    {
        _storage.SaveNotes(NotesEditorBox.Text);
        OpenFileOrFolderWithExplorer(PortablePaths.NotesFile);
    }

    // --- Downloads Drawer ---
    private void OpenDownloadsFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_storage.Settings.DownloadsDirectory);
        OpenFileOrFolderWithExplorer(_storage.Settings.DownloadsDirectory);
    }

    private void ClearFinishedDownloads_Click(object sender, RoutedEventArgs e)
    {
        var done = _downloads.Where(d => !d.CanCancel).ToList();
        foreach (var d in done) _downloads.Remove(d);
    }

    private void DownloadItemOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadTaskItem item })
        {
            if (!string.IsNullOrEmpty(item.TargetPath) && File.Exists(item.TargetPath))
                OpenFileOrFolderWithExplorer(item.TargetPath);
            else
                OpenFileOrFolderWithExplorer(_storage.Settings.DownloadsDirectory);
        }
    }

    private void DownloadItemCancel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadTaskItem item })
        {
            item.CancelAction?.Invoke();
        }
    }

    // --- Bookmarks & History Library ---
    private void ShowBookmarksList_Click(object sender, RoutedEventArgs e)
    {
        _isLibraryShowingBookmarks = true;
        ClearHistoryBtn.Visibility = Visibility.Collapsed;
        RefreshLibraryList();
    }

    private void ShowHistoryList_Click(object sender, RoutedEventArgs e)
    {
        _isLibraryShowingBookmarks = false;
        ClearHistoryBtn.Visibility = Visibility.Visible;
        RefreshLibraryList();
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        _storage.ClearHistory();
        RefreshLibraryList();
        ShowToast("🗑 Đã xóa toàn bộ lịch sử duyệt web.");
    }

    private void LibrarySearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshLibraryList();

    private void RefreshLibraryList()
    {
        var q = (LibrarySearchBox?.Text ?? "").Trim();
        if (_isLibraryShowingBookmarks)
        {
            var list = string.IsNullOrEmpty(q)
                ? _storage.Bookmarks.ToList()
                : _storage.Bookmarks.Where(b => b.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || b.Url.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
            LibraryListBox.ItemsSource = list;
        }
        else
        {
            var list = string.IsNullOrEmpty(q)
                ? _storage.History.ToList()
                : _storage.History.Where(h => h.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || h.Url.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
            LibraryListBox.ItemsSource = list;
        }
    }

    private void LibraryOpenUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url } && !string.IsNullOrWhiteSpace(url))
            CreateAndSelectTab(url);
    }

    private void LibraryListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LibraryListBox.SelectedItem is BookmarkItem bm)
            CreateAndSelectTab(bm.Url);
        else if (LibraryListBox.SelectedItem is HistoryItem hi)
            CreateAndSelectTab(hi.Url);
    }

    // --- Side Web Panel (On-Demand) ---
    private async Task EnsureSideWebPanelLoadedAsync(string url)
    {
        SideWebUrlBox.Text = url;
        if (_sidePanelWebView == null)
        {
            _sidePanelWebView = new WebView2
            {
                DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 17, 21, 33)
            };
            SideWebHost.Children.Clear();
            SideWebHost.Children.Add(_sidePanelWebView);

            await _webEnv.InitializeWebViewAsync(_sidePanelWebView, isIncognito: false);
            _sidePanelWebView.CoreWebView2.SourceChanged += (_, _) =>
            {
                SideWebUrlBox.Text = _sidePanelWebView.CoreWebView2.Source;
                _storage.Settings.SidePanelUrl = _sidePanelWebView.CoreWebView2.Source;
                _storage.SaveSettings();
            };
            _sidePanelWebView.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                _sidePanelWebView.CoreWebView2.Navigate(args.Uri);
            };
            _sidePanelWebView.CoreWebView2.Navigate(url);
        }
    }

    private async void SideWebPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string presetUrl })
        {
            _storage.Settings.SidePanelUrl = presetUrl;
            _storage.SaveSettings();
            await EnsureSideWebPanelLoadedAsync(presetUrl);
            _sidePanelWebView?.CoreWebView2?.Navigate(presetUrl);
        }
    }

    private async void SideWebUrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            var url = UrlHelper.NormalizeInputToUrl(SideWebUrlBox.Text, _storage.Settings.SearchEngine);
            await EnsureSideWebPanelLoadedAsync(url);
            _sidePanelWebView?.CoreWebView2?.Navigate(url);
        }
    }

    private void DisposeSideWeb_Click(object sender, RoutedEventArgs e)
    {
        if (_sidePanelWebView != null)
        {
            SideWebHost.Children.Clear();
            try { _sidePanelWebView.Dispose(); } catch { }
            _sidePanelWebView = null;
        }
        CloseRightDrawer();
        UpdateRamMeter();
        ShowToast("🧹 Đã đóng & xả 100% RAM của Bảng Web phụ!");
    }

    // =========================================================================
    // SETTINGS, HAGEZI ADBLOCK UPDATE, CUSTOM CSS/JS & PORTABLE CACHE
    // =========================================================================

    private void SyncSettingsToUi()
    {
        _isSuppressingSettingEvents = true;
        try
        {
            var s = _storage.Settings;
            var mode = string.IsNullOrWhiteSpace(s.ThemeMode) ? "Light" : s.ThemeMode;
            SettingThemeCombo.SelectedIndex = mode switch
            {
                "Dark" => 1,
                "System" => 2,
                _ => 0
            };
            UpdateThemeQuickButtonVisual(mode);

            SearchEngineBadgeBtn.Content = s.SearchEngine == "DuckDuckGo" ? "🦆" : "G";
            SearchEngineBadgeBtn.ToolTip = $"Đang tìm bằng {s.SearchEngine} — Bấm để đổi nhanh Google ↔ DuckDuckGo";
            SettingSearchCombo.SelectedIndex = s.SearchEngine == "DuckDuckGo" ? 1 : 0;

            SettingSleepCombo.SelectedIndex = s.AutoSleepMinutes switch
            {
                1 => 0,
                3 => 1,
                5 => 2,
                10 => 3,
                15 => 4,
                0 => 5,
                _ => 2
            };

            SettingShowPickerOnStartChk.IsChecked = _profileManager.Registry.ShowOnStartup;
            SettingRestoreSessionChk.IsChecked = s.RestoreSessionOnStartup;
            SettingTabSoundsChk.IsChecked = s.EnableTabSounds;
            SettingBlockBgAutoplayChk.IsChecked = s.BlockBackgroundAutoplay;
            SettingAdBlockChk.IsChecked = s.AdBlockEnabled;
            SettingPopupBlockerChk.IsChecked = s.PopupBlockerEnabled;
            SettingCleanUrlChk.IsChecked = s.CleanTrackingUrls;
            SettingSponsorBlockChk.IsChecked = s.SponsorBlockEnabled;
            SettingDislikeChk.IsChecked = s.ReturnYouTubeDislikeEnabled;
            SettingHideShortsChk.IsChecked = s.HideYouTubeShorts;
            SettingGlobalDarkChk.IsChecked = s.GlobalForceDarkWeb;
            SettingPinBox.Password = s.LockPin;
            CurrentVersionText.Text = $"Phiên bản hiện tại: v{AutoUpdateService.GetCurrentVersionString()}";
            SettingUpdateRepoBox.Text = s.UpdateGitHubRepo ?? "";
            SettingAutoUpdateStartupChk.IsChecked = s.CheckUpdateOnStartup;
        }
        finally
        {
            _isSuppressingSettingEvents = false;
        }
    }

    private void SettingThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSuppressingSettingEvents) return;
        if (SettingThemeCombo.SelectedItem is ComboBoxItem { Tag: string mode })
        {
            SetAppThemeMode(mode);
        }
    }

    private void AppThemeQuickBtn_Click(object sender, RoutedEventArgs e) => ToolsHubBtn_Click(sender, e);

    private void SetAppThemeMode(string mode)
    {
        _storage.Settings.ThemeMode = mode;
        _storage.SaveSettings();
        ThemeManagerService.ApplyTheme(mode);
        SyncSettingsToUi();

        string label = mode switch
        {
            "Dark" => "🌙 Đã chuyển sang giao diện Tối (Dark Mode)",
            "System" => "💻 Đã bật giao diện tự động theo hệ thống Windows",
            _ => "☀ Đã chuyển sang giao diện Sáng (Nền trắng)"
        };
        ShowToast(label);
    }

    private void UpdateThemeQuickButtonVisual(string mode) { }

    private void OnAppThemeChanged(bool isDark)
    {
        RefreshSpaceVisuals();
        UpdateBookmarkStarVisual();
        UpdateAdBlockBadge();
        ApplyAlwaysOnTopVisual(_storage.Settings.AlwaysOnTop);
        _ = RefreshCredentialSuggestionsForTabAsync(_activeTab);

        var bgCol = isDark ? System.Drawing.Color.FromArgb(255, 17, 21, 32) : System.Drawing.Color.White;
        foreach (var tab in _allTabs)
        {
            if (tab.WebView != null)
            {
                tab.WebView.DefaultBackgroundColor = bgCol;
                if (tab.WebView.CoreWebView2 != null)
                {
                    ApplyWebViewPreferredColorScheme(tab.WebView.CoreWebView2);
                    if (string.Equals(tab.Url, "lite://newtab", StringComparison.OrdinalIgnoreCase) &&
                        tab.SleepState == TabSleepState.Active)
                    {
                        NavigateCoreToTabUrl(tab.WebView.CoreWebView2, tab);
                    }
                }
            }
        }
    }

    private void ApplyWebViewPreferredColorScheme(CoreWebView2 core)
    {
        try
        {
            core.Profile.PreferredColorScheme = _storage.Settings.ThemeMode switch
            {
                "Dark" => CoreWebView2PreferredColorScheme.Dark,
                "System" => CoreWebView2PreferredColorScheme.Auto,
                _ => CoreWebView2PreferredColorScheme.Light
            };
        }
        catch { }
    }

    private void SettingSearchCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSuppressingSettingEvents) return;
        if (SettingSearchCombo.SelectedItem is ComboBoxItem { Tag: string eng })
        {
            _storage.Settings.SearchEngine = eng;
            _storage.SaveSettings();
            SearchEngineBadgeBtn.Content = eng == "DuckDuckGo" ? "🦆" : "G";
            SearchEngineBadgeBtn.ToolTip = $"Đang tìm bằng {eng} — Bấm để đổi nhanh Google ↔ DuckDuckGo";
        }
    }

    private void SettingSleepCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSuppressingSettingEvents) return;
        if (SettingSleepCombo.SelectedItem is ComboBoxItem { Tag: string minsStr } && int.TryParse(minsStr, out int mins))
        {
            _storage.Settings.AutoSleepMinutes = mins;
            _storage.SaveSettings();
        }
    }

    private async void SettingsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSuppressingSettingEvents) return;
        var s = _storage.Settings;
        s.RestoreSessionOnStartup = SettingRestoreSessionChk.IsChecked == true;
        s.EnableTabSounds = SettingTabSoundsChk.IsChecked == true;
        s.BlockBackgroundAutoplay = SettingBlockBgAutoplayChk.IsChecked == true;
        s.AdBlockEnabled = SettingAdBlockChk.IsChecked == true;
        s.PopupBlockerEnabled = SettingPopupBlockerChk.IsChecked == true;
        s.CleanTrackingUrls = SettingCleanUrlChk.IsChecked == true;
        s.SponsorBlockEnabled = SettingSponsorBlockChk.IsChecked == true;
        s.ReturnYouTubeDislikeEnabled = SettingDislikeChk.IsChecked == true;
        s.HideYouTubeShorts = SettingHideShortsChk.IsChecked == true;
        s.GlobalForceDarkWeb = SettingGlobalDarkChk.IsChecked == true;
        s.CheckUpdateOnStartup = SettingAutoUpdateStartupChk.IsChecked == true;
        _storage.SaveSettings();

        UpdateAdBlockBadge();

        if (_activeTab?.WebView != null && _activeTab.IsWebViewInitialized)
        {
            await _scripts.ApplyPageEnhancementsAsync(
                _activeTab.WebView,
                s,
                _storage.UserScripts,
                _activeTab.VideoSpeed,
                isBackgroundTab: false);
        }
    }

    private async void UpdateHaGeZi_Click(object sender, RoutedEventArgs e)
    {
        UpdateHaGeZiBtn.IsEnabled = false;
        UpdateHaGeZiBtn.Content = "⏳ Đang tải...";
        var (ok, _, msg) = await _adBlock.UpdateFromHaGeZiLightAsync();
        UpdateHaGeZiBtn.IsEnabled = true;
        UpdateHaGeZiBtn.Content = "🔄 Cập nhật HaGeZi Light";
        UpdateAdBlockBadge();
        ShowToast(msg);
    }

    private void OpenAdBlockFile_Click(object sender, RoutedEventArgs e)
    {
        OpenFileOrFolderWithExplorer(PortablePaths.AdBlockFile);
    }

    private void SavePin_Click(object sender, RoutedEventArgs e)
    {
        _storage.Settings.LockPin = SettingPinBox.Password.Trim();
        _storage.SaveSettings();
        ShowToast(string.IsNullOrEmpty(_storage.Settings.LockPin)
            ? "Đã tắt mã PIN khóa trình duyệt."
            : "🔐 Đã lưu mã PIN khóa cá nhân!");
    }

    private void AddUserScript_Click(object sender, RoutedEventArgs e)
    {
        var name = NewRuleNameBox.Text.Trim();
        var domain = NewRuleDomainBox.Text.Trim();
        var css = NewRuleCssBox.Text.Trim();
        var js = NewRuleJsBox.Text.Trim();

        if (string.IsNullOrEmpty(css) && string.IsNullOrEmpty(js))
        {
            ShowToast("Hãy nhập ít nhất mã CSS hoặc JS cho quy tắc.");
            return;
        }

        var rule = new UserScriptRule
        {
            Name = string.IsNullOrEmpty(name) ? "Custom Rule" : name,
            DomainPattern = string.IsNullOrEmpty(domain) ? "*" : domain,
            Css = css,
            Js = js,
            IsEnabled = true
        };

        _storage.UserScripts.Add(rule);
        _userScriptsObservable.Add(rule);
        _storage.SaveUserScripts();

        NewRuleCssBox.Clear();
        NewRuleJsBox.Clear();
        ShowToast($"✅ Đã lưu quy tắc CSS/JS cho {rule.DomainPattern}!");
    }

    private void UserScriptToggle_Click(object sender, RoutedEventArgs e)
    {
        _storage.SaveUserScripts();
    }

    private void DeleteUserScript_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: UserScriptRule rule })
        {
            _storage.UserScripts.Remove(rule);
            _userScriptsObservable.Remove(rule);
            _storage.SaveUserScripts();
        }
    }

    private void SaveUpdateRepo_Click(object sender, RoutedEventArgs e)
    {
        var normalized = AutoUpdateService.NormalizeOwnerRepo(SettingUpdateRepoBox.Text);
        if (string.IsNullOrWhiteSpace(SettingUpdateRepoBox.Text))
        {
            _storage.Settings.UpdateGitHubRepo = "";
            _storage.SaveSettings();
            UpdateStatusLabel.Text = "Đã tắt kiểm tra cập nhật GitHub.";
            return;
        }

        if (string.IsNullOrEmpty(normalized))
        {
            UpdateStatusLabel.Text = "⚠ Sai định dạng! Nhập kiểu: username/LiteBrowser hoặc link https://github.com/username/LiteBrowser";
            return;
        }

        _storage.Settings.UpdateGitHubRepo = normalized;
        SettingUpdateRepoBox.Text = normalized;
        _storage.SaveSettings();
        UpdateStatusLabel.Text = $"✅ Đã lưu repo cập nhật: github.com/{normalized}";
        ShowToast($"✅ Đã lưu repo Auto-Update: {normalized}");
    }

    private async void CheckUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        await RunUpdateCheckAsync(silentIfNoUpdate: false);
    }

    private async Task RunUpdateCheckAsync(bool silentIfNoUpdate)
    {
        var repo = string.IsNullOrWhiteSpace(SettingUpdateRepoBox.Text)
            ? _storage.Settings.UpdateGitHubRepo
            : SettingUpdateRepoBox.Text;

        if (!silentIfNoUpdate)
        {
            CheckUpdateNowBtn.IsEnabled = false;
            UpdateStatusLabel.Text = "⏳ Đang kiểm tra bản mới trên GitHub Releases...";
        }

        try
        {
            var res = await AutoUpdateService.CheckForUpdateAsync(repo);
            if (!silentIfNoUpdate)
            {
                UpdateStatusLabel.Text = res.Message;
            }

            if (!res.Success)
            {
                if (!silentIfNoUpdate) ShowToast(res.Message);
                return;
            }

            if (!res.HasUpdate)
            {
                if (!silentIfNoUpdate) ShowToast(res.Message);
                return;
            }

            // New version available!
            UpdateStatusLabel.Text = res.Message;
            var notesSnippet = string.IsNullOrWhiteSpace(res.ReleaseNotes)
                ? ""
                : $"\n\nGhi chú phiên bản:\n{(res.ReleaseNotes.Length > 400 ? res.ReleaseNotes[..400] + "..." : res.ReleaseNotes)}";

            var ask = System.Windows.MessageBox.Show(
                $"Đã có bản cập nhật mới Velok v{res.LatestVersion} (bản hiện tại: v{res.CurrentVersion}).{notesSnippet}\n\nBạn có muốn tự động tải và cài đè ngay không? (Toàn bộ Hồ sơ, Cookie, Dấu trang được giữ nguyên 100%).",
                "Cập nhật Velok mới",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Information);

            if (ask == System.Windows.MessageBoxResult.Yes)
            {
                var prog = new Progress<string>(msg =>
                {
                    UpdateStatusLabel.Text = msg;
                    ShowToast(msg);
                });

                var dlDir = string.IsNullOrWhiteSpace(_storage.Settings.DownloadsDirectory)
                    ? PortablePaths.DefaultDownloadsDir
                    : _storage.Settings.DownloadsDirectory;

                var (ok, msg) = await AutoUpdateService.DownloadAndRunInstallerAsync(res, dlDir, prog);
                UpdateStatusLabel.Text = msg;
                ShowToast(msg);

                if (ok)
                {
                    SaveCurrentSession();
                    Application.Current.Shutdown();
                }
            }
        }
        finally
        {
            CheckUpdateNowBtn.IsEnabled = true;
        }
    }

    private async void ClearWebViewCache_Click(object sender, RoutedEventArgs e)
    {
        var msg = await _webEnv.ClearDiskCacheAsync(_activeTab?.WebView);
        ShowToast(msg);
    }

    private async void SettingsInstallVideoTools_Click(object sender, RoutedEventArgs e)
    {
        SettingsInstallVideoToolsBtn.IsEnabled = false;
        var prog = new Progress<string>(msg => ShowToast(msg));
        try
        {
            await _videoDownloader.InstallOrUpdateToolsAsync(prog);
            SettingsInstallVideoToolsBtn.Content = "✅ Đã cài yt-dlp + ffmpeg";
        }
        catch (Exception ex)
        {
            ShowToast($"Lỗi cài bộ tải video: {ex.Message}");
        }
        finally
        {
            SettingsInstallVideoToolsBtn.IsEnabled = true;
        }
    }

    private void OpenPortableDataFolder_Click(object sender, RoutedEventArgs e)
    {
        OpenFileOrFolderWithExplorer(PortablePaths.DataDir);
    }

    // =========================================================================
    // BOSS KEY (ALT + SHIFT + X) & PIN LOCK SCREEN
    // =========================================================================

    private void LockOrBossMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var mBoss = new System.Windows.Controls.MenuItem { Header = "🕵️ Boss Key: Ẩn ngay xuống khay hệ thống & Tắt tiếng (Alt+Shift+X)" };
        mBoss.Click += (_, _) => ToggleBossKeyTray();

        var mLock = new System.Windows.Controls.MenuItem { Header = "🔐 Khóa màn hình trình duyệt bằng mã PIN (Ctrl+Shift+L)" };
        mLock.Click += (_, _) => LockBrowserWithPin();

        menu.Items.Add(mBoss);
        menu.Items.Add(mLock);
        menu.PlacementTarget = sender as UIElement;
        menu.IsOpen = true;
    }

    private void ToggleBossKeyTray()
    {
        if (_isBossHidden)
        {
            RestoreFromBossTray();
        }
        else
        {
            _isBossHidden = true;
            MuteAllTabsForPrivacy();
            _trayHelper?.ShowInTray("Velok đang ẩn (Click hoặc Alt+Shift+X để mở lại)");
            Hide();
        }
    }

    private void RestoreFromBossTray()
    {
        _isBossHidden = false;
        _trayHelper?.HideFromTray();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();

        if (!string.IsNullOrEmpty(_storage.Settings.LockPin))
        {
            LockBrowserWithPin();
        }
        else
        {
            RestoreMuteStatesAfterPrivacy();
        }
    }

    private void LockBrowserWithPin()
    {
        if (string.IsNullOrEmpty(_storage.Settings.LockPin))
        {
            OpenRightDrawer("settings");
            SettingPinBox.Focus();
            ShowToast("🔐 Hãy đặt mã PIN cá nhân ở ô 'Mã PIN khóa nhanh trình duyệt' rồi bấm Lưu PIN!");
            return;
        }

        _isPinLocked = true;
        MuteAllTabsForPrivacy();
        WorkspaceGrid.Visibility = Visibility.Collapsed; // Completely hides all WebView2 native HWNDs!
        LockHintText.Text = "Nhập mã PIN cá nhân để mở khóa phiên làm việc";
        UnlockPinInput.Clear();
        LockScreenOverlay.Visibility = Visibility.Visible;
        UnlockPinInput.Focus();
    }

    private void UnlockPin_Click(object sender, RoutedEventArgs e) => TryUnlockPin();

    private void UnlockPinInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            TryUnlockPin();
        }
    }

    private void TryUnlockPin()
    {
        if (UnlockPinInput.Password == _storage.Settings.LockPin)
        {
            _isPinLocked = false;
            LockScreenOverlay.Visibility = Visibility.Collapsed;
            WorkspaceGrid.Visibility = Visibility.Visible;
            UnlockPinInput.Clear();
            RestoreMuteStatesAfterPrivacy();
        }
        else
        {
            LockHintText.Text = "❌ Mã PIN chưa đúng, vui lòng thử lại!";
            LockHintText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            UnlockPinInput.Clear();
            UnlockPinInput.Focus();
        }
    }

    private void MuteAllTabsForPrivacy()
    {
        _preLockMuteStates.Clear();
        foreach (var tab in _allTabs)
        {
            _preLockMuteStates[tab.Id] = tab.IsMuted;
            if (tab.WebView?.CoreWebView2 != null)
                tab.WebView.CoreWebView2.IsMuted = true;
        }
    }

    private void RestoreMuteStatesAfterPrivacy()
    {
        foreach (var tab in _allTabs)
        {
            bool wasMuted = _preLockMuteStates.TryGetValue(tab.Id, out var m) ? m : tab.IsMuted;
            if (tab.WebView?.CoreWebView2 != null)
                tab.WebView.CoreWebView2.IsMuted = wasMuted;
        }
        _preLockMuteStates.Clear();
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
                Background = new SolidColorBrush(Color.FromArgb(215, 15, 23, 42)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(75, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(18),
                Padding = new Thickness(18, 9, 18, 9),
                Effect = new DropShadowEffect
                {
                    BlurRadius = 16,
                    ShadowDepth = 4,
                    Opacity = 0.45,
                    Color = Colors.Black
                },
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = message,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White
                }
            };

            var hintWin = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false,
                Focusable = false,
                IsHitTestVisible = false,
                Topmost = true,
                Opacity = 0,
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

    // =========================================================================
    // MULTI-PROFILE SWITCHER & GUEST MODE (CHROME-STYLE)
    // =========================================================================

    private void UpdateProfilePillVisual()
    {
        if (_isGuestMode)
        {
            TopAvatarCircle.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            TopAvatarLetter.Text = "👤";
            TopAvatarLetter.Visibility = Visibility.Visible;
            TopAvatarImgCircle.Visibility = Visibility.Collapsed;
            ProfileMenuBtn.ToolTip = "Đang ở Chế độ Khách — Bấm để đổi hồ sơ";
            UpdateWindowTitle();
            return;
        }

        var prof = _activeProfile;
        if (prof == null) return;

        ProfileManagerService.LoadAvatarImage(prof);
        ProfileMenuBtn.ToolTip = $"Hồ sơ: {prof.Name} — Bấm để đổi tài khoản";
        UpdateWindowTitle();

        try
        {
            TopAvatarCircle.Fill = (SolidColorBrush)new BrushConverter().ConvertFromString(prof.AccentHex)!;
        }
        catch { }

        if (prof.HasAvatarImage && prof.AvatarImage != null)
        {
            TopAvatarImgBrush.ImageSource = prof.AvatarImage;
            TopAvatarImgCircle.Visibility = Visibility.Visible;
            TopAvatarLetter.Visibility = Visibility.Collapsed;
        }
        else
        {
            TopAvatarLetter.Text = prof.InitialLetter;
            TopAvatarLetter.Visibility = Visibility.Visible;
            TopAvatarImgCircle.Visibility = Visibility.Collapsed;
        }
    }

    private void ProfileMenuBtn_Click(object sender, RoutedEventArgs e)
    {
        _profileManager.Load();
        var menu = new ContextMenu();

        if (_isGuestMode)
        {
            var mGuestInfo = new System.Windows.Controls.MenuItem { Header = "👤 Đang ở Chế độ Khách (Không lưu dữ liệu)", IsEnabled = false };
            menu.Items.Add(mGuestInfo);
        }
        else if (_activeProfile != null)
        {
            var current = _profileManager.GetByIdOrDefault(_activeProfile.Id);
            _activeProfile = current;

            var mCurrent = new System.Windows.Controls.MenuItem
            {
                Header = $"● {current.Name}" + (string.IsNullOrWhiteSpace(current.Subtitle) ? "" : $" ({current.Subtitle})"),
                IsEnabled = false
            };
            menu.Items.Add(mCurrent);

            var mEdit = new System.Windows.Controls.MenuItem { Header = "✏ Đổi tên & Ảnh đại diện hồ sơ này" };
            mEdit.Click += (_, _) =>
            {
                var dlg = new ProfileEditorDialog(current) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    _profileManager.UpdateProfile(
                        current,
                        dlg.ResultName,
                        dlg.ResultSubtitle,
                        dlg.ResultAccentHex,
                        dlg.SelectedNewAvatarPath,
                        dlg.ClearExistingAvatar);
                    _activeProfile = current;
                    UpdateProfilePillVisual();
                    ShowToast($"✅ Đã cập nhật hồ sơ \"{current.Name}\"!");
                }
            };
            menu.Items.Add(mEdit);
        }

        // List all other profiles to launch in separate isolated windows side-by-side
        var others = _profileManager.Registry.Profiles
            .Where(p => _isGuestMode || !p.Id.Equals(_activeProfile?.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (others.Count > 0)
        {
            menu.Items.Add(new Separator());
            var mHeader = new System.Windows.Controls.MenuItem { Header = "Hồ sơ khác (Mở cửa sổ riêng tách Cookie):", IsEnabled = false };
            menu.Items.Add(mHeader);

            foreach (var prof in others)
            {
                var target = prof;
                var sub = string.IsNullOrWhiteSpace(target.Subtitle) ? "" : $" — {target.Subtitle}";
                var item = new System.Windows.Controls.MenuItem { Header = $"👤 {target.Name}{sub}" };
                item.Click += (_, _) => SpawnProfileProcess($"--profile={target.Id}");
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator());

        var mAdd = new System.Windows.Controls.MenuItem { Header = "＋ Thêm hồ sơ mới..." };
        mAdd.Click += (_, _) =>
        {
            var dlg = new ProfileEditorDialog(editingProfile: null) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                var created = _profileManager.CreateProfile(
                    dlg.ResultName,
                    dlg.ResultSubtitle,
                    dlg.ResultAccentHex,
                    dlg.SelectedNewAvatarPath);
                ShowToast($"✅ Đã tạo hồ sơ \"{created.Name}\" — Đang mở cửa sổ riêng...");
                SpawnProfileProcess($"--profile={created.Id}");
            }
        };
        menu.Items.Add(mAdd);

        var mGuest = new System.Windows.Controls.MenuItem { Header = "🕶 Mở cửa sổ Chế độ Khách (Guest mode)" };
        mGuest.Click += (_, _) => SpawnProfileProcess("--guest");
        menu.Items.Add(mGuest);

        var mPicker = new System.Windows.Controls.MenuItem { Header = "👥 Mở màn hình Chọn tài khoản (\"Ai đang dùng?\")" };
        mPicker.Click += (_, _) => OpenProfilePickerWindow();
        menu.Items.Add(mPicker);

        menu.PlacementTarget = ProfileMenuBtn;
        menu.IsOpen = true;
    }

    private void OpenProfilePickerWindow()
    {
        _profileManager.Load();
        var picker = new ProfilePickerWindow(_profileManager, spawnNewProcessOnSelect: true);
        picker.Show();
    }

    private void SettingShowPickerOnStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSuppressingSettingEvents) return;
        _profileManager.Load();
        _profileManager.Registry.ShowOnStartup = SettingShowPickerOnStartChk.IsChecked == true;
        _profileManager.Save();
        ShowToast(_profileManager.Registry.ShowOnStartup
            ? "👥 Đã bật màn hình Chọn tài khoản khi khởi động."
            : "Đã tắt màn hình Chọn tài khoản (sẽ vào thẳng hồ sơ gần nhất).");
    }

    private static void SpawnProfileProcess(string arguments)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = arguments,
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }

    // =========================================================================
    // ENCRYPTED PASSWORD VAULT (DPAPI), AUTO-CAPTURE, AUTOFILL & CHROME CSV
    // =========================================================================

    private void PromptToSaveCredential(string url, string username, string password)
    {
        if (_isGuestMode) return;
        if (_passwordVault.HasExactMatch(url, username, password)) return;

        var domain = PasswordVaultService.NormalizeDomain(url);
        if (string.IsNullOrEmpty(domain)) return;

        _pendingSaveCredential = (url, domain, username, password);
        SavePasswordPromptText.Text = $"Lưu mật khẩu cho \"{domain}\" — Tài khoản: {username}?";
        SavePasswordBar.Visibility = Visibility.Visible;
    }

    private async Task RefreshCredentialSuggestionsForTabAsync(BrowserTabItem? tab)
    {
        if (tab == null || tab.IsIncognito || _isGuestMode || tab.WebView?.CoreWebView2 == null) return;
        try
        {
            var url = tab.WebView.CoreWebView2.Source;
            if (string.IsNullOrWhiteSpace(url) || url == "about:blank" || url.StartsWith("lite://", StringComparison.OrdinalIgnoreCase))
                return;

            var matches = _passwordVault.GetMatchesForUrl(url);
            await _scripts.InjectCredentialSuggestionsAsync(tab.WebView, matches, ThemeManagerService.IsDarkActive);
        }
        catch { }
    }

    private void ConfirmSavePassword_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingSaveCredential is { } p)
        {
            var (_, updated) = _passwordVault.Upsert(p.Url, p.Username, p.Password);
            _pendingSaveCredential = null;
            SavePasswordBar.Visibility = Visibility.Collapsed;
            UpdatePasswordKeyBadge();
            RefreshPasswordsList();
            _ = RefreshCredentialSuggestionsForTabAsync(_activeTab);
            ShowToast(updated
                ? $"🔑 Đã cập nhật mật khẩu mã hóa cho {p.Domain}!"
                : $"🔑 Đã lưu mật khẩu mã hóa (DPAPI) cho {p.Domain}!");
        }
    }

    private void DismissSavePassword_Click(object sender, RoutedEventArgs e)
    {
        _pendingSaveCredential = null;
        SavePasswordBar.Visibility = Visibility.Collapsed;
    }

    private void UpdatePasswordKeyBadge()
    {
        if (_isGuestMode || _activeTab == null || _activeTab.IsIncognito)
        {
            PasswordCountText.Visibility = Visibility.Collapsed;
            PasswordKeyBtn.Foreground = (Brush)(Application.Current.TryFindResource("LbTextPrimary") ?? Brushes.Black);
            return;
        }

        var matches = _passwordVault.GetMatchesForUrl(_activeTab.Url);
        if (matches.Count > 0)
        {
            PasswordCountText.Text = matches.Count.ToString();
            PasswordCountText.Visibility = Visibility.Visible;
            PasswordKeyBtn.Foreground = new SolidColorBrush(Color.FromRgb(217, 119, 6));
        }
        else
        {
            PasswordCountText.Visibility = Visibility.Collapsed;
            PasswordKeyBtn.Foreground = (Brush)(Application.Current.TryFindResource("LbTextPrimary") ?? Brushes.Black);
        }
    }

    private void PasswordKeyBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var currentUrl = _activeTab?.Url ?? "";
        var matches = _passwordVault.GetMatchesForUrl(currentUrl);

        if (matches.Count > 0)
        {
            var header = new System.Windows.Controls.MenuItem { Header = $"Tài khoản đã lưu cho {PasswordVaultService.NormalizeDomain(currentUrl)}:", IsEnabled = false };
            menu.Items.Add(header);

            foreach (var cred in matches)
            {
                var c = cred;
                var label = string.IsNullOrWhiteSpace(c.Note) ? c.Username : $"{c.Username} ({c.Note})";
                var fillItem = new System.Windows.Controls.MenuItem { Header = $"⚡ Điền: {label}" };
                fillItem.Click += async (_, _) =>
                {
                    bool ok = await _scripts.AutofillCredentialAsync(_activeTab?.WebView, c.Username, c.Password, onlyIfEmpty: false);
                    ShowToast(ok ? $"🔑 Đã điền tài khoản \"{c.Username}\"!" : "Không tìm thấy ô nhập mật khẩu trên trang này (bạn có thể Copy từ Kho Mật khẩu).");
                };
                menu.Items.Add(fillItem);
            }
            menu.Items.Add(new Separator());
        }

        var addHere = new System.Windows.Controls.MenuItem { Header = "＋ Lưu tài khoản mới cho trang này..." };
        addHere.Click += (_, _) =>
        {
            OpenRightDrawer("passwords");
            AddPasswordFormBorder.Visibility = Visibility.Visible;
            NewPassDomainBox.Text = PasswordVaultService.NormalizeDomain(currentUrl);
            NewPassUserBox.Focus();
        };
        menu.Items.Add(addHere);

        var openVault = new System.Windows.Controls.MenuItem { Header = $"🔑 Mở Kho Mật khẩu ({_passwordVault.Credentials.Count} mục) & Nhập CSV Chrome" };
        openVault.Click += (_, _) => OpenRightDrawer("passwords");
        menu.Items.Add(openVault);

        menu.PlacementTarget = PasswordKeyBtn;
        menu.IsOpen = true;
    }

    private void RefreshPasswordsList()
    {
        if (PasswordsListBox == null) return;
        var q = (PasswordSearchBox?.Text ?? "").Trim();
        var list = string.IsNullOrEmpty(q)
            ? _passwordVault.Credentials.ToList()
            : _passwordVault.Credentials.Where(c =>
                c.Domain.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Username.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Note.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        PasswordsListBox.ItemsSource = list;
    }

    private void PasswordSearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshPasswordsList();

    private void ToggleAddPasswordForm_Click(object sender, RoutedEventArgs e)
    {
        if (AddPasswordFormBorder.Visibility == Visibility.Visible)
        {
            AddPasswordFormBorder.Visibility = Visibility.Collapsed;
        }
        else
        {
            AddPasswordFormBorder.Visibility = Visibility.Visible;
            if (string.IsNullOrWhiteSpace(NewPassDomainBox.Text) && _activeTab != null)
                NewPassDomainBox.Text = PasswordVaultService.NormalizeDomain(_activeTab.Url);
            NewPassDomainBox.Focus();
        }
    }

    private void CancelAddPasswordForm_Click(object sender, RoutedEventArgs e)
    {
        AddPasswordFormBorder.Visibility = Visibility.Collapsed;
    }

    private void SaveManualPassword_Click(object sender, RoutedEventArgs e)
    {
        var domain = NewPassDomainBox.Text.Trim();
        var user = NewPassUserBox.Text.Trim();
        var pass = NewPassSecretBox.Password;
        var note = NewPassNoteBox.Text.Trim();

        if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
        {
            ShowToast("⚠ Hãy nhập đủ Website, Tài khoản và Mật khẩu.");
            return;
        }

        _passwordVault.Upsert(domain, user, pass, note);
        NewPassDomainBox.Clear();
        NewPassUserBox.Clear();
        NewPassSecretBox.Clear();
        NewPassNoteBox.Clear();
        AddPasswordFormBorder.Visibility = Visibility.Collapsed;

        RefreshPasswordsList();
        UpdatePasswordKeyBadge();
        _ = RefreshCredentialSuggestionsForTabAsync(_activeTab);
        ShowToast($"🔑 Đã lưu tài khoản \"{user}\" vào Kho Mật khẩu mã hóa!");
    }

    private void ImportChromePasswordsCsv_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn file CSV mật khẩu xuất từ Google Chrome / Edge",
            Filter = "CSV Files (*.csv)|*.csv|All Files (*.*)|*.*"
        };

        if (ofd.ShowDialog(this) == true)
        {
            var (_, _, msg) = _passwordVault.ImportFromChromeCsv(ofd.FileName);
            RefreshPasswordsList();
            UpdatePasswordKeyBadge();
            _ = RefreshCredentialSuggestionsForTabAsync(_activeTab);
            ShowToast(msg);
        }
    }

    private async void AutofillPasswordItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SavedCredential cred })
        {
            bool ok = await _scripts.AutofillCredentialAsync(_activeTab?.WebView, cred.Username, cred.Password, onlyIfEmpty: false);
            ShowToast(ok
                ? $"⚡ Đã điền \"{cred.Username}\" vào trang hiện tại!"
                : "Trang hiện tại không có ô nhập đăng nhập hiển thị.");
        }
    }

    private void CopyPasswordUser_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SavedCredential cred })
        {
            Clipboard.SetText(cred.Username);
            ShowToast($"👤 Đã copy tài khoản: {cred.Username}");
        }
    }

    private void CopyPasswordSecret_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SavedCredential cred })
        {
            if (!EnsureVaultPinUnlocked()) return;
            Clipboard.SetText(cred.Password);
            ShowToast($"🔑 Đã copy mật khẩu của {cred.Domain} vào Clipboard!");
        }
    }

    private void ToggleRevealPassword_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SavedCredential cred })
        {
            if (!cred.IsPasswordVisible && !EnsureVaultPinUnlocked()) return;
            cred.IsPasswordVisible = !cred.IsPasswordVisible;
        }
    }

    private void DeletePasswordItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SavedCredential cred })
        {
            var ask = System.Windows.MessageBox.Show(
                $"Xóa tài khoản \"{cred.Username}\" của trang {cred.Domain}?",
                "Xóa mật khẩu đã lưu",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);
            if (ask == System.Windows.MessageBoxResult.Yes)
            {
                _passwordVault.Remove(cred);
                RefreshPasswordsList();
                UpdatePasswordKeyBadge();
                _ = RefreshCredentialSuggestionsForTabAsync(_activeTab);
                ShowToast("🗑 Đã xóa tài khoản khỏi Kho Mật khẩu.");
            }
        }
    }

    private bool EnsureVaultPinUnlocked()
    {
        if (string.IsNullOrEmpty(_storage.Settings.LockPin) || _vaultPinUnlockedThisSession)
            return true;

        // Prompt simple inline PIN verification window before revealing/copying secrets
        var dlg = new Window
        {
            Title = "Xác nhận mã PIN",
            Width = 340,
            Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = (Brush)(Application.Current.TryFindResource("LbBgPopup") ?? Brushes.White),
            Foreground = (Brush)(Application.Current.TryFindResource("LbTextPrimary") ?? Brushes.Black)
        };

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "🔐 Nhập mã PIN trình duyệt để xem/copy mật khẩu:", Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap });
        var pinBox = new System.Windows.Controls.PasswordBox { Padding = new Thickness(8, 6, 8, 6), FontSize = 14 };
        panel.Children.Add(pinBox);
        var okBtn = new System.Windows.Controls.Button { Content = "Xác nhận", Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Right };
        okBtn.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        pinBox.KeyDown += (_, ke) => { if (ke.Key == Key.Enter) { dlg.DialogResult = true; dlg.Close(); } };
        panel.Children.Add(okBtn);
        dlg.Content = panel;
        dlg.Loaded += (_, _) => pinBox.Focus();

        if (dlg.ShowDialog() == true && pinBox.Password == _storage.Settings.LockPin)
        {
            _vaultPinUnlockedThisSession = true;
            return true;
        }

        ShowToast("❌ Mã PIN chưa đúng — không thể xem mật khẩu.");
        return false;
    }

    // =========================================================================
    // 3-LAYER STRICT POPUP BLOCKER & WHITELIST HELPERS
    // =========================================================================

    private bool ShouldBlockPopupWindow(string targetUri, string currentPageUri, bool isUserInitiated)
    {
        if (!_storage.Settings.PopupBlockerEnabled) return false;

        var srcDomain = UrlHelper.ExtractDomain(currentPageUri);
        var dstDomain = UrlHelper.ExtractDomain(targetUri);

        // 1. User explicitly whitelisted popups on this site
        if (!string.IsNullOrEmpty(srcDomain) && _storage.Settings.PopupAllowedDomains.Contains(srcDomain))
            return false;

        // 2. Trusted OAuth / Login / Payment popups are always allowed so sign-ins never break
        if (targetUri.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Contains("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Contains("appleid.apple.com", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Contains("oauth", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Contains("auth0.com", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Contains("paypal.com", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Contains("vnpayment.vn", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Contains("momo.vn", StringComparison.OrdinalIgnoreCase))
            return false;

        // 3. Script-triggered popup without genuine user click -> ALWAYS BLOCK
        if (!isUserInitiated)
            return true;

        // 4. Same-site navigation (e.g. clicking an episode/post on the same website) -> allow
        if (!string.IsNullOrEmpty(srcDomain) && !string.IsNullOrEmpty(dstDomain) &&
            string.Equals(GetRootDomainSimple(srcDomain), GetRootDomainSimple(dstDomain), StringComparison.OrdinalIgnoreCase))
            return false;

        // 5. Known safe hub sites (Google, GitHub, Facebook, YouTube, ChatGPT...) -> allow user-initiated external links
        if (ScriptInjectorService.IsSafePopupHub(srcDomain))
            return false;

        // 6. Cross-domain popup from any streaming/movie/random website -> BLOCK & show 1-click Allow banner!
        return true;
    }

    private void ShowPopupBlockedNotice(string blockedUrl, string pageUrl, BrowserTabItem tab)
    {
        tab.BlockedAdsCount++;
        if (tab == _activeTab) UpdateAdBlockBadge();

        var srcDomain = UrlHelper.ExtractDomain(pageUrl);
        var dstDomain = UrlHelper.ExtractDomain(blockedUrl);
        _lastBlockedPopup = (blockedUrl, srcDomain, tab.IsIncognito, tab.SpaceId);

        PopupBlockedText.Text = string.IsNullOrEmpty(dstDomain)
            ? $"Đã chặn popup tự bật từ {srcDomain}"
            : $"Đã chặn popup nhảy sang \"{dstDomain}\" (từ {srcDomain})";
        PopupBlockedBar.Visibility = Visibility.Visible;

        _popupBarTimer.Stop();
        _popupBarTimer.Start();
    }

    private void OpenBlockedPopupOnce_Click(object sender, RoutedEventArgs e)
    {
        _popupBarTimer.Stop();
        PopupBlockedBar.Visibility = Visibility.Collapsed;
        if (_lastBlockedPopup is { } p)
        {
            CreateAndSelectTab(p.PopupUrl, isIncognito: p.IsIncognito, spaceId: p.SpaceId, selectImmediately: true);
            _lastBlockedPopup = null;
        }
    }

    private async void AllowPopupsForCurrentSite_Click(object sender, RoutedEventArgs e)
    {
        _popupBarTimer.Stop();
        PopupBlockedBar.Visibility = Visibility.Collapsed;
        if (_lastBlockedPopup is { } p && !string.IsNullOrEmpty(p.SourceDomain))
        {
            _storage.Settings.PopupAllowedDomains.Add(p.SourceDomain);
            _storage.SaveSettings();
            if (_activeTab?.WebView != null)
            {
                await _scripts.ApplyPageEnhancementsAsync(_activeTab.WebView, _storage.Settings, _storage.UserScripts, _activeTab.VideoSpeed, false, _activeTab.VolumeBoostPercent);
            }
            CreateAndSelectTab(p.PopupUrl, isIncognito: p.IsIncognito, spaceId: p.SpaceId, selectImmediately: true);
            ShowToast($"✔ Đã cho phép Popup trên {p.SourceDomain} (có thể bật chặn lại trong ✨ Công cụ).");
            _lastBlockedPopup = null;
        }
    }

    private void DismissPopupBar_Click(object sender, RoutedEventArgs e)
    {
        _popupBarTimer.Stop();
        PopupBlockedBar.Visibility = Visibility.Collapsed;
    }

    private async Task TogglePopupWhitelistForDomainAsync(string domain)
    {
        if (_storage.Settings.PopupAllowedDomains.Contains(domain))
        {
            _storage.Settings.PopupAllowedDomains.Remove(domain);
            ShowToast($"🛡 Đã BẬT lại Chặn Popup 3 lớp trên {domain}!");
        }
        else
        {
            _storage.Settings.PopupAllowedDomains.Add(domain);
            ShowToast($"🔓 Đã cho phép Popup trên {domain}.");
        }
        _storage.SaveSettings();
        if (_activeTab?.WebView != null)
        {
            await _scripts.ApplyPageEnhancementsAsync(_activeTab.WebView, _storage.Settings, _storage.UserScripts, _activeTab.VideoSpeed, false, _activeTab.VolumeBoostPercent);
        }
    }

    private static string GetRootDomainSimple(string host)
    {
        var parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2) return host;
        if (parts.Length >= 3 && parts[^1].Length == 2 && parts[^2].Length <= 3)
            return $"{parts[^3]}.{parts[^2]}.{parts[^1]}";
        return $"{parts[^2]}.{parts[^1]}";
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
