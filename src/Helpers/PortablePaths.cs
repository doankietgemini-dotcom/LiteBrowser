using System;
using System.IO;
using System.Runtime.InteropServices;

namespace LiteBrowser.Helpers;

public static class PortablePaths
{
    public static string RootDir { get; }
    public static string DataDir { get; }
    public static string ProfilesRootDir { get; }
    public static string ToolsDir { get; }
    public static string LegacyPortableDownloadsDir { get; }
    public static string DefaultDownloadsDir { get; }

    // Shared across all profiles
    public static string ProfilesRegistryFile => Path.Combine(DataDir, "profiles.json");
    public static string AdBlockFile => Path.Combine(DataDir, "adblock.txt");
    public static string YtDlpExe => Path.Combine(ToolsDir, "yt-dlp.exe");
    public static string FfmpegExe => Path.Combine(ToolsDir, "ffmpeg.exe");
    public static string ReadabilityJsFile => Path.Combine(ToolsDir, "Readability.js");

    // Active profile-scoped paths (isolated per profile!)
    public static string ActiveProfileId { get; private set; } = "default";
    public static bool IsGuestSession { get; private set; }
    public static string ActiveProfileDir { get; private set; }

    public static string WebViewProfileDir => Path.Combine(ActiveProfileDir, "WebView2Profile");
    public static string SettingsFile => Path.Combine(ActiveProfileDir, "settings.json");
    public static string SessionFile => Path.Combine(ActiveProfileDir, "session.json");
    public static string BookmarksFile => Path.Combine(ActiveProfileDir, "bookmarks.json");
    public static string HistoryFile => Path.Combine(ActiveProfileDir, "history.json");
    public static string UserScriptsFile => Path.Combine(ActiveProfileDir, "userscripts.json");
    public static string NotesFile => Path.Combine(ActiveProfileDir, "notes.md");
    public static string PasswordsFile => Path.Combine(ActiveProfileDir, "passwords.dat");

    static PortablePaths()
    {
        RootDir = ResolvePortableRoot();
        DataDir = Path.Combine(RootDir, "Data");
        ProfilesRootDir = Path.Combine(DataDir, "Profiles");
        ToolsDir = Path.Combine(DataDir, "Tools");
        LegacyPortableDownloadsDir = Path.Combine(DataDir, "Downloads");
        DefaultDownloadsDir = ResolveSystemDownloadsDir();
        ActiveProfileDir = DataDir; // Default profile uses existing DataDir (preserves existing logins!)

        EnsureDirectories();
    }

    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    private static string ResolveSystemDownloadsDir()
    {
        try
        {
            var guid = FolderIdDownloads;
            if (SHGetKnownFolderPath(ref guid, 0, IntPtr.Zero, out var ptr) == 0 && ptr != IntPtr.Zero)
            {
                try
                {
                    var path = Marshal.PtrToStringUni(ptr);
                    if (!string.IsNullOrWhiteSpace(path))
                        return path;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(ptr);
                }
            }
        }
        catch { }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
            return Path.Combine(userProfile, "Downloads");

        return LegacyPortableDownloadsDir;
    }

    public static string GetProfileDirectory(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId) || profileId.Equals("default", StringComparison.OrdinalIgnoreCase))
            return DataDir;

        return Path.Combine(ProfilesRootDir, profileId);
    }

    public static void ActivateProfile(string profileId, bool isGuest = false)
    {
        IsGuestSession = isGuest;
        if (isGuest)
        {
            ActiveProfileId = "guest";
            ActiveProfileDir = Path.Combine(ProfilesRootDir, "_guest_" + Environment.ProcessId);
        }
        else
        {
            ActiveProfileId = string.IsNullOrWhiteSpace(profileId) ? "default" : profileId;
            ActiveProfileDir = GetProfileDirectory(ActiveProfileId);
        }

        EnsureDirectories();
    }

    public static void CleanupGuestDirectory()
    {
        if (!IsGuestSession) return;
        try
        {
            if (Directory.Exists(ActiveProfileDir))
                Directory.Delete(ActiveProfileDir, recursive: true);
        }
        catch { }
    }

    private static string ResolvePortableRoot()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var current = new DirectoryInfo(baseDir);

        // 1. Check existing dev/portable folder layout (e.g. App\LiteBrowser.exe with sibling ..\Data)
        for (int i = 0; i < 6 && current != null; i++)
        {
            var candidateData = Path.Combine(current.FullName, "Data");
            var candidateSrc = Path.Combine(current.FullName, "src");
            var candidateApp = Path.Combine(current.FullName, "App");
            if (Directory.Exists(candidateData) && (Directory.Exists(candidateSrc) || Directory.Exists(candidateApp)))
            {
                return current.FullName;
            }
            current = current.Parent;
        }

        // 2. If running from a folder named "App", prefer parent if writable
        var dirInfo = new DirectoryInfo(baseDir);
        if (dirInfo.Name.Equals("App", StringComparison.OrdinalIgnoreCase) && dirInfo.Parent != null && IsDirectoryWritable(dirInfo.Parent.FullName))
        {
            return dirInfo.Parent.FullName;
        }

        // 3. Installed via Setup.exe on another PC:
        //    - If installed inside Program Files (read-only for standard users), store Data cleanly in %LocalAppData%\LiteBrowser
        //    - If installed on D:\LiteBrowser, E:\LiteBrowser, etc. (writable), keep 100% Portable right inside the install folder!
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        bool inProgramFiles =
            (!string.IsNullOrEmpty(pf) && baseDir.StartsWith(pf, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(pf86) && baseDir.StartsWith(pf86, StringComparison.OrdinalIgnoreCase));

        if (!inProgramFiles && IsDirectoryWritable(baseDir))
        {
            return baseDir;
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiteBrowser");
    }

    private static bool IsDirectoryWritable(string dirPath)
    {
        try
        {
            Directory.CreateDirectory(dirPath);
            var probe = Path.Combine(dirPath, ".write_test_" + Environment.ProcessId);
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ProfilesRootDir);
        Directory.CreateDirectory(ToolsDir);
        Directory.CreateDirectory(DefaultDownloadsDir);
        Directory.CreateDirectory(ActiveProfileDir);
        Directory.CreateDirectory(WebViewProfileDir);
    }
}
