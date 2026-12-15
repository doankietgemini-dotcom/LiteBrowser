using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LiteBrowser.Services;

public class UpdateCheckResult
{
    public bool Success { get; set; }
    public bool HasUpdate { get; set; }
    public string CurrentVersion { get; set; } = "1.0.0";
    public string LatestVersion { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string ReleasePageUrl { get; set; } = "";
    public string Message { get; set; } = "";
}

public static class AutoUpdateService
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("LiteBrowser-AutoUpdater/1.0");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    public static Version GetCurrentVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        if (v == null) return new Version(1, 0, 0);
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    public static string GetCurrentVersionString()
    {
        var v = GetCurrentVersion();
        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(string? ownerRepo, CancellationToken ct = default)
    {
        var curVer = GetCurrentVersion();
        var curStr = GetCurrentVersionString();

        var repo = NormalizeOwnerRepo(ownerRepo);
        if (string.IsNullOrEmpty(repo))
        {
            return new UpdateCheckResult
            {
                Success = false,
                CurrentVersion = curStr,
                Message = "Chưa nhập repo GitHub (VD: ten-cua-ban/LiteBrowser) trong ⚙ Cài đặt."
            };
        }

        try
        {
            var apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
            using var resp = await Http.GetAsync(apiUrl, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = curStr,
                    Message = $"Không tìm thấy bản Release nào trên github.com/{repo} (hãy đảm bảo repo Public và đã tạo Release)."
                };
            }

            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tn) ? (tn.GetString() ?? "") : "";
            var notes = root.TryGetProperty("body", out var bd) ? (bd.GetString() ?? "") : "";
            var htmlUrl = root.TryGetProperty("html_url", out var hu) ? (hu.GetString() ?? "") : "";

            var remoteVer = ParseVersionSafe(tagName);
            if (remoteVer == null)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = curStr,
                    Message = $"Tag phiên bản '{tagName}' không đúng định dạng số (hãy đặt tag kiểu v1.0.1)."
                };
            }

            string downloadUrl = "";
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                    var dl = asset.TryGetProperty("browser_download_url", out var du) ? (du.GetString() ?? "") : "";
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = dl;
                        if (name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                            break; // Prefer LiteBrowser_Setup.exe
                    }
                }
            }

            bool hasNewer = remoteVer > curVer;
            string latestStr = $"{remoteVer.Major}.{remoteVer.Minor}.{Math.Max(0, remoteVer.Build)}";

            return new UpdateCheckResult
            {
                Success = true,
                HasUpdate = hasNewer,
                CurrentVersion = curStr,
                LatestVersion = latestStr,
                ReleaseNotes = notes.Trim(),
                DownloadUrl = downloadUrl,
                ReleasePageUrl = htmlUrl,
                Message = hasNewer
                    ? $"🎉 Có bản cập nhật mới v{latestStr} (hiện tại v{curStr})!"
                    : $"✅ Bạn đang dùng bản mới nhất (v{curStr})!"
            };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                Success = false,
                CurrentVersion = curStr,
                Message = $"Lỗi kiểm tra cập nhật: {ex.Message}"
            };
        }
    }

    public static async Task<(bool Success, string Message)> DownloadAndRunInstallerAsync(
        UpdateCheckResult update,
        string downloadDir,
        IProgress<string> progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
        {
            return (false, "Bản Release trên GitHub chưa đính kèm file LiteBrowser_Setup.exe.");
        }

        try
        {
            Directory.CreateDirectory(downloadDir);
            var outPath = Path.Combine(downloadDir, $"LiteBrowser_Setup_v{update.LatestVersion}.exe");
            var tempPath = outPath + ".tmp";

            progress.Report($"⬇ Đang tải bản cập nhật v{update.LatestVersion}...");
            using (var resp = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? -1L;
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(tempPath);

                var buffer = new byte[65536];
                long readTotal = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    readTotal += read;
                    if (total > 0)
                    {
                        progress.Report($"⬇ Đang tải bản cập nhật v{update.LatestVersion}... {(readTotal * 100 / total)}%");
                    }
                }
            }

            File.Move(tempPath, outPath, overwrite: true);
            progress.Report("🚀 Đang khởi chạy bộ cài đè tự động (giữ nguyên toàn bộ dữ liệu)...");

            // /SILENT installs silently over existing AppId folder, closes LiteBrowser cleanly & restarts it automatically!
            Process.Start(new ProcessStartInfo
            {
                FileName = outPath,
                Arguments = "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
                UseShellExecute = true
            });

            return (true, $"Đã tải xong v{update.LatestVersion} và đang cài đặt tự động...");
        }
        catch (Exception ex)
        {
            return (false, $"Lỗi tải bản cập nhật: {ex.Message}");
        }
    }

    public static string NormalizeOwnerRepo(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var s = input.Trim();
        // Allow user to paste full https://github.com/owner/repo URL or just owner/repo
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
                s = uri.AbsolutePath.Trim('/');
        }
        s = s.Trim('/');
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];

        var parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[0]}/{parts[1]}" : "";
    }

    private static Version? ParseVersionSafe(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var clean = tag.Trim().TrimStart('v', 'V');
        var dashIdx = clean.IndexOf('-');
        if (dashIdx > 0) clean = clean[..dashIdx];
        if (Version.TryParse(clean, out var parsed))
        {
            return new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        }
        return null;
    }
}
