using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LiteBrowser.Helpers;
using LiteBrowser.Models;
using Microsoft.Web.WebView2.Wpf;

namespace LiteBrowser.Services;

public enum VideoQualityPreset
{
    BestMp4,
    Mp4_1080p,
    Mp4_720p,
    AudioMp3
}

public class DetectedPageMedia
{
    public string Url { get; set; } = "";
    public string Label { get; set; } = "";
}

public class VideoDownloaderService
{
    private const string YtDlpDownloadUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    private const string FfmpegZipDownloadUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";

    private static readonly Regex ProgressRegex = new(
        @"\[download\]\s+(?<pct>\d+(?:\.\d+)?)%\s+of\s+~?\s*(?<size>\S+)\s+at\s+(?<speed>\S+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DestinationRegex = new(
        @"\[(?:download|Merger|ExtractAudio)\]\s+(?:Destination:\s+|Merging formats into\s+"")(?<file>[^""\r\n]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public bool IsYtDlpReady => File.Exists(PortablePaths.YtDlpExe);
    public bool IsFfmpegReady => File.Exists(PortablePaths.FfmpegExe);
    public bool AreVideoToolsReady => IsYtDlpReady && IsFfmpegReady;

    public async Task<List<DetectedPageMedia>> DetectDirectVideosInPageAsync(WebView2? webView)
    {
        var results = new List<DetectedPageMedia>();
        if (webView?.CoreWebView2 == null) return results;

        const string js = @"
(() => {
    const found = new Map();
    const addUrl = (u, tag) => {
        if (!u || typeof u !== 'string') return;
        if (u.startsWith('blob:') || u.startsWith('data:')) return;
        try {
            const abs = new URL(u, location.href).href;
            if (!found.has(abs)) found.set(abs, tag);
        } catch {}
    };
    document.querySelectorAll('video, audio').forEach((el, idx) => {
        if (el.currentSrc) addUrl(el.currentSrc, el.tagName + ' #' + (idx + 1));
        if (el.src) addUrl(el.src, el.tagName + ' #' + (idx + 1));
        el.querySelectorAll('source').forEach(s => addUrl(s.src, 'SOURCE'));
    });
    try {
        performance.getEntriesByType('resource').forEach(r => {
            if (/\.(mp4|webm|m4a|mp3|mov)(\?|$)/i.test(r.name)) {
                addUrl(r.name, 'Media Stream');
            }
        });
    } catch {}
    return Array.from(found.entries()).map(([url, label]) => ({ url, label }));
})();";

        try
        {
            var rawJson = await webView.CoreWebView2.ExecuteScriptAsync(js);
            if (!string.IsNullOrWhiteSpace(rawJson) && rawJson != "null")
            {
                using var doc = JsonDocument.Parse(rawJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        var url = item.TryGetProperty("url", out var u) ? u.GetString() : null;
                        var label = item.TryGetProperty("label", out var l) ? l.GetString() : "Video trực tiếp";
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            results.Add(new DetectedPageMedia { Url = url!, Label = label ?? "Video" });
                        }
                    }
                }
            }
        }
        catch { }

