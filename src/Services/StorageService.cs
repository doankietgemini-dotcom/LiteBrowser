using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using LiteBrowser.Helpers;
using LiteBrowser.Models;

namespace LiteBrowser.Services;

public class StorageService
{
    private const int MaxHistoryItems = 500;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public AppSettings Settings { get; private set; } = new();
    public List<BookmarkItem> Bookmarks { get; private set; } = new();
    public List<HistoryItem> History { get; private set; } = new();
    public List<UserScriptRule> UserScripts { get; private set; } = new();

    public void LoadAll()
    {
        PortablePaths.EnsureDirectories();
        Settings = ReadJsonOrDefault(PortablePaths.SettingsFile, CreateDefaultSettings);
        var legacyDl = PortablePaths.LegacyPortableDownloadsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(Settings.DownloadsDirectory) ||
            string.Equals(
                Settings.DownloadsDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                legacyDl,
                StringComparison.OrdinalIgnoreCase))
        {
            Settings.DownloadsDirectory = PortablePaths.DefaultDownloadsDir;
            SaveSettings();
        }
        Directory.CreateDirectory(Settings.DownloadsDirectory);

        Bookmarks = ReadJsonOrDefault(PortablePaths.BookmarksFile, CreateDefaultBookmarks);
        History = ReadJsonOrDefault(PortablePaths.HistoryFile, () => new List<HistoryItem>());
        UserScripts = ReadJsonOrDefault(PortablePaths.UserScriptsFile, CreateDefaultUserScripts);

        if (!File.Exists(PortablePaths.NotesFile))
        {
            File.WriteAllText(PortablePaths.NotesFile,
                "# Ghi chú nhanh (LiteBrowser)\n- File này lưu tự động tại `D:\\03_Du-An\\LiteBrowser\\Data\\notes.md`\n- Mở nhanh bằng `Ctrl+Shift+M`\n\n",
                Encoding.UTF8);
        }
    }

    public void SaveSettings() => WriteJsonSafe(PortablePaths.SettingsFile, Settings);
    public void SaveBookmarks() => WriteJsonSafe(PortablePaths.BookmarksFile, Bookmarks);
    public void SaveHistory() => WriteJsonSafe(PortablePaths.HistoryFile, History);
    public void SaveUserScripts() => WriteJsonSafe(PortablePaths.UserScriptsFile, UserScripts);

    public SessionData LoadSession()
    {
        return ReadJsonOrDefault(PortablePaths.SessionFile, () => new SessionData
        {
            ActiveSpaceId = "personal",
            Favorites = CreateDefaultFavorites(),
            Tabs = new List<SavedTabState>
            {
                new() { Title = "Trang bắt đầu", Url = "lite://newtab", SpaceId = "personal" }
            }
        });
    }

    public void SaveSession(SessionData session) => WriteJsonSafe(PortablePaths.SessionFile, session);

    public string LoadNotes()
    {
        try
        {
            return File.Exists(PortablePaths.NotesFile)
                ? File.ReadAllText(PortablePaths.NotesFile, Encoding.UTF8)
                : "";
        }
        catch
        {
            return "";
        }
    }

    public void SaveNotes(string content)
    {
        try
        {
            File.WriteAllText(PortablePaths.NotesFile, content ?? "", Encoding.UTF8);
        }
        catch { }
    }

    public void AddHistory(string title, string url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            url.StartsWith("lite://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return;

        History.RemoveAll(h => string.Equals(h.Url, url, StringComparison.OrdinalIgnoreCase));
        History.Insert(0, new HistoryItem
        {
            Title = string.IsNullOrWhiteSpace(title) ? url : title,
            Url = url,
            VisitedAt = DateTime.Now
        });

        if (History.Count > MaxHistoryItems)
        {
            History.RemoveRange(MaxHistoryItems, History.Count - MaxHistoryItems);
        }

        SaveHistory();
    }

    public void ClearHistory()
    {
        History.Clear();
        SaveHistory();
    }

    public bool IsBookmarked(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        return Bookmarks.Exists(b => string.Equals(b.Url, url, StringComparison.OrdinalIgnoreCase));
    }

    public bool ToggleBookmark(string title, string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var existing = Bookmarks.FindIndex(b => string.Equals(b.Url, url, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            Bookmarks.RemoveAt(existing);
            SaveBookmarks();
            return false;
        }

        Bookmarks.Insert(0, new BookmarkItem
        {
            Title = string.IsNullOrWhiteSpace(title) ? url : title,
            Url = url,
            CreatedAt = DateTime.Now
        });
        SaveBookmarks();
        return true;
    }

    public static List<FavoriteTile> CreateDefaultFavorites() => new()
    {
        new() { Title = "YouTube", Url = "https://www.youtube.com", AccentHex = "#EF4444" },
        new() { Title = "Google", Url = "https://www.google.com", AccentHex = "#3B82F6" },
        new() { Title = "ChatGPT", Url = "https://chatgpt.com", AccentHex = "#10B981" },
        new() { Title = "GitHub", Url = "https://github.com", AccentHex = "#8B5CF6" },
        new() { Title = "Gmail", Url = "https://mail.google.com", AccentHex = "#F59E0B" },
        new() { Title = "Facebook", Url = "https://www.facebook.com", AccentHex = "#2563EB" }
    };

    private static AppSettings CreateDefaultSettings() => new()
    {
        ThemeMode = "Light",
        SearchEngine = "Google",
        HomePage = "lite://newtab",
        AutoSleepMinutes = 5,
        RestoreSessionOnStartup = true,
        AdBlockEnabled = true,
        PopupBlockerEnabled = true,
        CleanTrackingUrls = true,
        BlockBackgroundAutoplay = true,
        SponsorBlockEnabled = true,
        ReturnYouTubeDislikeEnabled = true,
        HideYouTubeShorts = false,
        GlobalForceDarkWeb = false,
        DownloadsDirectory = PortablePaths.DefaultDownloadsDir,
        SidePanelUrl = "https://translate.google.com/?sl=auto&tl=vi&op=translate",
        UpdateGitHubRepo = "doankietgemini-dotcom/LiteBrowser",
        CheckUpdateOnStartup = true
    };

    private static List<BookmarkItem> CreateDefaultBookmarks() => new()
    {
        new() { Title = "Google", Url = "https://www.google.com" },
        new() { Title = "DuckDuckGo", Url = "https://duckduckgo.com" },
        new() { Title = "YouTube", Url = "https://www.youtube.com" },
        new() { Title = "GitHub", Url = "https://github.com" }
    };

    private static List<UserScriptRule> CreateDefaultUserScripts() => new()
    {
        new()
        {
            Name = "Ẩn quảng cáo khung YouTube",
            DomainPattern = "youtube.com",
            Css = "ytd-ad-slot-renderer, ytd-banner-promo-renderer, #masthead-ad, ytd-promoted-sparkles-web-renderer, ytd-display-ad-renderer, .ytp-ad-overlay-container { display: none !important; }",
            Js = "",
            IsEnabled = true
        }
    };

    private static T ReadJsonOrDefault<T>(string path, Func<T> fallback)
    {
        try
        {
            if (File.Exists(path))
            {
                var raw = File.ReadAllText(path, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize<T>(raw, JsonOpts);
                if (parsed != null) return parsed;
            }
        }
        catch { }

        var def = fallback();
        WriteJsonSafe(path, def);
        return def;
    }

    private static void WriteJsonSafe<T>(string path, T data)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(data, JsonOpts);
            File.WriteAllText(path, json, Encoding.UTF8);
        }
        catch { }
    }
}
