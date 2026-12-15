using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LiteBrowser.Helpers;

namespace LiteBrowser.Services;

public class AdBlockService
{
    public const string HaGeZiLightUrl = "https://raw.githubusercontent.com/hagezi/dns-blocklists/main/domains/light.txt";

    private volatile HashSet<string> _blockedDomains = new(StringComparer.OrdinalIgnoreCase);
    private long _totalBlockedCount;

    public int RuleCount => _blockedDomains.Count;
    public long TotalBlockedCount => Interlocked.Read(ref _totalBlockedCount);

    private static readonly string[] BuiltInDefaultDomains =
    {
        // Global Ad & Tracker Networks
        "doubleclick.net", "googlesyndication.com", "googleadservices.com", "google-analytics.com",
        "googletagmanager.com", "googletagservices.com", "adservice.google.com", "pagead2.googlesyndication.com",
        "adnxs.com", "adsrvr.org", "criteo.com", "criteo.net", "taboola.com", "outbrain.com",
        "rubiconproject.com", "pubmatic.com", "openx.net", "casalemedia.com", "smartadserver.com",
        "advertising.com", "moatads.com", "scorecardresearch.com", "quantserve.com", "zedo.com",
        "adform.net", "advertising.amazon.com", "amazon-adsystem.com", "aaxads.com",
        "popads.net", "popcash.net", "propellerads.com", "exoclick.com", "juicyads.com",
        "mgid.com", "revcontent.com", "adskeeper.com", "adsterra.com", "hilltopads.net",
        "trafficjunky.net", "tsyndicate.com", "onclickads.net", "clickadu.com", "galaksion.com",
        // Analytics / Session Replay / Telemetry
        "hotjar.com", "clarity.ms", "mixpanel.com", "amplitude.com", "segment.io", "segment.com",
        "appsflyer.com", "adjust.com", "branch.io", "bugsnag.com", "fullstory.com", "logrocket.io",
        "mouseflow.com", "crazyegg.com", "luckyorange.com", "newrelic.com", "nr-data.net",
        "mc.yandex.ru", "an.yandex.ru", "analytics.tiktok.com", "ads-api.twitter.com",
        "connect.facebook.net", "pixel.facebook.com", "an.facebook.com", "tr.snapchat.com",
        // Common Regional / VN Ad Networks
        "admicro.vn", "vcmedia.vn", "adi.admicro.vn", "lg1.logging.admicro.vn",
        "eclick.vn", "ants.vn", "novanet.vn", "ambientplatform.vn", "adbro.me",
        "yomedia.vn", "innity.com", "innity.net", "geniee.jp", "gssprt.jp", "adtrue.com"
    };

    public void Initialize()
    {
        if (!File.Exists(PortablePaths.AdBlockFile))
        {
            var sb = new StringBuilder();
            sb.AppendLine("# LiteBrowser Ad & Tracker Blocklist (mỗi dòng 1 domain, bắt đầu bằng # là ghi chú)");
            sb.AppendLine("# Bạn có thể tự thêm domain vào đây hoặc bấm nút 'Cập nhật HaGeZi Light' trong Cài đặt.");
            foreach (var d in BuiltInDefaultDomains)
            {
                sb.AppendLine(d);
            }
            File.WriteAllText(PortablePaths.AdBlockFile, sb.ToString(), Encoding.UTF8);
        }

        ReloadFromFile();
    }

    public void ReloadFromFile()
    {
        var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in BuiltInDefaultDomains)
        {
            next.Add(d);
        }

        if (File.Exists(PortablePaths.AdBlockFile))
        {
            try
            {
                foreach (var rawLine in File.ReadLines(PortablePaths.AdBlockFile, Encoding.UTF8))
                {
                    var domain = ParseDomainLine(rawLine);
                    if (!string.IsNullOrEmpty(domain))
                        next.Add(domain);
                }
            }
            catch { }
        }

