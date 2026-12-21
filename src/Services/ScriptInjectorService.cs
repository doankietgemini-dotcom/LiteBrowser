using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using LiteBrowser.Helpers;
using LiteBrowser.Models;
using Microsoft.Web.WebView2.Wpf;

namespace LiteBrowser.Services;

public class ScriptInjectorService
{
    private const string ReadabilityCdnUrl = "https://unpkg.com/@mozilla/readability@0.5.0/Readability.js";
    private static readonly HttpClient SharedHttp = CreateHttpClient();
    private string? _cachedReadabilityJs;

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LiteBrowser/1.0");
        return client;
    }

    /// <summary>
    /// Base bridge script injected once per WebView:
    /// - Shift+Click on link -> posts 'peekUrl' to open quick Peek Preview modal without tab clutter
    /// - YouTube SPA navigation watcher -> posts 'ytVideo' for C# SponsorBlock & ReturnYouTubeDislike
    /// - Background tab autoplay blocker when requested
    /// </summary>
    public static string GetBootstrapBridgeScript() => @"
(() => {
    if (window.__liteBrowserBootstrapped) return;
    window.__liteBrowserBootstrapped = true;

    // 1. Shift + Click link => Peek Preview
    document.addEventListener('click', (e) => {
        if (!e.shiftKey || e.ctrlKey || e.altKey || e.metaKey || e.button !== 0) return;
        const a = e.target && e.target.closest ? e.target.closest('a[href]') : null;
        if (!a) return;
        const href = a.href;
        if (!href || href.startsWith('javascript:') || href.startsWith('#')) return;
        e.preventDefault();
        e.stopPropagation();
        window.chrome?.webview?.postMessage(JSON.stringify({ type: 'peekUrl', url: href }));
    }, true);

    // 2. YouTube video ID watcher & Smart Ad Fast-Skip (SPA-aware)
    if (location.hostname.includes('youtube.com')) {
        let lastVid = '';
        let adMutedByUs = false;
        let wasMutedBeforeAd = false;

        const checkYt = () => {
            try {
                const u = new URL(location.href);
                const vid = u.pathname === '/watch' ? (u.searchParams.get('v') || '') : '';
                if (vid && vid !== lastVid) {
                    lastVid = vid;
                    window.chrome?.webview?.postMessage(JSON.stringify({ type: 'ytVideo', videoId: vid }));
                }

                if (window.__lbAdBlockEnabled === false) return;

                const player = document.getElementById('movie_player');
                const video = document.querySelector('video.html5-main-video') || document.querySelector('video');
                const isAd = player && (player.classList.contains('ad-showing') || player.classList.contains('ad-interrupting'));

                if (isAd && video) {
                    if (!adMutedByUs) {
                        wasMutedBeforeAd = video.muted;
                        adMutedByUs = true;
                    }
                    video.muted = true;
                    if (video.playbackRate < 15) video.playbackRate = 16.0;
                    if (isFinite(video.duration) && video.duration > 0.3 && video.currentTime < video.duration - 0.15) {
                        video.currentTime = video.duration - 0.05;
                    }
                    const skipBtn = document.querySelector('.ytp-skip-ad-button, .ytp-ad-skip-button, .ytp-ad-skip-button-modern, button[id^=""skip-button""]');
                    if (skipBtn) skipBtn.click();
                } else if (adMutedByUs && video) {
                    adMutedByUs = false;
                    video.muted = wasMutedBeforeAd;
                    video.playbackRate = window.__lbUserVideoSpeed || 1.0;
                }
            } catch {}
        };
        window.addEventListener('yt-navigate-finish', checkYt);
        setInterval(checkYt, 350);
        setTimeout(checkYt, 500);
    }

    // 3. Smart Login Credential Capture (works on standard forms, 2-step logins & React/Vue/SPA pages)
    let lastCapturedPass = '';
    let lastCapturedUser = '';
    let lastHintedUser = '';
    let lastEmittedPair = '';

    const findBestUsername = (passEl) => {
        const scope = (passEl && passEl.form) || document;
        const inputs = Array.from(scope.querySelectorAll('input')).filter(el => {
            if (!el || el === passEl || el.disabled || el.offsetParent === null) return false;
            const t = (el.type || 'text').toLowerCase();
            return t === 'email' || t === 'text' || t === 'tel' || t === 'username';
        });
        // Prefer input directly preceding password field, or matching email/user name/autocomplete hints
        const hintMatch = inputs.find(el => {
            const sig = ((el.name || '') + ' ' + (el.id || '') + ' ' + (el.autocomplete || '') + ' ' + (el.placeholder || '') + ' ' + (el.getAttribute('aria-label') || '')).toLowerCase();
            return (el.value || '').trim().length > 0 && /(user|email|mail|login|phone|account|ident|sdt|sđt|tài khoản|tai khoan|điện thoại|dien thoai)/i.test(sig);
        });
        if (hintMatch) return hintMatch.value.trim();

        const filled = inputs.filter(el => (el.value || '').trim().length > 0);
        if (filled.length > 0) return filled[filled.length - 1].value.trim();
        return lastCapturedUser;
    };

    const emitUserHint = (usr) => {
        try {
            const cleaned = (usr || '').trim();
            if (cleaned.length < 3 || cleaned.length > 180 || cleaned === lastHintedUser) return;
            lastHintedUser = cleaned;
            window.chrome?.webview?.postMessage(JSON.stringify({
                type: 'loginUserHint',
                url: location.href,
                username: cleaned
            }));
        } catch {}
    };

    const emitCredentialIfReady = (passEl) => {
        try {
            const pw = passEl ? (passEl.value || '') : lastCapturedPass;
            if (!pw || pw.length < 2) return;
            const usr = findBestUsername(passEl) || lastCapturedUser || '';
            const pairKey = location.hostname + '|' + usr + '|' + pw;
            if (pairKey === lastEmittedPair) return;
            lastEmittedPair = pairKey;
            window.chrome?.webview?.postMessage(JSON.stringify({
                type: 'savePasswordPrompt',
                url: location.href,
                username: usr,
                password: pw
            }));
            lastCapturedPass = '';
        } catch {}
    };

    document.addEventListener('input', (e) => {
        const el = e.target;
        if (!el || el.tagName !== 'INPUT') return;
        const t = (el.type || '').toLowerCase();
        if (t === 'password' && el.value) {
            lastCapturedPass = el.value;
            const u = findBestUsername(el);
            if (u) {
                lastCapturedUser = u;
                emitUserHint(u);
            }
        } else if ((t === 'email' || t === 'text' || t === 'tel' || t === 'username') && el.value && el.value.trim().length >= 3) {
            const sig = ((el.name || '') + ' ' + (el.id || '') + ' ' + (el.autocomplete || '') + ' ' + (el.placeholder || '') + ' ' + (el.getAttribute('aria-label') || '')).toLowerCase();
            if (!/(search|tim.?kiem|tìm.?kiếm|query|filter|otp|captcha)/i.test(sig) &&
                (/(user|email|mail|login|phone|account|ident|sdt|sđt|tài khoản|tai khoan|điện thoại|dien thoai)/i.test(sig) || document.querySelector('input[type=""password""]'))) {
                lastCapturedUser = el.value.trim();
            }
        }
    }, true);

    document.addEventListener('change', (e) => {
        const el = e.target;
        if (!el || el.tagName !== 'INPUT') return;
        const t = (el.type || '').toLowerCase();
        if ((t === 'email' || t === 'text' || t === 'tel' || t === 'username') && el.value && el.value.trim().length >= 3) {
            const sig = ((el.name || '') + ' ' + (el.id || '') + ' ' + (el.autocomplete || '') + ' ' + (el.placeholder || '')).toLowerCase();
            if (!/(search|tim.?kiem|tìm.?kiếm|query|filter|otp|captcha)/i.test(sig) &&
                (/(user|email|mail|login|phone|account|ident|sdt|sđt|tài khoản|tai khoan|điện thoại|dien thoai)/i.test(sig) || document.querySelector('input[type=""password""]'))) {
                lastCapturedUser = el.value.trim();
                emitUserHint(lastCapturedUser);
            }
        }
    }, true);

    document.addEventListener('submit', (e) => {
        const form = e.target;
        const pw = form && form.querySelector ? form.querySelector('input[type=""password""]') : null;
        if (pw && pw.value) {
            emitCredentialIfReady(pw);
        } else if (lastCapturedUser) {
            emitUserHint(lastCapturedUser);
        }
    }, true);

    document.addEventListener('keydown', (e) => {
        if (e.key === 'Enter' && e.target && e.target.tagName === 'INPUT') {
            const t = (e.target.type || '').toLowerCase();
            if (t === 'password') {
                emitCredentialIfReady(e.target);
            } else if (lastCapturedUser) {
                emitUserHint(lastCapturedUser);
            }
        }
    }, true);

    document.addEventListener('click', (e) => {
        const btn = e.target && e.target.closest ? e.target.closest('button, input[type=""submit""], [role=""button""], a') : null;
        if (!btn) return;
        const pw = document.querySelector('input[type=""password""]');
        if ((pw && pw.value) || lastCapturedPass) {
            const label = ((btn.innerText || btn.value || btn.getAttribute('aria-label') || '') + ' ' + (btn.type || '')).toLowerCase();
            const sameForm = pw && pw.form && btn.closest('form') === pw.form;
            if (btn.type === 'submit' || sameForm || /(log ?in|sign ?in|đăng nhập|dang nhap|tiếp|next|continue|submit|xác nhận|xac nhan|enter|vào)/i.test(label)) {
                emitCredentialIfReady(pw);
            }
        } else if (lastCapturedUser) {
            const label = ((btn.innerText || btn.value || btn.getAttribute('aria-label') || '') + ' ' + (btn.type || '')).toLowerCase();
            if (btn.type === 'submit' || /(tiếp|next|continue|log ?in|sign ?in|đăng nhập|dang nhap)/i.test(label)) {
                emitUserHint(lastCapturedUser);
            }
        }
    }, true);

    window.addEventListener('pagehide', () => {
        if (lastCapturedPass) emitCredentialIfReady(null);
        else if (lastCapturedUser) emitUserHint(lastCapturedUser);
    });

    // 4. Floating Selection Mini-Toolbar (Highlight text => Translate / Search / Copy right at cursor!)
    let selHost = null;
    const hideSelBar = () => {
        if (selHost) { selHost.remove(); selHost = null; }
    };

    const showSelBar = (text, rect) => {
        hideSelBar();
        if (!text || text.length < 2 || text.length > 1500) return;

        selHost = document.createElement('div');
        selHost.id = '__lb_sel_host';
        const top = Math.max(8, rect.top - 42);
        const left = Math.min(Math.max(8, rect.left + rect.width / 2 - 110), Math.max(8, window.innerWidth - 236));
        selHost.style.cssText = `position:fixed!important;top:${top}px!important;left:${left}px!important;z-index:2147483645!important;pointer-events:auto!important;`;

        const shadow = selHost.attachShadow({ mode: 'open' });
        shadow.innerHTML = `
            <style>
                .bar {
                    display:flex; align-items:center; gap:3px; padding:4px 5px;
                    background:rgba(15, 23, 42, 0.94); border:1px solid rgba(99, 102, 241, 0.55);
                    border-radius:9px; box-shadow:0 8px 24px rgba(0,0,0,0.32);
                    font-family:'Segoe UI',system-ui,sans-serif; backdrop-filter:blur(10px);
                }
                button {
                    background:transparent; color:#F8FAFC; border:none; border-radius:6px;
                    padding:4px 8px; font-size:12px; font-weight:600; cursor:pointer;
                    display:flex; align-items:center; gap:4px; white-space:nowrap;
                }
                button:hover { background:rgba(99, 102, 241, 0.35); }
                .sep { width:1px; height:14px; background:rgba(255,255,255,0.16); }
            </style>
            <div class=""bar"">
                <button id=""btn-tr"">🌐 Dịch</button>
                <div class=""sep""></div>
                <button id=""btn-sr"">🔍 Tìm</button>
                <div class=""sep""></div>
                <button id=""btn-cp"">📋 Copy</button>
            </div>
        `;

        shadow.getElementById('btn-tr').addEventListener('mousedown', (ev) => {
            ev.preventDefault(); ev.stopPropagation();
            hideSelBar();
            window.chrome?.webview?.postMessage(JSON.stringify({ type: 'quickTranslateText', text }));
        });
        shadow.getElementById('btn-sr').addEventListener('mousedown', (ev) => {
            ev.preventDefault(); ev.stopPropagation();
            hideSelBar();
            window.chrome?.webview?.postMessage(JSON.stringify({ type: 'quickSearchText', text }));
        });
        shadow.getElementById('btn-cp').addEventListener('mousedown', (ev) => {
            ev.preventDefault(); ev.stopPropagation();
            try { navigator.clipboard.writeText(text); } catch { try { document.execCommand('copy'); } catch {} }
            hideSelBar();
        });

        document.documentElement.appendChild(selHost);
    };

    document.addEventListener('mouseup', (e) => {
        if (selHost && e.target === selHost) return;
        const tag = e.target && e.target.tagName ? e.target.tagName.toUpperCase() : '';
        if (tag === 'INPUT' || tag === 'TEXTAREA' || (e.target && e.target.isContentEditable)) {
            hideSelBar();
            return;
        }
        setTimeout(() => {
            try {
                const sel = window.getSelection();
                const txt = sel ? sel.toString().trim() : '';
                if (!txt || txt.length < 2 || sel.rangeCount === 0) { hideSelBar(); return; }
                const rect = sel.getRangeAt(0).getBoundingClientRect();
                if (rect.width < 4 && rect.height < 4) { hideSelBar(); return; }
                showSelBar(txt, rect);
            } catch { hideSelBar(); }
        }, 40);
    }, true);

    document.addEventListener('mousedown', (e) => {
        if (selHost && e.target !== selHost) hideSelBar();
    }, true);
    document.addEventListener('scroll', hideSelBar, true);
    document.addEventListener('keydown', (e) => { if (e.key === 'Escape') hideSelBar(); }, true);

    // 5. Anti-Popup & Anti-Clickjacking Shield (Anti-AdBlock-safe: never removes DOM / never uses display:none)
    const isAuthOrSameHost = (rawUrl) => {
        if (!rawUrl || rawUrl === 'about:blank') return false;
        try {
            const u = new URL(rawUrl, location.href);
            if (u.hostname === location.hostname) return true;
            const curParts = location.hostname.split('.').slice(-2).join('.');
            const dstParts = u.hostname.split('.').slice(-2).join('.');
            if (curParts === dstParts) return true;
            if (/(accounts\.google|login\.microsoftonline|appleid\.apple|oauth|auth0|paypal\.com|vnpayment|momo\.vn)/i.test(u.href)) return true;
            return false;
        } catch { return false; }
    };

    const origOpen = window.open;
    window.open = function(url, target, features) {
        if (window.__lbPopupShieldActive === true && !isAuthOrSameHost(url)) {
            try {
                const abs = url ? new URL(url, location.href).href : '';
                if (abs) {
                    window.chrome?.webview?.postMessage(JSON.stringify({ type: 'popupBlocked', url: abs }));
                }
            } catch {}
            // Return harmless dummy proxy so Anti-AdBlock scripts think popup succeeded!
            return { closed: false, focus: () => {}, blur: () => {}, close: () => {}, location: {}, document: { write: () => {}, close: () => {} } };
        }
        return origOpen.apply(this, arguments);
    };

    // Neutralize invisible transparent clickjacking overlays covering video players or screen
    const neutralizeIfClickjack = (el) => {
        if (!el || el === document.body || el === document.documentElement) return false;
        if (el.tagName === 'VIDEO' || el.tagName === 'IFRAME' || el.closest?.('#__lb_sel_host')) return false;
        try {
            const st = getComputedStyle(el);
            if (st.position !== 'fixed' && st.position !== 'absolute') return false;
            const z = parseInt(st.zIndex, 10);
            const r = el.getBoundingClientRect();
            const coversBigArea = (r.width >= window.innerWidth * 0.35 && r.height >= window.innerHeight * 0.35) ||
                                  (r.width >= 300 && r.height >= 200 && z >= 999);
            if (!coversBigArea) return false;

            const isTransparent = parseFloat(st.opacity) <= 0.05 ||
                (st.backgroundColor === 'rgba(0, 0, 0, 0)' && st.backgroundImage === 'none' && (el.innerText || '').trim().length === 0 && !el.querySelector('video, img, input, button'));
            if (!isTransparent) return false;

            // Only disable pointer-events (keep height & display intact so Anti-AdBlock doesn't trigger!)
            el.style.pointerEvents = 'none';
            return true;
        } catch { return false; }
    };

    document.addEventListener('pointerdown', (e) => {
        if (window.__lbPopupShieldActive !== true) return;
        let cur = e.target;
        for (let i = 0; i < 4 && cur; i++) {
            if (neutralizeIfClickjack(cur)) {
                e.preventDefault();
                e.stopPropagation();
                window.chrome?.webview?.postMessage(JSON.stringify({ type: 'clickjackBlocked' }));
                return;
            }
            cur = cur.parentElement;
        }
    }, true);
})();";

    public static readonly HashSet<string> SafePopupHubDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "google.com", "duckduckgo.com", "bing.com", "github.com", "chatgpt.com", "claude.ai",
        "facebook.com", "messenger.com", "youtube.com", "wikipedia.org", "reddit.com",
        "stackoverflow.com", "notion.so", "discord.com", "zalo.me", "shopee.vn", "lazada.vn",
        "tiki.vn", "vnexpress.net", "dantri.com.vn", "tuoitre.vn"
    };

    public static bool IsSafePopupHub(string? domain)
    {
        if (string.IsNullOrEmpty(domain)) return false;
        foreach (var safe in SafePopupHubDomains)
        {
            if (domain.Equals(safe, StringComparison.OrdinalIgnoreCase) ||
                domain.EndsWith("." + safe, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public async Task ApplyPageEnhancementsAsync(
        WebView2 webView,
        AppSettings settings,
        IReadOnlyList<UserScriptRule> userScripts,
        double tabVideoSpeed,
        bool isBackgroundTab,
        int tabVolumeBoostPercent = 100)
    {
        if (webView.CoreWebView2 == null) return;
        var url = webView.Source?.AbsoluteUri ?? webView.CoreWebView2.Source ?? "";
        var domain = UrlHelper.ExtractDomain(url);
        if (string.IsNullOrEmpty(domain)) return;

        // 0. Sync Strict Popup & Anti-Clickjacking Shield state for this site
        bool shieldActive = settings.PopupBlockerEnabled
                            && !settings.PopupAllowedDomains.Contains(domain)
                            && !IsSafePopupHub(domain);
        try
        {
            await webView.CoreWebView2.ExecuteScriptAsync($"window.__lbPopupShieldActive = {(shieldActive ? "true" : "false")};");
        }
        catch { }

        // 1. Force Dark Web (per-domain override aware)
        bool shouldDark = ShouldApplyForceDark(domain, settings);
        await SetForceDarkOnPageAsync(webView, shouldDark);

        // 2. YouTube Shorts visibility & Ad-Element CSS hiding
        if (domain.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
        {
            await ApplyYouTubeShortsFilterAsync(webView, settings.HideYouTubeShorts);
            await ApplyYouTubeAdHidingAsync(webView, settings.AdBlockEnabled);
        }

        // 3. Background tab autoplay prevention
        if (isBackgroundTab && settings.BlockBackgroundAutoplay)
        {
            const string pauseBgMedia = @"document.querySelectorAll('video, audio').forEach(m => { if (!m.paused) m.pause(); });";
            try { await webView.CoreWebView2.ExecuteScriptAsync(pauseBgMedia); } catch { }
        }

        // 4. Re-apply custom video speed & volume boost if customized
        if (Math.Abs(tabVideoSpeed - 1.0) > 0.01)
        {
            await SetVideoSpeedAsync(webView, tabVideoSpeed, showToast: false);
        }
        if (tabVolumeBoostPercent != 100)
        {
            await SetVolumeBoostAsync(webView, tabVolumeBoostPercent, showToast: false);
        }

        // 5. Custom User CSS / JS rules matching domain
        foreach (var rule in userScripts)
        {
            if (!rule.IsEnabled) continue;
            if (!MatchesDomainPattern(domain, rule.DomainPattern)) continue;

            if (!string.IsNullOrWhiteSpace(rule.Css))
            {
                var cssJson = JsonSerializer.Serialize(rule.Css);
                var ruleIdJson = JsonSerializer.Serialize("lb-us-" + rule.Id);
                var injectCss = $@"
(() => {{
    let el = document.getElementById({ruleIdJson});
    if (!el) {{
        el = document.createElement('style');
        el.id = {ruleIdJson};
        (document.head || document.documentElement).appendChild(el);
    }}
    el.textContent = {cssJson};
}})();";
                try { await webView.CoreWebView2.ExecuteScriptAsync(injectCss); } catch { }
            }

            if (!string.IsNullOrWhiteSpace(rule.Js))
            {
                try { await webView.CoreWebView2.ExecuteScriptAsync(rule.Js); } catch { }
            }
        }
    }

    public bool ShouldApplyForceDark(string domain, AppSettings settings)
    {
        if (string.IsNullOrEmpty(domain)) return false;
        if (settings.DisabledDarkDomains.Contains(domain)) return false;
        if (settings.ForceDarkDomains.Contains(domain)) return true;
        return settings.GlobalForceDarkWeb;
    }

    public async Task SetForceDarkOnPageAsync(WebView2 webView, bool enable)
    {
        if (webView.CoreWebView2 == null) return;

        string js = enable
            ? @"
(() => {
    const id = '__lb_force_dark';
    if (document.getElementById(id)) return true;
    // Detect if page already uses a dark background natively
    const bg = getComputedStyle(document.body || document.documentElement).backgroundColor;
    const m = bg && bg.match(/\d+/g);
    if (m && m.length >= 3) {
        const r = +m[0], g = +m[1], b = +m[2], a = m.length >= 4 ? +m[3] : 1;
        if (a > 0.2 && (0.299*r + 0.587*g + 0.114*b) < 75) return false;
    }
    const s = document.createElement('style');
    s.id = id;
    s.textContent = `
        html { filter: invert(0.91) hue-rotate(180deg) !important; background-color: #121212 !important; color-scheme: dark !important; }
        img, video, picture, canvas, svg, iframe, embed, object, [style*='background-image'] {
            filter: invert(1) hue-rotate(180deg) !important;
        }
    `;
    (document.head || document.documentElement).appendChild(s);
    return true;
})();"
            : @"
(() => {
    const el = document.getElementById('__lb_force_dark');
    if (el) el.remove();
    return false;
})();";

        try { await webView.CoreWebView2.ExecuteScriptAsync(js); } catch { }
    }

    public async Task ApplyYouTubeAdHidingAsync(WebView2 webView, bool adBlockEnabled)
    {
        if (webView.CoreWebView2 == null) return;
        string js = adBlockEnabled
            ? @"
(() => {
    window.__lbAdBlockEnabled = true;
    let s = document.getElementById('__lb_yt_ad_css');
    if (!s) {
        s = document.createElement('style');
        s.id = '__lb_yt_ad_css';
        s.textContent = `
            #player-ads,
            ytd-companion-slot-renderer,
            ytd-action-companion-ad-renderer,
            ytd-ad-slot-renderer,
            ytd-in-feed-ad-layout-renderer,
            ytd-banner-promo-renderer,
            #masthead-ad,
            ytd-promoted-sparkles-web-renderer,
            ytd-display-ad-renderer,
            .ytp-ad-overlay-container,
            .ytp-ad-image-overlay,
            .ytp-ad-text-overlay { display: none !important; }
        `;
        (document.head || document.documentElement).appendChild(s);
    }
})();"
            : @"(() => { window.__lbAdBlockEnabled = false; document.getElementById('__lb_yt_ad_css')?.remove(); })();";

        try { await webView.CoreWebView2.ExecuteScriptAsync(js); } catch { }
    }

    public async Task ApplyYouTubeShortsFilterAsync(WebView2 webView, bool hideShorts)
    {
        if (webView.CoreWebView2 == null) return;
        string js = hideShorts
            ? @"
(() => {
    let s = document.getElementById('__lb_hide_shorts');
    if (!s) {
        s = document.createElement('style');
        s.id = '__lb_hide_shorts';
        s.textContent = `
            ytd-rich-shelf-renderer[is-shorts],
            ytd-reel-shelf-renderer,
            ytd-guide-entry-renderer a[title='Shorts'],
            ytd-mini-guide-entry-renderer[aria-label='Shorts'],
            ytm-shorts-lockup-view-model-v2,
            ytm-shorts-lockup-view-model { display: none !important; }
        `;
        (document.head || document.documentElement).appendChild(s);
    }
})();"
            : @"(() => { document.getElementById('__lb_hide_shorts')?.remove(); })();";

        try { await webView.CoreWebView2.ExecuteScriptAsync(js); } catch { }
    }

    public async Task HandleYouTubeEnhancementsAsync(WebView2 webView, string videoId, AppSettings settings)
    {
        if (webView.CoreWebView2 == null || string.IsNullOrWhiteSpace(videoId)) return;

        // 1. SponsorBlock segments via official public API (fetched from C# to bypass page CSP)
        if (settings.SponsorBlockEnabled)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var categories = Uri.EscapeDataString("[\"sponsor\",\"selfpromo\",\"interaction\"]");
                    var apiUrl = $"https://sponsor.ajayyy.com/api/skipSegments?videoID={Uri.EscapeDataString(videoId)}&categories={categories}";
                    using var resp = await SharedHttp.GetAsync(apiUrl);
                    if (!resp.IsSuccessStatusCode) return;

                    var json = await resp.Content.ReadAsStringAsync();
                    await webView.Dispatcher.InvokeAsync(async () =>
                    {
                        if (webView.CoreWebView2 == null) return;
                        var inject = $@"
(() => {{
    const segments = {json};
    window.__lbSponsorSegments = Array.isArray(segments) ? segments.map(s => s.segment).filter(Boolean) : [];
    if (window.__lbSponsorTimer) clearInterval(window.__lbSponsorTimer);
    window.__lbSponsorTimer = setInterval(() => {{
        const v = document.querySelector('video');
        if (!v || !window.__lbSponsorSegments) return;
        for (const [start, end] of window.__lbSponsorSegments) {{
            if (v.currentTime >= start && v.currentTime < end - 0.4) {{
                v.currentTime = end;
                const toast = document.createElement('div');
                toast.textContent = '⏭ SponsorBlock: Đã bỏ qua đoạn quảng cáo tài trợ';
                toast.style.cssText = 'position:fixed;bottom:72px;right:24px;z-index:999999;background:rgba(16,185,129,0.92);color:#fff;padding:8px 14px;border-radius:8px;font:600 13px Segoe UI,sans-serif;box-shadow:0 4px 16px rgba(0,0,0,0.4);pointer-events:none;';
                document.body.appendChild(toast);
                setTimeout(() => toast.remove(), 2400);
                break;
            }}
        }}
    }}, 800);
}})();";
                        try { await webView.CoreWebView2.ExecuteScriptAsync(inject); } catch { }
                    });
                }
                catch { }
            });
        }

        // 2. Return YouTube Dislike via official public API
        if (settings.ReturnYouTubeDislikeEnabled)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var apiUrl = $"https://returnyoutubedislikeapi.com/votes?videoId={Uri.EscapeDataString(videoId)}";
                    using var resp = await SharedHttp.GetAsync(apiUrl);
                    if (!resp.IsSuccessStatusCode) return;

                    var raw = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(raw);
                    if (!doc.RootElement.TryGetProperty("dislikes", out var dProp)) return;
                    long dislikes = dProp.GetInt64();
                    string formatted = FormatCompactCount(dislikes);
                    var labelJson = JsonSerializer.Serialize(formatted);

                    await webView.Dispatcher.InvokeAsync(async () =>
                    {
                        if (webView.CoreWebView2 == null) return;
                        var inject = $@"
(() => {{
    let tries = 0;
    const applyDislike = () => {{
        const btn = document.querySelector('dislike-view-model button, #segmented-dislike-button button');
        if (!btn) {{
            if (++tries < 12) setTimeout(applyDislike, 600);
            return;
        }}
        let badge = btn.querySelector('.__lb_ryd');
        if (!badge) {{
            badge = document.createElement('span');
            badge.className = '__lb_ryd';
            badge.style.cssText = 'margin-left:6px;font-size:13px;font-weight:500;';
            btn.appendChild(badge);
        }}
        badge.textContent = {labelJson};
    }};
    applyDislike();
}})();";
                        try { await webView.CoreWebView2.ExecuteScriptAsync(inject); } catch { }
                    });
                }
                catch { }
            });
        }
    }

    public async Task SetVideoSpeedAsync(WebView2 webView, double speed, bool showToast = true)
    {
        if (webView.CoreWebView2 == null) return;
        string speedStr = speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        string toastJs = showToast
            ? $@"
    const t = document.createElement('div');
    t.textContent = '⚡ Tốc độ Video: {speedStr}x';
    t.style.cssText = 'position:fixed;top:24px;right:24px;z-index:2147483647;background:rgba(15,23,42,0.92);color:#38BDF8;border:1px solid rgba(56,189,248,0.4);padding:8px 14px;border-radius:8px;font:600 13px Segoe UI,sans-serif;pointer-events:none;';
    document.body?.appendChild(t);
    setTimeout(() => t.remove(), 1400);"
            : "";

        string js = $@"
(() => {{
    window.__lbUserVideoSpeed = {speedStr};
    const vids = document.querySelectorAll('video, audio');
    vids.forEach(v => {{ v.playbackRate = {speedStr}; }});
    {toastJs}
    return vids.length;
}})();";
        try { await webView.CoreWebView2.ExecuteScriptAsync(js); } catch { }
    }

    /// <summary>
    /// Boosts or lowers web audio/video volume (50% - 300%) using Web Audio API GainNode + DynamicsCompressor soft-limiter
    /// to amplify quiet media clearly without harsh digital clipping.
    /// </summary>
    public async Task<int> SetVolumeBoostAsync(WebView2 webView, int percent, bool showToast = true)
    {
        if (webView.CoreWebView2 == null) return 0;
        percent = Math.Clamp(percent, 50, 300);
        string gainStr = (percent / 100.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

        string toastJs = showToast
            ? $@"
    const oldT = document.getElementById('__lb_vol_toast');
    if (oldT) oldT.remove();
    const t = document.createElement('div');
    t.id = '__lb_vol_toast';
    t.textContent = '🔊 Âm lượng Web: {percent}%';
    t.style.cssText = 'position:fixed;top:24px;right:24px;z-index:2147483647;background:rgba(15,23,42,0.92);color:#34D399;border:1px solid rgba(52,211,153,0.45);padding:8px 14px;border-radius:8px;font:600 13px Segoe UI,sans-serif;pointer-events:none;box-shadow:0 6px 20px rgba(0,0,0,0.35);';
    document.body?.appendChild(t);
    setTimeout(() => t.remove(), 1600);"
            : "";

        string js = $@"
(() => {{
    const targetGain = {gainStr};
    window.__lbVolumeGain = targetGain;

    // If resetting to 100% and Web Audio graph wasn't created yet, leave native audio untouched
    if (Math.abs(targetGain - 1.0) < 0.01 && !window.__lbAudioCtx) {{
        {toastJs}
        return document.querySelectorAll('video, audio').length;
    }}

    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    if (!AudioCtx) return 0;

    if (!window.__lbAudioCtx) {{
        const ctx = new AudioCtx();
        const gainNode = ctx.createGain();
        const limiter = ctx.createDynamicsCompressor();
        limiter.threshold.value = -3;
        limiter.knee.value = 12;
        limiter.ratio.value = 12;
        limiter.attack.value = 0.003;
        limiter.release.value = 0.15;

        gainNode.connect(limiter);
        limiter.connect(ctx.destination);

        window.__lbAudioCtx = ctx;
        window.__lbGainNode = gainNode;
    }}

    const ctx = window.__lbAudioCtx;
    const gainNode = window.__lbGainNode;
    if (ctx.state === 'suspended') {{
        try {{ ctx.resume(); }} catch {{}}
    }}
    gainNode.gain.setTargetAtTime(targetGain, ctx.currentTime, 0.02);

    const hookMedia = () => {{
        let count = 0;
        document.querySelectorAll('video, audio').forEach(el => {{
            count++;
            if (el.__lbBoostHooked) return;
            try {{
                const src = ctx.createMediaElementSource(el);
                src.connect(gainNode);
                el.__lbBoostHooked = true;
            }} catch {{}}
        }});
        return count;
    }};

    const hooked = hookMedia();

    if (!window.__lbVolObserver) {{
        window.__lbVolObserver = new MutationObserver(() => {{
            if (window.__lbVolumeGain && Math.abs(window.__lbVolumeGain - 1.0) > 0.01) {{
                hookMedia();
            }}
        }});
        if (document.documentElement) {{
            window.__lbVolObserver.observe(document.documentElement, {{ childList: true, subtree: true }});
        }}
    }}

    {toastJs}
    return hooked;
}})();";

        try
        {
            var raw = await webView.CoreWebView2.ExecuteScriptAsync(js);
            return int.TryParse(raw, out int n) ? n : 0;
        }
        catch
        {
            return 0;
        }
    }

    public async Task<string> TogglePictureInPictureAsync(WebView2 webView)
    {
        if (webView.CoreWebView2 == null) return "Chưa có trang web hoạt động.";
        const string js = @"
(async () => {
    try {
        if (document.pictureInPictureElement) {
            await document.exitPictureInPicture();
            return 'exited';
        }
        const vids = Array.from(document.querySelectorAll('video'));
        const target = vids.find(v => !v.paused && v.readyState >= 2) || vids[0];
        if (!target) return 'no-video';
        target.removeAttribute('disablePictureInPicture');
        await target.requestPictureInPicture();
        return 'entered';
    } catch (e) {
        return 'error:' + e.message;
    }
})();";
        try
        {
            var res = await webView.CoreWebView2.ExecuteScriptAsync(js);
            if (res.Contains("no-video")) return "Không tìm thấy video nào trên trang hiện tại.";
            if (res.Contains("entered")) return "Đã bật cửa sổ Video nổi (Picture-in-Picture)!";
            if (res.Contains("exited")) return "Đã thoát chế độ Video nổi.";
            return "Trình phát trên trang này chặn hoặc chưa sẵn sàng PiP.";
        }
        catch
        {
            return "Không thể bật Picture-in-Picture trên trang này.";
        }
    }

    public async Task<bool> ToggleReaderModeAsync(WebView2 webView, bool defaultDarkTheme = false)
    {
        if (webView.CoreWebView2 == null) return false;

        // 1. Check if reader iframe is already open -> close cleanly and restore Force Dark if it was paused
        var checkRaw = await webView.CoreWebView2.ExecuteScriptAsync(@"
(() => {
    const frame = document.getElementById('__lb_reader_iframe');
    if (frame) {
        frame.remove();
        document.documentElement.style.overflow = '';
        if (window.__lbPausedForceDark) {
            window.__lbPausedForceDark.disabled = false;
            window.__lbPausedForceDark = null;
        }
        return 'closed';
    }
    return 'open';
})();");
        if (checkRaw.Contains("closed")) return false;

        // 2. Load Mozilla Readability.js cleanly into window.__LB_Readability (isolated from host webpack/AMD)
        var readabilityJs = await EnsureReadabilityJsAsync();
        if (!string.IsNullOrEmpty(readabilityJs))
        {
            try
            {
                var safeWrapped = $@"
(() => {{
    if (typeof window.__LB_Readability === 'function') return;
    try {{
        const exports = {{}};
        const module = {{ exports }};
        {readabilityJs}
        window.__LB_Readability = (typeof Readability === 'function' ? Readability : (module.exports?.Readability || module.exports));
    }} catch {{}}
}})();";
                await webView.CoreWebView2.ExecuteScriptAsync(safeWrapped);
            }
            catch { }
        }

        string initialTheme = defaultDarkTheme ? "dark" : "light";

        string readerOverlayJs = $@"
(() => {{
    const initialTheme = '{initialTheme}';

    // Helper: resolve relative URL to absolute URL
    const absUrl = (u) => {{
        if (!u) return '';
        try {{ return new URL(u, location.href).href; }} catch {{ return u; }}
    }};

    // Step A: Clone document and fix lazy images + strip noise BEFORE extraction
    const docClone = document.cloneNode(true);
    const noiseSelector = [
        'script','style','noscript','iframe','form','button','input','select','textarea','svg','canvas',
        'nav','footer','aside','[role=""navigation""]','[role=""banner""]','[role=""complementary""]','[aria-hidden=""true""]',
        '.ads','.advertisement','.ad-box','.ad-container','[class*=""banner""]','[id*=""banner""]',
        '.box-tinlienquan','.related-news','.related','.box-category','.comment','.comments','#comment','#comments',
        '.social','.share','.breadcrumb','.tags','.tag-list','.author-box','.recommend','.sidebar'
    ].join(',');

    docClone.querySelectorAll('img').forEach(img => {{
        const realSrc = img.getAttribute('data-src') || img.getAttribute('data-original') || img.getAttribute('data-lazy-src') || img.getAttribute('data-actualsrc') || img.getAttribute('src');
        if (realSrc && !realSrc.startsWith('data:image/gif') && !realSrc.startsWith('data:image/svg')) {{
            img.setAttribute('src', absUrl(realSrc));
        }} else {{
            img.remove();
        }}
        img.removeAttribute('srcset');
        img.removeAttribute('loading');
    }});

    docClone.querySelectorAll('a[href]').forEach(a => {{
        a.setAttribute('href', absUrl(a.getAttribute('href')));
    }});

    let title = (document.querySelector('h1')?.innerText || document.title || '').trim();
    let byline = '';
    let rawHtml = '';

    // Try Mozilla Readability first
    const ReadabilityCtor = window.__LB_Readability || (typeof Readability === 'function' ? Readability : null);
    if (typeof ReadabilityCtor === 'function') {{
        try {{
            const parsed = new ReadabilityCtor(docClone.cloneNode(true), {{ charThreshold: 120 }}).parse();
            if (parsed && parsed.content && (parsed.textContent || '').trim().length >= 160) {{
                title = (parsed.title || title).trim();
                byline = (parsed.byline || '').trim();
                rawHtml = parsed.content;
            }}
        }} catch {{}}
    }}

    // Fallback extractor tuned for Vietnamese news & blogs (VnExpress, Tuổi Trẻ, Dân Trí, Kenh14, GenK, Medium...)
    if (!rawHtml) {{
        docClone.querySelectorAll(noiseSelector).forEach(e => e.remove());
        const selectors = [
            '.fck_detail', '.detail-content', '.singular-content', '.article__body',
            '.article-content', '.content-detail', '.entry-content', '.post-content',
            'article', '[role=""main""]', 'main'
        ];
        let best = null;
        let bestLen = 0;
        for (const sel of selectors) {{
            const el = docClone.querySelector(sel);
            if (el) {{
                const len = (el.textContent || '').trim().length;
                if (len > bestLen) {{ best = el; bestLen = len; }}
            }}
        }}
        if (!best || bestLen < 120) {{
            // Pick container with largest aggregate <p> text length
            let maxP = 0;
            docClone.querySelectorAll('div, section').forEach(el => {{
                let sum = 0;
                el.querySelectorAll(':scope > p').forEach(p => sum += (p.textContent || '').trim().length);
                if (sum > maxP) {{ maxP = sum; best = el; }}
            }});
        }}
        best = best || docClone.body;
        rawHtml = best ? best.innerHTML : '';
    }}

    // Step B: Deep-clean HTML to eliminate broken host styles/colors/overlapping elements
    const sandbox = document.createElement('div');
    sandbox.innerHTML = rawHtml;
    sandbox.querySelectorAll(noiseSelector).forEach(e => e.remove());
    sandbox.querySelectorAll('*').forEach(el => {{
        const tag = el.tagName.toLowerCase();
        // Keep only safe semantic attributes
        const keepHref = tag === 'a' ? el.getAttribute('href') : null;
        const keepSrc = tag === 'img' ? el.getAttribute('src') : null;
        const keepAlt = tag === 'img' ? el.getAttribute('alt') : null;
        while (el.attributes.length > 0) el.removeAttribute(el.attributes[0].name);
        if (keepHref) {{ el.setAttribute('href', keepHref); el.setAttribute('target', '_blank'); el.setAttribute('rel', 'noopener'); }}
        if (keepSrc) el.setAttribute('src', keepSrc);
        if (keepAlt) el.setAttribute('alt', keepAlt);
    }});

    // Remove empty leaf nodes
    sandbox.querySelectorAll('p, div, span').forEach(el => {{
        if (!el.querySelector('img, table, pre, code, ul, ol') && !(el.textContent || '').trim()) {{
            el.remove();
        }}
    }});

    const cleanBodyHtml = sandbox.innerHTML;
    const esc = (s) => (s || '').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/""/g,'&quot;');

    // Pause Force Dark CSS while Reader Mode is open so iframe is NEVER inverted
    const fd = document.getElementById('__lb_force_dark');
    if (fd && !fd.disabled) {{
        fd.disabled = true;
        window.__lbPausedForceDark = fd;
    }}

    // Step C: Build 100% CSS-isolated srcdoc document inside a fullscreen iframe
    const srcDoc = `<!DOCTYPE html>
<html lang=""vi"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width, initial-scale=1"">
<base href=""${{esc(location.href)}}"">
<style>
    :root {{
        --bg: #FFFFFF; --fg: #1E293B; --muted: #64748B; --bar: rgba(248,250,252,0.92);
        --border: #E2E8F0; --link: #2563EB; --code-bg: #F1F5F9; --btn-bg: #FFFFFF;
    }}
    body.sepia {{
        --bg: #FBF4E4; --fg: #3B2F2F; --muted: #7C6A58; --bar: rgba(246,236,214,0.94);
        --border: #E5D4B3; --link: #9A3412; --code-bg: #F2E5C9; --btn-bg: #FBF4E4;
    }}
    body.dark {{
        --bg: #13161F; --fg: #E2E8F0; --muted: #94A3B8; --bar: rgba(22,27,40,0.92);
        --border: #262F45; --link: #60A5FA; --code-bg: #1E2436; --btn-bg: #1C2233;
    }}
    * {{ box-sizing: border-box; }}
    html, body {{
        margin: 0; padding: 0; background: var(--bg); color: var(--fg);
        font-family: 'Segoe UI', system-ui, -apple-system, Roboto, Arial, sans-serif;
        transition: background .15s, color .15s;
        -webkit-font-smoothing: antialiased;
    }}
    body.serif #article-wrap {{ font-family: Georgia, 'Times New Roman', serif; }}
    #toolbar {{
        position: sticky; top: 0; z-index: 99;
        background: var(--bar); border-bottom: 1px solid var(--border);
        backdrop-filter: blur(12px);
        padding: 10px 20px;
        display: flex; align-items: center; justify-content: space-between; gap: 10px; flex-wrap: wrap;
    }}
    .brand {{ font-weight: 700; font-size: 13.5px; color: var(--fg); }}
    .controls {{ display: flex; gap: 6px; align-items: center; flex-wrap: wrap; }}
    button {{
        padding: 5px 11px; border-radius: 7px; border: 1px solid var(--border);
        background: var(--btn-bg); color: var(--fg); font-size: 12.5px; font-weight: 600;
        cursor: pointer; font-family: 'Segoe UI', sans-serif;
    }}
    button:hover {{ opacity: 0.85; }}
    button.close {{ background: #EF4444; color: #fff; border-color: #EF4444; }}
    #article-wrap {{
        max-width: 760px; margin: 32px auto 80px; padding: 0 24px;
        font-size: 18px; line-height: 1.82; word-break: break-word;
    }}
    h1.doc-title {{
        font-size: 1.85em; line-height: 1.32; margin: 0 0 10px; font-weight: 700;
        font-family: 'Segoe UI', system-ui, sans-serif;
    }}
    .meta {{ font-size: 0.84em; color: var(--muted); margin-bottom: 28px; padding-bottom: 16px; border-bottom: 1px solid var(--border); }}
    #content p {{ margin: 0 0 1.15em; }}
    #content h2, #content h3, #content h4 {{ margin: 1.5em 0 0.6em; line-height: 1.35; }}
    #content img {{ max-width: 100%; height: auto; display: block; margin: 18px auto; border-radius: 8px; }}
    #content figure {{ margin: 20px 0; text-align: center; }}
    #content figcaption {{ font-size: 0.85em; color: var(--muted); margin-top: 6px; }}
    #content a {{ color: var(--link); text-decoration: underline; text-underline-offset: 2px; }}
    #content blockquote {{ border-left: 3.5px solid #6366F1; margin: 18px 0; padding: 8px 16px; background: var(--code-bg); border-radius: 0 8px 8px 0; }}
    #content pre {{ background: var(--code-bg); padding: 14px; border-radius: 8px; overflow-x: auto; font-size: 0.88em; line-height: 1.55; }}
    #content code {{ background: var(--code-bg); padding: 2px 5px; border-radius: 4px; font-size: 0.9em; }}
    #content ul, #content ol {{ padding-left: 1.5em; margin: 0 0 1.15em; }}
    #content li {{ margin-bottom: 0.45em; }}
    #content table {{ width: 100%; border-collapse: collapse; margin: 18px 0; font-size: 0.92em; }}
    #content th, #content td {{ border: 1px solid var(--border); padding: 8px 10px; text-align: left; }}
</style>
</head>
<body class=""${{initialTheme === 'dark' ? 'dark' : ''}}"">
    <div id=""toolbar"">
        <span class=""brand"">📖 Chế độ Đọc sạch</span>
        <div class=""controls"">
            <button id=""b-dec"">A-</button>
            <button id=""b-inc"">A+</button>
            <button id=""b-font"">Đổi Font</button>
            <button id=""b-light"">☀ Sáng</button>
            <button id=""b-sepia"">📜 Giấy vàng</button>
            <button id=""b-dark"">🌙 Tối</button>
            <button id=""b-close"" class=""close"">✕ Đóng (Esc)</button>
        </div>
    </div>
    <article id=""article-wrap"">
        <h1 class=""doc-title"">${{esc(title)}}</h1>
        <div class=""meta"">${{esc(byline ? byline + '  •  ' : '')}}${{esc(location.hostname)}}</div>
        <div id=""content"">${{cleanBodyHtml}}</div>
    </article>
<script>
    let sz = 18;
    const wrap = document.getElementById('article-wrap');
    document.getElementById('b-dec').onclick = () => {{ sz = Math.max(14, sz - 2); wrap.style.fontSize = sz + 'px'; }};
    document.getElementById('b-inc').onclick = () => {{ sz = Math.min(30, sz + 2); wrap.style.fontSize = sz + 'px'; }};
    document.getElementById('b-font').onclick = () => document.body.classList.toggle('serif');
    document.getElementById('b-light').onclick = () => {{ document.body.classList.remove('dark','sepia'); }};
    document.getElementById('b-sepia').onclick = () => {{ document.body.classList.remove('dark'); document.body.classList.add('sepia'); }};
    document.getElementById('b-dark').onclick = () => {{ document.body.classList.remove('sepia'); document.body.classList.add('dark'); }};
    const closeMe = () => window.parent.postMessage('__lb_close_reader', '*');
    document.getElementById('b-close').onclick = closeMe;
    document.addEventListener('keydown', e => {{ if (e.key === 'Escape') closeMe(); }});
<\/script>
</body>
</html>`;

    const iframe = document.createElement('iframe');
    iframe.id = '__lb_reader_iframe';
    iframe.style.cssText = 'position:fixed!important;top:0!important;left:0!important;width:100vw!important;height:100vh!important;border:none!important;z-index:2147483647!important;margin:0!important;padding:0!important;background:#fff!important;';
    iframe.srcdoc = srcDoc;

    const closeParent = () => {{
        const f = document.getElementById('__lb_reader_iframe');
        if (f) f.remove();
        document.documentElement.style.overflow = '';
        if (window.__lbPausedForceDark) {{
            window.__lbPausedForceDark.disabled = false;
            window.__lbPausedForceDark = null;
        }}
    }};

    window.addEventListener('message', function onMsg(ev) {{
        if (ev.data === '__lb_close_reader') {{
            closeParent();
            window.removeEventListener('message', onMsg);
        }}
    }});

    document.documentElement.style.overflow = 'hidden';
    document.body.appendChild(iframe);
    return true;
}})();";

        await webView.CoreWebView2.ExecuteScriptAsync(readerOverlayJs);
        return true;
    }

    public async Task<string> GetSelectedTextAsync(WebView2? webView)
    {
        if (webView?.CoreWebView2 == null) return "";
        try
        {
            var raw = await webView.CoreWebView2.ExecuteScriptAsync("window.getSelection()?.toString() || ''");
            return JsonSerializer.Deserialize<string>(raw) ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Injects an in-page Chrome/Bitwarden-style credential suggestion dropdown + key badge
    /// anchored directly to login inputs. Only safe metadata (username/domain/note) is sent to JS;
    /// plaintext passwords stay exclusively inside DPAPI vault and are filled only upon user click.
    /// </summary>
    public async Task InjectCredentialSuggestionsAsync(WebView2? webView, IReadOnlyList<SavedCredential> matches, bool isDark)
    {
        if (webView?.CoreWebView2 == null) return;

        var safeItems = matches.Select(m => new
        {
            u = m.Username ?? "",
            d = m.Domain ?? "",
            n = m.Note ?? ""
        }).ToList();

        var itemsJson = JsonSerializer.Serialize(safeItems);
        var darkJs = isDark ? "true" : "false";

        var js = $@"
(() => {{
    const incomingItems = {itemsJson};
    const incomingDark = {darkJs};

    if (typeof window.__lbCredUpdate === 'function') {{
        window.__lbCredUpdate(incomingItems, incomingDark);
        return;
    }}

    let creds = incomingItems || [];
    let isDark = incomingDark;
    let activeInput = null;
    let dropdownHost = null;
    let dropdownShadow = null;
    let badgeHost = null;
    let badgeShadow = null;
    let badgeInput = null;
    let selectedIdx = -1;
    let visibleItems = [];
    let isDropdownOpen = false;
    let justFilledUntil = 0;
    const autoShownInputs = new WeakSet();

    const isElemVisible = (el) => {{
        if (!el || !el.isConnected || el.disabled || el.readOnly) return false;
        const style = window.getComputedStyle(el);
        if (!style || style.display === 'none' || style.visibility === 'hidden' || parseFloat(style.opacity || '1') === 0) return false;
        const r = el.getBoundingClientRect();
        return r.width >= 60 && r.height >= 18;
    }};

    const getSig = (el) => (
        (el.name || '') + ' ' +
        (el.id || '') + ' ' +
        (el.autocomplete || '') + ' ' +
        (el.placeholder || '') + ' ' +
        (el.getAttribute('aria-label') || '')
    ).toLowerCase();

    const isExcludedInput = (el) => {{
        const t = (el.type || 'text').toLowerCase();
        if (['hidden', 'checkbox', 'radio', 'submit', 'button', 'file', 'date', 'number', 'range', 'color', 'search', 'image', 'reset'].includes(t))
            return true;
        const sig = getSig(el);
        return /(search|tim.?kiem|tìm.?kiếm|query|filter|keyword|otp|captcha|verify|2fa|promo|coupon|voucher|comment|message|chat|status|post|title|subject|address|city|zip|card|cvv)/i.test(sig);
    }};

    const hasStrongUserHint = (el) => {{
        const ac = (el.autocomplete || '').toLowerCase();
        if (ac === 'username' || ac === 'email' || ac.includes('username')) return true;
        const t = (el.type || 'text').toLowerCase();
        if (t === 'email') return true;
        const sig = getSig(el);
        return /(user|email|mail|login|phone|account|ident|sdt|sđt|tài khoản|tai khoan|điện thoại|dien thoai|ten.?dang.?nhap|tên.?đăng.?nhập|mssv|mã sinh viên)/i.test(sig);
    }};

    const isLoginUrl = () => /(login|signin|sign-in|log-in|auth|account|dang-nhap|dangnhap|sso|oauth|session)/i.test(location.hostname + location.pathname + location.search);

    const getVisiblePasswordInputs = (scope) =>
        Array.from((scope || document).querySelectorAll('input[type=""password""]')).filter(isElemVisible);

    const isSignupUrl = () => /(register|signup|sign-up|create.?account|dang-ky|dangky|reset|change.?pass|doi.?mat.?khau)/i.test(location.pathname + location.search);

    const isNewPasswordField = (el) => {{
        if (!el || el.tagName !== 'INPUT' || !isElemVisible(el)) return false;
        if ((el.type || '').toLowerCase() !== 'password') return false;
        const ac = (el.autocomplete || '').toLowerCase();
        if (ac === 'new-password') return true;
        const sig = getSig(el);
        if (/(new.?pass|confirm|repeat|retype|nhập lại|mật khẩu mới)/i.test(sig)) return true;
        const scope = el.form || el.closest('[role=""dialog""], main, section, form') || document;
        if (getVisiblePasswordInputs(scope).length >= 2) return true;
        return isSignupUrl();
    }};

    const isLoginField = (el) => {{
        if (!el || el.tagName !== 'INPUT' || !isElemVisible(el) || isExcludedInput(el)) return false;
        const t = (el.type || 'text').toLowerCase();
        if (t === 'password') return true;
        if (t !== 'text' && t !== 'email' && t !== 'tel' && t !== 'username') return false;

        // If inside a form/page with a visible password input, check if this is the username/email input
        const scope = el.form || el.closest('[role=""dialog""], main, section, form') || document;
        const pwList = getVisiblePasswordInputs(scope);
        if (pwList.length > 0) {{
            if (hasStrongUserHint(el)) return true;
            // Or the nearest text/email/tel input right before the password input
            const candidates = Array.from(scope.querySelectorAll('input')).filter(x => {{
                if (!isElemVisible(x) || isExcludedInput(x)) return false;
                const xt = (x.type || 'text').toLowerCase();
                return xt === 'text' || xt === 'email' || xt === 'tel' || xt === 'username';
            }});
            const idx = candidates.indexOf(el);
            return idx >= 0 && candidates.length <= 2;
        }}

        // 2-step login pages (Google / Microsoft / Shopee step 1: email/phone before password)
        if (isLoginUrl() && hasStrongUserHint(el)) return true;
        const ac = (el.autocomplete || '').toLowerCase();
        if (ac === 'username' || ac.includes('webauthn')) return true;

        return false;
    }};

    const findPrimaryLoginInput = () => {{
        const pwList = getVisiblePasswordInputs(document);
        if (pwList.length > 0) {{
            const pw = pwList[0];
            const scope = pw.form || pw.closest('[role=""dialog""], main, section, form') || document;
            const userCandidates = Array.from(scope.querySelectorAll('input')).filter(x => x !== pw && isLoginField(x));
            if (userCandidates.length > 0) return userCandidates[0];
            return isLoginField(pw) ? pw : null;
        }}
        const allInputs = Array.from(document.querySelectorAll('input'));
        return allInputs.find(isLoginField) || null;
    }};

    const escHtml = (s) => String(s || '').replace(/[&<>""']/g, c => ({{'&':'&amp;','<':'&lt;','>':'&gt;','""':'&quot;',""'"":'&#39;'}}[c]));

    const hideDropdown = () => {{
        isDropdownOpen = false;
        selectedIdx = -1;
        if (dropdownHost) {{
            dropdownHost.remove();
            dropdownHost = null;
            dropdownShadow = null;
        }}
    }};

    const hideBadge = () => {{
        badgeInput = null;
        if (badgeHost) {{
            badgeHost.remove();
            badgeHost = null;
            badgeShadow = null;
        }}
    }};

    const triggerFill = (item) => {{
        if (!item) return;
        justFilledUntil = Date.now() + 900;
        window.__lbLastTargetInput = activeInput || badgeInput || null;
        hideDropdown();
        try {{
            if (item.__gen) {{
                window.chrome?.webview?.postMessage(JSON.stringify({{
                    type: 'requestStrongPasswordGenerate'
                }}));
                return;
            }}
            window.chrome?.webview?.postMessage(JSON.stringify({{
                type: 'requestCredentialFill',
                username: item.u,
                domain: item.d
            }}));
        }} catch {{}}
    }};

    const positionDropdown = () => {{
        if (!dropdownHost || !activeInput || !isElemVisible(activeInput)) {{
            hideDropdown();
            return;
        }}
        const r = activeInput.getBoundingClientRect();
        if (r.bottom < 0 || r.top > window.innerHeight) {{
            hideDropdown();
            return;
        }}
        const width = Math.min(Math.max(r.width, 275), Math.min(370, window.innerWidth - 16));
        const left = Math.min(Math.max(8, r.left), Math.max(8, window.innerWidth - width - 8));
        const estHeight = Math.min(280, 44 + visibleItems.length * 52);
        let top = r.bottom + 5;
        if (top + estHeight > window.innerHeight - 8 && r.top - estHeight - 5 > 8) {{
            top = r.top - estHeight - 5;
        }}
        dropdownHost.style.left = left + 'px';
        dropdownHost.style.top = top + 'px';
        dropdownHost.style.width = width + 'px';
    }};

    const positionBadge = () => {{
        if (!badgeHost || !badgeInput || !isElemVisible(badgeInput)) {{
            hideBadge();
            return;
        }}
        const r = badgeInput.getBoundingClientRect();
        if (r.bottom < 0 || r.top > window.innerHeight || r.right < 0 || r.left > window.innerWidth) {{
            badgeHost.style.display = 'none';
            return;
        }}
        badgeHost.style.display = 'block';
        const btnSize = 24;
        const rightOffset = (badgeInput.type || '').toLowerCase() === 'password' ? 34 : 8;
        const left = Math.max(r.left + 4, r.right - btnSize - rightOffset);
        const top = r.top + (r.height - btnSize) / 2;
        badgeHost.style.left = left + 'px';
        badgeHost.style.top = top + 'px';
    }};

    const showBadgeFor = (el) => {{
        if (!creds || creds.length === 0 || !el || !isElemVisible(el)) {{
            hideBadge();
            return;
        }}
        badgeInput = el;
        if (!badgeHost) {{
            badgeHost = document.createElement('div');
            badgeHost.id = '__lb_cred_badge_host';
            badgeHost.style.cssText = 'position:fixed!important;z-index:2147483646!important;pointer-events:auto!important;';
            badgeShadow = badgeHost.attachShadow({{ mode: 'closed' }});
            document.documentElement.appendChild(badgeHost);
        }}
        const bg = isDark ? 'rgba(30,41,59,0.92)' : 'rgba(255,251,235,0.96)';
        const border = isDark ? 'rgba(251,191,36,0.55)' : 'rgba(217,119,6,0.45)';
        const fg = isDark ? '#FBBF24' : '#B45309';
        badgeShadow.innerHTML = `
            <style>
                button {{
                    width:24px; height:24px; padding:0; border-radius:6px;
                    border:1px solid ${{border}}; background:${{bg}}; color:${{fg}};
                    display:flex; align-items:center; justify-content:center;
                    cursor:pointer; box-shadow:0 2px 6px rgba(0,0,0,0.18);
                    transition:transform 0.12s ease, background 0.12s ease;
                }}
                button:hover {{ transform:scale(1.08); }}
            </style>
            <button id=""btn"" type=""button"" title=""Velok: Chọn tài khoản đã lưu để tự điền"">
                <svg width=""14"" height=""14"" viewBox=""0 0 20 20"" fill=""none"">
                    <path d=""M 7,13.5 A 3.8,3.8 0 1 1 7,5.9 A 3.8,3.8 0 1 1 7,13.5 M 10.8,9.7 L 17.8,9.7 M 15,9.7 L 15,13.0 M 17.8,9.7 L 17.8,12.4""
                          stroke=""currentColor"" stroke-width=""2.1"" stroke-linecap=""round"" stroke-linejoin=""round""/>
                </svg>
            </button>
        `;
        const btn = badgeShadow.getElementById('btn');
        btn.addEventListener('mousedown', (e) => {{
            e.preventDefault();
            e.stopPropagation();
            if (isDropdownOpen && activeInput === badgeInput) {{
                hideDropdown();
            }} else {{
                showDropdownFor(badgeInput, false);
            }}
        }});
        positionBadge();
    }};

    const renderDropdownContent = () => {{
        if (!dropdownShadow) return;
        const bg = isDark ? '#0F172A' : '#FFFFFF';
        const headerBg = isDark ? '#151E32' : '#F8FAFC';
        const border = isDark ? '#334155' : '#CBD5E1';
        const textPrimary = isDark ? '#F8FAFC' : '#0F172A';
        const textSecondary = isDark ? '#94A3B8' : '#64748B';
        const hoverBg = isDark ? '#1E293B' : '#EEF2FF';
        const accentBg = isDark ? 'rgba(99,102,241,0.22)' : '#E0E7FF';
        const accentFg = isDark ? '#A5B4FC' : '#4338CA';
        const pillBg = isDark ? '#4F46E5' : '#4F46E5';

        const rowsHtml = visibleItems.map((it, i) => {{
            if (it.__gen) {{
                const selClass = i === selectedIdx ? 'item sel' : 'item';
                return `
                    <button class=""${{selClass}}"" data-idx=""${{i}}"" type=""button"">
                        <div class=""av"" style=""background:#059669;color:#FFFFFF;"">✨</div>
                        <div class=""meta"">
                            <div class=""user"">${{escHtml(it.u)}}</div>
                            <div class=""sub"">${{escHtml(it.d)}}</div>
                        </div>
                        <div class=""pill"" style=""background:#059669;"">Tạo</div>
                    </button>
                `;
            }}
            const initial = (it.u || '?').trim().charAt(0).toUpperCase() || '?';
            const sub = it.n ? `${{it.n}} · ${{it.d}}` : it.d;
            const selClass = i === selectedIdx ? 'item sel' : 'item';
            return `
                <button class=""${{selClass}}"" data-idx=""${{i}}"" type=""button"">
                    <div class=""av"">${{escHtml(initial)}}</div>
                    <div class=""meta"">
                        <div class=""user"">${{escHtml(it.u)}}</div>
                        <div class=""sub"">••••••••  ·  ${{escHtml(sub)}}</div>
                    </div>
                    <div class=""pill"">Điền</div>
                </button>
            `;
        }}).join('');

        dropdownShadow.innerHTML = `
            <style>
                * {{ box-sizing:border-box; font-family:'Segoe UI',system-ui,-apple-system,sans-serif; }}
                .card {{
                    background:${{bg}}; border:1px solid ${{border}}; border-radius:12px;
                    box-shadow:0 12px 32px rgba(0,0,0,${{isDark ? '0.52' : '0.18'}});
                    overflow:hidden; animation:lbFade 0.12s ease-out;
                }}
                @keyframes lbFade {{ from {{ opacity:0; transform:translateY(-4px); }} to {{ opacity:1; transform:translateY(0); }} }}
                .hdr {{
                    display:flex; align-items:center; justify-content:space-between;
                    padding:7px 11px; background:${{headerBg}}; border-bottom:1px solid ${{border}};
                    font-size:11.5px; font-weight:700; color:${{textSecondary}};
                }}
                .hdr-l {{ display:flex; align-items:center; gap:6px; }}
                .close {{
                    background:transparent; border:none; color:${{textSecondary}}; cursor:pointer;
                    font-size:12px; width:20px; height:20px; border-radius:5px; display:flex;
                    align-items:center; justify-content:center; padding:0;
                }}
                .close:hover {{ background:${{hoverBg}}; color:${{textPrimary}}; }}
                .list {{ max-height:230px; overflow-y:auto; padding:4px; }}
                .item {{
                    width:100%; display:flex; align-items:center; gap:9px;
                    padding:7px 8px; border:none; border-radius:8px; background:transparent;
                    cursor:pointer; text-align:left; transition:background 0.1s ease;
                }}
                .item:hover, .item.sel {{ background:${{hoverBg}}; }}
                .av {{
                    width:30px; height:30px; border-radius:50%; flex-shrink:0;
                    background:${{accentBg}}; color:${{accentFg}};
                    display:flex; align-items:center; justify-content:center;
                    font-size:13px; font-weight:800;
                }}
                .meta {{ flex:1; min-width:0; }}
                .user {{
                    font-size:13px; font-weight:700; color:${{textPrimary}};
                    white-space:nowrap; overflow:hidden; text-overflow:ellipsis;
                }}
                .sub {{
                    font-size:11px; color:${{textSecondary}}; margin-top:1px;
                    white-space:nowrap; overflow:hidden; text-overflow:ellipsis;
                }}
                .pill {{
                    flex-shrink:0; font-size:11px; font-weight:700; color:#FFFFFF;
                    background:${{pillBg}}; padding:3px 9px; border-radius:999px;
                    opacity:0.9;
                }}
                .item:hover .pill, .item.sel .pill {{ opacity:1; }}
            </style>
            <div class=""card"">
                <div class=""hdr"">
                    <div class=""hdr-l"">
                        <span>🔑</span>
                        <span>Tài khoản đã lưu — Bấm để tự điền</span>
                    </div>
                    <button id=""lb-close"" class=""close"" type=""button"" title=""Đóng (Esc)"">✕</button>
                </div>
                <div class=""list"">${{rowsHtml}}</div>
            </div>
        `;

        const closeBtn = dropdownShadow.getElementById('lb-close');
        if (closeBtn) {{
            closeBtn.addEventListener('mousedown', (e) => {{
                e.preventDefault();
                e.stopPropagation();
                hideDropdown();
            }});
        }}

        dropdownShadow.querySelectorAll('.item').forEach((btn) => {{
            btn.addEventListener('mousedown', (e) => {{
                e.preventDefault();
                e.stopPropagation();
                const idx = parseInt(btn.getAttribute('data-idx') || '-1', 10);
                if (idx >= 0 && idx < visibleItems.length) {{
                    triggerFill(visibleItems[idx]);
                }}
            }});
            btn.addEventListener('mouseenter', () => {{
                const idx = parseInt(btn.getAttribute('data-idx') || '-1', 10);
                selectedIdx = idx;
            }});
        }});
    }};

    const showDropdownFor = (el, filterByTyped = false) => {{
        if (!el || !isElemVisible(el)) {{
            hideDropdown();
            return;
        }}
        if (Date.now() < justFilledUntil) return;

        activeInput = el;
        const isPw = (el.type || '').toLowerCase() === 'password';
        const isNewPw = isNewPasswordField(el);
        const typed = (!isPw && filterByTyped) ? (el.value || '').trim().toLowerCase() : '';

        visibleItems = (creds || []).length > 0
            ? (typed
                ? creds.filter(c => (c.u || '').toLowerCase().includes(typed) || (c.n || '').toLowerCase().includes(typed))
                : creds.slice())
            : [];

        if (isNewPw) {{
            visibleItems.unshift({{
                __gen: true,
                u: 'Tạo mật khẩu mạnh (16 ký tự)',
                d: 'Tự điền mật khẩu & gợi ý lưu vào Kho DPAPI',
                n: ''
            }});
        }}

        if (visibleItems.length === 0) {{
            hideDropdown();
            return;
        }}

        selectedIdx = -1;
        if (!dropdownHost) {{
            dropdownHost = document.createElement('div');
            dropdownHost.id = '__lb_cred_dropdown_host';
            dropdownHost.style.cssText = 'position:fixed!important;z-index:2147483647!important;pointer-events:auto!important;';
            dropdownShadow = dropdownHost.attachShadow({{ mode: 'closed' }});
            document.documentElement.appendChild(dropdownHost);
        }}
        isDropdownOpen = true;
        renderDropdownContent();
        positionDropdown();
        if ((creds || []).length > 0) showBadgeFor(el);
    }};

    const scanForLoginForms = (allowAutoOpen) => {{
        if (!creds || creds.length === 0) {{
            hideDropdown();
            hideBadge();
            return;
        }}
        const primary = findPrimaryLoginInput();
        if (!primary) {{
            if (!activeInput || !isElemVisible(activeInput)) {{
                hideDropdown();
                hideBadge();
            }}
            return;
        }}
        showBadgeFor(primary);

        // Auto-open suggestion dropdown once when an empty login form appears on screen
        if (allowAutoOpen && !isDropdownOpen && !autoShownInputs.has(primary) && !(primary.value || '').trim()) {{
            const r = primary.getBoundingClientRect();
            if (r.top >= 0 && r.bottom <= window.innerHeight) {{
                autoShownInputs.add(primary);
                showDropdownFor(primary, false);
            }}
        }}
    }};

    document.addEventListener('focusin', (e) => {{
        const el = e.target;
        if (isLoginField(el)) {{
            showDropdownFor(el, false);
        }}
    }}, true);

    document.addEventListener('click', (e) => {{
        const el = e.target;
        if (el === dropdownHost || el === badgeHost) return;
        if (isLoginField(el)) {{
            showDropdownFor(el, false);
        }} else if (isDropdownOpen) {{
            hideDropdown();
        }}
    }}, true);

    document.addEventListener('input', (e) => {{
        const el = e.target;
        if (el === activeInput && isLoginField(el)) {{
            showDropdownFor(el, true);
        }}
    }}, true);

    document.addEventListener('keydown', (e) => {{
        if (!isDropdownOpen || !visibleItems.length) return;
        if (e.key === 'Escape') {{
            hideDropdown();
        }} else if (e.key === 'ArrowDown') {{
            e.preventDefault();
            selectedIdx = (selectedIdx + 1) % visibleItems.length;
            renderDropdownContent();
        }} else if (e.key === 'ArrowUp') {{
            e.preventDefault();
            selectedIdx = selectedIdx <= 0 ? visibleItems.length - 1 : selectedIdx - 1;
            renderDropdownContent();
        }} else if (e.key === 'Enter' && selectedIdx >= 0 && selectedIdx < visibleItems.length) {{
            e.preventDefault();
            e.stopPropagation();
            triggerFill(visibleItems[selectedIdx]);
        }}
    }}, true);

    const onViewportMove = () => {{
        if (isDropdownOpen) positionDropdown();
        if (badgeHost) positionBadge();
    }};
    window.addEventListener('scroll', onViewportMove, true);
    window.addEventListener('resize', onViewportMove, true);

    let scanTimer = null;
    const scheduleScan = (allowAutoOpen) => {{
        if (scanTimer) clearTimeout(scanTimer);
        scanTimer = setTimeout(() => scanForLoginForms(allowAutoOpen), 220);
    }};

    const mo = new MutationObserver(() => scheduleScan(true));
    if (document.documentElement) {{
        mo.observe(document.documentElement, {{ childList: true, subtree: true }});
    }}

    window.__lbCredUpdate = (newItems, darkMode) => {{
        creds = newItems || [];
        isDark = !!darkMode;
        if (creds.length === 0) {{
            hideDropdown();
            hideBadge();
            return;
        }}
        if (isDropdownOpen && activeInput && isElemVisible(activeInput)) {{
            showDropdownFor(activeInput, false);
        }} else {{
            scheduleScan(true);
        }}
    }};

    scheduleScan(true);
}})();";

        try
        {
            await webView.CoreWebView2.ExecuteScriptAsync(js);
        }
        catch { }
    }

    /// <summary>
    /// Fills a freshly generated strong password into the focused signup/new-password field
    /// (and matching confirm-password field if present), returning any detected username on the form.
    /// </summary>
    public async Task<(bool Filled, string DetectedUsername)> FillGeneratedPasswordAsync(WebView2? webView, string password)
    {
        if (webView?.CoreWebView2 == null) return (false, "");
        var passJson = JsonSerializer.Serialize(password ?? "");

        var js = $@"
(() => {{
    const passVal = {passJson};
    const setNativeVal = (el, val) => {{
        const prev = el.value;
        el.dispatchEvent(new Event('focus', {{ bubbles: true }}));
        const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value')?.set;
        if (setter) setter.call(el, val);
        else el.value = val;
        if (el._valueTracker) el._valueTracker.setValue(prev === val ? '' : prev);
        el.dispatchEvent(new Event('input', {{ bubbles: true }}));
        el.dispatchEvent(new Event('change', {{ bubbles: true }}));
    }};
    const isVis = (el) => el && el.isConnected && !el.disabled && !el.readOnly && el.getBoundingClientRect().width > 0;
    const target = window.__lbLastTargetInput && isVis(window.__lbLastTargetInput) ? window.__lbLastTargetInput : null;
    window.__lbLastTargetInput = null;

    const scope = (target && (target.form || target.closest('[role=""dialog""], main, section, form'))) || document;
    const pwInputs = Array.from(scope.querySelectorAll('input[type=""password""]')).filter(isVis);
    if (pwInputs.length === 0 && target) pwInputs.push(target);
    if (pwInputs.length === 0) return JSON.stringify({{ filled: false, user: '' }});

    // Fill focused new-password field and any confirm-password field (skip 'current-password' on change-password pages)
    let count = 0;
    for (const pw of pwInputs) {{
        const ac = (pw.autocomplete || '').toLowerCase();
        const sig = ((pw.name || '') + ' ' + (pw.id || '') + ' ' + (pw.placeholder || '')).toLowerCase();
        if (pw !== target && (ac === 'current-password' || /(current|old|hiện tại|mật khẩu cũ)/i.test(sig))) continue;
        setNativeVal(pw, passVal);
        count++;
    }}
    if (count === 0 && target) {{
        setNativeVal(target, passVal);
        count = 1;
    }}

    // Detect username/email already entered on the form
    const textInputs = Array.from(scope.querySelectorAll('input')).filter(el => {{
        if (!isVis(el) || pwInputs.includes(el)) return false;
        const t = (el.type || 'text').toLowerCase();
        return (t === 'email' || t === 'text' || t === 'tel' || t === 'username') && (el.value || '').trim().length >= 3;
    }});
    const userEl = textInputs.find(el => {{
        const sig = ((el.name || '') + ' ' + (el.id || '') + ' ' + (el.autocomplete || '') + ' ' + (el.placeholder || '')).toLowerCase();
        return /(user|email|mail|login|phone|account|sdt|tài khoản)/i.test(sig);
    }}) || textInputs[0] || null;

    return JSON.stringify({{ filled: count > 0, user: userEl ? userEl.value.trim() : '' }});
}})();";

        try
        {
            var raw = await webView.CoreWebView2.ExecuteScriptAsync(js);
            var inner = JsonSerializer.Deserialize<string>(raw);
            if (!string.IsNullOrWhiteSpace(inner))
            {
                using var doc = JsonDocument.Parse(inner);
                bool filled = doc.RootElement.TryGetProperty("filled", out var f) && f.GetBoolean();
                string user = doc.RootElement.TryGetProperty("user", out var u) ? (u.GetString() ?? "") : "";
                return (filled, user);
            }
        }
        catch { }
        return (false, "");
    }

    public async Task<bool> AutofillCredentialAsync(WebView2? webView, string username, string password, bool onlyIfEmpty = false)
    {
        if (webView?.CoreWebView2 == null) return false;
        var userJson = JsonSerializer.Serialize(username ?? "");
        var passJson = JsonSerializer.Serialize(password ?? "");
        var onlyEmptyJs = onlyIfEmpty ? "true" : "false";

        var js = $@"
(() => {{
    const userVal = {userJson};
    const passVal = {passJson};
    const onlyIfEmpty = {onlyEmptyJs};

    const setNativeVal = (el, val) => {{
        const prev = el.value;
        el.dispatchEvent(new Event('focus', {{ bubbles: true }}));
        const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value')?.set;
        if (setter) setter.call(el, val);
        else el.value = val;
        if (el._valueTracker) {{
            el._valueTracker.setValue(prev === val ? '' : prev);
        }}
        el.dispatchEvent(new Event('input', {{ bubbles: true }}));
        el.dispatchEvent(new Event('change', {{ bubbles: true }}));
    }};

    const isVisible = (el) => {{
        if (!el || !el.isConnected || el.disabled || el.readOnly) return false;
        const st = window.getComputedStyle(el);
        if (!st || st.display === 'none' || st.visibility === 'hidden') return false;
        const r = el.getBoundingClientRect();
        return r.width > 0 && r.height > 0;
    }};

    const targetEl = window.__lbLastTargetInput && isVisible(window.__lbLastTargetInput)
        ? window.__lbLastTargetInput
        : null;
    window.__lbLastTargetInput = null;

    let pwEl = null;
    let userEl = null;

    const findUserInScope = (scope, excludePw) => {{
        const textInputs = Array.from(scope.querySelectorAll('input')).filter(el => {{
            if (!isVisible(el) || el === excludePw) return false;
            const t = (el.type || 'text').toLowerCase();
            if (t !== 'email' && t !== 'text' && t !== 'tel' && t !== 'username') return false;
            const sig = ((el.name || '') + ' ' + (el.id || '') + ' ' + (el.autocomplete || '') + ' ' + (el.placeholder || '')).toLowerCase();
            return !/(search|tim.?kiem|tìm.?kiếm|query|filter|otp|captcha)/i.test(sig);
        }});
        return textInputs.find(el => {{
            const sig = ((el.name || '') + ' ' + (el.id || '') + ' ' + (el.autocomplete || '') + ' ' + (el.placeholder || '') + ' ' + (el.getAttribute('aria-label') || '')).toLowerCase();
            return /(user|email|mail|login|phone|account|ident|sdt|sđt|tài khoản|tai khoan|điện thoại|dien thoai)/i.test(sig);
        }}) || (excludePw ? textInputs[0] : null);
    }};

    if (targetEl) {{
        const t = (targetEl.type || 'text').toLowerCase();
        const scope = targetEl.form || targetEl.closest('[role=""dialog""], main, section, form') || document;
        if (t === 'password') {{
            pwEl = targetEl;
            userEl = findUserInScope(scope, pwEl);
        }} else {{
            userEl = targetEl;
            const pws = Array.from(scope.querySelectorAll('input[type=""password""]')).filter(isVisible);
            pwEl = pws[0] || null;
        }}
    }} else {{
        const passInputs = Array.from(document.querySelectorAll('input[type=""password""]')).filter(isVisible);
        pwEl = passInputs[0] || null;
        const scope = (pwEl && pwEl.form) || document;
        userEl = findUserInScope(scope, pwEl);
    }}

    if (!pwEl && !userEl) return false;
    if (onlyIfEmpty && pwEl && pwEl.value && pwEl.value.length > 0) return false;

    let filled = false;
    if (userEl && userVal && (!onlyIfEmpty || !userEl.value)) {{
        setNativeVal(userEl, userVal);
        filled = true;
    }}
    if (pwEl && passVal) {{
        setNativeVal(pwEl, passVal);
        filled = true;
    }}
    try {{
        (pwEl || userEl)?.focus();
    }} catch {{}}
    return filled;
}})();";

        try
        {
            var res = await webView.CoreWebView2.ExecuteScriptAsync(js);
            return res.Contains("true", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private async Task<string> EnsureReadabilityJsAsync()
    {
        if (!string.IsNullOrEmpty(_cachedReadabilityJs)) return _cachedReadabilityJs;

        if (File.Exists(PortablePaths.ReadabilityJsFile))
        {
            try
            {
                _cachedReadabilityJs = await File.ReadAllTextAsync(PortablePaths.ReadabilityJsFile, Encoding.UTF8);
                return _cachedReadabilityJs;
            }
            catch { }
        }

        try
        {
            var js = await SharedHttp.GetStringAsync(ReadabilityCdnUrl);
            if (!string.IsNullOrWhiteSpace(js) && js.Contains("Readability"))
            {
                await File.WriteAllTextAsync(PortablePaths.ReadabilityJsFile, js, Encoding.UTF8);
                _cachedReadabilityJs = js;
                return js;
            }
        }
        catch { }

        return "";
    }

    private static bool MatchesDomainPattern(string domain, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Trim() == "*") return true;
        foreach (var part in pattern.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = part.Trim().TrimStart('*', '.').ToLowerInvariant();
            if (string.IsNullOrEmpty(p)) continue;
            if (domain.Equals(p, StringComparison.OrdinalIgnoreCase) ||
                domain.EndsWith("." + p, StringComparison.OrdinalIgnoreCase) ||
                domain.Contains(p, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string FormatCompactCount(long num)
    {
        if (num >= 1_000_000) return $"{num / 1_000_000.0:0.#}Tr";
        if (num >= 1_000) return $"{num / 1_000.0:0.#}N";
        return num.ToString();
    }

    public static string BuildNewTabHtml(string searchEngine, IEnumerable<FavoriteTile> favorites, bool isIncognito, bool isDark)
    {
        var tilesSb = new StringBuilder();
        foreach (var fav in favorites)
        {
            var safeTitle = HttpUtility.HtmlEncode(fav.Title);
            var safeUrl = HttpUtility.HtmlAttributeEncode(fav.Url);
            var safeLetter = HttpUtility.HtmlEncode(fav.ShortLabel);
            var safeColor = HttpUtility.HtmlAttributeEncode(string.IsNullOrWhiteSpace(fav.AccentHex) ? "#4F46E5" : fav.AccentHex);
            tilesSb.Append($@"
                <a class='tile' href='{safeUrl}'>
                    <div class='tile-icon' style='background:{safeColor}1F;color:{safeColor};border:1px solid {safeColor}44;'>{safeLetter}</div>
                    <div class='tile-label'>{safeTitle}</div>
                </a>");
        }

        string badge = isIncognito
            ? "<div class='incog'>🔒 CHẾ ĐỘ ẨN DANH — Không lưu Cookie, Lịch sử hay Phiên duyệt web</div>"
            : "";

        string engineLabel = HttpUtility.HtmlEncode(searchEngine);

        string bodyBg = isDark ? "radial-gradient(circle at 50% 18%, #1A2138 0%, #0D1018 70%)" : "radial-gradient(circle at 50% 12%, #EEF2FF 0%, #FFFFFF 65%)";
        string fg = isDark ? "#F1F5F9" : "#0F172A";
        string muted = isDark ? "#94A3B8" : "#64748B";
        string searchBg = isDark ? "rgba(22, 27, 42, 0.92)" : "#FFFFFF";
        string searchBorder = isDark ? "#2D3652" : "#CBD5E1";
        string searchShadow = isDark ? "0 12px 32px rgba(0,0,0,0.35)" : "0 8px 28px rgba(15,23,42,0.08)";
        string tileBg = isDark ? "rgba(22, 27, 42, 0.72)" : "#FFFFFF";
        string tileBorder = isDark ? "#232B42" : "#E2E8F0";
        string tileHoverBg = isDark ? "#1E253A" : "#F8FAFC";
        string chipBg = isDark ? "rgba(255,255,255,0.05)" : "#F1F5F9";
        string chipBorder = isDark ? "rgba(255,255,255,0.09)" : "#E2E8F0";
        string chipBold = isDark ? "#A5B4FC" : "#4338CA";
        string incogStyle = isDark ? "background:#2E1065;border:1px solid #7C3AED;color:#DDD6FE;" : "background:#F3E8FF;border:1px solid #9333EA;color:#581C87;";

        return $@"<!DOCTYPE html>
<html lang='vi'>
<head>
<meta charset='utf-8'>
<title>Tab mới</title>
<style>
    * {{ box-sizing: border-box; margin: 0; padding: 0; }}
    body {{
        background: {bodyBg};
        color: {fg};
        font-family: 'Segoe UI', system-ui, sans-serif;
        min-height: 100vh;
        display: flex;
        flex-direction: column;
        align-items: center;
        justify-content: center;
        padding: 32px 20px;
        user-select: none;
    }}
    .clock {{ font-size: 62px; font-weight: 700; letter-spacing: -1.5px; color: {fg}; line-height: 1.05; }}
    .date {{ font-size: 14px; color: {muted}; margin-top: 6px; margin-bottom: 26px; }}
    .incog {{ {incogStyle} padding: 8px 16px; border-radius: 999px; font-size: 12.5px; font-weight: 600; margin-bottom: 20px; }}
    .search-wrap {{
        width: 100%; max-width: 580px;
        background: {searchBg};
        border: 1px solid {searchBorder};
        border-radius: 14px;
        padding: 6px 8px 6px 16px;
        display: flex; align-items: center; gap: 10px;
        box-shadow: {searchShadow};
        transition: border-color .15s;
    }}
    .search-wrap:focus-within {{ border-color: #4F46E5; }}
    .search-wrap input {{
        flex: 1; background: transparent; border: none; outline: none;
        color: {fg}; font-size: 15px; padding: 8px 0;
    }}
    .search-wrap button {{
        background: #4F46E5; color: #fff; border: none; border-radius: 10px;
        padding: 9px 16px; font-weight: 600; font-size: 13px; cursor: pointer;
    }}
    .search-wrap button:hover {{ opacity: 0.92; }}
    .tiles {{
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(96px, 1fr));
        gap: 12px;
        width: 100%; max-width: 580px;
        margin-top: 28px;
    }}
    .tile {{
        background: {tileBg};
        border: 1px solid {tileBorder};
        border-radius: 12px;
        padding: 14px 10px;
        text-decoration: none;
        color: {fg};
        display: flex; flex-direction: column; align-items: center; gap: 8px;
        transition: transform .12s, background .12s, border-color .12s;
    }}
    .tile:hover {{ transform: translateY(-2px); background: {tileHoverBg}; border-color: #6366F1; }}
    .tile-icon {{ width: 38px; height: 38px; border-radius: 10px; display: flex; align-items: center; justify-content: center; font-weight: 700; font-size: 16px; }}
    .tile-label {{ font-size: 12px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; max-width: 100%; }}
    .shortcuts {{
        margin-top: 36px; display: flex; flex-wrap: wrap; gap: 8px; justify-content: center; max-width: 660px;
    }}
    .chip {{ background: {chipBg}; border: 1px solid {chipBorder}; border-radius: 7px; padding: 4px 10px; font-size: 11.5px; color: {muted}; }}
    .chip b {{ color: {chipBold}; font-weight: 600; }}
</style>
</head>
<body>
    {badge}
    <div class='clock' id='clk'>--:--</div>
    <div class='date' id='dt'>Velok • Siêu nhẹ &amp; Chặn quảng cáo</div>
    <form class='search-wrap' id='sf'>
        <span style='color:#6366F1;font-size:16px;'>🔍</span>
        <input id='q' type='text' placeholder='Tìm kiếm trên {engineLabel}, nhập URL, hoặc gõ !yt / !gh...' autocomplete='off' autofocus />
        <button type='submit'>{engineLabel}</button>
    </form>
    <div class='tiles'>{tilesSb}</div>
    <div class='shortcuts'>
        <span class='chip'><b>🛡 Chặn quảng cáo</b> bật sẵn</span>
        <span class='chip'><b>🌐 Bôi đen chữ</b> để Dịch nhanh</span>
        <span class='chip'><b>🎬 Video</b> tải YouTube/TikTok</span>
        <span class='chip'><b>✨ Công cụ</b> &amp; <b>Ctrl+K</b> mọi lệnh</span>
        <span class='chip'><b>Shift+Click</b> Xem nhanh link</span>
        <span class='chip'><b>Alt+Shift+X</b> Boss Key</span>
    </div>
<script>
    function tick() {{
        const now = new Date();
        document.getElementById('clk').textContent = now.toLocaleTimeString('vi-VN', {{ hour: '2-digit', minute: '2-digit' }});
        document.getElementById('dt').textContent = now.toLocaleDateString('vi-VN', {{ weekday: 'long', day: '2-digit', month: '2-digit', year: 'numeric' }}) + '  •  Portable Drive D';
    }}
    tick(); setInterval(tick, 5000);
    document.getElementById('sf').addEventListener('submit', (e) => {{
        e.preventDefault();
        const v = document.getElementById('q').value.trim();
        if (v) window.chrome?.webview?.postMessage(JSON.stringify({{ type: 'newtabSearch', query: v }}));
    }});
</script>
</body>
</html>";
    }
}
