using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JellyfinNormalizer;

/// <summary>
/// Identifies the spoken language of an audio track by listening to short clips with whisper.cpp
/// (runs locally; nothing is uploaded). Three 30 second clips are taken from the middle of the
/// file, since intros are often music or silence, and the language is only accepted when the clips agree.
/// </summary>
public sealed class SpeechDetector
{
    private const int ClipSeconds = 30;

    private readonly string _ffmpeg;
    private readonly WhisperTool _whisper;
    private readonly Dictionary<string, CacheEntry> _cache;

    public sealed record CacheEntry(string Language, double Confidence);

    private static string CachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JellyfinNormalizer", "speech-cache.json");

    public SpeechDetector(string ffmpeg, WhisperTool whisper)
    {
        _ffmpeg = ffmpeg;
        _whisper = whisper;
        try { _cache = JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(File.ReadAllText(CachePath)) ?? new(); }
        catch { _cache = new(); }
    }

    /// <summary>Language (canonical three-letter code) and confidence, or null if unclear.</summary>
    public async Task<(string Language, double Confidence)?> DetectAsync(string path, int audioOrdinal)
    {
        // Results are cached per file version, so a dry run followed by --apply listens only once.
        var fi = new FileInfo(path);
        var key = $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{audioOrdinal}";
        if (_cache.TryGetValue(key, out var hit))
            return hit.Language == "" ? null : (hit.Language, hit.Confidence);

        var result = await DetectUncachedAsync(path, audioOrdinal);
        _cache[key] = result == null ? new CacheEntry("", 0) : new CacheEntry(result.Value.Language, result.Value.Confidence);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(_cache));
        }
        catch { /* cache is an optimization only */ }
        return result;
    }

    private async Task<(string Language, double Confidence)?> DetectUncachedAsync(string path, int audioOrdinal)
    {
        var duration = await GetDurationAsync(_ffmpeg, path);
        double[] offsets =
            duration >= 180 ? new[] { duration * 0.2, duration * 0.5, duration * 0.8 }
            : duration >= 45 ? new[] { duration * 0.4 }
            : new[] { 0.0 };

        var clips = new List<(string Lang, double P)>();
        var tmpDir = Path.Combine(Path.GetTempPath(), "jfnorm-clips");
        Directory.CreateDirectory(tmpDir);
        foreach (var offset in offsets)
        {
            var wav = Path.Combine(tmpDir, Guid.NewGuid().ToString("N") + ".wav");
            try
            {
                var (rc, _) = await Fixer.RunToolAsync(_ffmpeg, new[]
                {
                    "-nostdin", "-y", "-v", "error",
                    "-ss", offset.ToString("F1", CultureInfo.InvariantCulture), "-t", ClipSeconds.ToString(),
                    "-i", path, "-map", $"0:a:{audioOrdinal}", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav,
                });
                if (rc != 0 || !File.Exists(wav) || new FileInfo(wav).Length < 16000 * 2 * 3) continue; // under ~3 seconds

                var (_, output) = await Fixer.RunToolAsync(_whisper.Exe, new[] { "-m", _whisper.Model, "-f", wav, "-dl" });
                var m = Regex.Match(output, @"auto-detected language:\s*(\w+)\s*\(p\s*=\s*([0-9.]+)\)");
                if (m.Success &&
                    double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
                {
                    var code = Languages.Normalize(m.Groups[1].Value);
                    if (Languages.IsThreeLetterCode(code)) clips.Add((code, p));
                }
            }
            finally { Fixer.TryDelete(wav); }
        }

        // Accept only when the clips agree. A single clip (short file) must be very sure.
        if (offsets.Length == 1)
            return clips.Count == 1 && clips[0].P >= 0.90 ? (clips[0].Lang, clips[0].P) : null;

        var best = clips.Where(c => c.P >= 0.6).GroupBy(c => c.Lang)
            .Select(g => (Lang: g.Key, Count: g.Count(), Mean: g.Average(c => c.P)))
            .OrderByDescending(g => g.Count).ThenByDescending(g => g.Mean).FirstOrDefault();
        return best.Count >= 2 && best.Mean >= 0.80 ? (best.Lang, best.Mean) : null;
    }

    internal static async Task<double> GetDurationAsync(string ffmpeg, string path)
    {
        var (_, output) = await Fixer.RunToolAsync(ffmpeg, new[] { "-hide_banner", "-i", path });
        var m = Regex.Match(output, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
        return m.Success
            ? int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)
            : 0;
    }
}
