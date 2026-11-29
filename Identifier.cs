using System.Globalization;
using System.Text.RegularExpressions;
using LanguageDetection;

namespace JellyfinNormalizer;

/// <summary>
/// Works out the language of tracks tagged "und" and (with --apply) writes the tag into the file.
/// Methods: (1) the track title, e.g. "English 5.1"; (2) for embedded text subtitles, the subtitle
/// text itself run through a language detector. Audio without a telling title is left alone
/// (identifying speech needs a different tool).
/// </summary>
public static class Identifier
{
    private const double MinConfidence = 0.90;
    private const int MinTextChars = 200;

    private sealed record Finding(ItemResult Item, StreamInfo Stream, string Type, int Ordinal, string Language, string How);

    public static async Task<int> RunAsync(ScanReport report, JellyfinClient jf, FixOptions opt)
    {
        var detector = new LanguageDetector { RandomSeed = 1 };
        detector.AddAllLanguages();

        // Listening to audio is on by default (--no-speech turns it off): it downloads whisper.cpp on first use and takes CPU time.
        var speech = opt.Speech && opt.Whisper != null ? new SpeechDetector(opt.FFmpeg, opt.Whisper) : null;

        int files = 0, tagged = 0, unresolvedAudio = 0, unresolvedSubs = 0, failed = 0, written = 0;
        bool? haveMkvProp = null;

        foreach (var item in report.Items)
        {
            var audio = item.Streams.Where(s => s.Type == "Audio" && !s.IsExternal).OrderBy(s => s.Index).ToList();
            var subs = item.Streams.Where(s => s.Type == "Subtitle" && !s.IsExternal).OrderBy(s => s.Index).ToList();
            bool Und(StreamInfo s) => Languages.Normalize(s.Language) == "und";
            if (!audio.Any(Und) && !subs.Any(Und)) continue;

            var path = Fixer.MapPath(item.Path, opt.PathMaps);
            var findings = new List<Finding>();

            var missingFile = false;
            for (var i = 0; i < audio.Count; i++)
            {
                if (!Und(audio[i])) continue;
                var hint = FromTitle(audio[i]);
                if (hint != null) { findings.Add(new Finding(item, audio[i], "audio", i, hint, $"title \"{audio[i].Title ?? audio[i].DisplayTitle}\"")); continue; }
                if (speech == null) { unresolvedAudio++; continue; }

                if (path == null || !File.Exists(path)) { missingFile = true; break; }
                Console.WriteLine($"LISTEN {item.Name}: audio #{i + 1}...");
                var heard = await speech.DetectAsync(path, i);
                if (heard != null) findings.Add(new Finding(item, audio[i], "audio", i, heard.Value.Language, $"speech, {heard.Value.Confidence:P0} sure"));
                else unresolvedAudio++;
            }

            // Title hints first. Whatever is left needs its text read, and all of those tracks are
            // read in a single pass over the file.
            var needText = new List<int>();
            for (var i = 0; i < subs.Count; i++)
            {
                if (!Und(subs[i])) continue;
                var hint = FromTitle(subs[i]);
                if (hint != null) { findings.Add(new Finding(item, subs[i], "subtitle", i, hint, $"title \"{subs[i].Title ?? subs[i].DisplayTitle}\"")); continue; }
                needText.Add(i);
            }
            if (needText.Count > 0 && !missingFile)
            {
                if (path == null || !File.Exists(path)) missingFile = true;
                else
                {
                    var texts = await ReadSubtitleTextsAsync(opt.FFmpeg, path, needText, subs);
                    foreach (var i in needText)
                    {
                        if (!texts.TryGetValue(i, out var text) || text.Length < MinTextChars) { unresolvedSubs++; continue; } // image-based or too little text
                        var best = detector.DetectAll(text).OrderByDescending(d => d.Probability).FirstOrDefault();
                        var code = best == null ? "" : Languages.Normalize(best.Language);
                        if (best != null && best.Probability >= MinConfidence && Languages.IsThreeLetterCode(code))
                            findings.Add(new Finding(item, subs[i], "subtitle", i, code, $"subtitle text, {best.Probability:P0} sure"));
                        else unresolvedSubs++;
                    }
                }
            }

            if (missingFile)
            {
                Console.WriteLine($"FAIL  {item.Name}: file not found at {path ?? item.Path} (use --path-map?)");
                failed++;
                continue;
            }
            if (findings.Count == 0) continue;
            files++;
            tagged += findings.Count;
            foreach (var f in findings)
                Console.WriteLine($"{(opt.Apply ? "TAG  " : "WOULD")} {item.Name}: {f.Type} #{f.Ordinal + 1} und -> {f.Language}  ({f.How})");

            if (!opt.Apply) continue;
            if (path == null || !File.Exists(path)) { Console.WriteLine($"FAIL  {item.Name}: file not found at {path ?? item.Path}"); failed++; continue; }

            var isMkv = path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase);
            haveMkvProp ??= isMkv ? await Tools.RunsAsync(opt.MkvPropEdit, "--version") : false;
            var ok = await WriteTagsAsync(path, audio, subs, findings, isMkv && haveMkvProp == true, opt);
            if (!ok) { failed++; continue; }
            try { await jf.RefreshItemAsync(item.Id); }
            catch (Exception ex) { Console.WriteLine($"WARN  {item.Name}: tagged, but Jellyfin refresh failed: {ex.Message}"); }
            written++;
        }

