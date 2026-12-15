using System;
using System.Collections.Generic;
using System.Text;
using System.Web;

namespace LiteBrowser.Services;

public static class UrlHelper
{
    private static readonly HashSet<string> TrackingParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "fbclid", "gclid", "dclid", "msclkid", "twclid", "igshid", "yclid",
        "utm_source", "utm_medium", "utm_campaign", "utm_term", "utm_content", "utm_id", "utm_name", "utm_reader",
        "mc_cid", "mc_eid", "_hsenc", "_hsmi", "mkt_tok", "vero_id",
        "oly_anon_id", "oly_enc_id", "rb_clickid", "s_kwcid", "spm", "scm",
        "_ga", "_gl", "ref_src", "ref_url"
    };

    public static string NormalizeInputToUrl(string rawInput, string searchEngine)
    {
        var input = (rawInput ?? "").Trim();
        if (string.IsNullOrEmpty(input))
            return "https://www.google.com";

        // DuckDuckGo !bangs shortcut support even when Google is default (e.g. !yt, !gh, !ddg, !w)
        if (input.StartsWith('!') && input.Contains(' '))
        {
            return $"https://duckduckgo.com/?q={Uri.EscapeDataString(input)}";
        }

        // Known schemes
        if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("edge://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return input;
        }

        // Windows local file path
        if (input.Length >= 3 && char.IsLetter(input[0]) && input[1] == ':' && (input[2] == '\\' || input[2] == '/'))
        {
            return new Uri(input).AbsoluteUri;
        }

        // Localhost or IP
        if (input.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("127.0.0.1") ||
            input.StartsWith("192.168.") ||
            input.StartsWith("10."))
        {
            return "http://" + input;
        }

        // Looks like a domain (no spaces, contains a dot with a 2+ char TLD)
        if (!input.Contains(' ') && input.Contains('.'))
        {
            var slashIdx = input.IndexOf('/');
            var hostPart = slashIdx >= 0 ? input[..slashIdx] : input;
            var lastDot = hostPart.LastIndexOf('.');
            if (lastDot > 0 && lastDot < hostPart.Length - 1)
            {
                var tld = hostPart[(lastDot + 1)..];
                var colonIdx = tld.IndexOf(':');
                if (colonIdx > 0) tld = tld[..colonIdx];
                if (tld.Length >= 2)
                {
                    return "https://" + input;
                }
            }
        }

        // Otherwise treat as search query
        var encoded = Uri.EscapeDataString(input);
        if (string.Equals(searchEngine, "DuckDuckGo", StringComparison.OrdinalIgnoreCase))
        {
            return $"https://duckduckgo.com/?q={encoded}";
        }

        return $"https://www.google.com/search?q={encoded}";
    }

    public static string CleanTrackingUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        if (string.IsNullOrEmpty(uri.Query) || uri.Query.Length <= 1) return url;

        try
        {
            var isYouTube = uri.Host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                            uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase);

            var queryParts = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            var kept = new List<string>(queryParts.Length);
            bool removedAny = false;

            foreach (var part in queryParts)
            {
                var eqIdx = part.IndexOf('=');
                var key = eqIdx >= 0 ? Uri.UnescapeDataString(part[..eqIdx]) : Uri.UnescapeDataString(part);

                if (TrackingParams.Contains(key) || (isYouTube && (key.Equals("si", StringComparison.OrdinalIgnoreCase) || key.Equals("pp", StringComparison.OrdinalIgnoreCase) || key.Equals("feature", StringComparison.OrdinalIgnoreCase))))
                {
                    removedAny = true;
                    continue;
                }
                kept.Add(part);
            }

            if (!removedAny) return url;

            var builder = new UriBuilder(uri)
            {
                Query = kept.Count > 0 ? string.Join("&", kept) : ""
            };

            // UriBuilder adds port 443/80 in ToString unless we use Uri.AbsoluteUri
            return builder.Uri.AbsoluteUri;
        }
        catch
        {
            return url;
        }
    }

    public static string ExtractDomain(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        }
        return "";
    }
}
