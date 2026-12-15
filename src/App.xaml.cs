using System;
using System.Linq;
using System.Windows;
using LiteBrowser.Helpers;
using LiteBrowser.Services;
using LiteBrowser.Views;

namespace LiteBrowser;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            System.Diagnostics.Debug.WriteLine("Unhandled UI exception: " + args.Exception);
        };

        var profileManager = new ProfileManagerService();
        profileManager.Load();

        // Parse optional command-line arguments: --guest | --picker | --profile=<id>
        bool forceGuest = e.Args.Any(a => a.Equals("--guest", StringComparison.OrdinalIgnoreCase));
        bool forcePicker = e.Args.Any(a => a.Equals("--picker", StringComparison.OrdinalIgnoreCase));
        string? requestedProfileId = e.Args
            .FirstOrDefault(a => a.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
            ?.Substring("--profile=".Length);

        // Pre-apply theme from last active profile (defaults to Light / nền trắng)
        var themeSourceProfile = profileManager.GetByIdOrDefault(requestedProfileId);
        PortablePaths.ActivateProfile(themeSourceProfile.Id, isGuest: false);
        var bootStorage = new StorageService();
        bootStorage.LoadAll();
        ThemeManagerService.ApplyTheme(bootStorage.Settings.ThemeMode);

        if (forceGuest)
        {
            PortablePaths.ActivateProfile("guest", isGuest: true);
            var win = new MainWindow(null, isGuest: true);
            MainWindow = win;
            win.Show();
            return;
        }

        if (!string.IsNullOrWhiteSpace(requestedProfileId))
        {
            var target = profileManager.GetByIdOrDefault(requestedProfileId);
            profileManager.Registry.LastProfileId = target.Id;
            profileManager.Save();

            PortablePaths.ActivateProfile(target.Id, isGuest: false);
            var win = new MainWindow(target, isGuest: false);
            MainWindow = win;
            win.Show();
            return;
        }

        if (forcePicker || profileManager.Registry.ShowOnStartup)
        {
            var picker = new ProfilePickerWindow(profileManager, spawnNewProcessOnSelect: false);
            MainWindow = picker;
            picker.Show();
        }
        else
        {
            var last = profileManager.GetByIdOrDefault(profileManager.Registry.LastProfileId);
            PortablePaths.ActivateProfile(last.Id, isGuest: false);
            var win = new MainWindow(last, isGuest: false);
            MainWindow = win;
            win.Show();
        }
    }
}
