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

public partial class MainWindow
{
    // =========================================================================
    // SPACES & TAB MANAGEMENT (LAZY LOAD + TRY-SUSPEND + UNLOAD 0 MB)
    // =========================================================================

    private Point _tabDragStartPoint;
    private BrowserTabItem? _draggingTab;

    private void RefreshSpaceVisuals()
    {
        UpdateWindowTitle();

        var ordered = _allTabs
            .Where(t => t.SpaceId == _activeSpaceId)
            .OrderByDescending(t => t.IsPinned)
            .ToList();

        _visibleSpaceTabs.Clear();
        foreach (var t in ordered)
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

        SetUrlTextBoxProgrammatically((tab.Url == "about:blank" || tab.Url == "lite://newtab") ? "" : tab.Url);
        UpdateSiteInfoVisual();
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
                var pageDom = UrlHelper.ExtractDomain(core.Source);
                if (!string.IsNullOrEmpty(pageDom) && _storage.Settings.AdBlockAllowedDomains.Contains(pageDom))
                    return;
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
                UpdateDownloadsTopIndicator();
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
                        UpdateDownloadsTopIndicator();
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
                            UpdateDownloadsTopIndicator(justCompleted: true);
                            ShowToast($"✅ Đã tải xong: {dlTask.FileName}");
                        }
                        else if (op.State == CoreWebView2DownloadState.Interrupted)
                        {
                            dlTask.IsFailed = true;
                            dlTask.StatusText = $"Gián đoạn ({op.InterruptReason})";
                            UpdateDownloadsTopIndicator();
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
                            SetUrlTextBoxProgrammatically("");
                    }
                    else
                    {
                        tab.Url = src;
                        if (tab == _activeTab && !UrlTextBox.IsKeyboardFocusWithin)
                            SetUrlTextBoxProgrammatically(src);
                        if (tab == _splitTab && !SplitUrlBox.IsKeyboardFocusWithin)
                            SplitUrlBox.Text = src;
                    }
                    if (tab == _activeTab)
                    {
                        UpdateSiteInfoVisual();
                        UpdateBookmarkStarVisual();
                        UpdatePasswordKeyBadge();
                        UpdateAdBlockBadge();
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
                    else if (type == "requestStrongPasswordGenerate" && !tab.IsIncognito && !_isGuestMode)
                    {
                        var strongPwd = PasswordVaultService.GenerateStrongPassword(16);
                        var (filled, detectedUser) = await _scripts.FillGeneratedPasswordAsync(wv, strongPwd);
                        if (filled)
                        {
                            try { Clipboard.SetText(strongPwd); } catch { }
                            var url = core.Source ?? tab.Url;
                            var dom = PasswordVaultService.NormalizeDomain(url);
                            if (string.IsNullOrWhiteSpace(detectedUser) && !string.IsNullOrEmpty(dom) &&
                                _recentLoginUserByDomain.TryGetValue(dom, out var recent) &&
                                (DateTime.UtcNow - recent.SeenUtc).TotalMinutes <= 10)
                            {
                                detectedUser = recent.Username;
                            }
                            if (!string.IsNullOrWhiteSpace(detectedUser))
                            {
                                PromptToSaveCredential(url, detectedUser, strongPwd);
                            }
                            ShowToast("✨ Đã tạo & điền mật khẩu mạnh 16 ký tự (đã copy Clipboard)!");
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

            if (tab.SleepState == TabSleepState.Active && tab.LastActiveUtc < cutoff && !IsProtectedCallOrMeetingTab(tab))
            {
                await FreezeTabAsync(tab);
            }
        }
    }

    private static bool IsProtectedCallOrMeetingTab(BrowserTabItem tab)
    {
        var u = tab.Url ?? "";
        return u.Contains("meet.google.com", StringComparison.OrdinalIgnoreCase) ||
               u.Contains("zoom.us", StringComparison.OrdinalIgnoreCase) ||
               u.Contains("teams.microsoft.com", StringComparison.OrdinalIgnoreCase) ||
               u.Contains("discord.com/channels", StringComparison.OrdinalIgnoreCase) ||
               u.Contains("messenger.com", StringComparison.OrdinalIgnoreCase) ||
               u.Contains("chat.zalo.me", StringComparison.OrdinalIgnoreCase);
    }

    private void RamMeterBtn_Click(object sender, RoutedEventArgs e)
    {
        var (totalMb, shellMb, childProcs) = RamMonitorService.GetMemoryUsage();
        int activeCount = _allTabs.Count(t => t.SleepState == TabSleepState.Active);
        int frozenCount = _allTabs.Count(t => t.SleepState == TabSleepState.Frozen);
        int unloadedCount = _allTabs.Count(t => t.SleepState == TabSleepState.Unloaded);

        var menu = new ContextMenu();
        menu.Items.Add(new System.Windows.Controls.MenuItem
        {
            Header = $"⚡ Tổng RAM: {totalMb} MB  (Velok: {shellMb} MB  •  WebView2 x{childProcs}: {Math.Max(0, totalMb - shellMb)} MB)",
            IsEnabled = false
        });
        menu.Items.Add(new System.Windows.Controls.MenuItem
        {
            Header = $"📊 Sống: {activeCount}  |  Đóng băng (❄): {frozenCount}  |  0 MB (○): {unloadedCount}",
            IsEnabled = false
        });
        menu.Items.Add(new Separator());

        var activeTabs = _allTabs.Where(t => t.SleepState == TabSleepState.Active).Take(12).ToList();
        if (activeTabs.Count > 0)
        {
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = "Tab đang dùng RAM (bấm để quản lý):", IsEnabled = false });
            foreach (var t in activeTabs)
            {
                var tab = t;
                string tag = tab == _activeTab ? " [Đang xem]" : (tab == _splitTab ? " [Split]" : "");
                string shortTitle = tab.Title.Length > 34 ? tab.Title[..34] + "…" : tab.Title;
                var tabItem = new System.Windows.Controls.MenuItem { Header = $"🌐 {shortTitle}{tag}" };

                var mGo = new System.Windows.Controls.MenuItem { Header = "↗ Chuyển tới tab này" };
                mGo.Click += (_, _) =>
                {
                    if (tab.SpaceId != _activeSpaceId) SwitchToSpace(tab.SpaceId);
                    TabsListBox.SelectedItem = tab;
                    TabsListBox.ScrollIntoView(tab);
                };
                tabItem.Items.Add(mGo);

                if (tab != _activeTab && tab != _splitTab)
                {
                    var mFreeze = new System.Windows.Controls.MenuItem { Header = "❄ Đóng băng nhẹ (TrySuspend)" };
                    mFreeze.Click += async (_, _) =>
                    {
                        await FreezeTabAsync(tab);
                        UpdateRamMeter();
                        ShowToast($"❄ Đã đóng băng nhẹ tab: {tab.Title}");
                    };
                    tabItem.Items.Add(mFreeze);

                    var mUnload = new System.Windows.Controls.MenuItem { Header = "🧹 Xả sạch 100% RAM (0 MB)" };
                    mUnload.Click += (_, _) =>
                    {
                        UnloadTabRam(tab);
                        ShowToast($"🧹 Đã xả 100% RAM tab: {tab.Title}");
                    };
                    tabItem.Items.Add(mUnload);
                }

                menu.Items.Add(tabItem);
            }
            menu.Items.Add(new Separator());
        }

