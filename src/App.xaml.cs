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

        // Silently register Velok in HKCU so Windows Default Apps always recognizes it
        DefaultBrowserService.RegisterInWindowsRegistry();

        // Parse optional command-line arguments: --guest | --picker | --profile=<id> | <url or html path>
        bool forceGuest = e.Args.Any(a => a.Equals("--guest", StringComparison.OrdinalIgnoreCase));
        bool forcePicker = e.Args.Any(a => a.Equals("--picker", StringComparison.OrdinalIgnoreCase));
        string? requestedProfileId = e.Args
            .FirstOrDefault(a => a.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
            ?.Substring("--profile=".Length);
        string? launchUrl = DefaultBrowserService.ExtractLaunchUrlFromArgs(e.Args);

        // If launched by Windows to open an external link (e.g. from Zalo/Discord), forward to running Velok window
        if (!string.IsNullOrWhiteSpace(launchUrl) && !forceGuest && string.IsNullOrWhiteSpace(requestedProfileId))
        {
            if (DefaultBrowserService.TryForwardUrlToRunningInstance(launchUrl))
            {
                Shutdown();
                return;
            }
        }

        // Pre-apply theme from last active profile (defaults to Light / nền trắng)
        var themeSourceProfile = profileManager.GetByIdOrDefault(requestedProfileId);
        PortablePaths.ActivateProfile(themeSourceProfile.Id, isGuest: false);
        var bootStorage = new StorageService();
        bootStorage.LoadAll();
        ThemeManagerService.ApplyTheme(bootStorage.Settings.ThemeMode);

        if (forceGuest)
        {
            PortablePaths.ActivateProfile("guest", isGuest: true);
            var win = new MainWindow(null, isGuest: true, initialUrl: launchUrl);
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
            var win = new MainWindow(target, isGuest: false, initialUrl: launchUrl);
            MainWindow = win;
            win.Show();
            return;
        }

        // If opened with an external URL, jump straight into the last profile without blocking on Profile Picker
        if (!string.IsNullOrWhiteSpace(launchUrl))
        {
            var last = profileManager.GetByIdOrDefault(profileManager.Registry.LastProfileId);
            PortablePaths.ActivateProfile(last.Id, isGuest: false);
            var win = new MainWindow(last, isGuest: false, initialUrl: launchUrl);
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
