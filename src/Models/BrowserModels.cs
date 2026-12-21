using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;
using Microsoft.Web.WebView2.Wpf;

namespace LiteBrowser.Models;

public enum TabSleepState
{
    Unloaded = 0,
    Active = 1,
    Frozen = 2
}

public class BrowserProfile : INotifyPropertyChanged
{
    private string _name = "Hồ sơ chính";
    private string _subtitle = "Cá nhân";
    private string _accentHex = "#4F46E5";
    private string _avatarFileName = "";
    private ImageSource? _avatarImage;

    public string Id { get; set; } = "default";

    public string Name
    {
        get => _name;
        set { if (_name != value) { _name = value; OnPropertyChanged(); OnPropertyChanged(nameof(InitialLetter)); } }
    }

    public string Subtitle
    {
        get => _subtitle;
        set { if (_subtitle != value) { _subtitle = value; OnPropertyChanged(); } }
    }

    public string AccentHex
    {
        get => _accentHex;
        set { if (_accentHex != value) { _accentHex = value; OnPropertyChanged(); } }
    }

    public string AvatarFileName
    {
        get => _avatarFileName;
        set { if (_avatarFileName != value) { _avatarFileName = value; OnPropertyChanged(); } }
    }

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public ImageSource? AvatarImage
    {
        get => _avatarImage;
        set { _avatarImage = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAvatarImage)); }
    }

    [JsonIgnore]
    public bool HasAvatarImage => _avatarImage != null;

    [JsonIgnore]
    public string InitialLetter => string.IsNullOrWhiteSpace(Name) ? "U" : Name.Trim()[..1].ToUpperInvariant();

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class ProfilesRegistry
{
    public bool ShowOnStartup { get; set; } = true;
    public string LastProfileId { get; set; } = "default";
    public List<BrowserProfile> Profiles { get; set; } = new();
}

public class BrowserSpace : INotifyPropertyChanged
{
    private bool _isSelected;

