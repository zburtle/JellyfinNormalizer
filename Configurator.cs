using System.Text;

namespace JellyfinNormalizer;

/// <summary>Interactive setup: asks for each setting, showing the current value as the default.</summary>
public static class Configurator
{
    public static async Task<AppConfig> RunAsync(AppConfig cfg)
    {
        Console.WriteLine("JellyfinNormalizer setup. Press Enter to keep the value in [brackets].");
        Console.WriteLine();

        // 1. Server + key, verified by listing libraries.
        List<Library> libs;
        while (true)
        {
            cfg.Url = Ask("Jellyfin URL (e.g. http://localhost:8096)", cfg.Url);
            cfg.ApiKey = AskSecret("API key (Dashboard > API Keys)", cfg.ApiKey);
            try
            {
                using var jf = new JellyfinClient(cfg.Url, cfg.ApiKey);
                libs = await jf.GetLibrariesAsync();
                Console.WriteLine($"Connected. Found {libs.Count} libraries.");
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not connect: {ex.Message}");
                if (!AskYesNo("Try again?", true)) { libs = new(); break; }
            }
        }

        // 2. Libraries
        if (libs.Count > 0)
        {
            Console.WriteLine();
            for (var i = 0; i < libs.Count; i++)
                Console.WriteLine($"  {i + 1}. {libs[i].Name} [{libs[i].CollectionType ?? "mixed"}]");
            var current = cfg.Libraries.Count == 0 ? "all" : string.Join(",", cfg.Libraries);
            while (true)
            {
                var ans = Ask("Libraries to process: numbers separated by commas, or 'all'", current);
                if (ans.Equals("all", StringComparison.OrdinalIgnoreCase)) { cfg.Libraries = new(); break; }
                var picked = new List<string>();
                var ok = true;
                foreach (var part in Split(ans))
                {
                    if (int.TryParse(part, out var n) && n >= 1 && n <= libs.Count) picked.Add(libs[n - 1].Name);
                    else if (libs.FirstOrDefault(l => l.Name.Equals(part, StringComparison.OrdinalIgnoreCase)) is { } l) picked.Add(l.Name);
                    else { Console.WriteLine($"  Not a library: {part}"); ok = false; }
                }
                if (ok && picked.Count > 0) { cfg.Libraries = picked.Distinct().ToList(); break; }
            }
        }

        // 3. Languages
        Console.WriteLine();
        while (true)
        {
            var ans = Ask("Wanted languages as three-letter codes in priority order (e.g. eng,jpn)", string.Join(",", cfg.Languages));
            var langs = Split(ans);
            if (langs.Count == 0) { Console.WriteLine("  At least one language is required."); continue; }
            var bad = langs.Where(l => !Languages.IsThreeLetterCode(l)).ToList();
            if (bad.Count > 0)
            {
                Console.WriteLine("  Use the three-letter code: " + string.Join(", ", bad.Select(b =>
                    Languages.IsKnown(b) ? $"{b} -> {Languages.Normalize(b)}" : $"{b} is not a three-letter code")));
                continue;
            }
            foreach (var l in langs.Where(l => !Languages.IsKnown(l)))
                Console.WriteLine($"  Note: '{l}' has no known alternatives; only tracks tagged exactly '{l}' will match.");
            cfg.Languages = langs;
            break;
        }

        // 3b. Untagged tracks
        Console.WriteLine();
        Console.WriteLine("Many files have tracks with no language tag (\"und\" = undetermined).");
        cfg.IgnoreUndefined = AskYesNo("Ignore untagged (und) tracks when scanning, so they are not reported?", cfg.IgnoreUndefined);

        // 4. Subtitles
        cfg.Subtitles = AskYesNo("When fixing, also move an existing default subtitle to a wanted language?", cfg.Subtitles);

        // 4b. Track removal (destructive)
        Console.WriteLine();
        Console.WriteLine("Track removal rewrites files with ffmpeg (no re-encoding). Tracks with an unknown language are always kept.");
        cfg.RemoveHearingImpaired = AskYesNo("Remove hearing-impaired (SDH/CC) subtitles? (kept if it is the only subtitle in a wanted language)", cfg.RemoveHearingImpaired);
        cfg.RemoveCommentary = AskYesNo("Remove commentary tracks (audio and subtitles, in any language)?", cfg.RemoveCommentary);
        cfg.RemoveAudio = AskYesNo("Remove audio tracks that are not in a wanted language?", cfg.RemoveAudio);
        cfg.RemoveSubtitles = AskYesNo("Remove subtitle tracks that are not in a wanted language?", cfg.RemoveSubtitles);
        if (!cfg.RemoveSubtitles)
            cfg.RemoveSubsIfNoneSelected = AskYesNo("Remove ALL subtitles from a file when none of them are in a wanted language?", cfg.RemoveSubsIfNoneSelected);
        else cfg.RemoveSubsIfNoneSelected = false; // already covered by removing every non-wanted subtitle

        // 5. Path maps (show a real example path from Jellyfin to help)
        Console.WriteLine();
        if (libs.Count > 0 && cfg.Url != "")
        {
            try
            {
                using var jf = new JellyfinClient(cfg.Url, cfg.ApiKey);
                var scope = cfg.Libraries.Count == 0 ? libs : libs.Where(l => cfg.Libraries.Contains(l.Name)).ToList();
                foreach (var lib in scope)
                {
                    var first = await FirstAsync(jf, lib);
                    if (first?.Path != null) { Console.WriteLine($"Example path as Jellyfin sees it: {first.Path}"); break; }
                }
            }
            catch { /* example is a nicety only */ }
        }
        if (AskYesNo("Does this computer see your media at a different path than Jellyfin does?", cfg.PathMaps.Count > 0))
        {
            Console.WriteLine("Enter path pairs; leave the Jellyfin path blank to finish. Existing: " +
                              (cfg.PathMaps.Count == 0 ? "none" : string.Join(" | ", cfg.PathMaps)));
            var maps = new List<string>();
            while (true)
            {
                var from = Ask("  Jellyfin path prefix (e.g. /media)", "");
                if (from == "") break;
                var to = Ask("  Same folder on this computer (e.g. D:\\Media)", "");
                if (to != "") maps.Add($"{from}={to}");
            }
            if (maps.Count > 0 || AskYesNo("Clear existing path maps?", false)) cfg.PathMaps = maps;
        }
        else cfg.PathMaps = new();

        // Optional: Radarr/Sonarr, used by 'replace' to fetch a release with the right audio language.
        Console.WriteLine("Radarr/Sonarr are optional (for 'replace'). Leave the URL blank to skip or clear.");
        cfg.RadarrUrl = Ask("Radarr URL (e.g. http://localhost:7878)", cfg.RadarrUrl);
        if (cfg.RadarrUrl != "") cfg.RadarrKey = AskSecret("Radarr API key (Settings > General)", cfg.RadarrKey); else cfg.RadarrKey = "";
        cfg.SonarrUrl = Ask("Sonarr URL (e.g. http://localhost:8989)", cfg.SonarrUrl);
        if (cfg.SonarrUrl != "") cfg.SonarrKey = AskSecret("Sonarr API key (Settings > General)", cfg.SonarrKey); else cfg.SonarrKey = "";

        // 6. Safety + tools
        cfg.Backup = AskYesNo("Keep a .orig backup of files that get rewritten by ffmpeg (strongly advised with removal)? (needs extra disk space)", cfg.Backup);
        Console.WriteLine("ffmpeg is downloaded automatically if missing; leave blank to use PATH/auto-download.");
        cfg.FFmpeg = Ask("ffmpeg path (optional)", cfg.FFmpeg);
        cfg.MkvPropEdit = Ask("mkvpropedit path (optional, faster for MKV)", cfg.MkvPropEdit);
        Console.WriteLine($"Scan reports are saved automatically to {ScanReport.ReportsDir}.");
        cfg.Report = Ask("Custom report file (optional, blank = automatic)", cfg.Report == "report.json" ? "" : cfg.Report);

        cfg.Save();
        Console.WriteLine();
        Console.WriteLine($"Saved to {AppConfig.FilePath} (contains your API key; keep it private).");
        return cfg;
    }

