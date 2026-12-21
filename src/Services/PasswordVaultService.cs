using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiteBrowser.Helpers;
using LiteBrowser.Models;

namespace LiteBrowser.Services;

public class PasswordVaultService
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LiteBrowser-DPAPI-Vault-v1-Entropy");
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public List<SavedCredential> Credentials { get; private set; } = new();

    public void Load()
    {
        Credentials.Clear();
        if (PortablePaths.IsGuestSession) return;
        if (!File.Exists(PortablePaths.PasswordsFile)) return;

        try
        {
            byte[] encrypted = File.ReadAllBytes(PortablePaths.PasswordsFile);
            if (encrypted.Length == 0) return;

            byte[] plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(plain);
            var loaded = JsonSerializer.Deserialize<List<SavedCredential>>(json, JsonOpts);
            if (loaded != null)
            {
                Credentials = loaded;
            }
        }
        catch
        {
            // Corrupted or different Windows user context
            Credentials = new List<SavedCredential>();
        }
    }

    public void Save()
    {
        if (PortablePaths.IsGuestSession) return;

        try
        {
            var dir = Path.GetDirectoryName(PortablePaths.PasswordsFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(Credentials, JsonOpts);
            byte[] plain = Encoding.UTF8.GetBytes(json);
            byte[] encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(PortablePaths.PasswordsFile, encrypted);
        }
        catch { }
    }

    public bool HasExactMatch(string urlOrDomain, string username, string password)
    {
        var domain = NormalizeDomain(urlOrDomain);
        if (string.IsNullOrEmpty(domain)) return true;

        return Credentials.Any(c =>
            DomainsMatch(c.Domain, domain) &&
            string.Equals(c.Username, username, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Password, password, StringComparison.Ordinal));
    }

    public (SavedCredential Item, bool WasUpdated) Upsert(string urlOrDomain, string username, string password, string note = "")
    {
        var domain = NormalizeDomain(urlOrDomain);
        var originUrl = urlOrDomain.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? urlOrDomain
            : $"https://{domain}";

        var existing = Credentials.FirstOrDefault(c =>
            string.Equals(c.Domain, domain, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Username, username, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            existing.Password = password;
            existing.OriginUrl = originUrl;
            if (!string.IsNullOrWhiteSpace(note)) existing.Note = note.Trim();
            existing.UpdatedAt = DateTime.Now;
            Save();
            return (existing, true);
        }

        var created = new SavedCredential
        {
            Domain = domain,
            OriginUrl = originUrl,
            Username = username.Trim(),
            Password = password,
            Note = note.Trim(),
            UpdatedAt = DateTime.Now
        };
        Credentials.Insert(0, created);
        Save();
        return (created, false);
    }

    public void Remove(SavedCredential cred)
    {
        Credentials.Remove(cred);
        Save();
    }

    public List<SavedCredential> GetMatchesForUrl(string? url)
    {
        var domain = NormalizeDomain(url);
        if (string.IsNullOrEmpty(domain)) return new List<SavedCredential>();

        return Credentials
            .Where(c => DomainsMatch(c.Domain, domain))
            .OrderByDescending(c => string.Equals(c.Domain, domain, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(c => c.UpdatedAt)
            .ToList();
    }

    /// <summary>
    /// Generates a cryptographically strong password guaranteed to contain uppercase, lowercase, digits, and symbols.
    /// </summary>
    public static string GenerateStrongPassword(int length = 16)
    {
        length = Math.Clamp(length, 12, 32);
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!@#$%^&*-_+=?";
        const string all = upper + lower + digits + symbols;

        var chars = new char[length];
        chars[0] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        chars[1] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        chars[3] = symbols[RandomNumberGenerator.GetInt32(symbols.Length)];

        for (int i = 4; i < length; i++)
        {
            chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        }

        // Cryptographic Fisher-Yates shuffle
        for (int i = length - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);
    }

    /// <summary>
    /// Imports standard Chrome / Edge exported passwords CSV (name,url,username,password,note).
    /// </summary>
    public (int Added, int Updated, string Message) ImportFromChromeCsv(string csvFilePath)
    {
        if (!File.Exists(csvFilePath))
            return (0, 0, "Không tìm thấy file CSV.");

        try
        {
            var raw = File.ReadAllText(csvFilePath, Encoding.UTF8);
            var rows = ParseCsvRows(raw);
            if (rows.Count < 2)
                return (0, 0, "File CSV trống hoặc không đúng định dạng mật khẩu Chrome.");

            var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
            int urlIdx = header.FindIndex(h => h == "url" || h == "origin_url" || h == "website");
            int userIdx = header.FindIndex(h => h == "username" || h == "user" || h == "login");
            int passIdx = header.FindIndex(h => h == "password" || h == "pass");
            int nameIdx = header.FindIndex(h => h == "name" || h == "note" || h == "title");

            if (urlIdx < 0 || userIdx < 0 || passIdx < 0)
                return (0, 0, "File CSV thiếu cột url / username / password chuẩn của Chrome.");

            int added = 0, updated = 0;
            for (int i = 1; i < rows.Count; i++)
            {
                var cols = rows[i];
                if (cols.Count <= Math.Max(urlIdx, Math.Max(userIdx, passIdx))) continue;

                var url = cols[urlIdx].Trim();
                var user = cols[userIdx].Trim();
                var pass = cols[passIdx];
                var note = (nameIdx >= 0 && nameIdx < cols.Count) ? cols[nameIdx].Trim() : "";

                if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(pass)) continue;
                var domain = NormalizeDomain(url);
                if (string.IsNullOrEmpty(domain)) continue;

                var (_, wasUpdated) = Upsert(url, user, pass, note);
                if (wasUpdated) updated++; else added++;
            }

            return (added, updated, $"✅ Đã nhập xong từ CSV Chrome: +{added} mới, cập nhật {updated} mục (đã mã hóa DPAPI)!");
        }
        catch (Exception ex)
        {
            return (0, 0, $"Lỗi đọc file CSV: {ex.Message}");
        }
    }

    public static string NormalizeDomain(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var s = input.Trim();
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        }
        if (Uri.TryCreate("https://" + s, UriKind.Absolute, out var uri2) && !string.IsNullOrWhiteSpace(uri2.Host))
        {
            return uri2.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        }
        return s.ToLowerInvariant();
    }

    private static bool DomainsMatch(string storedDomain, string pageDomain)
    {
        if (string.IsNullOrEmpty(storedDomain) || string.IsNullOrEmpty(pageDomain)) return false;
        if (string.Equals(storedDomain, pageDomain, StringComparison.OrdinalIgnoreCase)) return true;

        var rootA = GetRootDomain(storedDomain);
        var rootB = GetRootDomain(pageDomain);
        return !string.IsNullOrEmpty(rootA) && string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetRootDomain(string host)
    {
        var parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2) return host;
        if (parts.Length >= 3 && parts[^1].Length == 2 && parts[^2].Length <= 3)
            return $"{parts[^3]}.{parts[^2]}.{parts[^1]}";
        return $"{parts[^2]}.{parts[^1]}";
    }

    private static List<List<string>> ParseCsvRows(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
            }
            else
            {
                if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == ',')
                {
                    row.Add(field.ToString());
                    field.Clear();
                }
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    row.Add(field.ToString());
                    field.Clear();
                    if (row.Any(x => !string.IsNullOrEmpty(x))) rows.Add(row);
                    row = new List<string>();
                }
                else
                {
                    field.Append(c);
                }
            }
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            if (row.Any(x => !string.IsNullOrEmpty(x))) rows.Add(row);
        }
        return rows;
    }
}