    public string Id { get; set; } = "personal";
    public string Name { get; set; } = "Cá nhân";
    public string Icon { get; set; } = "🏠";
    public string AccentHex { get; set; } = "#6366F1";

    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class FavoriteTile : INotifyPropertyChanged
{
    private string _title = "";
    private string _url = "";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title
    {
        get => _title;
        set { _title = value; OnPropertyChanged(); OnPropertyChanged(nameof(ShortLabel)); }
    }
    public string Url
    {
        get => _url;
        set { _url = value; OnPropertyChanged(); OnPropertyChanged(nameof(ShortLabel)); }
    }
    public string AccentHex { get; set; } = "#3B82F6";

    [JsonIgnore]
    public string ShortLabel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Title))
            {
                var trimmed = Title.Trim();
                return trimmed.Length <= 2 ? trimmed.ToUpperInvariant() : trimmed[..1].ToUpperInvariant();
            }
            if (Uri.TryCreate(Url, UriKind.Absolute, out var uri))
            {
                var host = uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase);
                return string.IsNullOrEmpty(host) ? "W" : host[..1].ToUpperInvariant();
            }
            return "W";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class BrowserTabItem : INotifyPropertyChanged
{
    private string _title = "Tab mới";
    private string _url = "about:blank";
    private string _spaceId = "personal";
    private bool _isSelected;
    private bool _isPinned;
    private bool _isIncognito;
    private bool _isMuted;
    private bool _isPlayingAudio;
    private bool _isLoading;
    private bool _isReaderMode;
    private TabSleepState _sleepState = TabSleepState.Unloaded;
    private int _blockedAdsCount;
    private double _videoSpeed = 1.0;
    private int _volumeBoostPercent = 100;
    private ImageSource? _favicon;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string SpaceId
    {
        get => _spaceId;
        set { if (_spaceId != value) { _spaceId = value; OnPropertyChanged(); } }
    }

    public string Title
    {
        get => _title;
        set
        {
            if (_title != value)
            {
                _title = string.IsNullOrWhiteSpace(value) ? "Tab mới" : value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(InitialLetter));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public string Url
    {
        get => _url;
        set
        {
            if (_url != value)
            {
                _url = string.IsNullOrWhiteSpace(value) ? "about:blank" : value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(InitialLetter));
                OnPropertyChanged(nameof(HostDisplay));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (_isPinned != value)
            {
                _isPinned = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PinMenuHeader));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    [JsonIgnore]
    public string PinMenuHeader => IsPinned ? "📌 Bỏ ghim tab" : "📌 Ghim tab (thu gọn icon)";

    public bool IsIncognito
    {
        get => _isIncognito;
        set
        {
            if (_isIncognito != value)
            {
                _isIncognito = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusBadge));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (_isMuted != value)
            {
                _isMuted = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AudioButtonText));
                OnPropertyChanged(nameof(ShowAudioIndicator));
            }
        }
    }

    public bool IsPlayingAudio
    {
        get => _isPlayingAudio;
        set
        {
            if (_isPlayingAudio != value)
            {
                _isPlayingAudio = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AudioButtonText));
                OnPropertyChanged(nameof(ShowAudioIndicator));
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (_isLoading != value)
            {
                _isLoading = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusBadge));
            }
        }
    }

    public bool IsReaderMode
    {
        get => _isReaderMode;
        set { if (_isReaderMode != value) { _isReaderMode = value; OnPropertyChanged(); } }
    }

    public TabSleepState SleepState
    {
        get => _sleepState;
        set
        {
            if (_sleepState != value)
            {
                _sleepState = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusBadge));
                OnPropertyChanged(nameof(IsSleepingOrUnloaded));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public int BlockedAdsCount
    {
        get => _blockedAdsCount;
        set { if (_blockedAdsCount != value) { _blockedAdsCount = value; OnPropertyChanged(); } }
    }

    public double VideoSpeed
    {
        get => _videoSpeed;
        set { if (Math.Abs(_videoSpeed - value) > 0.01) { _videoSpeed = value; OnPropertyChanged(); } }
    }

    public int VolumeBoostPercent
    {
        get => _volumeBoostPercent;
        set { if (_volumeBoostPercent != value) { _volumeBoostPercent = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public ImageSource? Favicon
    {
        get => _favicon;
        set
        {
            _favicon = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasFavicon));
        }
    }

    [JsonIgnore]
    public bool HasFavicon => _favicon != null;

    [JsonIgnore]
    public DateTime LastActiveUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore]
    public WebView2? WebView { get; set; }

    [JsonIgnore]
    public bool IsWebViewInitialized { get; set; }

    [JsonIgnore]
    public bool IsSleepingOrUnloaded => SleepState != TabSleepState.Active;

    [JsonIgnore]
    public bool ShowAudioIndicator => IsPlayingAudio || IsMuted;

    [JsonIgnore]
    public string AudioButtonText => IsMuted ? "🔇" : "🔊";

    [JsonIgnore]
    public string StatusBadge
    {
        get
        {
            if (IsLoading) return "⟳";
            var prefix = IsIncognito ? "🔒" : "";
            return SleepState switch
            {
                TabSleepState.Frozen => prefix + "❄",
                TabSleepState.Unloaded => prefix + "○",
                _ => prefix
            };
        }
    }

    [JsonIgnore]
    public string InitialLetter
    {
        get
        {
            if (Uri.TryCreate(Url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                var h = uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(h)) return h[..1].ToUpperInvariant();
            }
            return string.IsNullOrWhiteSpace(Title) ? "•" : Title.Trim()[..1].ToUpperInvariant();
        }
    }

    [JsonIgnore]
    public string HostDisplay
    {
        get
        {
            if (Uri.TryCreate(Url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
                return uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase);
            return Url;
        }
    }

    [JsonIgnore]
    public string TooltipText
    {
        get
        {
            var state = SleepState switch
            {
                TabSleepState.Frozen => "Đang đóng băng nhẹ (Frozen - tiết kiệm CPU/RAM)",
                TabSleepState.Unloaded => "Chưa nạp / Đã xả sạch RAM (0 MB)",
                _ => "Đang hoạt động"
            };
            var inc = IsIncognito ? " [Ẩn danh]" : "";
            return $"{Title}{inc}\n{Url}\nTrạng thái: {state}";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class SavedTabState
{
    public string Title { get; set; } = "Tab mới";
    public string Url { get; set; } = "https://www.google.com";
    public string SpaceId { get; set; } = "personal";
    public bool IsPinned { get; set; }
}

public class SessionData
{
    public string ActiveSpaceId { get; set; } = "personal";
    public int SelectedTabIndex { get; set; } = 0;
    public List<FavoriteTile> Favorites { get; set; } = new();
    public List<SavedTabState> Tabs { get; set; } = new();
}

public class AppSettings
{
    public string ThemeMode { get; set; } = "Light"; // Light | Dark | System
    public string SearchEngine { get; set; } = "Google"; // Google | DuckDuckGo
    public string HomePage { get; set; } = "https://www.google.com";
    public int AutoSleepMinutes { get; set; } = 5; // 0 = off
    public bool RestoreSessionOnStartup { get; set; } = true;
    public bool EnableTabSounds { get; set; } = true;
    public bool AdBlockEnabled { get; set; } = true;
    public HashSet<string> AdBlockAllowedDomains { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool PopupBlockerEnabled { get; set; } = true;
    public HashSet<string> PopupAllowedDomains { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool CleanTrackingUrls { get; set; } = true;
    public bool BlockBackgroundAutoplay { get; set; } = true;
    public bool SponsorBlockEnabled { get; set; } = true;
    public bool ReturnYouTubeDislikeEnabled { get; set; } = true;
    public bool HideYouTubeShorts { get; set; } = false;
    public bool GlobalForceDarkWeb { get; set; } = false;
    public HashSet<string> ForceDarkDomains { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DisabledDarkDomains { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string DownloadsDirectory { get; set; } = "";
    public string SidePanelUrl { get; set; } = "https://translate.google.com/?sl=auto&tl=vi&op=translate";
    public string LockPin { get; set; } = ""; // Empty = no PIN, or 4-8 digits
    public bool SidebarCompact { get; set; } = false;
    public bool AlwaysOnTop { get; set; } = false;
    public bool WindowMaximized { get; set; } = true;
    public double WindowWidth { get; set; } = 1120;
    public double WindowHeight { get; set; } = 680;
    public string UpdateGitHubRepo { get; set; } = "doankietgemini-dotcom/LiteBrowser";
    public bool CheckUpdateOnStartup { get; set; } = true;
}

public class BookmarkItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Folder { get; set; } = "Chung";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public class HistoryItem
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public DateTime VisitedAt { get; set; } = DateTime.Now;
}

public class SavedCredential : INotifyPropertyChanged
{
    private bool _isPasswordVisible;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Domain { get; set; } = "";
    public string OriginUrl { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public bool IsPasswordVisible
    {
        get => _isPasswordVisible;
        set
        {
            if (_isPasswordVisible != value)
            {
                _isPasswordVisible = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayPassword));
                OnPropertyChanged(nameof(ToggleVisibilityText));
            }
        }
    }

    [JsonIgnore]
    public string DisplayPassword => IsPasswordVisible ? Password : new string('•', Math.Clamp(Password.Length, 6, 12));

    [JsonIgnore]
    public string ToggleVisibilityText => IsPasswordVisible ? "🙈" : "👁";

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class UserScriptRule : INotifyPropertyChanged
{
    private bool _isEnabled = true;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Quy tắc mới";
    public string DomainPattern { get; set; } = "*"; // e.g. youtube.com or *
    public string Css { get; set; } = "";
    public string Js { get; set; } = "";
    public bool IsEnabled
    {
        get => _isEnabled;
        set { if (_isEnabled != value) { _isEnabled = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class DownloadTaskItem : INotifyPropertyChanged
{
    private string _fileName = "";
    private double _progressPercent;
    private string _statusText = "Đang chuẩn bị...";
    private string _speedText = "";
    private bool _isCompleted;
    private bool _isFailed;
    private bool _isCancelled;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SourceUrl { get; set; } = "";
    public string TargetPath { get; set; } = "";
    public bool IsVideoDownload { get; set; }

    public string FileName
    {
        get => _fileName;
        set { _fileName = value; OnPropertyChanged(); }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        set { if (Math.Abs(_progressPercent - value) > 0.05) { _progressPercent = value; OnPropertyChanged(); } }
    }

    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; OnPropertyChanged(); }
    }

    public string SpeedText
    {
        get => _speedText;
        set { _speedText = value; OnPropertyChanged(); }
    }

    public bool IsCompleted
    {
        get => _isCompleted;
        set { _isCompleted = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanCancel)); }
    }

    public bool IsFailed
    {
        get => _isFailed;
        set { _isFailed = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanCancel)); }
    }

    public bool IsCancelled
    {
        get => _isCancelled;
        set { _isCancelled = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanCancel)); }
    }

    public bool CanCancel => !IsCompleted && !IsFailed && !IsCancelled;

    [JsonIgnore]
    public Action? CancelAction { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
