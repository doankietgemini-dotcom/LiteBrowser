using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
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
    // NAVIGATION, SMART OMNIBAR AUTOCOMPLETE & SITE INFO
    // =========================================================================

    private sealed class OmniSuggestionItem
    {
        public string Icon { get; init; } = "🔍";
        public string Title { get; init; } = "";
        public string Subtitle { get; init; } = "";
        public string KindBadge { get; init; } = "";
        public string ActionInput { get; init; } = "";
        public BrowserTabItem? TargetTab { get; init; }
    }

    private static readonly HttpClient OmniSuggestHttp = new() { Timeout = TimeSpan.FromSeconds(2.2) };
    private readonly ObservableCollection<OmniSuggestionItem> _omniSuggestions = new();
    private CancellationTokenSource? _omniSuggestCts;
    private bool _isSuppressingOmniSuggest;

    private void SetUrlTextBoxProgrammatically(string text)
    {
        _isSuppressingOmniSuggest = true;
        try
        {
            UrlTextBox.Text = text;
        }
        finally
        {
            _isSuppressingOmniSuggest = false;
        }
    }

    private void CloseOmniSuggestions()
    {
        try { _omniSuggestCts?.Cancel(); } catch { }
        if (OmniSuggestionsPopup != null) OmniSuggestionsPopup.IsOpen = false;
        if (OmniSuggestionsListBox != null) OmniSuggestionsListBox.SelectedIndex = -1;
    }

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
        {
            CloseOmniSuggestions();
            SetUrlTextBoxProgrammatically(finalUrl == "lite://newtab" ? "" : finalUrl);
            UpdateSiteInfoVisual();
        }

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

    private async void UrlTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSuppressingOmniSuggest || !UrlTextBox.IsKeyboardFocusWithin) return;

        var query = (UrlTextBox.Text ?? "").Trim();
        if (string.IsNullOrEmpty(query))
        {
            CloseOmniSuggestions();
            return;
        }

        if (OmniSuggestionsListBox.ItemsSource == null)
            OmniSuggestionsListBox.ItemsSource = _omniSuggestions;

        var local = BuildLocalOmniSuggestions(query);
        _omniSuggestions.Clear();
        foreach (var item in local) _omniSuggestions.Add(item);
        OmniSuggestionsListBox.SelectedIndex = -1;
        OmniSuggestionsPopup.IsOpen = _omniSuggestions.Count > 0;

        // Fetch live Google / DuckDuckGo search suggestions asynchronously (debounced)
        try { _omniSuggestCts?.Cancel(); } catch { }
        _omniSuggestCts = new CancellationTokenSource();
        var ct = _omniSuggestCts.Token;

        if (query.Contains("://", StringComparison.Ordinal) || query.Length < 2) return;

        try
        {
            await Task.Delay(140, ct);
            var remote = await FetchRemoteSearchSuggestionsAsync(query, ct);
            if (ct.IsCancellationRequested || !UrlTextBox.IsKeyboardFocusWithin) return;
            if (!string.Equals((UrlTextBox.Text ?? "").Trim(), query, StringComparison.Ordinal)) return;

            var existingTitles = new HashSet<string>(_omniSuggestions.Select(x => x.Title), StringComparer.OrdinalIgnoreCase);
            foreach (var s in remote)
            {
                if (existingTitles.Add(s) && _omniSuggestions.Count < 9)
                {
                    _omniSuggestions.Add(new OmniSuggestionItem
                    {
                        Icon = "🔍",
                        Title = s,
                        Subtitle = $"Tìm kiếm với {_storage.Settings.SearchEngine}",
                        KindBadge = "Gợi ý",
                        ActionInput = s
                    });
                }
            }
            OmniSuggestionsPopup.IsOpen = _omniSuggestions.Count > 0;
        }
        catch { }
    }

    private List<OmniSuggestionItem> BuildLocalOmniSuggestions(string query)
    {
        var list = new List<OmniSuggestionItem>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Open Tabs ("Switch to tab")
        foreach (var tab in _allTabs)
        {
            if (tab == _activeTab) continue;
            if (tab.Url.Equals("lite://newtab", StringComparison.OrdinalIgnoreCase)) continue;
            if (tab.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                tab.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                seenUrls.Add(tab.Url);
                list.Add(new OmniSuggestionItem
                {
                    Icon = "🌐",
                    Title = tab.Title,
                    Subtitle = tab.Url,
                    KindBadge = "Chuyển tab",
                    ActionInput = tab.Url,
                    TargetTab = tab
                });
                if (list.Count >= 2) break;
            }
        }

        // 2. Bookmarks
        foreach (var bm in _storage.Bookmarks)
        {
            if (bm.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                bm.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                if (!seenUrls.Add(bm.Url)) continue;
                list.Add(new OmniSuggestionItem
                {
                    Icon = "★",
                    Title = string.IsNullOrWhiteSpace(bm.Title) ? bm.Url : bm.Title,
                    Subtitle = bm.Url,
                    KindBadge = "Dấu trang",
                    ActionInput = bm.Url
                });
                if (list.Count >= 5) break;
            }
        }

        // 3. History
        foreach (var h in _storage.History)
        {
            if (h.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                h.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                if (!seenUrls.Add(h.Url)) continue;
                list.Add(new OmniSuggestionItem
                {
                    Icon = "🕘",
                    Title = string.IsNullOrWhiteSpace(h.Title) ? h.Url : h.Title,
                    Subtitle = h.Url,
                    KindBadge = "Lịch sử",
                    ActionInput = h.Url
                });
                if (list.Count >= 7) break;
            }
        }

        return list;
    }

    private async Task<List<string>> FetchRemoteSearchSuggestionsAsync(string query, CancellationToken ct)
    {
        var results = new List<string>();
        try
        {
            var encoded = Uri.EscapeDataString(query);
            bool isDdg = string.Equals(_storage.Settings.SearchEngine, "DuckDuckGo", StringComparison.OrdinalIgnoreCase);
            var url = isDdg
                ? $"https://duckduckgo.com/ac/?q={encoded}"
                : $"https://suggestqueries.google.com/complete/search?client=firefox&hl=vi&q={encoded}";

            using var resp = await OmniSuggestHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return results;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (isDdg)
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.TryGetProperty("phrase", out var p))
                        {
                            var val = p.GetString();
                            if (!string.IsNullOrWhiteSpace(val)) results.Add(val!);
                        }
                        if (results.Count >= 4) break;
                    }
                }
            }
            else
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() >= 2)
                {
                    var arr = doc.RootElement[1];
                    if (arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in arr.EnumerateArray())
                        {
                            var val = el.GetString();
                            if (!string.IsNullOrWhiteSpace(val)) results.Add(val!);
                            if (results.Count >= 4) break;
                        }
                    }
                }
            }
        }
        catch { }
        return results;
    }

    private void ExecuteOmniSuggestion(OmniSuggestionItem item)
    {
        CloseOmniSuggestions();
        if (item.TargetTab != null && _allTabs.Contains(item.TargetTab))
        {
            if (item.TargetTab.SpaceId != _activeSpaceId) SwitchToSpace(item.TargetTab.SpaceId);
            TabsListBox.SelectedItem = item.TargetTab;
            TabsListBox.ScrollIntoView(item.TargetTab);
            item.TargetTab.WebView?.Focus();
            return;
        }
        NavigateActiveTab(item.ActionInput);
    }

    private void OmniSuggestionsListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var lbi = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (lbi?.DataContext is OmniSuggestionItem item)
        {
            e.Handled = true;
            ExecuteOmniSuggestion(item);
        }
    }

    private void UrlTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        CloseOmniSuggestions();
    }

    private void UrlTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (OmniSuggestionsPopup.IsOpen && _omniSuggestions.Count > 0)
        {
            if (e.Key == Key.Down)
            {
                e.Handled = true;
                int next = OmniSuggestionsListBox.SelectedIndex + 1;
                if (next >= _omniSuggestions.Count) next = 0;
                OmniSuggestionsListBox.SelectedIndex = next;
                OmniSuggestionsListBox.ScrollIntoView(_omniSuggestions[next]);
                return;
            }
            if (e.Key == Key.Up)
            {
                e.Handled = true;
                int prev = OmniSuggestionsListBox.SelectedIndex - 1;
                if (prev < 0) prev = _omniSuggestions.Count - 1;
                OmniSuggestionsListBox.SelectedIndex = prev;
                OmniSuggestionsListBox.ScrollIntoView(_omniSuggestions[prev]);
                return;
            }
            if (e.Key == Key.Enter && OmniSuggestionsListBox.SelectedItem is OmniSuggestionItem chosen)
            {
                e.Handled = true;
                ExecuteOmniSuggestion(chosen);
                return;
            }
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CloseOmniSuggestions();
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
        else if (e.Key == Key.Escape)
        {
            if (OmniSuggestionsPopup.IsOpen)
            {
                e.Handled = true;
                CloseOmniSuggestions();
                return;
            }
            if (_activeTab != null)
            {
                SetUrlTextBoxProgrammatically(_activeTab.Url == "lite://newtab" ? "" : _activeTab.Url);
                _activeTab.WebView?.Focus();
            }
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

    private void UpdateSiteInfoVisual()
    {
        if (SiteInfoBtn == null) return;
        var url = _activeTab?.Url ?? "";
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            SiteInfoBtn.Foreground = new SolidColorBrush(ThemeManagerService.IsDarkActive
                ? Color.FromRgb(52, 211, 153)
                : Color.FromRgb(5, 150, 105));
            SiteInfoBtn.ToolTip = "Kết nối an toàn (HTTPS) — Bấm để xem quyền, Whitelist AdBlock & xóa Cookie";
        }
        else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            SiteInfoBtn.Foreground = new SolidColorBrush(Color.FromRgb(217, 119, 6));
            SiteInfoBtn.ToolTip = "Kết nối không mã hóa (HTTP) — Bấm để xem chi tiết & xóa Cookie";
        }
        else
        {
            SiteInfoBtn.Foreground = (Brush)(Application.Current.TryFindResource("LbTextSecondary") ?? Brushes.Gray);
            SiteInfoBtn.ToolTip = "Trang nội bộ Velok";
        }
    }

    private void SiteInfoBtn_Click(object sender, RoutedEventArgs e)
    {
        var url = _activeTab?.Url ?? "";
        var domain = UrlHelper.ExtractDomain(url);
        var menu = new ContextMenu();

        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = $"🔒 Kết nối an toàn (HTTPS) — {domain}", IsEnabled = false });
        }
        else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = $"⚠ Kết nối không mã hóa (HTTP) — {domain}", IsEnabled = false });
        }
        else
        {
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = "🌐 Trang nội bộ trình duyệt Velok", IsEnabled = false });
        }

        if (!string.IsNullOrEmpty(domain))
        {
            menu.Items.Add(new Separator());

            bool isAdWhitelisted = _storage.Settings.AdBlockAllowedDomains.Contains(domain);
            var mAdSite = new System.Windows.Controls.MenuItem
            {
                Header = isAdWhitelisted
                    ? $"⚪ Đang TẮT Chặn quảng cáo riêng cho {domain} (Bấm để bật lại)"
                    : $"🛡 Đang BẬT Chặn quảng cáo trên {domain} (Bấm để tắt riêng trang này)",
                IsChecked = !isAdWhitelisted && _storage.Settings.AdBlockEnabled
            };
            mAdSite.Click += (_, _) => ToggleAdBlockWhitelistForDomain(domain);
            menu.Items.Add(mAdSite);

            bool isPopupAllowed = _storage.Settings.PopupAllowedDomains.Contains(domain);
            var mPopSite = new System.Windows.Controls.MenuItem
            {
                Header = isPopupAllowed
                    ? $"🔓 Đang cho phép Popup trên {domain} (Bấm để chặn lại)"
                    : $"🪟 Đang chặn Popup trên {domain} (Bấm để cho phép)",
                IsChecked = !isPopupAllowed
            };
            mPopSite.Click += async (_, _) => await TogglePopupWhitelistForDomainAsync(domain);
            menu.Items.Add(mPopSite);

            menu.Items.Add(new Separator());

            var mClearCookies = new System.Windows.Controls.MenuItem
            {
                Header = $"🍪 Xóa Cookie & dữ liệu riêng của {domain}"
            };
            mClearCookies.Click += async (_, _) => await ClearSiteCookiesAndStorageAsync(_activeTab, url, domain);
            menu.Items.Add(mClearCookies);

            var mCopyClean = new System.Windows.Controls.MenuItem
            {
                Header = "🧹 Copy Link sạch bỏ tracking (Ctrl+Shift+C)"
            };
            mCopyClean.Click += (_, _) => CopyCleanUrl_Click(this, new RoutedEventArgs());
            menu.Items.Add(mCopyClean);
        }

        menu.PlacementTarget = SiteInfoBtn;
        menu.IsOpen = true;
    }

    private void ToggleAdBlockWhitelistForDomain(string domain)
    {
        if (string.IsNullOrEmpty(domain)) return;
        if (_storage.Settings.AdBlockAllowedDomains.Contains(domain))
        {
            _storage.Settings.AdBlockAllowedDomains.Remove(domain);
            ShowToast($"🛡 Đã bật lại Chặn quảng cáo cho {domain}!");
        }
        else
        {
            _storage.Settings.AdBlockAllowedDomains.Add(domain);
            ShowToast($"⚪ Đã tắt tạm Chặn quảng cáo riêng cho {domain} (Whitelist).");
        }
        _storage.SaveSettings();
        UpdateAdBlockBadge();
        _activeTab?.WebView?.CoreWebView2?.Reload();
    }

    private async Task ClearSiteCookiesAndStorageAsync(BrowserTabItem? tab, string url, string domain)
    {
        if (tab?.WebView?.CoreWebView2 == null) return;
        try
        {
            var core = tab.WebView.CoreWebView2;
            var cookies = await core.CookieManager.GetCookiesAsync(url);
            int removed = 0;
            foreach (var c in cookies)
            {
                core.CookieManager.DeleteCookie(c);
                removed++;
            }
            await core.ExecuteScriptAsync("try { localStorage.clear(); sessionStorage.clear(); } catch {}");
            core.Reload();
            ShowToast($"🍪 Đã xóa {removed} cookie & bộ nhớ cục bộ của {domain}!");
        }
        catch (Exception ex)
        {
            ShowToast($"Lỗi xóa dữ liệu trang: {ex.Message}");
        }
    }

    private void UpdateAdBlockBadge()
    {
        int tabCount = _activeTab?.BlockedAdsCount ?? 0;
        var curDomain = UrlHelper.ExtractDomain(_activeTab?.Url);
        bool isSiteWhitelisted = !string.IsNullOrEmpty(curDomain) && _storage.Settings.AdBlockAllowedDomains.Contains(curDomain);

        if (!_storage.Settings.AdBlockEnabled)
        {
            AdBlockCountText.Text = "Tắt";
            AdBlockBadgeBtn.Foreground = (Brush)(Application.Current.TryFindResource("LbTextSecondary") ?? Brushes.Gray);
        }
        else if (isSiteWhitelisted)
        {
            AdBlockCountText.Text = "Bỏ qua";
            AdBlockBadgeBtn.Foreground = new SolidColorBrush(Color.FromRgb(217, 119, 6));
        }
        else
        {
            AdBlockCountText.Text = tabCount.ToString();
            AdBlockBadgeBtn.Foreground = new SolidColorBrush(ThemeManagerService.IsDarkActive
                ? Color.FromRgb(52, 211, 153)
                : Color.FromRgb(5, 150, 105));
        }
        AdBlockStatsLabel.Text = $"Đang nạp: {_adBlock.RuleCount:N0} domain  •  Đã chặn tổng: {_adBlock.TotalBlockedCount:N0}";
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

}