    private static async Task<MediaItem?> FirstAsync(JellyfinClient jf, Library lib)
    {
        await foreach (var item in jf.GetItemsAsync(lib)) return item;
        return null;
    }

    private static List<string> Split(string s) =>
        s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    public static string Ask(string prompt, string current)
    {
        Console.Write(current == "" ? $"{prompt}: " : $"{prompt} [{current}]: ");
        var line = Console.ReadLine()?.Trim() ?? "";
        return line == "" ? current : line;
    }

    public static bool AskYesNo(string prompt, bool def)
    {
        while (true)
        {
            Console.Write($"{prompt} [{(def ? "Y/n" : "y/N")}]: ");
            var s = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
            if (s == "") return def;
            if (s is "y" or "yes") return true;
            if (s is "n" or "no") return false;
        }
    }

    private static string AskSecret(string prompt, string current)
    {
        var hint = current == "" ? "" : " [keep saved key]";
        Console.Write($"{prompt}{hint}: ");
        if (Console.IsInputRedirected)
        {
            var l = Console.ReadLine()?.Trim() ?? "";
            return l == "" ? current : l;
        }
        var sb = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) { sb.Length--; Console.Write("\b \b"); } }
            else if (!char.IsControl(k.KeyChar)) { sb.Append(k.KeyChar); Console.Write('*'); }
        }
        Console.WriteLine();
        return sb.Length == 0 ? current : sb.ToString().Trim();
    }
}