        Console.WriteLine();
        Console.WriteLine($"{(opt.Apply ? "Tagged" : "Would tag")} {tagged} track(s) in {files} file(s). " +
                          $"Could not identify: {unresolvedAudio} audio ({(speech != null ? "unclear speech" : "run without --no-speech to listen")}), {unresolvedSubs} subtitle (image-based or unclear). Failed: {failed}.");
        if (!opt.Apply && tagged > 0) Console.WriteLine("Dry run only. Re-run with --apply to write the tags.");
        if (opt.Apply && written > 0) Console.WriteLine("Run 'scan' again to refresh the report.");
        return failed > 0 ? 1 : 0;
    }

    /// <summary>A language named in the title, only if exactly one is named.</summary>
    private static string? FromTitle(StreamInfo s)
    {
        var langs = Languages.FindInText(s.Title);
        if (langs.Count == 0) langs = Languages.FindInText(s.DisplayTitle);
        return langs.Count == 1 ? langs.First() : null;
    }

    // 25 minutes of subtitles is far more dialogue than detection needs, and it means ffmpeg
    // only reads the start of the file instead of all of it.
    private const int WindowSeconds = 1500;

    private static readonly string[] BitmapSubtitleCodecs =
        { "hdmv_pgs_subtitle", "pgssub", "dvd_subtitle", "dvdsub", "dvb_subtitle", "dvbsub", "xsub" };

    /// <summary>Text of each requested subtitle track (by position among the file's subtitle tracks); unreadable ones are absent.</summary>
    private static async Task<Dictionary<int, string>> ReadSubtitleTextsAsync(string ffmpeg, string path, List<int> ordinals, List<StreamInfo> subs)
    {
        var texts = new Dictionary<int, string>();
        // Image-based subtitles (PGS, VobSub) cannot be turned into text, so do not even try.
        var todo = ordinals.Where(o => !BitmapSubtitleCodecs.Contains(subs[o].Codec ?? "", StringComparer.OrdinalIgnoreCase)).ToList();
        if (todo.Count == 0) return texts;

        await ExtractWindowAsync(ffmpeg, path, todo, 0, texts);

        // Tracks with little dialogue early on (forced or sparse subtitles) also get a window from the middle.
        var sparse = todo.Where(o => !texts.TryGetValue(o, out var t) || t.Length < MinTextChars).ToList();
        if (sparse.Count > 0)
        {
            var duration = await SpeechDetector.GetDurationAsync(ffmpeg, path);
            if (duration > 2 * WindowSeconds)
                await ExtractWindowAsync(ffmpeg, path, sparse, duration * 0.5, texts);
        }
        return texts;
    }

    /// <summary>One ffmpeg pass that writes every requested track from a window of the file; keeps the longest text seen per track.</summary>
    private static async Task ExtractWindowAsync(string ffmpeg, string path, List<int> ordinals, double startSeconds, Dictionary<int, string> texts)
    {
        var dir = Path.Combine(Path.GetTempPath(), "jfnorm-subs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            async Task<bool> PassAsync(List<int> group)
            {
                var args = new List<string> { "-nostdin", "-y", "-v", "error" };
                if (startSeconds > 0) { args.Add("-ss"); args.Add(startSeconds.ToString("F1", CultureInfo.InvariantCulture)); }
                args.AddRange(new[] { "-t", WindowSeconds.ToString(), "-i", path });
                foreach (var o in group)
                    args.AddRange(new[] { "-map", $"0:s:{o}", "-f", "srt", Path.Combine(dir, $"s{o}.srt") });
                var (rc, _) = await Fixer.RunToolAsync(ffmpeg, args);
                return rc == 0;
            }

            // If ffmpeg rejects any track in the batch (for example an image-based one from an older report),
            // fall back to reading each track on its own so one bad track cannot hide the others.
            if (!await PassAsync(ordinals) && ordinals.Count > 1)
                foreach (var o in ordinals) await PassAsync(new List<int> { o });

            foreach (var o in ordinals)
            {
                var f = Path.Combine(dir, $"s{o}.srt");
                if (!File.Exists(f)) continue;
                var text = CleanSubtitleText(await File.ReadAllTextAsync(f));
                if (!texts.TryGetValue(o, out var existing) || text.Length > existing.Length) texts[o] = text;
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private static string CleanSubtitleText(string srt)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var raw in srt.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.Contains("-->") || line.All(char.IsDigit)) continue;
            line = Regex.Replace(line, @"<[^>]+>|\{[^}]*\}", "");
            line = line.Replace("\u266A", "").Trim();
            if (line.Length > 0) sb.Append(line).Append(' ');
            if (sb.Length > 20000) break;
        }
        return sb.ToString();
    }

    private static async Task<bool> WriteTagsAsync(string path, List<StreamInfo> audio, List<StreamInfo> subs,
        List<Finding> findings, bool useMkvProp, FixOptions opt)
    {
        // Confirm the file still has the tracks the scan saw, so a track number never points at the wrong stream.
        var actual = await Fixer.ProbeAsync(opt.FFmpeg, path);
        if (actual == null || !actual.Audio.SequenceEqual(audio.Select(a => Languages.Normalize(a.Language)))
                          || !actual.Subs.SequenceEqual(subs.Select(s => Languages.Normalize(s.Language))))
        {
            Console.WriteLine($"FAIL  {path}: tracks in the file do not match the scan (changed since?). Re-run scan. Nothing was modified.");
            return false;
        }

        if (useMkvProp)
        {
            var args = new List<string> { path };
            foreach (var f in findings)
                args.AddRange(new[] { "--edit", $"track:{(f.Type == "audio" ? "a" : "s")}{f.Ordinal + 1}", "--set", $"language={f.Language}" });
            var (code, output) = await Fixer.RunToolAsync(opt.MkvPropEdit, args);
            if (code > 1) { Console.WriteLine($"FAIL  {path}: mkvpropedit exit {code}: {output.Trim()}"); return false; }
            return true;
        }

        var tmp = Path.Combine(Path.GetDirectoryName(path)!,
            Path.GetFileNameWithoutExtension(path) + ".jfnorm-tmp" + Path.GetExtension(path));
        var ffArgs = new List<string> { "-nostdin", "-y", "-v", "error", "-i", path, "-ignore_unknown",
                                        "-map", "0", "-map_metadata", "0", "-map_chapters", "0", "-c", "copy" };
        foreach (var f in findings)
            ffArgs.AddRange(new[] { $"-metadata:s:{(f.Type == "audio" ? "a" : "s")}:{f.Ordinal}", $"language={f.Language}" });
        ffArgs.Add(tmp);

        var (rc, rout) = await Fixer.RunToolAsync(opt.FFmpeg, ffArgs);
        if (rc != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length == 0)
        {
            Console.WriteLine($"FAIL  {path}: ffmpeg exit {rc}: {rout.Trim()}");
            Fixer.TryDelete(tmp);
            return false;
        }

        var expectAudio = audio.Select((a, i) => findings.FirstOrDefault(f => f.Type == "audio" && f.Ordinal == i)?.Language ?? Languages.Normalize(a.Language)).ToList();
        var expectSubs = subs.Select((s, i) => findings.FirstOrDefault(f => f.Type == "subtitle" && f.Ordinal == i)?.Language ?? Languages.Normalize(s.Language)).ToList();
        var result = await Fixer.ProbeAsync(opt.FFmpeg, tmp);
        if (result == null || !result.Audio.SequenceEqual(expectAudio) || !result.Subs.SequenceEqual(expectSubs))
        {
            Console.WriteLine($"FAIL  {path}: rewritten file has unexpected tracks; original left untouched.");
            Fixer.TryDelete(tmp);
            return false;
        }

        try
        {
            if (opt.Backup) { File.Move(path, path + ".orig", overwrite: true); File.Move(tmp, path); }
            else File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL  {path}: could not replace file: {ex.Message} (new file left at {tmp})");
            return false;
        }
        return true;
    }
}