        var mFreezeAll = new System.Windows.Controls.MenuItem { Header = "❄ Đóng băng nhẹ tất cả tab nền" };
        mFreezeAll.Click += async (_, _) =>
        {
            int c = 0;
            foreach (var tab in _allTabs.ToList())
            {
                if (tab == _activeTab || tab == _splitTab) continue;
                if (tab.SleepState == TabSleepState.Active)
                {
                    await FreezeTabAsync(tab);
                    c++;
                }
            }
            UpdateRamMeter();
            ShowToast($"❄ Đã đóng băng nhẹ {c} tab nền!");
        };
        menu.Items.Add(mFreezeAll);

        var mUnloadAll = new System.Windows.Controls.MenuItem { Header = "🧹 Xả sạch 100% RAM tất cả tab nền (0 MB)" };
        mUnloadAll.Click += (_, _) =>
        {
            int c = 0;
            foreach (var tab in _allTabs.ToList())
            {
                if (tab == _activeTab || tab == _splitTab) continue;
                if (tab.SleepState != TabSleepState.Unloaded)
                {
                    UnloadTabRam(tab);
                    c++;
                }
            }
            UpdateRamMeter();
            ShowToast($"🧹 Đã xả sạch 100% RAM của {c} tab nền!");
        };
        menu.Items.Add(mUnloadAll);

