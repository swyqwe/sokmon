using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MonitorProfileSwitcher.Models;

namespace MonitorProfileSwitcher.Services;

/// <summary>Az alkalmazás tartós beállításai (%AppData%\MonitorProfileSwitcher\settings.json).</summary>
public sealed class AppSettings
{
    public string? LastActiveProfileName { get; set; }

    /// <summary>"Light" vagy "Dark"; ha üres, a Windows alkalmazás-témáját követjük.</summary>
    public string? Theme { get; set; }
}

/// <summary>
/// Profilok JSON mentése, betöltése, törlése és átnevezése a
/// %AppData%\MonitorProfileSwitcher\Profiles\ mappában.
/// </summary>
public sealed class ProfileRepository
{
    private const int MaxFileNameLength = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public ProfileRepository()
    {
        RootDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MonitorProfileSwitcher");
        ProfilesDirectory = Path.Combine(RootDirectory, "Profiles");
        SettingsFilePath = Path.Combine(RootDirectory, "settings.json");
        EnsureDirectories();
    }

    public string RootDirectory { get; }

    public string ProfilesDirectory { get; }

    public string SettingsFilePath { get; }

    /// <summary>Az utoljára sikeresen betöltött (és megtartott) profil neve.</summary>
    public string? LastActiveProfileName
    {
        get => LoadSettings().LastActiveProfileName;
        set => UpdateSettings(s => s.LastActiveProfileName = value);
    }

    /// <summary>Az alkalmazás beállításai (settings.json). Hiba esetén alapértelmezett értékeket ad vissza.</summary>
    public AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsFilePath, Encoding.UTF8), JsonOptions)
                       ?? new AppSettings();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine($"Beállítások olvasása sikertelen: {ex}");
        }

        return new AppSettings();
    }

    /// <summary>Beolvassa, módosítja és visszaírja a beállításokat (a többi mező megmarad).</summary>
    public void UpdateSettings(Action<AppSettings> update)
    {
        try
        {
            var settings = LoadSettings();
            update(settings);
            EnsureDirectories();
            WriteAtomic(SettingsFilePath, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Beállítások mentése sikertelen: {ex}");
        }
    }

    /// <summary>Betölti az összes profilt. A hibás fájlokat kihagyja, és a hibákat az <paramref name="errors"/> listába gyűjti.</summary>
    public IReadOnlyList<DisplayProfile> LoadAll(out List<string> errors)
    {
        errors = new List<string>();
        var result = new List<DisplayProfile>();

        try
        {
            EnsureDirectories();
            foreach (var file in Directory.EnumerateFiles(ProfilesDirectory, "*.json"))
            {
                try
                {
                    result.Add(Load(file));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"A profilok mappája nem olvasható ({ProfilesDirectory}): {ex.Message}");
        }

        return result
            .OrderBy(p => p.ProfileName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public DisplayProfile Load(string filePath)
    {
        var json = File.ReadAllText(filePath, Encoding.UTF8);
        var profile = JsonSerializer.Deserialize<DisplayProfile>(json, JsonOptions)
                      ?? throw new InvalidDataException("A fájl üres vagy nem profil formátumú.");

        if (string.IsNullOrWhiteSpace(profile.ProfileName))
        {
            profile.ProfileName = Path.GetFileNameWithoutExtension(filePath);
        }

        profile.Monitors ??= new List<MonitorConfig>();
        foreach (var monitor in profile.Monitors)
        {
            monitor.DevicePath ??= string.Empty;
            monitor.FriendlyName ??= string.Empty;
            monitor.EdidId ??= string.Empty;
        }

        profile.FilePath = filePath;
        return profile;
    }

    public DisplayProfile? FindByName(string name)
    {
        var path = GetFilePathForName(name);
        return File.Exists(path) ? Load(path) : null;
    }

    public bool Exists(string profileName) => File.Exists(GetFilePathForName(profileName));

    /// <summary>Profil mentése. Ha <paramref name="overwrite"/> hamis és már létezik ilyen nevű profil, kivételt dob.</summary>
    public void Save(DisplayProfile profile, bool overwrite)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ValidateName(profile.ProfileName);
        EnsureDirectories();

        var path = GetFilePathForName(profile.ProfileName);
        if (!overwrite && File.Exists(path))
        {
            throw new InvalidOperationException($"Már létezik „{profile.ProfileName}” nevű profil.");
        }

        var json = JsonSerializer.Serialize(profile, JsonOptions);
        WriteAtomic(path, json);
        profile.FilePath = path;
    }

    public void Rename(DisplayProfile profile, string newName)
    {
        ArgumentNullException.ThrowIfNull(profile);
        newName = newName.Trim();
        ValidateName(newName);

        var oldPath = profile.FilePath ?? GetFilePathForName(profile.ProfileName);
        var newPath = GetFilePathForName(newName);
        var samePath = string.Equals(Path.GetFullPath(oldPath), Path.GetFullPath(newPath), StringComparison.OrdinalIgnoreCase);

        if (!samePath && File.Exists(newPath))
        {
            throw new InvalidOperationException($"Már létezik „{newName}” nevű profil.");
        }

        var oldName = profile.ProfileName;
        profile.ProfileName = newName;
        try
        {
            var json = JsonSerializer.Serialize(profile, JsonOptions);
            if (samePath)
            {
                // Csak kis-/nagybetű eltérés: átmeneti fájlon keresztül nevezzük át, hogy a fájlnév is frissüljön.
                var temp = oldPath + ".renaming";
                File.Move(oldPath, temp, overwrite: true);
                WriteAtomic(newPath, json);
                File.Delete(temp);
            }
            else
            {
                WriteAtomic(newPath, json);
                if (File.Exists(oldPath))
                {
                    File.Delete(oldPath);
                }
            }

            profile.FilePath = newPath;
        }
        catch
        {
            profile.ProfileName = oldName;
            throw;
        }

        if (string.Equals(LastActiveProfileName, oldName, StringComparison.CurrentCultureIgnoreCase))
        {
            LastActiveProfileName = newName;
        }
    }

    public void Delete(DisplayProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var path = profile.FilePath ?? GetFilePathForName(profile.ProfileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        if (string.Equals(LastActiveProfileName, profile.ProfileName, StringComparison.CurrentCultureIgnoreCase))
        {
            LastActiveProfileName = null;
        }
    }

    public void OpenProfilesFolder()
    {
        EnsureDirectories();
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{ProfilesDirectory}\"",
            UseShellExecute = true,
        });
    }

    public string GetFilePathForName(string profileName) =>
        Path.Combine(ProfilesDirectory, SanitizeFileName(profileName) + ".json");

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var c in name.Trim())
        {
            builder.Append(invalid.Contains(c) ? '_' : c);
        }

        var result = builder.ToString().Trim().TrimEnd('.');
        if (result.Length > MaxFileNameLength)
        {
            result = result[..MaxFileNameLength];
        }

        return string.IsNullOrWhiteSpace(result) ? "profil" : result;
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A profil neve nem lehet üres.");
        }

        if (name.Trim().Length > MaxFileNameLength)
        {
            throw new ArgumentException($"A profil neve legfeljebb {MaxFileNameLength} karakter lehet.");
        }
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(ProfilesDirectory);
    }

    private static void WriteAtomic(string path, string content)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
    }
}
