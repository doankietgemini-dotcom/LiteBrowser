using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LiteBrowser.Helpers;
using LiteBrowser.Models;
using LiteBrowser.Services;
using Wpf.Ui.Controls;

namespace LiteBrowser.Views;

public sealed class AddProfileCardPlaceholder { }

public partial class ProfilePickerWindow : Window
{
    private readonly ProfileManagerService _profileManager;
    private readonly bool _spawnNewProcessOnSelect;
    private readonly ObservableCollection<object> _items = new();
    private bool _suppressToggleEvent;

    public ProfilePickerWindow(ProfileManagerService profileManager, bool spawnNewProcessOnSelect = false)
    {
        InitializeComponent();
        _profileManager = profileManager;
        _spawnNewProcessOnSelect = spawnNewProcessOnSelect;

        ProfilesItemsControl.ItemsSource = _items;
        SourceInitialized += (_, _) => ThemeManagerService.ApplyWindowTitleBarTheme(this, ThemeManagerService.IsDarkActive);
        Loaded += (_, _) =>
        {
            var work = SystemParameters.WorkArea;
            if (Width > work.Width - 24) Width = Math.Max(640, work.Width - 24);
            if (Height > work.Height - 24) Height = Math.Max(460, work.Height - 24);
            Left = work.Left + Math.Max(0, (work.Width - Width) / 2.0);
            Top = work.Top + Math.Max(0, (work.Height - Height) / 2.0);
        };
        ReloadList();
    }

    private void ReloadList()
    {
        _profileManager.Load();
        _items.Clear();
        foreach (var p in _profileManager.Registry.Profiles)
            _items.Add(p);
        _items.Add(new AddProfileCardPlaceholder());

        _suppressToggleEvent = true;
        ShowOnStartupToggle.IsChecked = _profileManager.Registry.ShowOnStartup;
        _suppressToggleEvent = false;
    }

    private void ProfileCard_Click(object sender, MouseButtonEventArgs e)
    {
        // Ignore clicks that originated from the 3-dot button
        if (e.OriginalSource is DependencyObject dep && FindAncestorButton(dep) != null)
            return;

        if (sender is FrameworkElement { Tag: BrowserProfile profile })
        {
            LaunchProfile(profile, isGuest: false);
        }
    }

    private void ProfileCardMenu_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: BrowserProfile profile } btn) return;

        var menu = new ContextMenu();

        var mOpen = new System.Windows.Controls.MenuItem { Header = "🚀 Mở hồ sơ này" };
        mOpen.Click += (_, _) => LaunchProfile(profile, isGuest: false);

        var mEdit = new System.Windows.Controls.MenuItem { Header = "✏ Đổi tên & Ảnh đại diện" };
        mEdit.Click += (_, _) =>
        {
            var dlg = new ProfileEditorDialog(profile) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                _profileManager.UpdateProfile(
                    profile,
                    dlg.ResultName,
                    dlg.ResultSubtitle,
                    dlg.ResultAccentHex,
                    dlg.SelectedNewAvatarPath,
                    dlg.ClearExistingAvatar);
                ReloadList();
            }
        };

        var mFolder = new System.Windows.Controls.MenuItem { Header = "📁 Mở thư mục dữ liệu hồ sơ (ổ D)" };
        mFolder.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = PortablePaths.GetProfileDirectory(profile.Id),
                    UseShellExecute = true
                });
            }
            catch { }
        };

        menu.Items.Add(mOpen);
        menu.Items.Add(mEdit);
        menu.Items.Add(mFolder);

        if (_profileManager.Registry.Profiles.Count > 1)
        {
            menu.Items.Add(new Separator());
            var mDel = new System.Windows.Controls.MenuItem { Header = "🗑 Xóa hồ sơ này" };
            mDel.Click += (_, _) =>
            {
                var confirm = System.Windows.MessageBox.Show(
                    $"Bạn có chắc muốn xóa hồ sơ \"{profile.Name}\"?\nToàn bộ cookie, lịch sử và dấu trang riêng của hồ sơ này sẽ bị xóa.",
                    "Xóa hồ sơ LiteBrowser",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Warning);
                if (confirm == System.Windows.MessageBoxResult.Yes)
                {
                    _profileManager.DeleteProfile(profile);
                    ReloadList();
                }
            };
            menu.Items.Add(mDel);
        }

        menu.PlacementTarget = btn;
        menu.IsOpen = true;
    }

    private void AddProfileCard_Click(object sender, MouseButtonEventArgs e)
    {
        var dlg = new ProfileEditorDialog(editingProfile: null) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            var created = _profileManager.CreateProfile(
                dlg.ResultName,
                dlg.ResultSubtitle,
                dlg.ResultAccentHex,
                dlg.SelectedNewAvatarPath);
            ReloadList();

            // Open newly created profile right away for smooth Chrome-like flow
            LaunchProfile(created, isGuest: false);
        }
    }

    private void GuestMode_Click(object sender, RoutedEventArgs e)
    {
        LaunchProfile(null, isGuest: true);
    }

    private void ShowOnStartupToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvent) return;
        _profileManager.Registry.ShowOnStartup = ShowOnStartupToggle.IsChecked == true;
        _profileManager.Save();
    }

    private void LaunchProfile(BrowserProfile? profile, bool isGuest)
    {
        if (!isGuest && profile != null)
        {
            _profileManager.Registry.LastProfileId = profile.Id;
            _profileManager.Save();
        }

        if (_spawnNewProcessOnSelect)
        {
            // Spawn isolated process for the chosen profile so multiple profiles run side-by-side cleanly!
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                var arg = isGuest ? "--guest" : $"--profile={profile!.Id}";
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arg,
                    UseShellExecute = true
                });
            }
            Close();
            return;
        }

        // First launch: open MainWindow directly in-process (zero extra startup delay!)
        if (isGuest)
        {
            PortablePaths.ActivateProfile("guest", isGuest: true);
        }
        else
        {
            PortablePaths.ActivateProfile(profile!.Id, isGuest: false);
        }

        var mainWin = new MainWindow(profile, isGuest);
        Application.Current.MainWindow = mainWin;
        mainWin.Show();
        Close();
    }

    private static System.Windows.Controls.Button? FindAncestorButton(DependencyObject current)
    {
        while (current != null)
        {
            if (current is System.Windows.Controls.Button b) return b;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
