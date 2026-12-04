using System.Text;
using System.Text.RegularExpressions;

namespace JellyfinNormalizer;

/// <summary>
/// For each wanted language that only has hearing-impaired (SDH/CC) subtitles, writes a regular copy as an
/// external "&lt;media&gt;.&lt;lang&gt;.srt": sound descriptions and speaker names are stripped. Nothing existing
/// is modified or overwritten. Image subtitles (PGS/VobSub) cannot be converted without OCR.
/// </summary>
public static class HiConverter
{
    private static readonly HashSet<string> TextCodecs = new(StringComparer.OrdinalIgnoreCase)
        { "subrip", "srt", "ass", "ssa", "mov_text", "webvtt", "vtt", "text" };

    public static async Task<int> RunAsync(ScanReport report, JellyfinClient jf, FixOptions opt)
    {
        int done = 0, exists = 0, skipped = 0, failed = 0;
        var items = opt.ItemFilter == "" ? report.Items : report.Items.Where(i =>
            i.Id.Equals(opt.ItemFilter, StringComparison.OrdinalIgnoreCase) ||
            i.Name.Contains(opt.ItemFilter, StringComparison.OrdinalIgnoreCase) ||
            (i.Path ?? "").Contains(opt.ItemFilter, StringComparison.OrdinalIgnoreCase)).ToList();

        foreach (var item in items)
        {
            var subs = item.Streams.Where(s => s.Type == "Subtitle").OrderBy(s => s.Index).ToList();
            var embedded = subs.Where(s => !s.IsExternal).ToList();
            var wrote = false;

            foreach (var lang in report.Languages.Select(Languages.Normalize).Distinct())
            {
                // Forced and commentary tracks are not full dialogue subtitles.
                var inLang = subs.Where(s => Languages.Normalize(s.Language) == lang && !IsForced(s) && !Tracks.IsCommentary(s)).ToList();
                if (inLang.Count == 0 || inLang.Any(s => !Tracks.IsHearingImpaired(s))) continue;

                // Prefer an external file: no need to read the whole video to get at it.
                var source = inLang.Where(s => s.Codec != null && TextCodecs.Contains(s.Codec))
                                   .OrderByDescending(s => s.IsExternal).FirstOrDefault();
                if (source == null)
                {
                    Console.WriteLine($"SKIP  {item.Name}: {lang} SDH subtitle is image-based or of unknown format ({inLang[0].Codec ?? "?"})");
                    skipped++;
                    continue;
                }

                var path = Fixer.MapPath(item.Path, opt.PathMaps);
                if (path == null || !File.Exists(path))
                {
                    Console.WriteLine($"FAIL  {item.Name}: file not found at {path ?? item.Path} (use --path-map?)");
                    failed++;
                    continue;
                }
                var target = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + $".{lang}.srt");
                if (File.Exists(target)) { exists++; continue; }

                Console.WriteLine($"{(opt.Apply ? "MAKE " : "WOULD")} {item.Name}: {Path.GetFileName(target)} from {(source.IsExternal ? "external" : "embedded")} {lang} SDH subtitle");
                if (!opt.Apply) { done++; continue; }

                try
                {
                    var text = source.IsExternal
                        ? await ReadExternalAsync(source, opt)
                        : await ExtractAsync(path, embedded, source, opt);
                    var (clean, cues) = Clean(text);
                    if (cues == 0) throw new InvalidOperationException("no dialogue left after cleaning (or the subtitle could not be parsed)");
                    await File.WriteAllTextAsync(target, clean, new UTF8Encoding(false));
                    done++;
                    wrote = true;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"FAIL  {item.Name}: {ex.Message}");
                    failed++;
                }
            }

            if (wrote)
            {
                try { await jf.RefreshItemAsync(item.Id); }
                catch (Exception ex) { Console.WriteLine($"WARN  {item.Name}: written, but Jellyfin refresh failed: {ex.Message}"); }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{(opt.Apply ? "Created" : "Would create")}: {done}  already present: {exists}  skipped: {skipped}  failed: {failed}");
        if (!opt.Apply && done > 0) Console.WriteLine("Dry run only. Re-run with --apply to write the files.");
        return failed > 0 ? 1 : 0;
    }

    private static bool IsForced(StreamInfo s) =>
        new[] { s.Title, s.DisplayTitle }.Any(t => t != null && t.Contains("forced", StringComparison.OrdinalIgnoreCase));

