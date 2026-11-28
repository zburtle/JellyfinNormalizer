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
    public List<string> Languages { get; set; } = new();
    public DateTime ScannedAt { get; set; } = DateTime.UtcNow;
    public List<ItemResult> Items { get; set; } = new();
}

public static class Scanner
{
    public static ItemResult Evaluate(MediaItem item, string library, IReadOnlyList<string> languages)
    {
        var audio = item.Streams.Where(s => s.Type == "Audio").ToList();
        var subs = item.Streams.Where(s => s.Type == "Subtitle").ToList();

        var r = new ItemResult
        {
            Id = item.Id,
            Name = item.Name,
            Path = item.Path,
            Library = library,
            Streams = item.Streams.Where(s => s.Type is "Audio" or "Subtitle").ToList(),
            HasAudio = audio.Count > 0,
            HasSubtitles = subs.Count > 0,
        };

        r.AudioMatch = audio.Any(a => Languages.Matches(a.Language, languages));
        r.SubtitleMatch = subs.Any(s => Languages.Matches(s.Language, languages));

        if (!r.HasAudio) r.Problems.Add("no audio tracks");
        else if (!r.AudioMatch)
            r.Problems.Add("no audio track in selected language (has: " + Describe(audio) + ")");

        if (r.HasSubtitles && !r.SubtitleMatch)
            r.Problems.Add("subtitles present but none in selected language (has: " + Describe(subs) + ")");

        if (r.AudioMatch)
        {
            var target = PickPreferredAudio(audio, languages);
            var defaults = audio.Where(a => a.IsDefault).ToList();
            r.DefaultAudioOk = defaults.Count == 1 &&
                               Languages.Normalize(defaults[0].Language) == Languages.Normalize(target!.Language);
        }
        return r;
    }

    /// <summary>First audio stream matching the highest-priority selected language.</summary>
    public static StreamInfo? PickPreferredAudio(IEnumerable<StreamInfo> audio, IReadOnlyList<string> languages)
    {
        var list = audio.ToList();
        foreach (var lang in languages)
        {
            var hit = list.FirstOrDefault(a => Languages.Matches(a.Language, new[] { lang }));
            if (hit != null) return hit;
        }
        return null;
    }

    private static string Describe(IEnumerable<StreamInfo> streams) =>
        string.Join(", ", streams.Select(s => Languages.Normalize(s.Language)).Distinct());
}
