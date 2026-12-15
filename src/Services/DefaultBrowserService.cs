using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace LiteBrowser.Services;

/// <summary>
/// Registers Velok in HKCU Windows Registry as a valid Web Browser (http/https/html),
/// checks whether Velok is currently the default browser, opens Windows Default Apps settings,
/// and forwards external links from Zalo/Discord/Windows to an already-running Velok window.
/// </summary>
public static class DefaultBrowserService
{
    public const string AppDisplayName = "Velok";
    public const string UrlProgId = "VelokURL";
    public const string HtmlProgId = "VelokHTML";

    private static string PipeName => $"Velok_Browser_UrlBridge_{Environment.UserName}";

    public static string? GetCurrentExecutablePath()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return path;
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Registers Velok under HKCU (no Administrator / UAC required — works for Portable & Installed copies).
    /// </summary>
    public static bool RegisterInWindowsRegistry(string? exePath = null)
    {
        exePath ??= GetCurrentExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return false;

        try
        {
            string iconValue = $"\"{exePath}\",0";
            string openCmd = $"\"{exePath}\" \"%1\"";

            // 1. URL ProgID (http / https)
            using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{UrlProgId}"))
            {
                key.SetValue("", $"{AppDisplayName} URL");
                key.SetValue("URL Protocol", "");
                key.SetValue("FriendlyTypeName", $"{AppDisplayName} Web Link");
            }
            using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{UrlProgId}\DefaultIcon"))
                key.SetValue("", iconValue);
            using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{UrlProgId}\shell\open\command"))
                key.SetValue("", openCmd);

            // 2. HTML Document ProgID (.html / .htm / .webp)
            using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{HtmlProgId}"))
            {
                key.SetValue("", $"{AppDisplayName} HTML Document");
                key.SetValue("FriendlyTypeName", $"{AppDisplayName} Web Document");
            }
            using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{HtmlProgId}\DefaultIcon"))
                key.SetValue("", iconValue);
            using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{HtmlProgId}\shell\open\command"))
                key.SetValue("", openCmd);

            // 3. StartMenuInternet Client Registration
            const string clientRoot = @"Software\Clients\StartMenuInternet\Velok";
            using (var key = Registry.CurrentUser.CreateSubKey(clientRoot))
                key.SetValue("", AppDisplayName);
            using (var key = Registry.CurrentUser.CreateSubKey($@"{clientRoot}\DefaultIcon"))
                key.SetValue("", iconValue);
            using (var key = Registry.CurrentUser.CreateSubKey($@"{clientRoot}\shell\open\command"))
                key.SetValue("", $"\"{exePath}\"");

            // 4. Capabilities (URL & File associations shown in Windows Settings -> Default apps)
            const string capRoot = $@"{clientRoot}\Capabilities";
            using (var key = Registry.CurrentUser.CreateSubKey(capRoot))
            {
                key.SetValue("ApplicationName", AppDisplayName);
                key.SetValue("ApplicationDescription", "Velok — Trình duyệt web siêu nhẹ, chặn quảng cáo & popup 3 lớp");
                key.SetValue("ApplicationIcon", iconValue);
            }
            using (var key = Registry.CurrentUser.CreateSubKey($@"{capRoot}\URLAssociations"))
            {
                key.SetValue("http", UrlProgId);
                key.SetValue("https", UrlProgId);
            }
            using (var key = Registry.CurrentUser.CreateSubKey($@"{capRoot}\FileAssociations"))
            {
                key.SetValue(".htm", HtmlProgId);
                key.SetValue(".html", HtmlProgId);
                key.SetValue(".shtml", HtmlProgId);
                key.SetValue(".xhtml", HtmlProgId);
                key.SetValue(".webp", HtmlProgId);
            }
            using (var key = Registry.CurrentUser.CreateSubKey($@"{capRoot}\Startmenu"))
            {
                key.SetValue("StartMenuInternet", "Velok");
            }

            // 5. Register under RegisteredApplications so Windows Settings lists Velok
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
            {
                key.SetValue(AppDisplayName, capRoot);
            }

            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"RegisterInWindowsRegistry failed: {ex.Message}");
            return false;
        }
    }

    public static bool IsDefaultBrowser()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            var progId = key?.GetValue("ProgId") as string;
            return !string.IsNullOrWhiteSpace(progId) &&
                   progId.StartsWith("Velok", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void OpenWindowsDefaultAppsSettings()
    {
        // Windows 11 22H2+ supports jumping straight to the app's "Set default" page
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=Velok")
            {
                UseShellExecute = true
            });
            return;
        }
        catch { }

        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps")
            {
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static string? ExtractLaunchUrlFromArgs(string[] args)
    {
        foreach (var raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("--", StringComparison.Ordinal))
                continue;

            var trimmed = raw.Trim().Trim('"');
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            try
            {
                if (File.Exists(trimmed))
                {
                    return new Uri(Path.GetFullPath(trimmed)).AbsoluteUri;
                }
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// If another Velok window is already running, forwards the URL to it so external clicks
    /// open as a new tab inside the existing window instead of spawning a duplicate window.
    /// </summary>
    public static bool TryForwardUrlToRunningInstance(string url)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(250);
            var bytes = Encoding.UTF8.GetBytes(url);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void StartUrlBridgeServer(Action<string> onUrlReceived, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct);

                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var incoming = (await reader.ReadToEndAsync(ct))?.Trim();
                    if (!string.IsNullOrWhiteSpace(incoming))
                    {
                        onUrlReceived(incoming);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(300, ct); } catch { break; }
                }
            }
        }, ct);
    }
}
