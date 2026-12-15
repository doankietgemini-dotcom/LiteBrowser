using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using LiteBrowser.Helpers;
using LiteBrowser.Models;

namespace LiteBrowser.Services;

public class ProfileManagerService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static readonly string[] PresetAccentColors =
    {
        "#4F46E5", "#0284C7", "#059669", "#D97706", "#E11D48", "#7C3AED", "#0D9488", "#2563EB"
    };

    public ProfilesRegistry Registry { get; private set; } = new();

    public void Load()
    {
        PortablePaths.EnsureDirectories();

        if (File.Exists(PortablePaths.ProfilesRegistryFile))
        {
            try
            {
                var raw = File.ReadAllText(PortablePaths.ProfilesRegistryFile, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize<ProfilesRegistry>(raw, JsonOpts);
                if (parsed != null && parsed.Profiles.Count > 0)
                {
                    Registry = parsed;
                    LoadAvatarImages();
                    return;
                }
            }
            catch { }
        }

        // First-time migration: preserve existing user profile as "default"
        Registry = new ProfilesRegistry
        {
            ShowOnStartup = true,
            LastProfileId = "default",
            Profiles = new List<BrowserProfile>
            {
                new()
                {
                    Id = "default",
                    Name = "Hồ sơ chính",
                    Subtitle = "Cá nhân (Mặc định)",
                    AccentHex = "#4F46E5",
                    CreatedAt = DateTime.Now
                }
            }
        };
        Save();
        LoadAvatarImages();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(PortablePaths.DataDir);
            var json = JsonSerializer.Serialize(Registry, JsonOpts);
            File.WriteAllText(PortablePaths.ProfilesRegistryFile, json, Encoding.UTF8);
        }
        catch { }
    }

    public BrowserProfile GetByIdOrDefault(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var found = Registry.Profiles.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (found != null) return found;
        }
        return Registry.Profiles.FirstOrDefault(p => p.Id.Equals(Registry.LastProfileId, StringComparison.OrdinalIgnoreCase))
               ?? Registry.Profiles.First();
    }

    public BrowserProfile CreateProfile(string name, string subtitle, string accentHex, string? sourceAvatarPath)
    {
        var id = "p_" + Guid.NewGuid().ToString("N")[..10];
        var profile = new BrowserProfile
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(name) ? $"Hồ sơ {Registry.Profiles.Count + 1}" : name.Trim(),
            Subtitle = string.IsNullOrWhiteSpace(subtitle) ? "Tài khoản riêng" : subtitle.Trim(),
            AccentHex = string.IsNullOrWhiteSpace(accentHex) ? PresetAccentColors[Registry.Profiles.Count % PresetAccentColors.Length] : accentHex,
            CreatedAt = DateTime.Now
        };

        var dir = PortablePaths.GetProfileDirectory(id);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "WebView2Profile"));

        if (!string.IsNullOrWhiteSpace(sourceAvatarPath) && File.Exists(sourceAvatarPath))
        {
            CopyAvatarToProfile(profile, sourceAvatarPath);
        }

        Registry.Profiles.Add(profile);
        Save();
        LoadAvatarImage(profile);
        return profile;
    }

    public void UpdateProfile(BrowserProfile profile, string name, string subtitle, string accentHex, string? newSourceAvatarPath, bool clearAvatar = false)
    {
        profile.Name = string.IsNullOrWhiteSpace(name) ? profile.Name : name.Trim();
        profile.Subtitle = subtitle.Trim();
        if (!string.IsNullOrWhiteSpace(accentHex)) profile.AccentHex = accentHex;

        if (clearAvatar)
        {
            profile.AvatarFileName = "";
            profile.AvatarImage = null;
        }
        else if (!string.IsNullOrWhiteSpace(newSourceAvatarPath) && File.Exists(newSourceAvatarPath))
        {
            CopyAvatarToProfile(profile, newSourceAvatarPath);
        }

        Save();
        LoadAvatarImage(profile);
    }

    public bool DeleteProfile(BrowserProfile profile)
    {
        if (Registry.Profiles.Count <= 1) return false; // Always keep at least 1 profile
        Registry.Profiles.Remove(profile);

        if (Registry.LastProfileId.Equals(profile.Id, StringComparison.OrdinalIgnoreCase))
        {
            Registry.LastProfileId = Registry.Profiles.First().Id;
        }
        Save();

        // Only delete subfolder for non-default profiles (never delete root DataDir!)
        if (!profile.Id.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var dir = PortablePaths.GetProfileDirectory(profile.Id);
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch { }
        }
        return true;
    }

    private static void CopyAvatarToProfile(BrowserProfile profile, string sourceImagePath)
    {
        try
        {
            var dir = PortablePaths.GetProfileDirectory(profile.Id);
            Directory.CreateDirectory(dir);
            var ext = Path.GetExtension(sourceImagePath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
            var fileName = $"avatar_{DateTime.Now:yyyyMMddHHmmss}{ext}";
            var dest = Path.Combine(dir, fileName);
            File.Copy(sourceImagePath, dest, overwrite: true);
            profile.AvatarFileName = fileName;
        }
        catch { }
    }

    public void LoadAvatarImages()
    {
        foreach (var p in Registry.Profiles)
            LoadAvatarImage(p);
    }

    public static void LoadAvatarImage(BrowserProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.AvatarFileName))
        {
            profile.AvatarImage = null;
            return;
        }

        try
        {
            var fullPath = Path.Combine(PortablePaths.GetProfileDirectory(profile.Id), profile.AvatarFileName);
            if (!File.Exists(fullPath))
            {
                profile.AvatarImage = null;
                return;
            }

            var bytes = File.ReadAllBytes(fullPath);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 180;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            profile.AvatarImage = bmp;
        }
        catch
        {
            profile.AvatarImage = null;
        }
    }
}
