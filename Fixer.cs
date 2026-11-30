using System.Diagnostics;
using System.Text.RegularExpressions;

namespace JellyfinNormalizer;

public class FixOptions
{
    public bool Apply { get; set; }
    public bool Subtitles { get; set; }
    public bool Backup { get; set; }
    /// <summary>identify: only handle items whose title, path or Jellyfin id matches this text.</summary>
    public string ItemFilter { get; set; } = "";
    /// <summary>identify: check every track of the selected items (not just untagged ones) and ignore saved results.</summary>
    public bool Force { get; set; }
    /// <summary>identify: print what whisper heard in each clip and which track was listened to (ignores saved results).</summary>
    public bool Explain { get; set; }
    /// <summary>identify --set: the language to write by hand onto one track of the --item.</summary>
    public string SetLanguage { get; set; } = "";
    /// <summary>identify --set: 1-based track number (audio, or subtitle with --subtitle).</summary>
    public int SetTrack { get; set; }
    public bool SetSubtitle { get; set; }
    /// <summary>convert: force the CPU (x265) encoder instead of NVIDIA hardware encoding.</summary>
    public bool Cpu { get; set; }
    /// <summary>Remove commentary audio and subtitle tracks (any language).</summary>
    public bool RemoveCommentary { get; set; }
    /// <summary>identify: also listen to untagged audio (whisper.cpp) to find its language.</summary>
    public bool Speech { get; set; }
    public WhisperTool? Whisper { get; set; }
    /// <summary>Remove hearing-impaired (SDH/CC) subtitles, unless one is the only subtitle in a selected language.</summary>
    public bool RemoveHearingImpaired { get; set; }
    /// <summary>Remove embedded audio tracks that are not in a selected language.</summary>
    public bool RemoveAudio { get; set; }
    /// <summary>Remove embedded subtitle tracks that are not in a selected language.</summary>
    public bool RemoveSubtitles { get; set; }
    /// <summary>Remove every embedded subtitle track when none of the item's subtitles are in a selected language.</summary>
    public bool RemoveSubsIfNoneSelected { get; set; }
    /// <summary>Folder (ideally on an SSD) where remuxes are written first, so an HDD reads steadily instead of seeking between read and write.</summary>
    public string TempDir { get; set; } = "";
    public string MkvPropEdit { get; set; } = "mkvpropedit";
    public string FFmpeg { get; set; } = "ffmpeg";
    public List<(string From, string To)> PathMaps { get; set; } = new();
}

