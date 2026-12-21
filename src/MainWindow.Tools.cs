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

                task.PropertyChanged += (_, pe) =>
                {
                    if (pe.PropertyName is nameof(DownloadTaskItem.ProgressPercent) or nameof(DownloadTaskItem.IsCompleted) or nameof(DownloadTaskItem.IsFailed))
                        UpdateDownloadsTopIndicator(task.IsCompleted);
                };
                _downloads.Insert(0, task);
                UpdateDownloadsTopIndicator();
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

                task.PropertyChanged += (_, pe) =>
                {
                    if (pe.PropertyName is nameof(DownloadTaskItem.ProgressPercent) or nameof(DownloadTaskItem.IsCompleted) or nameof(DownloadTaskItem.IsFailed))
                        UpdateDownloadsTopIndicator(task.IsCompleted);
                };
                _downloads.Insert(0, task);
                UpdateDownloadsTopIndicator();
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

        if (mode == "downloads")
        {
            ClearDownloadsCompletionDot();
        }
        else if (mode == "library")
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
            if (SettingDownloadsPathText != null)
            {
                SettingDownloadsPathText.Text = string.IsNullOrWhiteSpace(s.DownloadsDirectory)
                    ? PortablePaths.DefaultDownloadsDir
                    : s.DownloadsDirectory;
            }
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

}
