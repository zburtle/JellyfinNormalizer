using System.Text.RegularExpressions;

namespace JellyfinNormalizer;

/// <summary>
/// For items whose audio has no wanted language: asks Radarr/Sonarr whether a release in a wanted language
/// exists (using the language they parse from each release) and, with --apply, deletes the current file and
/// grabs that release. Dry run by default; the search itself is read-only.
/// </summary>
public static class Replacer
{
    // Rejections that only exist because a file is already there; they vanish once it is deleted.
    private static readonly Regex ExistingFileReason = new(
        @"existing file|already|upgrade|cutoff|meets|not an improvement|better quality|custom format score|equal or better",
        RegexOptions.IgnoreCase);

    public sealed record Options(string RadarrUrl, string RadarrKey, string SonarrUrl, string SonarrKey, bool Apply, int Limit);

    public static async Task<int> RunAsync(ScanReport report, JellyfinClient jf, Options opt)
    {
        if (report.Languages.Count == 0) { Console.Error.WriteLine("The report has no wanted languages. Run 'scan --lang ...' first."); return 2; }
        var wanted = report.Languages;

        using var radarr = opt.RadarrUrl != "" && opt.RadarrKey != "" ? new ArrClient(true, opt.RadarrUrl, opt.RadarrKey) : null;
        using var sonarr = opt.SonarrUrl != "" && opt.SonarrKey != "" ? new ArrClient(false, opt.SonarrUrl, opt.SonarrKey) : null;
        if (radarr == null && sonarr == null)
        {
            Console.Error.WriteLine("Need Radarr and/or Sonarr: run 'configure', or pass --radarr-url/--radarr-key and --sonarr-url/--sonarr-key.");
            return 2;
        }

        // Items with audio, none of it in a wanted language, and none untagged (untagged may already be right: run identify first).
        var targets = report.Items.Where(i => NeedsReplacement(i, wanted)).ToList();
        Console.WriteLine($"{targets.Count} item(s) have no audio in {string.Join("/", wanted)}.");
        if (targets.Count == 0) return 0;

        Console.WriteLine("Reading what Radarr/Sonarr manage...");
        var radarrFiles = radarr != null ? await radarr.IndexFilesAsync() : new();
        var sonarrFiles = sonarr != null ? await sonarr.IndexFilesAsync() : new();

        int found = 0, replaced = 0, noRelease = 0, unmanaged = 0, failed = 0, tried = 0;
        foreach (var item in targets)
        {
            if (opt.Limit > 0 && tried >= opt.Limit) { Console.WriteLine($"Stopped at --limit {opt.Limit}."); break; }

            var key = ArrClient.KeyFor(item.Path);
            ArrClient? app = null; ArrFile? file = null;
            if (radarr != null && radarrFiles.TryGetValue(key, out var rf)) { app = radarr; file = rf; }
            else if (sonarr != null && sonarrFiles.TryGetValue(key, out var sf)) { app = sonarr; file = sf; }
            if (app == null || file == null)
            {
                Console.WriteLine($"SKIP  {item.Name}: not found in {(radarr != null && sonarr != null ? "Radarr or Sonarr" : radarr != null ? "Radarr" : "Sonarr")}");
                unmanaged++;
                continue;
            }

            tried++;
            try
            {
                Console.WriteLine($"SEARCH {item.Name} ({app.Name}: {file.Title})...");
                var best = Pick(await app.SearchAsync(file), wanted);
                if (best == null) { Console.WriteLine("       no usable release in a wanted language"); noRelease++; continue; }

                found++;
                Console.WriteLine($"{(opt.Apply ? "REPLACE" : "FOUND  ")} {item.Name}: {best.Title}  [{string.Join(", ", best.Languages)}; {best.Size / 1048576} MB; indexer {best.IndexerId}]");
                if (!opt.Apply) continue;

                await app.DeleteFileAsync(file);
                try { await app.GrabAsync(best); replaced++; }
                catch (Exception ex)
                {
                    Console.WriteLine($"WARN  {item.Name}: file deleted but grabbing the release failed ({ex.Message}); starting an automatic search instead.");
                    try { await app.AutoSearchAsync(file); } catch (Exception ex2) { Console.WriteLine($"FAIL  {item.Name}: automatic search also failed: {ex2.Message}"); }
                    failed++;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAIL  {item.Name}: {ex.Message}");
                failed++;
            }
        }

        Console.WriteLine($"{(opt.Apply ? "Replacing" : "Release available for")}: {(opt.Apply ? replaced : found)}. No usable release: {noRelease}. Not managed by Radarr/Sonarr: {unmanaged}. Failed: {failed}.");
        if (opt.Apply && replaced > 0)
        {
            try { await jf.RefreshLibraryAsync(); } catch { /* the library catches up on its own scan */ }
            Console.WriteLine("Downloads are queued in your download client; they replace the deleted files once imported. Run 'scan' again afterwards.");
        }
        else if (!opt.Apply && found > 0) Console.WriteLine("Dry run: nothing was deleted or grabbed. Add --apply to delete the current files and download these releases.");
        return failed > 0 ? 1 : 0;
    }

    private static bool NeedsReplacement(ItemResult item, List<string> wanted)
    {
        var audio = item.Streams.Where(s => s.Type == "Audio" && !s.IsExternal).ToList();
        var real = audio.Where(a => !Tracks.IsCommentary(a)).ToList();
        if (real.Count == 0) return false;
        if (real.Any(a => Languages.Normalize(a.Language) == "und")) return false;
        return !real.Any(a => Languages.Matches(a.Language, wanted));
    }

    /// <summary>Best release that carries a wanted language and is otherwise acceptable.</summary>
    private static Release? Pick(List<Release> releases, List<string> wanted)
    {
        int Rank(Release r)
        {
            var codes = r.Languages.Select(Languages.Normalize).ToList();
            for (var i = 0; i < wanted.Count; i++)
                if (codes.Contains(Languages.Normalize(wanted[i]))) return i;
            return -1;
        }

        return releases
            .Where(r => r.Allowed && !r.FullSeason && r.EpisodeCount <= 1)
            .Where(r => r.Rejections.All(x => ExistingFileReason.IsMatch(x)))
            .Select(r => (R: r, Rank: Rank(r)))
            .Where(x => x.Rank >= 0)
            .OrderBy(x => x.Rank).ThenByDescending(x => x.R.CustomScore).ThenByDescending(x => x.R.Resolution).ThenByDescending(x => x.R.Seeders)
            .Select(x => x.R)
            .FirstOrDefault();
    }
}