        return results;
    }

    public async Task InstallOrUpdateToolsAsync(IProgress<string> statusProgress, CancellationToken ct = default)
    {
        PortablePaths.EnsureDirectories();
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LiteBrowser/1.0");

        // 1. Download yt-dlp.exe
        statusProgress.Report("Đang tải yt-dlp.exe chính chủ từ GitHub...");
        var tempYtDlp = PortablePaths.YtDlpExe + ".tmp";
        using (var resp = await http.GetAsync(YtDlpDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? -1L;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(tempYtDlp);
            var buffer = new byte[65536];
            long readTotal = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                readTotal += read;
                if (total > 0)
                {
                    statusProgress.Report($"Đang tải yt-dlp.exe... {(readTotal * 100 / total)}%");
                }
            }
        }
        File.Move(tempYtDlp, PortablePaths.YtDlpExe, overwrite: true);

        // 2. Download ffmpeg.exe if not already installed
        if (!IsFfmpegReady)
        {
            statusProgress.Report("Đang tải bộ ghép hình/tiếng ffmpeg.exe (chỉ tải 1 lần vào ổ D)...");
            var tempZip = Path.Combine(PortablePaths.ToolsDir, "ffmpeg_temp.zip");
            try
            {
                using (var resp = await http.GetAsync(FfmpegZipDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    resp.EnsureSuccessStatusCode();
                    var total = resp.Content.Headers.ContentLength ?? -1L;
                    await using var src = await resp.Content.ReadAsStreamAsync(ct);
                    await using var dst = File.Create(tempZip);
                    var buffer = new byte[131072];
                    long readTotal = 0;
                    int read;
                    while ((read = await src.ReadAsync(buffer, ct)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                        readTotal += read;
                        if (total > 0)
                        {
                            statusProgress.Report($"Đang tải ffmpeg... {(readTotal * 100 / total)}% ({readTotal / (1024 * 1024)} MB)");
                        }
                    }
                }

                statusProgress.Report("Đang giải nén ffmpeg.exe vào Data\\Tools...");
                using (var archive = ZipFile.OpenRead(tempZip))
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                            entry.Name.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            var outPath = Path.Combine(PortablePaths.ToolsDir, entry.Name.ToLowerInvariant());
                            entry.ExtractToFile(outPath, overwrite: true);
                        }
                    }
                }
            }
            finally
            {
                try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            }
        }

        statusProgress.Report("Đã cài đặt sẵn sàng yt-dlp + ffmpeg trong Data\\Tools!");
    }

    public async Task DownloadDirectMediaAsync(string mediaUrl, string outputDir, DownloadTaskItem task, Action<Action> uiInvoke)
    {
        Directory.CreateDirectory(outputDir);
        var cts = new CancellationTokenSource();
        task.CancelAction = () => cts.Cancel();

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromHours(1) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

            using var resp = await http.GetAsync(mediaUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            resp.EnsureSuccessStatusCode();

            var fileName = GuessFileNameFromUrl(mediaUrl, resp.Content.Headers.ContentType?.MediaType);
            var finalPath = GetUniqueFilePath(Path.Combine(outputDir, fileName));
            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;

            uiInvoke(() =>
            {
                task.FileName = Path.GetFileName(finalPath);
                task.TargetPath = finalPath;
                task.StatusText = "Đang tải trực tiếp...";
            });

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            await using var outFile = File.Create(finalPath);

            var buffer = new byte[65536];
            long totalRead = 0;
            var sw = Stopwatch.StartNew();
            long lastReportMs = 0;
            int read;

            while ((read = await stream.ReadAsync(buffer, cts.Token)) > 0)
            {
                await outFile.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                totalRead += read;

                if (sw.ElapsedMilliseconds - lastReportMs >= 200)
                {
                    lastReportMs = sw.ElapsedMilliseconds;
                    double sec = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                    double mbps = (totalRead / (1024.0 * 1024.0)) / sec;
                    double pct = totalBytes > 0 ? (totalRead * 100.0 / totalBytes) : 50.0;

                    uiInvoke(() =>
                    {
                        task.ProgressPercent = pct;
                        task.SpeedText = $"{mbps:F2} MB/s";
                        task.StatusText = totalBytes > 0
                            ? $"{totalRead / (1024 * 1024)} / {totalBytes / (1024 * 1024)} MB ({pct:F0}%)"
                            : $"Đã tải {totalRead / (1024 * 1024)} MB";
                    });
                }
            }

            uiInvoke(() =>
            {
                task.ProgressPercent = 100;
                task.IsCompleted = true;
                task.SpeedText = "";
                task.StatusText = "Hoàn tất";
            });
        }
        catch (OperationCanceledException)
        {
            uiInvoke(() =>
            {
                task.IsCancelled = true;
                task.SpeedText = "";
                task.StatusText = "Đã hủy";
            });
        }
        catch (Exception ex)
        {
            uiInvoke(() =>
            {
                task.IsFailed = true;
                task.SpeedText = "";
                task.StatusText = $"Lỗi: {ex.Message}";
            });
        }
    }

    public async Task DownloadWithYtDlpAsync(string pageUrl, VideoQualityPreset preset, string outputDir, DownloadTaskItem task, Action<Action> uiInvoke)
    {
        if (!IsYtDlpReady)
        {
            uiInvoke(() =>
            {
                task.IsFailed = true;
                task.StatusText = "Chưa cài yt-dlp (bấm Cài bộ tải video trong cửa sổ Tải Video / Cài đặt)";
            });
            return;
        }

        Directory.CreateDirectory(outputDir);
        var cts = new CancellationTokenSource();

        string formatArgs = preset switch
        {
            VideoQualityPreset.AudioMp3 => "-x --audio-format mp3 --audio-quality 0",
            VideoQualityPreset.Mp4_720p => "-f \"bv*[height<=720][ext=mp4]+ba[ext=m4a]/b[height<=720][ext=mp4]/bv*[height<=720]+ba/b[height<=720]\" --merge-output-format mp4",
            VideoQualityPreset.Mp4_1080p => "-f \"bv*[height<=1080][ext=mp4]+ba[ext=m4a]/b[height<=1080][ext=mp4]/bv*[height<=1080]+ba/b[height<=1080]\" --merge-output-format mp4",
            _ => "-f \"bv*[ext=mp4]+ba[ext=m4a]/b[ext=mp4]/bv*+ba/b\" --merge-output-format mp4"
        };

        string ffmpegArg = IsFfmpegReady ? $"--ffmpeg-location \"{PortablePaths.ToolsDir}\"" : "";
        string outputTemplate = Path.Combine(outputDir, "%(title).100B [%(id)s].%(ext)s");
        string args = $"--newline --no-playlist --no-part {ffmpegArg} {formatArgs} -o \"{outputTemplate}\" \"{pageUrl}\"";

        var psi = new ProcessStartInfo
        {
            FileName = PortablePaths.YtDlpExe,
            Arguments = args,
            WorkingDirectory = outputDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        task.CancelAction = () =>
        {
            cts.Cancel();
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        };

        try
        {
            uiInvoke(() =>
            {
                task.StatusText = "Đang phân tích link video...";
                task.ProgressPercent = 2;
            });

            proc.OutputDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                var line = e.Data.Trim();

                var destMatch = DestinationRegex.Match(line);
                if (destMatch.Success)
                {
                    var filePath = destMatch.Groups["file"].Value.Trim();
                    uiInvoke(() =>
                    {
                        task.TargetPath = filePath;
                        task.FileName = Path.GetFileName(filePath);
                    });
                }

                var progMatch = ProgressRegex.Match(line);
                if (progMatch.Success)
                {
                    if (double.TryParse(progMatch.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                    {
                        var speed = progMatch.Groups["speed"].Value;
                        var size = progMatch.Groups["size"].Value;
                        uiInvoke(() =>
                        {
                            task.ProgressPercent = pct;
                            task.SpeedText = speed;
                            task.StatusText = $"Đang tải {pct:F1}% ({size})";
                        });
                    }
                }
                else if (line.Contains("[Merger]", StringComparison.OrdinalIgnoreCase) ||
                         line.Contains("[ExtractAudio]", StringComparison.OrdinalIgnoreCase))
                {
                    uiInvoke(() =>
                    {
                        task.ProgressPercent = 98;
                        task.StatusText = "Đang ghép file bằng ffmpeg...";
                    });
                }
            };

            string lastErrorLine = "";
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data) && e.Data.Contains("ERROR:", StringComparison.OrdinalIgnoreCase))
                {
                    lastErrorLine = e.Data.Trim();
                }
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            await proc.WaitForExitAsync(cts.Token);

            if (cts.IsCancellationRequested)
            {
                uiInvoke(() =>
                {
                    task.IsCancelled = true;
                    task.SpeedText = "";
                    task.StatusText = "Đã hủy tải video";
                });
                return;
            }

            if (proc.ExitCode == 0)
            {
                uiInvoke(() =>
                {
                    task.ProgressPercent = 100;
                    task.IsCompleted = true;
                    task.SpeedText = "";
                    task.StatusText = "Tải video hoàn tất!";
                });
            }
            else
            {
                uiInvoke(() =>
                {
                    task.IsFailed = true;
                    task.SpeedText = "";
                    task.StatusText = string.IsNullOrEmpty(lastErrorLine)
                        ? $"Không tải được trang này (mã {proc.ExitCode})"
                        : lastErrorLine;
                });
            }
        }
        catch (OperationCanceledException)
        {
            uiInvoke(() =>
            {
                task.IsCancelled = true;
                task.SpeedText = "";
                task.StatusText = "Đã hủy tải video";
            });
        }
        catch (Exception ex)
        {
            uiInvoke(() =>
            {
                task.IsFailed = true;
                task.SpeedText = "";
                task.StatusText = $"Lỗi: {ex.Message}";
            });
        }
    }

    private static string GuessFileNameFromUrl(string url, string? mimeType)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                var name = Path.GetFileName(uri.LocalPath);
                if (!string.IsNullOrWhiteSpace(name) && Path.HasExtension(name))
                {
                    foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
                    return name;
                }
            }
        }
        catch { }

        var ext = mimeType switch
        {
            "video/webm" => ".webm",
            "audio/mpeg" => ".mp3",
            "audio/mp4" => ".m4a",
            _ => ".mp4"
        };
        return $"video_{DateTime.Now:yyyyMMdd_HHmmss}{ext}";
    }

    private static string GetUniqueFilePath(string fullPath)
    {
        if (!File.Exists(fullPath)) return fullPath;
        var dir = Path.GetDirectoryName(fullPath) ?? "";
        var stem = Path.GetFileNameWithoutExtension(fullPath);
        var ext = Path.GetExtension(fullPath);
        int idx = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{stem} ({idx++}){ext}");
        } while (File.Exists(candidate));
        return candidate;
    }
}
