using System.Text.Json;

namespace JellyfinNormalizer;

public class AppConfig
{
    public string Url { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public List<string> Languages { get; set; } = new();
    /// <summary>Empty = all libraries.</summary>
    public List<string> Libraries { get; set; } = new();
    /// <summary>"FROM=TO" entries translating Jellyfin paths to local ones.</summary>
    public List<string> PathMaps { get; set; } = new();
    public bool Subtitles { get; set; }
    public bool Backup { get; set; }
    public bool IgnoreUndefined { get; set; }
    public bool RemoveAudio { get; set; }
    public bool RemoveCommentary { get; set; }
    public bool RemoveHearingImpaired { get; set; }
    public bool RemoveSubtitles { get; set; }
    public bool RemoveSubsIfNoneSelected { get; set; }
    public string RadarrUrl { get; set; } = "";
    public string RadarrKey { get; set; } = "";
    public string SonarrUrl { get; set; } = "";
    public string SonarrKey { get; set; } = "";
    public string FFmpeg { get; set; } = "";
    public string MkvPropEdit { get; set; } = "";
    /// <summary>Custom report file. Empty = automatic (saved under the app data reports folder).</summary>
    public string Report { get; set; } = "";

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JellyfinNormalizer", "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception ex) { Console.Error.WriteLine($"Ignoring unreadable config {FilePath}: {ex.Message}"); }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        // The file holds the API key: keep it private to this user where the OS supports it.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