        _blockedDomains = next;
    }

    public bool ShouldBlock(string requestUri, string? pageUri)
    {
        if (string.IsNullOrWhiteSpace(requestUri)) return false;
        if (!Uri.TryCreate(requestUri, UriKind.Absolute, out var req)) return false;

        var host = req.Host;
        if (string.IsNullOrEmpty(host)) return false;

        // Do not block main first-party domain navigation assets if exact same root domain (except known pure ad subdomains)
        string? pageRoot = null;
        if (!string.IsNullOrWhiteSpace(pageUri) && Uri.TryCreate(pageUri, UriKind.Absolute, out var pg))
        {
            pageRoot = GetRegistrableApprox(pg.Host);
        }

        var set = _blockedDomains;
        var span = host.AsSpan();

        // Check full host and parent suffixes: a.b.doubleclick.net -> b.doubleclick.net -> doubleclick.net
        string current = host;
        while (true)
        {
            if (set.Contains(current))
            {
                // Avoid breaking first-party site if user accidentally blocked root of the site they explicitly visited
                if (pageRoot != null && current.Equals(pageRoot, StringComparison.OrdinalIgnoreCase))
                    return false;

                Interlocked.Increment(ref _totalBlockedCount);
                return true;
            }

            var dot = current.IndexOf('.');
            if (dot < 0 || dot >= current.Length - 1)
                break;

            var rest = current[(dot + 1)..];
            if (!rest.Contains('.'))
                break;

            current = rest;
        }

        // Fast path URL keyword pattern check for obvious ad tracking pixels
        var pathLower = req.AbsolutePath;
        if (pathLower.Contains("/pagead/", StringComparison.OrdinalIgnoreCase) ||
            pathLower.Contains("/adserver/", StringComparison.OrdinalIgnoreCase) ||
            pathLower.Contains("/doubleclick/", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref _totalBlockedCount);
            return true;
        }

        return false;
    }

    public async Task<(bool Success, int TotalRules, string Message)> UpdateFromHaGeZiLightAsync(CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LiteBrowser/1.0");
            var content = await http.GetStringAsync(HaGeZiLightUrl, ct);

            var merged = new HashSet<string>(BuiltInDefaultDomains, StringComparer.OrdinalIgnoreCase);

            // Preserve existing custom lines first
            if (File.Exists(PortablePaths.AdBlockFile))
            {
                foreach (var line in await File.ReadAllLinesAsync(PortablePaths.AdBlockFile, Encoding.UTF8, ct))
                {
                    var d = ParseDomainLine(line);
                    if (!string.IsNullOrEmpty(d)) merged.Add(d);
                }
            }

            using (var reader = new StringReader(content))
            {
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    var d = ParseDomainLine(line);
                    if (!string.IsNullOrEmpty(d)) merged.Add(d);
                }
            }

            var sb = new StringBuilder(merged.Count * 24);
            sb.AppendLine($"# LiteBrowser AdBlock - Cập nhật HaGeZi Light lúc {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"# Tổng số domain: {merged.Count}");
            foreach (var d in merged)
            {
                sb.AppendLine(d);
            }

            await File.WriteAllTextAsync(PortablePaths.AdBlockFile, sb.ToString(), Encoding.UTF8, ct);
            _blockedDomains = merged;

            return (true, merged.Count, $"Đã cập nhật thành công {merged.Count:N0} domain chặn quảng cáo/tracker!");
        }
        catch (Exception ex)
        {
            return (false, _blockedDomains.Count, $"Lỗi cập nhật danh sách: {ex.Message}");
        }
    }

    public void AddCustomDomain(string rawDomain)
    {
        var d = ParseDomainLine(rawDomain);
        if (string.IsNullOrEmpty(d)) return;

        File.AppendAllText(PortablePaths.AdBlockFile, Environment.NewLine + d, Encoding.UTF8);
        ReloadFromFile();
    }

    private static string ParseDomainLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return "";
        var s = line.Trim();
        if (s.StartsWith('#') || s.StartsWith('!') || s.StartsWith('[')) return "";

        // Hosts format: 0.0.0.0 domain.com or 127.0.0.1 domain.com
        if (s.StartsWith("0.0.0.0 ") || s.StartsWith("127.0.0.1 "))
        {
            var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2) s = parts[1].Trim();
        }

        // Adblock syntax: ||domain.com^
        if (s.StartsWith("||"))
        {
            s = s[2..];
            var caret = s.IndexOf('^');
            if (caret > 0) s = s[..caret];
        }

        var commentIdx = s.IndexOf('#');
        if (commentIdx >= 0) s = s[..commentIdx].Trim();

        if (s.StartsWith("*.")) s = s[2..];
        if (s.StartsWith('.')) s = s[1..];

        if (s.Contains('/') || s.Contains(' ') || !s.Contains('.') || s.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return "";

        return s.ToLowerInvariant();
    }

    private static string GetRegistrableApprox(string host)
    {
        var parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2) return host;
        // Handle .com.vn, .co.uk, .org.vn
        if (parts.Length >= 3 && parts[^1].Length == 2 && parts[^2].Length <= 3)
            return $"{parts[^3]}.{parts[^2]}.{parts[^1]}";
        return $"{parts[^2]}.{parts[^1]}";
    }
}
