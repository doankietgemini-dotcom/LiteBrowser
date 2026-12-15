using System;
using System.Threading;
using System.Threading.Tasks;
using LiteBrowser.Helpers;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LiteBrowser.Services;

public class WebViewEnvironmentService
{
    private CoreWebView2Environment? _sharedEnvironment;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    public async Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        if (_sharedEnvironment != null) return _sharedEnvironment;

        await _initLock.WaitAsync();
        try
        {
            if (_sharedEnvironment != null) return _sharedEnvironment;

            PortablePaths.EnsureDirectories();

            // Lightweight flags: strip background telemetry/phishing/updater overhead while keeping full media/GPU acceleration
            var options = new CoreWebView2EnvironmentOptions(
                additionalBrowserArguments:
                "--disable-background-networking " +
                "--disable-component-update " +
                "--disable-domain-reliability " +
                "--disable-client-side-phishing-detection " +
                "--no-first-run " +
                "--disable-features=msSmartScreenProtection,msEdgeSidebarV2"
            );

            _sharedEnvironment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: PortablePaths.WebViewProfileDir,
                options: options);

            return _sharedEnvironment;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task InitializeWebViewAsync(WebView2 webView, bool isIncognito)
    {
        var env = await GetEnvironmentAsync();
        var controllerOpts = env.CreateCoreWebView2ControllerOptions();
        controllerOpts.IsInPrivateModeEnabled = isIncognito;
        await webView.EnsureCoreWebView2Async(env, controllerOpts);

        // Minimal lightweight WebView2 settings
        var s = webView.CoreWebView2.Settings;
        s.AreDefaultContextMenusEnabled = true;
        s.AreDevToolsEnabled = true;
        s.IsStatusBarEnabled = false; // Cleaner minimal look; we show URL/status ourselves
        s.IsZoomControlEnabled = true;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false; // Handled cleanly by LiteBrowser's encrypted DPAPI PasswordVaultService
    }

    public async Task<string> ClearDiskCacheAsync(WebView2? anyActiveWebView)
    {
        try
        {
            if (anyActiveWebView?.CoreWebView2 != null)
            {
                await anyActiveWebView.CoreWebView2.Profile.ClearBrowsingDataAsync(
                    CoreWebView2BrowsingDataKinds.DiskCache |
                    CoreWebView2BrowsingDataKinds.CacheStorage |
                    CoreWebView2BrowsingDataKinds.DownloadHistory);
                return "Đã dọn sạch bộ nhớ đệm (Cache) WebView2 trên ổ D (vẫn giữ đăng nhập/cookies)!";
            }
            return "Hãy mở ít nhất 1 tab hoạt động để dọn Cache trực tiếp.";
        }
        catch (Exception ex)
        {
            return $"Không thể dọn Cache: {ex.Message}";
        }
    }
}