        menu.PlacementTarget = RamMeterBtn;
        menu.IsOpen = true;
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

    private void TabsListBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var sv = FindVisualChild<ScrollViewer>(TabsListBox);
        if (sv == null) return;
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta * 0.6);
        e.Handled = true;
    }

    private void TabsListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _tabDragStartPoint = e.GetPosition(null);
        var item = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        _draggingTab = item?.DataContext as BrowserTabItem;
    }

    private void TabsListBox_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggingTab == null) return;
        if (FindVisualParent<System.Windows.Controls.Button>(e.OriginalSource as DependencyObject) != null) return;

        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _tabDragStartPoint.X) > SystemParameters.MinimumHorizontalDragDistance + 4 ||
            Math.Abs(pos.Y - _tabDragStartPoint.Y) > SystemParameters.MinimumVerticalDragDistance + 4)
        {
            var tabToDrag = _draggingTab;
            _draggingTab = null;
            try
            {
                DragDrop.DoDragDrop(TabsListBox, new DataObject("VelokTabItem", tabToDrag), DragDropEffects.Move);
            }
            catch { }
        }
    }

    private void TabsListBox_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent("VelokTabItem"))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
    }

    private void TabsListBox_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent("VelokTabItem")) return;
        if (e.Data.GetData("VelokTabItem") is not BrowserTabItem sourceTab) return;

        var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (targetItem?.DataContext is not BrowserTabItem targetTab || ReferenceEquals(sourceTab, targetTab)) return;

        // Keep pinned tabs grouped on the left and unpinned tabs on the right
        if (sourceTab.IsPinned != targetTab.IsPinned) return;

        int oldVisIdx = _visibleSpaceTabs.IndexOf(sourceTab);
        int newVisIdx = _visibleSpaceTabs.IndexOf(targetTab);
        if (oldVisIdx < 0 || newVisIdx < 0 || oldVisIdx == newVisIdx) return;

        _visibleSpaceTabs.Move(oldVisIdx, newVisIdx);

        // Mirror order in _allTabs so session persistence keeps the exact user tab order
        int allOld = _allTabs.IndexOf(sourceTab);
        int allNew = _allTabs.IndexOf(targetTab);
        if (allOld >= 0 && allNew >= 0)
        {
            _allTabs.RemoveAt(allOld);
            int insertAt = _allTabs.IndexOf(targetTab);
            if (oldVisIdx < newVisIdx) insertAt++;
            _allTabs.Insert(Math.Clamp(insertAt, 0, _allTabs.Count), sourceTab);
        }

        TabsListBox.SelectedItem = sourceTab;
        SaveCurrentSession();
        e.Handled = true;
    }

    private static T? FindVisualChild<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent == null) return null;
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T match) return match;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    private void TabItemGrid_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // Middle-click closes normal tabs (pinned tabs are protected from accidental middle-click close)
        if (e.ChangedButton == MouseButton.Middle && sender is FrameworkElement { Tag: BrowserTabItem tab })
        {
            e.Handled = true;
            if (!tab.IsPinned) CloseTab(tab);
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
    private void TabCtxTogglePinTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: BrowserTabItem tab })
        {
            tab.IsPinned = !tab.IsPinned;
            var selected = _activeTab;
            // Re-sort _allTabs for this space so pinned tabs always stay on the left
            var spaceTabs = _allTabs.Where(t => t.SpaceId == tab.SpaceId).OrderByDescending(t => t.IsPinned).ToList();
            var otherTabs = _allTabs.Where(t => t.SpaceId != tab.SpaceId).ToList();
            _allTabs.Clear();
            _allTabs.AddRange(spaceTabs);
            _allTabs.AddRange(otherTabs);

            RefreshSpaceVisuals();
            if (selected != null && _visibleSpaceTabs.Contains(selected))
            {
                TabsListBox.SelectedItem = selected;
            }
            SaveCurrentSession();
            ShowToast(tab.IsPinned ? $"📌 Đã ghim gọn tab: {tab.Title}" : $"📌 Đã bỏ ghim tab: {tab.Title}");
        }
    }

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
            var others = _visibleSpaceTabs.Where(t => t != keep && !t.IsPinned).ToList();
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

}
