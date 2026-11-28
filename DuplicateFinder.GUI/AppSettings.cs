using System.IO;
using System.Text.Json;

namespace DuplicateFinder.GUI;

/// <summary>
/// Tiny per-user preferences file (%LocalAppData%\DuplicateFinder\settings.json).
/// Any read/write problem silently falls back to defaults — preferences are a
/// convenience, never a reason to block the app.
/// </summary>
internal sealed class AppSettings
{
    public static string AppDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DuplicateFinder");

    public static string DefaultCachePath { get; } =
        Path.Combine(AppDataDirectory, "hash-cache.db");

    private static string SettingsPath => Path.Combine(AppDataDirectory, "settings.json");

    public bool UseCache { get; set; } = true;
    public string CachePath { get; set; } = DefaultCachePath;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
                if (settings is not null)
                {
                    if (string.IsNullOrWhiteSpace(settings.CachePath))
                        settings.CachePath = DefaultCachePath;
                    return settings;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // fall back to defaults.
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppDataDirectory);
            File.WriteAllText(SettingsPath,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // preferences are best effort.
        }
    }
}
