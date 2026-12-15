using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using QRCoder;

namespace LiteBrowser.Services;

public static class PageToolsService
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return c;
    }

    /// <summary>
    /// Fast lightweight text translation (Auto -> Vietnamese, or Vietnamese -> English if text is predominantly Vietnamese).
    /// </summary>
    public static async Task<(bool Success, string TranslatedText, string DirectionLabel)> TranslateTextAsync(string text, string targetLang = "vi")
    {
        if (string.IsNullOrWhiteSpace(text))
            return (false, "Chưa có văn bản nào được chọn.", "");

        var trimmed = text.Trim();
        if (trimmed.Length > 3500) trimmed = trimmed[..3500];

        try
        {
            var url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl={Uri.EscapeDataString(targetLang)}&dt=t&q={Uri.EscapeDataString(trimmed)}";
            var json = await Http.GetStringAsync(url);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var sb = new StringBuilder();
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 && root[0].ValueKind == JsonValueKind.Array)
            {
                foreach (var seg in root[0].EnumerateArray())
                {
                    if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg[0].ValueKind == JsonValueKind.String)
                    {
                        sb.Append(seg[0].GetString());
                    }
                }
            }

            string detectedLang = "auto";
            if (root.GetArrayLength() > 2 && root[2].ValueKind == JsonValueKind.String)
            {
                detectedLang = root[2].GetString() ?? "auto";
            }

            // If user selected Vietnamese text and target was 'vi', automatically translate vi -> en!
            if (targetLang == "vi" && detectedLang.Equals("vi", StringComparison.OrdinalIgnoreCase))
            {
                return await TranslateTextAsync(trimmed, "en");
            }

            var result = sb.ToString().Trim();
            return (true, result, $"{detectedLang.ToUpperInvariant()} → {targetLang.ToUpperInvariant()}");
        }
        catch (Exception ex)
        {
            return (false, $"Không thể kết nối dịch nhanh: {ex.Message}", "");
        }
    }

    /// <summary>
    /// Generates an offline, instant high-DPI BitmapImage QR code for any URL or text.
    /// </summary>
    public static BitmapImage GenerateQrCodeImage(string content)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(string.IsNullOrWhiteSpace(content) ? "https://www.google.com" : content, QRCodeGenerator.ECCLevel.Q);
        using var pngQr = new PngByteQRCode(data);
        byte[] pngBytes = pngQr.GetGraphic(12);

        using var ms = new MemoryStream(pngBytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// Captures either the visible viewport or the entire scrollable page (via Chromium DevTools Protocol),
    /// copies directly to Windows Clipboard AND saves PNG into Downloads directory.
    /// </summary>
    public static async Task<(bool Success, string SavedPath, string Message)> CaptureScreenshotAsync(
        WebView2? webView,
        string outputDirectory,
        bool fullPage)
    {
        if (webView?.CoreWebView2 == null)
            return (false, "", "Tab hiện tại chưa tải nội dung.");

        try
        {
            Directory.CreateDirectory(outputDirectory);
            var fileName = $"Screenshot_{(fullPage ? "Full" : "View")}_{DateTime.Now:yyyyMMdd_HHmmss}.png";
            var outPath = Path.Combine(outputDirectory, fileName);

            if (!fullPage)
            {
                await using (var fs = File.Create(outPath))
                {
                    await webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                }
            }
            else
            {
                // Full-page screenshot via Chromium DevTools Protocol Page.captureScreenshot
                var cdpParams = "{\"format\":\"png\",\"captureBeyondViewport\":true,\"fromSurface\":true}";
                var responseJson = await webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", cdpParams);
                using var doc = JsonDocument.Parse(responseJson);
                var base64 = doc.RootElement.GetProperty("data").GetString();
                if (string.IsNullOrEmpty(base64))
                    return (false, "", "Không lấy được dữ liệu ảnh toàn trang.");

                var bytes = Convert.FromBase64String(base64);
                await File.WriteAllBytesAsync(outPath, bytes);
            }

            // Copy to Windows Clipboard for instant Ctrl+V pasting!
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(outPath);
            bmp.EndInit();
            bmp.Freeze();
            Clipboard.SetImage(bmp);

            return (true, outPath, $"Đã chụp {(fullPage ? "toàn trang" : "màn hình")} → Copy vào Clipboard & lưu tại {fileName}");
        }
        catch (Exception ex)
        {
            return (false, "", $"Lỗi chụp ảnh trang: {ex.Message}");
        }
    }

    public static async Task<(bool Success, string SavedPath, string Message)> ExportToPdfAsync(WebView2? webView, string outputDirectory)
    {
        if (webView?.CoreWebView2 == null)
            return (false, "", "Tab hiện tại chưa tải nội dung.");

        const string initLazyJs = @"
(() => {
    window.__lbPrePdfScrollY = window.scrollY || 0;
    document.querySelectorAll('img').forEach(img => {
        const real = img.getAttribute('data-src') || img.getAttribute('data-original') || img.getAttribute('data-lazy-src') || img.getAttribute('data-actualsrc');
        if (real && (!img.src || img.src.startsWith('data:image/gif') || img.src.startsWith('data:image/svg'))) {
            img.src = real;
        }
        img.loading = 'eager';
        img.decoding = 'sync';
    });
    const totalH = Math.max(document.body?.scrollHeight || 0, document.documentElement?.scrollHeight || 0);
    const viewH = Math.max(600, window.innerHeight || 800);
    return JSON.stringify({ totalH, viewH });
})();";

        const string injectPrintFixJs = @"
(() => {
    window.scrollTo(0, 0);
    let style = document.getElementById('__lb_pdf_print_fix');
    if (!style) {
        style = document.createElement('style');
        style.id = '__lb_pdf_print_fix';
        style.textContent = `
            @media print {
                * { -webkit-print-color-adjust: exact !important; print-color-adjust: exact !important; }
                html, body { height: auto !important; max-height: none !important; overflow: visible !important; }
                header, nav, .sticky, [style*='position: fixed'], [style*='position:fixed'] { position: static !important; }
                img, svg, figure, pre, table, blockquote { max-width: 100% !important; break-inside: avoid !important; }
                h1, h2, h3, h4 { break-after: avoid !important; }
            }
        `;
        (document.head || document.documentElement).appendChild(style);
    }
})();";

        const string cleanupPdfJs = @"
(() => {
    document.getElementById('__lb_pdf_print_fix')?.remove();
    if (typeof window.__lbPrePdfScrollY === 'number') {
        window.scrollTo(0, window.__lbPrePdfScrollY);
    }
})();";

        try
        {
            Directory.CreateDirectory(outputDirectory);
            var rawTitle = webView.CoreWebView2.DocumentTitle ?? "WebPage";
            foreach (var c in Path.GetInvalidFileNameChars()) rawTitle = rawTitle.Replace(c, '_');
            rawTitle = rawTitle.Trim();
            if (string.IsNullOrEmpty(rawTitle)) rawTitle = "WebPage";
            if (rawTitle.Length > 60) rawTitle = rawTitle[..60];
            var fileName = $"{rawTitle}_{DateTime.Now:yyyyMMdd_HHmmss}.pdf";
            var outPath = Path.Combine(outputDirectory, fileName);

            // 1. Trigger lazy images & measure document height synchronously
            int totalH = 0, viewH = 800;
            try
            {
                var metricsRaw = await webView.CoreWebView2.ExecuteScriptAsync(initLazyJs);
                var metricsStr = JsonSerializer.Deserialize<string>(metricsRaw);
                if (!string.IsNullOrEmpty(metricsStr))
                {
                    using var mDoc = JsonDocument.Parse(metricsStr);
                    totalH = mDoc.RootElement.GetProperty("totalH").GetInt32();
                    viewH = Math.Max(600, mDoc.RootElement.GetProperty("viewH").GetInt32());
                }
            }
            catch { }

            // 2. Step-scroll page from C# so IntersectionObservers & lazy images load reliably
            int steps = Math.Min(14, (int)Math.Ceiling(totalH / (double)viewH));
            for (int i = 1; i <= steps; i++)
            {
                try { await webView.CoreWebView2.ExecuteScriptAsync($"window.scrollTo(0, {i * viewH});"); } catch { }
                await Task.Delay(75);
            }

            // 3. Re-promote any newly inserted lazy images & wait up to 1.8s for images to complete
            try { await webView.CoreWebView2.ExecuteScriptAsync(initLazyJs); } catch { }
            for (int wait = 0; wait < 9; wait++)
            {
                try
                {
                    var pendingRaw = await webView.CoreWebView2.ExecuteScriptAsync(
                        "Array.from(document.querySelectorAll('img')).filter(i => i.src && !i.complete).length");
                    if (int.TryParse(pendingRaw, out int pending) && pending == 0) break;
                }
                catch { break; }
                await Task.Delay(200);
            }

            // 4. Scroll back to top, apply @media print fixes, wait for repaint
            try { await webView.CoreWebView2.ExecuteScriptAsync(injectPrintFixJs); } catch { }
            await Task.Delay(180);

            var printSettings = webView.CoreWebView2.Environment.CreatePrintSettings();
            printSettings.ShouldPrintBackgrounds = true;
            printSettings.ShouldPrintHeaderAndFooter = false;
            printSettings.Orientation = CoreWebView2PrintOrientation.Portrait;
            printSettings.PageWidth = 8.27;   // A4 portrait width (inches)
            printSettings.PageHeight = 11.69; // A4 portrait height (inches)
            printSettings.MarginTop = 0.4;
            printSettings.MarginBottom = 0.4;
            printSettings.MarginLeft = 0.4;
            printSettings.MarginRight = 0.4;
            printSettings.ScaleFactor = 0.88;

            bool ok = await webView.CoreWebView2.PrintToPdfAsync(outPath, printSettings);
            return ok
                ? (true, outPath, $"Đã xuất PDF khổ A4 đầy đủ nội dung: {fileName}")
                : (false, "", "Không thể xuất trang này ra PDF.");
        }
        catch (Exception ex)
        {
            return (false, "", $"Lỗi xuất PDF: {ex.Message}");
        }
        finally
        {
            try { await webView.CoreWebView2.ExecuteScriptAsync(cleanupPdfJs); } catch { }
        }
    }
}