public static class Fixer
{
    /// <summary>
    /// Normalizes tracks in each scanned file: optionally removes unwanted audio/subtitle tracks and
    /// makes the preferred-language audio track the primary one.
    /// Flag-only changes on MKV use mkvpropedit in place. Anything else (other containers, or any
    /// track removal) is a stream-copy ffmpeg remux, then the new file is swapped in. No re-encoding.
    /// Tracks with an undetermined language ("und") are kept, since they may be mislabeled wanted tracks.
    /// </summary>
    public static async Task<int> RunAsync(ScanReport report, JellyfinClient jf, FixOptions opt)
    {
        var langs = report.Languages;
        int fixedCount = 0, already = 0, skipped = 0, failed = 0;
        bool? haveMkvProp = null;

        bool Selected(StreamInfo s) => Languages.Matches(s.Language, langs) || Languages.Normalize(s.Language) == "und";

        // Leftovers from an interrupted run (Ctrl-C mid-remux): ours are always named *.jfnorm-tmp.*
        if (opt.Apply && opt.TempDir != "" && Directory.Exists(opt.TempDir))
        {
            var n = 0;
            foreach (var f in Directory.EnumerateFiles(opt.TempDir, "*.jfnorm-tmp.*"))
                try { File.Delete(f); n++; } catch { }
            if (n > 0) Console.WriteLine($"Removed {n} leftover temp file(s) from {opt.TempDir}.");
        }

        // Quick in-place edits first; slow remuxes wait for the second pass.
        var deferred = new List<ItemResult>();
        for (var pass = 1; pass <= 2; pass++)
        foreach (var item in pass == 1 ? report.Items : deferred)
        {
            if (pass == 1 && opt.Apply && MapPath(item.Path, opt.PathMaps) is { } p0)
            {
                // A temp file next to the media would show up in Jellyfin as a duplicate.
                var stale = Path.Combine(Path.GetDirectoryName(p0) ?? "", Path.GetFileNameWithoutExtension(p0) + ".jfnorm-tmp" + Path.GetExtension(p0));
                if (File.Exists(stale)) { TryDelete(stale); Console.WriteLine($"Removed leftover temp file {stale}"); }
            }
            if (!item.AudioMatch)
            {
                var audioStreams = item.Streams.Where(s => s.Type == "Audio").ToList();
                var onlyUnd = report.IgnoreUndefined && audioStreams.Count > 0 &&
                              audioStreams.All(s => Languages.Normalize(s.Language) == "und");
                Console.WriteLine(onlyUnd
                    ? $"SKIP  {item.Name}: only untagged (und) audio, ignored"
                    : $"SKIP  {item.Name}: no audio track in selected language");
                skipped++;
                continue;
            }

            var audio = item.Streams.Where(s => s.Type == "Audio" && !s.IsExternal).OrderBy(s => s.Index).ToList();
            var subs = item.Streams.Where(s => s.Type == "Subtitle" && !s.IsExternal).OrderBy(s => s.Index).ToList();

            // What survives removal.
            var keepAudio = audio;
            var keepSubs = subs;
            if (opt.RemoveCommentary)
            {
                keepAudio = keepAudio.Where(a => !Tracks.IsCommentary(a)).ToList();
                keepSubs = keepSubs.Where(s => !Tracks.IsCommentary(s)).ToList();
            }
            if (opt.RemoveHearingImpaired)
            {
                var allSubs = item.Streams.Where(s => s.Type == "Subtitle").ToList(); // includes external files
                keepSubs = keepSubs.Where(h =>
                {
                    if (!Tracks.IsHearingImpaired(h)) return true;
                    // Keep it if removing would leave nothing in a language the user wants.
                    var lang = Languages.Normalize(h.Language);
                    var hasRegular = allSubs.Any(o => o != h && !Tracks.IsHearingImpaired(o) && Languages.Normalize(o.Language) == lang);
                    if (Languages.Matches(h.Language, langs) && !hasRegular)
                    {
                        if (pass == 1) Console.WriteLine($"KEEP  {item.Name}: hearing-impaired {lang} subtitle is the only {lang} subtitle");
                        return true;
                    }
                    return false;
                }).ToList();
            }
            if (opt.RemoveAudio) keepAudio = keepAudio.Where(Selected).ToList();
            if (opt.RemoveSubtitles) keepSubs = keepSubs.Where(Selected).ToList();
            if (opt.RemoveSubsIfNoneSelected && !item.SubtitleMatch) keepSubs = new();

            if (keepAudio.Count > 0 && !keepAudio.Any(a => !Tracks.IsCommentary(a) && Languages.Matches(a.Language, langs)))
            {
                Console.WriteLine($"SKIP  {item.Name}: removal would leave no selected-language audio");
                skipped++;
                continue;
            }

            var changes = new List<string>();
            if (keepAudio.Count != audio.Count)
                changes.Add("remove audio: " + Describe(audio.Except(keepAudio)));
            if (keepSubs.Count != subs.Count)
                changes.Add(keepSubs.Count == 0 ? "remove all subtitles" : "remove subtitles: " + Describe(subs.Except(keepSubs)));
            var removal = changes.Count > 0;

            // Default audio, judged on what remains.
            StreamInfo? audioTarget = null;
            var preferred = Scanner.PickPreferredAudio(keepAudio, langs);
            var defaults = keepAudio.Where(a => a.IsDefault).ToList();
            if (preferred != null && !(defaults.Count == 1 && !Tracks.IsCommentary(defaults[0]) &&
                Languages.Normalize(defaults[0].Language) == Languages.Normalize(preferred.Language)))
            {
                audioTarget = preferred;
                changes.Add($"default audio -> {Languages.Normalize(preferred.Language)}");
            }

            // Subtitles: only move an already-default subtitle to the right language; never switch subs on.
            StreamInfo? subTarget = null;
            if (opt.Subtitles && keepSubs.Any(s => s.IsDefault) &&
                !keepSubs.Any(s => s.IsDefault && Languages.Matches(s.Language, langs)) &&
                keepSubs.FirstOrDefault(s => Languages.Matches(s.Language, langs)) is { } st)
            {
                subTarget = st;
                changes.Add($"default subtitle -> {Languages.Normalize(st.Language)}");
            }

            if (changes.Count == 0)
            {
                // The scan counted this item as fixable, yet nothing needs changing here: say why instead of staying silent.
                if (item.AudioMatch && !item.DefaultAudioOk)
                    Console.WriteLine($"NOTE  {item.Name}: scan flagged the default audio, but the embedded tracks look right. Audio as Jellyfin saw it: " +
                        string.Join(" | ", item.Streams.Where(s => s.Type == "Audio").Select(s =>
                            $"#{s.Index} {Languages.Normalize(s.Language)}{(s.IsDefault ? " default" : "")}{(s.IsExternal ? " external" : "")}{(Tracks.IsCommentary(s) ? " commentary" : "")}")));
                already++;
                continue;
            }

            var path = MapPath(item.Path, opt.PathMaps);
            if (path == null || !File.Exists(path))
            {
                Console.WriteLine($"FAIL  {item.Name}: file not found at {path ?? item.Path} (use --path-map?)");
                failed++;
                continue;
            }

            var isMkv = path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase);
            haveMkvProp ??= isMkv ? await Tools.RunsAsync(opt.MkvPropEdit, "--version") : false;
            var useMkvProp = isMkv && !removal && haveMkvProp == true;

            if (pass == 1 && !useMkvProp) { deferred.Add(item); continue; }
            Console.WriteLine($"{(opt.Apply ? "FIX  " : "WOULD")} {item.Name}: {string.Join("; ", changes)} [{(useMkvProp ? "mkvpropedit" : "ffmpeg remux")}]");
            if (!opt.Apply) { fixedCount++; continue; }

            var ok = useMkvProp
                ? await EditMkvAsync(path, audio, subs, audioTarget, subTarget, opt)
                : await RemuxAsync(path, audio, subs, keepAudio, keepSubs, audioTarget, subTarget, opt);
            if (!ok) { failed++; continue; }

            try { await jf.RefreshItemAsync(item.Id); }
            catch (Exception ex) { Console.WriteLine($"WARN  {item.Name}: edited, but Jellyfin refresh failed: {ex.Message}"); }
            fixedCount++;
        }