    private static async Task<string> ReadExternalAsync(StreamInfo source, FixOptions opt)
    {
        var path = Fixer.MapPath(source.Path, opt.PathMaps)
                   ?? throw new InvalidOperationException("the report has no path for the external subtitle; run 'scan' again");
        var bytes = await File.ReadAllBytesAsync(path);
        string text;
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            text = new StreamReader(new MemoryStream(bytes), true).ReadToEnd();
        else
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(bytes); }
        text = text.TrimStart('﻿');
        if (source.Codec!.Equals("subrip", StringComparison.OrdinalIgnoreCase) || source.Codec.Equals("srt", StringComparison.OrdinalIgnoreCase))
            return text;
        return await FFmpegToSrtAsync(path, "0:s:0", opt);
    }

    private static async Task<string> ExtractAsync(string path, List<StreamInfo> embedded, StreamInfo source, FixOptions opt)
    {
        // Confirm the file still has the subtitle tracks the scan saw, so we never extract the wrong one.
        var probe = await Fixer.ProbeAsync(opt.FFmpeg, path);
        if (probe == null || !probe.Subs.SequenceEqual(embedded.Select(s => Languages.Normalize(s.Language))))
            throw new InvalidOperationException("subtitle tracks in the file do not match the scan; run 'scan' again");
        return await FFmpegToSrtAsync(path, $"0:s:{embedded.IndexOf(source)}", opt);
    }

    private static async Task<string> FFmpegToSrtAsync(string input, string map, FixOptions opt)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"jfnorm-{Guid.NewGuid():N}.srt");
        try
        {
            var (code, output) = await Fixer.RunToolAsync(opt.FFmpeg,
                new[] { "-nostdin", "-y", "-v", "error", "-i", input, "-map", map, "-c:s", "srt", tmp });
            if (code != 0 || !File.Exists(tmp)) throw new InvalidOperationException($"ffmpeg exit {code}: {output.Trim()}");
            return await File.ReadAllTextAsync(tmp);
        }
        finally { Fixer.TryDelete(tmp); }
    }

    private static readonly Regex Timing = new(@"^\s*\d{1,2}:\d{2}:\d{2}[,.]\d{1,3}\s*-->");
    private static readonly Regex Bracketed = new(@"\[[^\[\]]*\]|\([^()]*\)|（[^（）]*）", RegexOptions.Singleline);
    // Speaker names are written in capitals ("JOHN:", "MAN #2:"), which keeps ordinary "Note: ..." dialogue safe.
    private static readonly Regex Speaker = new(@"^(?<lead>(?:<[^>]+>|\{[^}]*\}|\s|-)*)[\p{Lu}\d][\p{Lu}\d .'#&-]{1,30}:(?!\d)\s*");
    private static readonly Regex Tags = new(@"<[^>]+>|\{[^}]*\}");
    private static readonly Regex EmptyTagPair = new(@"<(\w+)[^>]*>\s*</\1>");

    /// <summary>Strips hearing-impaired annotations from SRT text; returns the new SRT and its cue count.</summary>
    internal static (string Text, int Cues) Clean(string srt)
    {
        var output = new StringBuilder();
        var n = 0;
        foreach (var block in Regex.Split(srt.Replace("\r\n", "\n").Replace('\r', '\n'), @"\n[ \t]*\n"))
        {
            var lines = block.Split('\n').ToList();
            var t = lines.FindIndex(l => Timing.IsMatch(l));
            if (t < 0) continue;

            var body = string.Join("\n", lines.Skip(t + 1));
            for (var before = ""; before != body;) { before = body; body = Bracketed.Replace(body, ""); } // nested brackets

            var kept = new List<string>();
            var removedAny = false;
            foreach (var raw in body.Split('\n'))
            {
                var line = Speaker.Replace(raw, "${lead}");
                line = Regex.Replace(EmptyTagPair.Replace(line, ""), " {2,}", " ").Trim();
                var bare = Tags.Replace(line, "").Trim();
                // Nothing but dashes, music notes or punctuation is not dialogue.
                if (!bare.Any(char.IsLetterOrDigit) && bare.Trim('-', '♪', '♫', '#', ':', ' ', '.').Length == 0)
                {
                    if (raw.Trim().Length > 0) removedAny = true;
                    continue;
                }
                kept.Add(line);
            }
            if (kept.Count == 0) continue;
            // A two-speaker cue reduced to one line no longer needs its dash.
            if (removedAny && kept.Count == 1) kept[0] = Regex.Replace(kept[0], @"^((?:<[^>]+>)*)-\s*", "$1");

            output.Append(++n).Append("\r\n").Append(lines[t].Trim()).Append("\r\n").AppendJoin("\r\n", kept).Append("\r\n\r\n");
        }
        return (output.ToString(), n);
    }
}
