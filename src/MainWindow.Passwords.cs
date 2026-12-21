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

        var genPass = new System.Windows.Controls.MenuItem { Header = "✨ Tạo mật khẩu mạnh (16 ký tự) & Copy" };
        genPass.Click += (_, _) =>
        {
            var pwd = PasswordVaultService.GenerateStrongPassword(16);
            try { Clipboard.SetText(pwd); } catch { }
            ShowToast("✨ Đã tạo mật khẩu mạnh 16 ký tự và copy vào Clipboard!");
        };
        menu.Items.Add(genPass);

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

    private void GenerateManualPassword_Click(object sender, RoutedEventArgs e)
    {
        var pwd = PasswordVaultService.GenerateStrongPassword(16);
        NewPassSecretBox.Password = pwd;
        try { Clipboard.SetText(pwd); } catch { }
        ShowToast("✨ Đã tạo mật khẩu mạnh 16 ký tự & điền vào ô Mật khẩu (đã copy Clipboard)!");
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

}