        Console.WriteLine();
        Console.WriteLine($"{(opt.Apply ? "Fixed" : "Would fix")}: {fixedCount}  already correct: {already}  skipped: {skipped}  failed: {failed}");
        if (!opt.Apply && fixedCount > 0) Console.WriteLine("Dry run only. Re-run with --apply to modify files.");
        return failed > 0 ? 1 : 0;
    }

    private static string Describe(IEnumerable<StreamInfo> streams) =>
        string.Join(", ", streams.Select(s => Languages.Normalize(s.Language) + (Tracks.IsCommentary(s) ? " (commentary)" : "") + (Tracks.IsHearingImpaired(s) ? " (HI)" : "")));

    private static async Task<bool> EditMkvAsync(string path, List<StreamInfo> audio, List<StreamInfo> subs,
        StreamInfo? audioTarget, StreamInfo? subTarget, FixOptions opt)
    {
        var args = new List<string> { path };
        if (audioTarget != null)
            for (var i = 0; i < audio.Count; i++)
            {
                var want = audio[i] == audioTarget;
                if (audio[i].IsDefault != want)
                    args.AddRange(new[] { "--edit", $"track:a{i + 1}", "--set", $"flag-default={(want ? 1 : 0)}" });
            }
        if (subTarget != null)
            for (var i = 0; i < subs.Count; i++)
            {
                var want = subs[i] == subTarget;
                if (subs[i].IsDefault != want)
                    args.AddRange(new[] { "--edit", $"track:s{i + 1}", "--set", $"flag-default={(want ? 1 : 0)}" });
            }
        if (args.Count == 1) return true;

        var (code, output) = await RunToolAsync(opt.MkvPropEdit, args);
        if (code > 1) // 0 = ok, 1 = warnings, 2 = error
        {
            Console.WriteLine($"FAIL  {path}: mkvpropedit exit {code}: {output.Trim()}");
            return false;
        }
        return true;
    }

    private static async Task<bool> RemuxAsync(string path,
        List<StreamInfo> audio, List<StreamInfo> subs,
        List<StreamInfo> keepAudio, List<StreamInfo> keepSubs,
        StreamInfo? audioTarget, StreamInfo? subTarget, FixOptions opt)
    {
        var removal = keepAudio.Count != audio.Count || keepSubs.Count != subs.Count;

        // Removal is destructive: first confirm the file really has the tracks Jellyfin reported,
        // so a stale scan can never delete the wrong track.
        if (removal)
        {
            var actual = await ProbeAsync(opt.FFmpeg, path);
            if (actual == null || !actual.Audio.SequenceEqual(audio.Select(a => Languages.Normalize(a.Language)))
                              || !actual.Subs.SequenceEqual(subs.Select(s => Languages.Normalize(s.Language))))
            {
                Console.WriteLine($"FAIL  {path}: tracks in the file do not match the scan (changed since?). " +
                    (actual == null ? "ffmpeg could not read it. "
                        : $"File: audio [{string.Join(",", actual.Audio)}] subs [{string.Join(",", actual.Subs)}]; scan: audio [{string.Join(",", audio.Select(a => Languages.Normalize(a.Language)))}] subs [{string.Join(",", subs.Select(s => Languages.Normalize(s.Language)))}]. ") +
                    "Re-run scan. Nothing was modified.");
                return false;
            }
        }

        // New audio order: target first, rest unchanged. (Reordering also covers containers
        // with no default flag, such as AVI, where players just pick the first track.)
        var order = keepAudio.Select(a => audio.IndexOf(a)).ToList(); // original audio ordinals to keep
        if (audioTarget != null)
        {
            var t = audio.IndexOf(audioTarget);
            order.Remove(t);
            order.Insert(0, t);
        }

        var sideTmp = Path.Combine(Path.GetDirectoryName(path)!,
            Path.GetFileNameWithoutExtension(path) + ".jfnorm-tmp" + Path.GetExtension(path));
        var tmp = sideTmp;
        if (opt.TempDir != "")
        {
            try { Directory.CreateDirectory(opt.TempDir); }
            catch (Exception ex) { Console.WriteLine($"FAIL  {path}: cannot use temp folder {opt.TempDir}: {ex.Message}"); return false; }
            tmp = Path.Combine(opt.TempDir, $"{Guid.NewGuid():N}.jfnorm-tmp" + Path.GetExtension(path));
        }

        var args = new List<string> { "-nostdin", "-y", "-v", "error", "-i", path, "-ignore_unknown", "-map", "0:v?" };
        foreach (var n in order) { args.Add("-map"); args.Add($"0:a:{n}"); }
        foreach (var s in keepSubs) { args.Add("-map"); args.Add($"0:s:{subs.IndexOf(s)}"); }
        args.AddRange(new[] { "-map", "0:t?", "-map", "0:d?",
                              "-map_metadata", "0", "-map_chapters", "0", "-c", "copy" });

        for (var k = 0; k < order.Count; k++)
        {
            var isTarget = audioTarget != null ? k == 0 : audio[order[k]].IsDefault;
            args.AddRange(new[] { $"-disposition:a:{k}", isTarget ? "default" : "0" });
        }
        for (var i = 0; i < keepSubs.Count; i++)
        {
            var isDefault = subTarget != null ? keepSubs[i] == subTarget : keepSubs[i].IsDefault;
            args.AddRange(new[] { $"-disposition:s:{i}", isDefault ? "default" : "0" });
        }
        args.Add(tmp);

        var (code, output) = await RunToolAsync(opt.FFmpeg, args);
        if (code != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length == 0)
        {
            Console.WriteLine($"FAIL  {path}: ffmpeg exit {code}: {output.Trim()}");
            TryDelete(tmp);
            return false;
        }

        // Check the result has exactly the tracks we meant to keep before it replaces the original.
        var result = await ProbeAsync(opt.FFmpeg, tmp);
        var expectAudio = order.Select(n => Languages.Normalize(audio[n].Language)).ToList();
        var expectSubs = keepSubs.Select(s => Languages.Normalize(s.Language)).ToList();
        if (result == null || !result.Audio.SequenceEqual(expectAudio) || !result.Subs.SequenceEqual(expectSubs))
        {
            Console.WriteLine($"FAIL  {path}: remuxed file has unexpected tracks; original left untouched. " +
                (result == null ? "ffmpeg could not read the new file." :
                $"Expected audio [{string.Join(",", expectAudio)}] subs [{string.Join(",", expectSubs)}], got audio [{string.Join(",", result.Audio)}] subs [{string.Join(",", result.Subs)}]."));
            TryDelete(tmp);
            return false;
        }

        try
        {
            // Temp folder elsewhere: copy next to the original first (one steady pass), so the final swap is a rename
            // and an interrupted copy can never damage the original.
            if (tmp != sideTmp)
            {
                var len = new FileInfo(tmp).Length;
                File.Copy(tmp, sideTmp, overwrite: true);
                if (new FileInfo(sideTmp).Length != len) { TryDelete(sideTmp); TryDelete(tmp); Console.WriteLine($"FAIL  {path}: copy back from temp folder was incomplete; original left untouched."); return false; }
                TryDelete(tmp);
                tmp = sideTmp;
            }
            if (opt.Backup)
            {
                File.Move(path, path + ".orig", overwrite: true);
                File.Move(tmp, path);
            }
            else
            {
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL  {path}: could not replace file: {ex.Message} (new file left at {tmp})");
            return false;
        }
        return true;
    }

    internal sealed record Probe(List<string> Audio, List<string> Subs);

    /// <summary>Lists a file's audio/subtitle languages (in file order) by parsing `ffmpeg -i` output.</summary>
    internal static async Task<Probe?> ProbeAsync(string ffmpeg, string path)
    {
        var (_, output) = await RunToolAsync(ffmpeg, new[] { "-hide_banner", "-i", path });
        var audio = new List<string>();
        var subs = new List<string>();
        var rx = new Regex(@"^\s*Stream #0:\d+(?:\[[^\]]*\])?(?:\((?<lang>[^)]*)\))?[^:\r\n]*: (?<type>Audio|Subtitle|Video|Data|Attachment)",
            RegexOptions.Multiline);
        var found = false;
        foreach (Match m in rx.Matches(output))
        {
            found = true;
            var lang = Languages.Normalize(m.Groups["lang"].Success ? m.Groups["lang"].Value : null);
            if (m.Groups["type"].Value == "Audio") audio.Add(lang);
            else if (m.Groups["type"].Value == "Subtitle") subs.Add(lang);
        }
        return found ? new Probe(audio, subs) : null;
    }

    internal static void TryDelete(string p) { try { File.Delete(p); } catch { } }

    internal static string? MapPath(string? path, List<(string From, string To)> maps)
    {
        if (path == null) return null;
        foreach (var (from, to) in maps)
            if (path.StartsWith(from, StringComparison.OrdinalIgnoreCase))
                return to + path[from.Length..].Replace('/', Path.DirectorySeparatorChar);
        return path;
    }

    internal static async Task<(int, string)> RunToolAsync(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true, // never let a tool read (or wait on) the console's keyboard
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            p.StandardInput.Close();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return (p.ExitCode, await stdout + await stderr);
        }
        catch (Exception ex)
        {
            return (2, $"could not run {exe}: {ex.Message}");
        }
    }
}
