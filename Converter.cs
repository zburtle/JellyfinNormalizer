using System.Globalization;

namespace JellyfinNormalizer;

/// <summary>
/// Converts AVI files to MP4. AVI cannot store per-track languages or default flags, so the other
/// functions cannot do much for it; MP4 can. Video is always re-encoded to H.265 and audio to AAC.
/// The original is only replaced after the new file has been checked.
/// </summary>
public static class Converter
{
    public static async Task<int> RunAsync(ScanReport report, JellyfinClient jf, FixOptions opt)
    {
        int found = 0, converted = 0, skipped = 0, failed = 0;

        // Prefer the NVIDIA hardware encoder (many times faster); fall back to the CPU encoder if it is not usable.
        var gpu = false;
        if (opt.Apply)
        {
            gpu = !opt.Cpu && await GpuEncoderWorksAsync(opt.FFmpeg);
            Console.WriteLine(gpu ? "Encoder: NVIDIA GPU (hevc_nvenc)" : opt.Cpu ? "Encoder: CPU (x265), as requested" : "Encoder: CPU (x265); NVIDIA hardware encoding is not available");
        }

        foreach (var item in report.Items)
        {
            var path = Fixer.MapPath(item.Path, opt.PathMaps);
            if (path == null || !path.EndsWith(".avi", StringComparison.OrdinalIgnoreCase)) continue;
            found++;

            if (!File.Exists(path)) { Console.WriteLine($"FAIL  {item.Name}: file not found at {path} (use --path-map?)"); failed++; continue; }
            var target = Path.ChangeExtension(path, ".mp4");
            if (File.Exists(target)) { Console.WriteLine($"SKIP  {item.Name}: {Path.GetFileName(target)} already exists"); skipped++; continue; }

            var sizeGb = new FileInfo(path).Length / 1073741824.0;
            if (!opt.Apply) { Console.WriteLine($"WOULD {item.Name}: {Path.GetFileName(path)} -> .mp4 ({sizeGb:F1} GB)"); continue; }

            Console.WriteLine($"CONVERT {item.Name} ({sizeGb:F1} GB, H.265 encode, this takes a while)...");
            if (await ConvertOneAsync(path, target, opt, gpu)) converted++; else failed++;
        }

        if (found == 0) Console.WriteLine("No AVI files in the scan report.");
        Console.WriteLine($"{(opt.Apply ? "Converted" : "Would convert")}: {(opt.Apply ? converted : found - skipped - failed)} of {found} AVI file(s). Skipped: {skipped}. Failed: {failed}.");
        if (opt.Apply && converted > 0)
        {
            try { await jf.RefreshLibraryAsync(); Console.WriteLine("Asked Jellyfin to rescan its libraries so it picks up the new files."); }
            catch (Exception ex) { Console.WriteLine($"WARN  could not ask Jellyfin to rescan ({ex.Message}); run a library scan in the dashboard."); }
            Console.WriteLine("Next: run 'scan' again, then 'identify --apply' to tag languages (MP4 can store them).");
        }
        return failed > 0 ? 1 : 0;
    }

    private static async Task<bool> ConvertOneAsync(string path, string target, FixOptions opt, bool gpu)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".jfnorm-tmp.mp4");
        var source = await Fixer.ProbeAsync(opt.FFmpeg, path);
        var sourceDuration = await SpeechDetector.GetDurationAsync(opt.FFmpeg, path);
        if (source == null) { Console.WriteLine($"FAIL  {path}: ffmpeg could not read the file."); return false; }

        // Always transcode: H.265 video and AAC audio. Subtitles (rare in AVI) become mov_text.
        var args = new List<string> { "-nostdin", "-y", "-v", "error", "-fflags", "+genpts", "-i", path,
            "-map", "0:v", "-map", "0:a?", "-map", "0:s?", "-map_metadata", "0", "-map_chapters", "0" };
        if (gpu) args.AddRange(new[] { "-c:v", "hevc_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "26", "-b:v", "0" });
        else args.AddRange(new[] { "-c:v", "libx265", "-preset", "medium", "-crf", "24", "-x265-params", "log-level=error" });
        args.AddRange(new[] { "-pix_fmt", "yuv420p", "-tag:v", "hvc1",
            "-c:a", "aac", "-b:a", "192k", "-c:s", "mov_text",
            "-movflags", "+faststart", tmp });

        var (rc, output) = await Fixer.RunToolAsync(opt.FFmpeg, args);
        if (rc != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length == 0)
        {
            Console.WriteLine($"FAIL  {path}: ffmpeg exit {rc}: {FirstLine(output)}");
            Fixer.TryDelete(tmp);
            return false;
        }

        // The new file must have the same tracks and (nearly) the same length before it replaces anything.
        var result = await Fixer.ProbeAsync(opt.FFmpeg, tmp);
        var newDuration = await SpeechDetector.GetDurationAsync(opt.FFmpeg, tmp);
        var tolerance = Math.Max(2.0, sourceDuration * 0.01);
        if (result == null || result.Audio.Count != source.Audio.Count || result.Subs.Count != source.Subs.Count
            || (sourceDuration > 0 && Math.Abs(newDuration - sourceDuration) > tolerance))
        {
            Console.WriteLine($"FAIL  {path}: converted file does not match the original " +
                $"(audio {source.Audio.Count}->{result?.Audio.Count.ToString() ?? "?"}, subs {source.Subs.Count}->{result?.Subs.Count.ToString() ?? "?"}, " +
                $"length {sourceDuration.ToString("F0", CultureInfo.InvariantCulture)}s->{newDuration.ToString("F0", CultureInfo.InvariantCulture)}s). Original left untouched.");
            Fixer.TryDelete(tmp);
            return false;
        }

        try
        {
            File.Move(tmp, target);
            if (opt.Backup) File.Move(path, path + ".orig", overwrite: true);
            else File.Delete(path);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL  {path}: could not finish: {ex.Message}");
            Fixer.TryDelete(tmp);
            return false;
        }
        return true;
    }

    /// <summary>True when ffmpeg can actually encode H.265 on an NVIDIA GPU here (driver, card and ffmpeg build all fine).</summary>
    private static async Task<bool> GpuEncoderWorksAsync(string ffmpeg)
    {
        var (rc, _) = await Fixer.RunToolAsync(ffmpeg, new[]
        {
            "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=black:s=320x240:d=0.2",
            "-c:v", "hevc_nvenc", "-f", "null", "-",
        });
        return rc == 0;
    }

    private static string FirstLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "no details";
}
