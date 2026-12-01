namespace JellyfinNormalizer;

public class ItemResult
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Path { get; set; }
    public string Library { get; set; } = "";
    public List<StreamInfo> Streams { get; set; } = new();

    public bool HasAudio { get; set; }
    public bool AudioMatch { get; set; }
    public bool HasSubtitles { get; set; }
    public bool SubtitleMatch { get; set; }

    /// <summary>The default audio track is already in the preferred language.</summary>
    public bool DefaultAudioOk { get; set; }

    public List<string> Problems { get; set; } = new();
    public bool Passed => Problems.Count == 0;
}

public class ScanReport
{
    /// <summary>Where scan saves reports when no custom file is given.</summary>
    public static string ReportsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JellyfinNormalizer", "reports");

    /// <summary>The report `fix` reads by default: always the most recent scan.</summary>
    public static string LatestPath => Path.Combine(ReportsDir, "latest.json");

    /// <summary>Saves a timestamped copy and updates latest.json; keeps the 20 newest copies.</summary>
    public string SaveAutomatic(string json)
    {
        Directory.CreateDirectory(ReportsDir);
        var stamped = Path.Combine(ReportsDir, $"scan-{ScannedAt.ToLocalTime():yyyyMMdd-HHmmss}.json");
        File.WriteAllText(stamped, json);
        File.WriteAllText(LatestPath, json);
        foreach (var old in Directory.GetFiles(ReportsDir, "scan-*.json").OrderByDescending(f => f).Skip(20))
            try { File.Delete(old); } catch { }
        return stamped;
    }

    public List<string> Languages { get; set; } = new();
    /// <summary>Tracks with no language tag ("und") were left out of the checks.</summary>
    public bool IgnoreUndefined { get; set; }
    public DateTime ScannedAt { get; set; } = DateTime.UtcNow;
    public List<ItemResult> Items { get; set; } = new();
}

public static class Scanner
{
    public static ItemResult Evaluate(MediaItem item, string library, IReadOnlyList<string> languages, bool ignoreUndefined = false, bool requireSubtitles = false)
    {
        var allAudio = item.Streams.Where(s => s.Type == "Audio").ToList();
        // With ignoreUndefined, tracks tagged "und" (no language) are left out of the checks entirely:
        // they neither satisfy a check nor cause a problem.
        bool Ignored(StreamInfo s) => ignoreUndefined && Languages.Normalize(s.Language) == "und";
        var audio = allAudio.Where(a => !Ignored(a)).ToList();
        var subs = item.Streams.Where(s => s.Type == "Subtitle" && !Ignored(s)).ToList();

        var r = new ItemResult
        {
            Id = item.Id,
            Name = item.Name,
            Path = item.Path,
            Library = library,
            Streams = item.Streams.Where(s => s.Type is "Audio" or "Subtitle").ToList(),
            HasAudio = allAudio.Count > 0,
            HasSubtitles = subs.Count > 0,
        };

        // A commentary track is not the language's real audio.
        r.AudioMatch = audio.Any(a => !Tracks.IsCommentary(a) && Languages.Matches(a.Language, languages));
        r.SubtitleMatch = subs.Any(s => Languages.Matches(s.Language, languages));

        if (!r.HasAudio) r.Problems.Add("no audio tracks");
        else if (audio.Count == 0) { /* only undefined-language audio, ignored */ }
        else if (!r.AudioMatch)
            r.Problems.Add("no audio track in selected language (has: " + Describe(audio) + ")");

        if (requireSubtitles && !r.HasSubtitles)
            r.Problems.Add("no subtitles");
        else if (r.HasSubtitles && !r.SubtitleMatch)
            r.Problems.Add("subtitles present but none in selected language (has: " + Describe(subs) + ")");

        if (r.AudioMatch)
        {
            var target = PickPreferredAudio(audio, languages);
            var defaults = allAudio.Where(a => a.IsDefault).ToList();
            r.DefaultAudioOk = defaults.Count == 1 && !Tracks.IsCommentary(defaults[0]) &&
                               Languages.Normalize(defaults[0].Language) == Languages.Normalize(target!.Language);
        }
        return r;
    }

    /// <summary>First non-commentary audio stream in the highest-priority selected language.</summary>
    public static StreamInfo? PickPreferredAudio(IEnumerable<StreamInfo> audio, IReadOnlyList<string> languages)
    {
        var list = audio.ToList();
        foreach (var lang in languages)
        {
            var hit = list.FirstOrDefault(a => !Tracks.IsCommentary(a) && Languages.Matches(a.Language, new[] { lang }));
            if (hit != null) return hit;
        }
        return null;
    }

    private static string Describe(IEnumerable<StreamInfo> streams) =>
        string.Join(", ", streams.Select(s => Languages.Normalize(s.Language)).Distinct());
}
