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

    private static List<ItemResult> Select(ScanReport report, string filter) =>
        report.Items.Where(i => filter == "" ||
            i.Id.Equals(filter, StringComparison.OrdinalIgnoreCase) ||
            i.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            (i.Path ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>--set LANG: write a language you know to be right onto one track of one item, no detection.</summary>
    private static async Task<int> SetManuallyAsync(ScanReport report, JellyfinClient jf, FixOptions opt)
    {
        var lang = Languages.Normalize(opt.SetLanguage);
        if (!Languages.IsThreeLetterCode(lang)) { Console.Error.WriteLine($"--set needs a three-letter language code (eng, deu...); '{opt.SetLanguage}' is not one."); return 2; }
        if (opt.ItemFilter == "") { Console.Error.WriteLine("--set needs --item to say which item to change."); return 2; }

        var matches = Select(report, opt.ItemFilter);
        if (matches.Count == 0) { Console.Error.WriteLine($"No item in the report matches \"{opt.ItemFilter}\" (title, path or Jellyfin id)."); return 1; }
        if (matches.Count > 1)
        {
            Console.Error.WriteLine($"{matches.Count} items match \"{opt.ItemFilter}\"; --set changes one item at a time. Narrow it down (a Jellyfin id works):");
            foreach (var m in matches.Take(10)) Console.Error.WriteLine($"  {m.Name}  [{m.Id}]  {m.Path}");
            return 2;
        }

        var item = matches[0];
        var path = Fixer.MapPath(item.Path, opt.PathMaps);
        if (path == null || !File.Exists(path)) { Console.Error.WriteLine($"File not found at {path ?? item.Path} (use --path-map?)"); return 1; }
        if (!CanStoreLanguage(path)) { Console.Error.WriteLine($"{Path.GetExtension(path).ToLowerInvariant()} files cannot store track languages (convert it to MP4 or MKV first)."); return 1; }

        var audio = item.Streams.Where(x => x.Type == "Audio" && !x.IsExternal).OrderBy(x => x.Index).ToList();
        var subs = item.Streams.Where(x => x.Type == "Subtitle" && !x.IsExternal).OrderBy(x => x.Index).ToList();
        var kind = opt.SetSubtitle ? "subtitle" : "audio";
        var list = opt.SetSubtitle ? subs : audio;
        if (list.Count == 0) { Console.Error.WriteLine($"{item.Name} has no embedded {kind} tracks."); return 1; }

        var track = opt.SetTrack;
        if (track == 0 && list.Count == 1) track = 1;
        if (track < 1 || track > list.Count)
        {
            Console.Error.WriteLine(track == 0
                ? $"{item.Name} has {list.Count} {kind} tracks; say which with --track N:"
                : $"--track {track} is out of range; {item.Name} has {list.Count} {kind} track(s):");
            for (var i = 0; i < list.Count; i++)
                Console.Error.WriteLine($"  {i + 1}: {Languages.Normalize(list[i].Language)}  {list[i].Title ?? list[i].DisplayTitle}");
            return 2;
        }

        var stream = list[track - 1];
        if (Languages.Normalize(stream.Language) == lang) { Console.WriteLine($"{item.Name}: {kind} #{track} is already {lang}. Nothing to change."); return 0; }

        var finding = new Finding(item, stream, kind, track - 1, lang, "set manually");
        Console.WriteLine($"{(opt.Apply ? "TAG  " : "WOULD")} {item.Name}: {kind} #{track} {Languages.Normalize(stream.Language)} -> {lang}  (set manually)");
        if (!opt.Apply) { Console.WriteLine("Dry run only. Re-run with --apply to write the tag."); return 0; }

        var isMkv = path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase);
        var useMkvProp = isMkv && await Tools.RunsAsync(opt.MkvPropEdit, "--version");
        opt.Force = true; // retagging a track that already has a (wrong) language is the whole point
        if (!await WriteTagsAsync(path, audio, subs, new List<Finding> { finding }, useMkvProp, opt)) return 1;
        try { await jf.RefreshItemAsync(item.Id); }
        catch (Exception ex) { Console.WriteLine($"WARN  {item.Name}: tagged, but Jellyfin refresh failed: {ex.Message}"); }
        Console.WriteLine("Done. Run 'scan' again to refresh the report.");
        return 0;
    }

    public static async Task<int> RunAsync(ScanReport report, JellyfinClient jf, FixOptions opt)
    {
        if (opt.SetLanguage != "") return await SetManuallyAsync(report, jf, opt);

        var detector = new LanguageDetector { RandomSeed = 1 };
        detector.AddAllLanguages();

        // Listening to audio is on by default (--no-speech turns it off): it downloads whisper.cpp on first use and takes CPU time.
        var speech = opt.Speech && opt.Whisper != null ? new SpeechDetector(opt.FFmpeg, opt.Whisper) : null;

        int skippedFormat = 0, files = 0, tagged = 0, unresolvedAudio = 0, unresolvedSubs = 0, failed = 0, written = 0;
        bool? haveMkvProp = null;

        var matching = Select(report, opt.ItemFilter);
        if (opt.ItemFilter != "")
        {
            Console.WriteLine(matching.Count == 0
                ? $"No item in the report matches \"{opt.ItemFilter}\" (matches the title, the path or the Jellyfin id)."
                : $"{matching.Count} item(s) match \"{opt.ItemFilter}\"{(opt.Force ? ", checking every track and ignoring saved results" : "")}.");
        }

        foreach (var item in matching)
        {
            var audio = item.Streams.Where(s => s.Type == "Audio" && !s.IsExternal).OrderBy(s => s.Index).ToList();
            var subs = item.Streams.Where(s => s.Type == "Subtitle" && !s.IsExternal).OrderBy(s => s.Index).ToList();
            // Normally only untagged (und) tracks are looked at. --force looks at every track of the selected items.
            bool Und(StreamInfo s) => opt.Force || Languages.Normalize(s.Language) == "und";
            if (!audio.Any(Und) && !subs.Any(Und)) continue;

            var path = Fixer.MapPath(item.Path, opt.PathMaps);
            var findings = new List<Finding>();

            // Some containers (AVI, MPEG-PS, ...) have nowhere to store a track language, so a tag could never
            // stick. Skip them up front rather than spending time identifying tracks we cannot write.
            if (path != null && !CanStoreLanguage(path))
            {
                Console.WriteLine($"SKIP  {item.Name}: {Path.GetExtension(path).ToLowerInvariant()} files cannot store track languages.");
                skippedFormat++;
                continue;
            }

            var missingFile = false;
            for (var i = 0; i < audio.Count; i++)
            {
                if (!Und(audio[i])) continue;
                var hint = FromTitle(audio[i]);
                if (hint != null)
                {
                    if (opt.Explain) Console.WriteLine($"       audio #{i + 1}: language taken from the title \"{audio[i].Title ?? audio[i].DisplayTitle}\" ({hint}); not listened to");
                    findings.Add(new Finding(item, audio[i], "audio", i, hint, $"title \"{audio[i].Title ?? audio[i].DisplayTitle}\"")); continue;
                }
                if (speech == null)
                {
                    if (opt.Explain) Console.WriteLine($"       audio #{i + 1}: speech detection is off or unavailable (--no-speech, or whisper could not be set up)");
                    unresolvedAudio++; continue;
                }

                if (path == null || !File.Exists(path)) { missingFile = true; break; }
                Console.WriteLine($"LISTEN {item.Name}: audio #{i + 1}...");
                var heard = await speech.DetectAsync(path, i, opt.Force || opt.Explain);
                if (opt.Explain) foreach (var line in speech.LastDetails) Console.WriteLine("       " + line);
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
                    // Results from an earlier run (e.g. the dry run before --apply) are reused as long as the file is unchanged.
                    var uncached = new List<int>();
                    foreach (var i in needText)
                    {
                        if (opt.Force || !ResultCache.TryGet(ResultCache.KeyFor("sub", path, i), out var cached)) { uncached.Add(i); continue; }
                        if (cached.Language == "") unresolvedSubs++;
                        else findings.Add(new Finding(item, subs[i], "subtitle", i, cached.Language, $"subtitle text, {cached.Confidence:P0} sure"));
                    }

                    var texts = uncached.Count > 0
                        ? await ReadSubtitleTextsAsync(opt.FFmpeg, path, uncached, subs)
                        : new Dictionary<int, string>();
                    foreach (var i in uncached)
                    {
                        // Not readable (image-based, or ffmpeg failed): count it, but do not cache, so a later run tries again.
                        if (!texts.TryGetValue(i, out var text)) { unresolvedSubs++; continue; }

                        string lang = "";
                        double conf = 0;
                        if (text.Length >= MinTextChars) // too little text stays unresolved (and is remembered)
                        {
                            var best = detector.DetectAll(text).OrderByDescending(d => d.Probability).FirstOrDefault();
                            var code = best == null ? "" : Languages.Normalize(best.Language);
                            if (best != null && best.Probability >= MinConfidence && Languages.IsThreeLetterCode(code))
                            {
                                lang = code;
                                conf = best.Probability;
                            }
                        }
                        ResultCache.Set(ResultCache.KeyFor("sub", path, i), new ResultCache.Entry(lang, conf));
                        if (lang == "") unresolvedSubs++;
                        else findings.Add(new Finding(item, subs[i], "subtitle", i, lang, $"subtitle text, {conf:P0} sure"));
                    }
                }
            }

            if (missingFile)
            {
                Console.WriteLine($"FAIL  {item.Name}: file not found at {path ?? item.Path} (use --path-map?)");
                failed++;
                continue;
            }
            // With --force, a track already tagged correctly needs no change.
            findings.RemoveAll(f => Languages.Normalize(f.Stream.Language) == f.Language);
            if (findings.Count == 0) { if (opt.ItemFilter != "") Console.WriteLine($"      {item.Name}: nothing to change."); continue; }
            files++;
            tagged += findings.Count;
            foreach (var f in findings)
                Console.WriteLine($"{(opt.Apply ? "TAG  " : "WOULD")} {item.Name}: {f.Type} #{f.Ordinal + 1} {Languages.Normalize(f.Stream.Language)} -> {f.Language}  ({f.How})");

            if (!opt.Apply) continue;
            if (path == null || !File.Exists(path)) { Console.WriteLine($"FAIL  {item.Name}: file not found at {path ?? item.Path}"); failed++; continue; }

            var isMkv = path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase);
            if (isMkv) haveMkvProp ??= await Tools.RunsAsync(opt.MkvPropEdit, "--version");
            var ok = await WriteTagsAsync(path, audio, subs, findings, isMkv && haveMkvProp == true, opt);
            if (!ok) { failed++; continue; }
            try { await jf.RefreshItemAsync(item.Id); }
            catch (Exception ex) { Console.WriteLine($"WARN  {item.Name}: tagged, but Jellyfin refresh failed: {ex.Message}"); }
            written++;
        }

        Console.WriteLine();
        Console.WriteLine($"{(opt.Apply ? "Tagged" : "Would tag")} {tagged} track(s) in {files} file(s). " +
                          $"Could not identify: {unresolvedAudio} audio ({(speech != null ? "unclear speech" : "run without --no-speech to listen")}), {unresolvedSubs} subtitle (image-based or unclear). Skipped (format cannot hold languages): {skippedFormat}. Failed: {failed}.");
        if (!opt.Apply && tagged > 0) Console.WriteLine("Dry run only. Re-run with --apply to write the tags.");
        if (opt.Apply && written > 0) Console.WriteLine("Run 'scan' again to refresh the report.");
        return failed > 0 ? 1 : 0;
    }

    /// <summary>A language named in the title, only if exactly one is named.</summary>
    private static string? FromTitle(StreamInfo s)
    {
        var langs = Languages.FindInText(s.Title);
        // Jellyfin builds DisplayTitle from the language tag ("German - Dolby Digital+ - Stereo"), so for a track that
        // already has a tag it only echoes that tag back. Use it only for untagged tracks, where it can add new information.
        if (langs.Count == 0 && Languages.Normalize(s.Language) == "und") langs = Languages.FindInText(s.DisplayTitle);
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

    private static readonly HashSet<string> LanguageCapable = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mka", ".webm", ".mp4", ".m4v", ".mov", ".m4a", ".ts", ".m2ts", ".mts" };

    private static bool CanStoreLanguage(string path) => LanguageCapable.Contains(Path.GetExtension(path));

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
        // Track counts must match, and every track we are about to tag must still be untagged (or already carry
        // the language we would set). Other tracks' tags may differ, e.g. when Jellyfin has not rescanned since an
        // earlier run; that is harmless here because we only touch the tracks listed in the findings.
        var actual = await Fixer.ProbeAsync(opt.FFmpeg, path);
        string? problem = null;
        if (actual == null) problem = "could not read the file with ffmpeg";
        else if (actual.Audio.Count != audio.Count || actual.Subs.Count != subs.Count)
            problem = $"file has {actual.Audio.Count} audio / {actual.Subs.Count} subtitle tracks, scan saw {audio.Count} / {subs.Count}";
        else
            foreach (var f in findings)
            {
                var cur = (f.Type == "audio" ? actual.Audio : actual.Subs)[f.Ordinal];
                if (!opt.Force && cur != "und" && cur != f.Language) { problem = $"{f.Type} track {f.Ordinal + 1} is already tagged '{cur}' in the file"; break; }
            }
        if (problem != null)
        {
            Console.WriteLine($"FAIL  {path}: {problem} (changed since the scan?). Re-run scan. Nothing was modified.");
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

        var expectAudio = actual!.Audio.Select((a, i) => findings.FirstOrDefault(f => f.Type == "audio" && f.Ordinal == i)?.Language ?? a).ToList();
        var expectSubs = actual.Subs.Select((s, i) => findings.FirstOrDefault(f => f.Type == "subtitle" && f.Ordinal == i)?.Language ?? s).ToList();
        var result = await Fixer.ProbeAsync(opt.FFmpeg, tmp);
        if (result == null || !result.Audio.SequenceEqual(expectAudio) || !result.Subs.SequenceEqual(expectSubs))
        {
            Console.WriteLine($"FAIL  {path}: rewritten file has unexpected tracks; original left untouched. " +
                (result == null ? "ffmpeg could not read the new file." :
                $"Expected audio [{string.Join(",", expectAudio)}] subs [{string.Join(",", expectSubs)}], got audio [{string.Join(",", result.Audio)}] subs [{string.Join(",", result.Subs)}]."));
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
