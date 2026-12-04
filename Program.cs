using System.Text.Json;
using JellyfinNormalizer;

ConsoleGuard.DisableQuickEdit();

const string Usage = """
jfnorm - normalize the media in Jellyfin libraries (currently: audio/subtitle languages)

Usage:
  jfnorm languages                 List known language codes and their alternative tags
  jfnorm configure                 Interactive setup; saves settings for later runs
  jfnorm libraries [--url URL] [--key KEY]
  jfnorm scan  --lang eng [--lang jpn ...] [--library NAME ...] [--ignore-und] [--require-subs] [--paths] [--report FILE]
  jfnorm replace [--apply] [--limit N]     Re-download items that have no audio in a wanted language
  jfnorm convert [--apply] [--backup] [--cpu]     Convert AVI files to MP4 (H.265 + AAC)
  jfnorm convert-hi [--apply] [--item TEXT]       Write regular .srt subtitles from hearing-impaired (SDH/CC) ones
  jfnorm identify [--apply] [--backup] [--no-speech] [--item TEXT] [--force] [--set LANG --track N] [--explain]   Find the language of untagged (und) tracks
  jfnorm fix   [--report FILE] [--apply] [--subtitles]
  (fix) --temp-dir <folder>   Write remuxes here first (use an SSD when media is on an HDD); quick in-place edits always run first
               [--remove-audio] [--remove-commentary] [--remove-hi] [--remove-subs | --remove-subs-if-none]
               [--path-map "/media=D:\Media" ...] [--backup]
               [--ffmpeg PATH] [--mkvpropedit PATH]

Settings come from options, then env JELLYFIN_URL / JELLYFIN_API_KEY, then the saved
configuration. If something required is missing, setup starts automatically.
Common options:
  --url URL        Jellyfin base URL, e.g. http://localhost:8096
  --key KEY        Jellyfin API key (Dashboard > API Keys)

scan:
  --lang CODE      Wanted language as a three-letter code (eng, jpn...). Repeat or comma-separate;
                   order is priority for choosing the primary track.
  --library NAME   Library to scan. Repeat for several. Default: all libraries.
  --require-subs   (scan) Also flag items that have no subtitles at all (not only ones lacking the wanted language)
  --paths          (scan) Show each failing item's full file path
  --ignore-und     Ignore tracks with no language tag ("und") entirely: they are not counted
                   as matches and never reported as problems. A file with only untagged
                   audio is not flagged.
  --report FILE    Save the report here instead. By default every scan is saved automatically
                   under %LOCALAPPDATA%\JellyfinNormalizer
eports (timestamped copy + latest.json).
  Passes when an item has an audio track in a wanted language and, if it has any
  subtitles, at least one in a wanted language.

identify:
  Reads the scan report and works out the language of tracks tagged "und": from the track
  title ("English 5.1"), or, for embedded text subtitles, by detecting the language of the
  subtitle text (needs 90%+ confidence). Untagged audio without a telling title is identified
  by listening (three 30-second clips from the middle) with whisper.cpp, which runs locally;
  nothing is uploaded. Pass --no-speech to skip this. The first use
  downloads whisper.cpp and a model (about 160 MB, checksum-verified). It takes several seconds
  per track, results are cached, and a language is only accepted when the clips agree.
  Dry run unless --apply is given; --apply writes the language into the file
  (MKV in place with mkvpropedit, anything else with an ffmpeg stream-copy remux).
  Run 'scan' again afterwards.
  --item TEXT      Only handle items whose title, path or Jellyfin id contains TEXT.
  --force          Check EVERY track of the selected items, not just untagged ones, and ignore saved
                   results. A track whose detected language differs from its tag is re-tagged
                   (identification is a best guess: use it with --item, and look at the dry run first).
  --explain        Show how a speech result was reached: which audio track was listened to (as ffmpeg
                   sees it) and what whisper heard in each clip. Ignores saved results. Use with --item.
  --set LANG       Skip detection and write this language (three-letter code) onto one track of the
                   one item chosen with --item, e.g. when you listened and know better than the tag.
                   --track N picks the audio track (1-based; optional when there is only one);
                   add --subtitle to number the subtitle tracks instead. Dry run unless --apply.

replace:
  For items whose audio has no wanted language (untagged "und" items are left alone: run identify
  first), asks Radarr/Sonarr to search the indexers and looks at the language each release is
  labelled with (read from the release name, so only as reliable as the names). Dry run unless
  --apply: it lists the release it would take. With --apply it DELETES the current file through
  Radarr/Sonarr (their recycle-bin setting applies) and grabs that release. Single-episode
  releases only (no season packs). If grabbing fails after the delete, it starts the normal
  automatic search instead. Items not found in Radarr/Sonarr (matched by file name) are skipped.
  --radarr-url/--radarr-key, --sonarr-url/--sonarr-key  (or env RADARR_URL, RADARR_API_KEY,
                   SONARR_URL, SONARR_API_KEY, or 'configure')
  --limit N        Handle at most N items; try a few first.

convert:
  Converts every .avi in the scan report to .mp4 next to it. AVI cannot hold track languages or
  default flags; MP4 can. Video is always re-encoded to H.265 and audio to AAC 192k (lossy).
  Uses the NVIDIA GPU (hevc_nvenc) when ffmpeg can, which is many times faster; otherwise the
  CPU (x265, CRF 24), which is slow. --cpu forces the CPU: smaller files, much longer.
  The original is deleted only after the new file is checked (same tracks and length);
  --backup keeps it as FILE.avi.orig. Dry run unless --apply is given. Afterwards Jellyfin is
  asked to rescan. Then run 'scan' and 'identify --apply'.

fix:
  Reads the scan report. For each item that has a wanted-language audio track, makes
  the preferred one the primary track in the file. MKV: flags edited in place with
  mkvpropedit if available. Any other format (or MKV without mkvpropedit): ffmpeg
  stream-copy remux (no re-encode) that puts the track first and sets it default.
  Dry run unless --apply is given.
  --apply          Needs ffmpeg: if not on PATH it is downloaded once (checksum-verified)
                   to the per-user tools folder. mkvpropedit is optional and used if present.
  --backup         Keep the original as FILE.orig after an ffmpeg remux (needs free space).
  --remove-audio   Remove audio tracks not in a wanted language (never the last wanted one).
  --remove-commentary
                   Remove commentary tracks (audio and subtitles) in any language, recognized by
                   track title ("Director's Commentary", etc.). Never removes the last real audio track.
  --remove-hi      Remove hearing-impaired subtitles (SDH/CC), recognized by Jellyfin's flag or the
                   title. A hearing-impaired track is kept when it is the only subtitle in a wanted
                   language, so the file still has subtitles you asked for.
  --remove-subs    Remove subtitle tracks not in a wanted language.
  --remove-subs-if-none
                   Remove ALL subtitles from a file when none are in a wanted language.
                   Removal needs an ffmpeg remux and checks the file still matches the scan first.
                   Tracks with unknown language (und) are kept. External subtitle files are untouched.
  --subtitles      Also move an existing default subtitle to a wanted language.
  --path-map A=B   Translate Jellyfin paths to local ones (e.g. when Jellyfin runs in Docker).
""";

Console.OutputEncoding = System.Text.Encoding.UTF8;

// Helper mode used by the auto-updater (see Updater.cs).
if (args.Length == 3 && args[0] == "--finish-update") return await Updater.FinishAsync(args);

// Always update automatically and silently; the new version takes effect on the next launch.
await Updater.CheckAsync();

// Help starts with the running version.
var HelpText = Usage.Replace("jfnorm - ", $"jfnorm {Updater.CurrentVersion()} - ");

try
{
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help") { Console.WriteLine(HelpText); return 0; }
    if (args[0] is "--version" or "version") { Console.WriteLine(Updater.CurrentVersion()); return 0; }

    var cmd = args[0].ToLowerInvariant();
    var opts = ParseArgs(args.Skip(1).ToArray());
    var cfg = AppConfig.Load();

    if (cmd == "languages")
    {
        Console.WriteLine("Configure languages with the three-letter code (first column). Tracks tagged with any alternative also match.");
        foreach (var (code, alts) in Languages.Rows())
            Console.WriteLine($"{code}  <-  {string.Join(", ", alts)}");
        return 0;
    }

    if (cmd == "configure")
    {
        await Configurator.RunAsync(cfg);
        return 0;
    }

    // Precedence: command-line option > environment variable > saved configuration.
    string One(string k, string? env, string saved) =>
        opts.TryGetValue(k, out var v) ? v[^1] : Or(env != null ? Environment.GetEnvironmentVariable(env) : null, saved);
    List<string> Many(string k, List<string> saved) => opts.TryGetValue(k, out var v) ? v : saved;

    var interactive = !Console.IsInputRedirected;
    var needsSetup = One("url", "JELLYFIN_URL", cfg.Url) == "" || One("key", "JELLYFIN_API_KEY", cfg.ApiKey) == ""
                     || (cmd == "scan" && Many("lang", cfg.Languages).Count == 0);
    if (needsSetup && interactive && (cmd is "scan" or "fix" or "libraries"))
    {
        Console.WriteLine("Some required settings are missing, starting setup." + Environment.NewLine);
        cfg = await Configurator.RunAsync(cfg);
        Console.WriteLine();
    }

    // Reports are saved automatically; --report (or a configured custom file) overrides the location.
    var customReport = One("report", null, cfg.Report);
    if (customReport == "report.json" && !opts.ContainsKey("report")) customReport = ""; // old default
    var reportPath = customReport != "" ? customReport : ScanReport.LatestPath;
    var json = new JsonSerializerOptions { WriteIndented = true };

    var url = One("url", "JELLYFIN_URL", cfg.Url);
    var key = One("key", "JELLYFIN_API_KEY", cfg.ApiKey);
    if (url == "" || key == "") { Console.Error.WriteLine("Need a Jellyfin URL and API key: run 'configure', or pass --url and --key."); return 2; }
    using var jf = new JellyfinClient(url, key);

    switch (cmd)
    {
        case "replace":
        {
            if (!File.Exists(reportPath)) { Console.Error.WriteLine($"Report not found: {reportPath}. Run 'scan' first (it saves a report automatically)."); return 2; }
            var rep = JsonSerializer.Deserialize<ScanReport>(await File.ReadAllTextAsync(reportPath))!;
            int.TryParse(One("limit", null, "0"), out var limit);
            var ro = new Replacer.Options(
                One("radarr-url", "RADARR_URL", cfg.RadarrUrl), One("radarr-key", "RADARR_API_KEY", cfg.RadarrKey),
                One("sonarr-url", "SONARR_URL", cfg.SonarrUrl), One("sonarr-key", "SONARR_API_KEY", cfg.SonarrKey),
                opts.ContainsKey("apply"), limit);
            return await Replacer.RunAsync(rep, jf, ro);
        }

        case "libraries":
            foreach (var l in await jf.GetLibrariesAsync()) Console.WriteLine($"{l.Name}  [{l.CollectionType ?? "mixed"}]");
            return 0;

        case "scan":
        {
            var langs = Many("lang", cfg.Languages).SelectMany(s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
            if (langs.Count == 0) { Console.Error.WriteLine("scan needs at least one --lang."); return 2; }
            var badLangs = langs.Where(l => !Languages.IsThreeLetterCode(l)).ToList();
            if (badLangs.Count > 0)
            {
                Console.Error.WriteLine("Languages must be three-letter codes (e.g. eng, jpn). Not valid: " + string.Join(", ", badLangs));
                return 2;
            }

            var all = await jf.GetLibrariesAsync();
            var wanted = Many("library", cfg.Libraries);
            var libs = wanted.Count == 0 ? all : all.Where(l => wanted.Contains(l.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            foreach (var w in wanted.Where(w => !all.Any(l => l.Name.Equals(w, StringComparison.OrdinalIgnoreCase))))
                Console.Error.WriteLine($"Library not found: {w}");
            if (libs.Count == 0) { Console.Error.WriteLine("No libraries to scan."); return 2; }

            var ignoreUnd = opts.ContainsKey("ignore-und") || cfg.IgnoreUndefined;
            var showPaths = opts.ContainsKey("paths");
            var requireSubs = opts.ContainsKey("require-subs");
            var report = new ScanReport { Languages = langs, IgnoreUndefined = ignoreUnd };
            foreach (var lib in libs)
            {
                Console.WriteLine($"Scanning {lib.Name}...");
                await foreach (var item in jf.GetItemsAsync(lib))
                {
                    var r = Scanner.Evaluate(item, lib.Name, langs, ignoreUnd, requireSubs);
                    report.Items.Add(r);
                    if (!r.Passed)
                    {
                        Console.WriteLine($"  FAIL {r.Name}: {string.Join("; ", r.Problems)}");
                        if (showPaths) Console.WriteLine($"       {r.Path}");
                    }
                }
            }

            var reportJson = JsonSerializer.Serialize(report, json);
            string? archived = null;
            if (customReport != "")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
                await File.WriteAllTextAsync(reportPath, reportJson);
            }
            else archived = report.SaveAutomatic(reportJson);
            var failed = report.Items.Count(i => !i.Passed);
            var fixable = report.Items.Count(i => i.AudioMatch && !i.DefaultAudioOk);
            Console.WriteLine();
            Console.WriteLine($"Scanned {report.Items.Count} items: {report.Items.Count - failed} passed, {failed} failed.");
            var noSubs = report.Items.Count(i => !i.SubtitleMatch);
            if (requireSubs) Console.WriteLine($"{noSubs} item(s) have no subtitle in {string.Join("/", langs)} ({report.Items.Count(i => !i.HasSubtitles)} have no subtitles at all).");
            Console.WriteLine($"{fixable} item(s) have a wanted audio track that is not the default (fixable with 'fix').");
            Console.WriteLine($"Report saved: {Path.GetFullPath(archived ?? reportPath)}");
            if (archived != null) Console.WriteLine($"'fix' will use it automatically (latest: {reportPath}).");
            return 0;
        }

        case "fix":
        case "identify":
        case "convert":
        case "convert-hi":
        {
            if (!File.Exists(reportPath)) { Console.Error.WriteLine($"Report not found: {reportPath}. Run 'scan' first (it saves a report automatically)."); return 2; }
            var report = JsonSerializer.Deserialize<ScanReport>(await File.ReadAllTextAsync(reportPath))!;
            var fo = new FixOptions
            {
                Apply = opts.ContainsKey("apply"),
                Subtitles = opts.ContainsKey("subtitles") || cfg.Subtitles,
                MkvPropEdit = One("mkvpropedit", null, Or(cfg.MkvPropEdit, "mkvpropedit")),
                FFmpeg = One("ffmpeg", null, Or(cfg.FFmpeg, "ffmpeg")),
                Backup = opts.ContainsKey("backup") || cfg.Backup,
                Cpu = opts.ContainsKey("cpu"),
                TempDir = One("temp-dir", null, ""),
                ItemFilter = One("item", null, ""),
                Force = opts.ContainsKey("force"),
                Explain = opts.ContainsKey("explain"),
                SetLanguage = One("set", null, ""),
                SetSubtitle = opts.ContainsKey("subtitle"),
                RemoveAudio = opts.ContainsKey("remove-audio") || cfg.RemoveAudio,
                RemoveCommentary = opts.ContainsKey("remove-commentary") || cfg.RemoveCommentary,
                RemoveHearingImpaired = opts.ContainsKey("remove-hi") || cfg.RemoveHearingImpaired,
                RemoveSubtitles = opts.ContainsKey("remove-subs") || cfg.RemoveSubtitles,
                RemoveSubsIfNoneSelected = opts.ContainsKey("remove-subs-if-none") || cfg.RemoveSubsIfNoneSelected,
            };
            foreach (var m in Many("path-map", cfg.PathMaps))
            {
                var eq = m.IndexOf('=');
                if (eq <= 0) { Console.Error.WriteLine($"Bad --path-map '{m}', expected FROM=TO"); return 2; }
                fo.PathMaps.Add((m[..eq], m[(eq + 1)..]));
            }
            int.TryParse(One("track", null, "0"), out var setTrack); fo.SetTrack = setTrack;
            fo.Speech = cmd == "identify" && !opts.ContainsKey("no-speech") && fo.SetLanguage == ""; // on by default
            if (fo.Apply || (cmd is "identify" && fo.SetLanguage == "") || cmd == "convert")
            {
                // Make sure ffmpeg exists before touching anything; downloads it on first run.
                var ff = await Tools.EnsureFFmpegAsync(fo.FFmpeg);
                if (ff != null) fo.FFmpeg = ff;
                else Console.Error.WriteLine("Continuing without ffmpeg: only MKV files with mkvpropedit can be fixed.");
            }
            if (fo.Apply && cmd is "fix" or "identify")
            {
                // mkvpropedit makes MKV changes instant; fetched automatically on Windows, otherwise ffmpeg is used.
                var mp = await Tools.EnsureMkvPropEditAsync(fo.MkvPropEdit);
                if (mp != null) fo.MkvPropEdit = mp;
            }
            if (fo.Speech)
            {
                await Tools.EnsureVcRuntimeAsync(); // whisper.cpp needs it on Windows
                fo.Whisper = await Tools.EnsureWhisperAsync();
                if (fo.Whisper == null) fo.Speech = false;
            }
            return cmd switch
            {
                "identify" => await Identifier.RunAsync(report, jf, fo),
                "convert" => await Converter.RunAsync(report, jf, fo),
                "convert-hi" => await HiConverter.RunAsync(report, jf, fo),
                _ => await Fixer.RunAsync(report, jf, fo),
            };
        }

        default:
            Console.Error.WriteLine($"Unknown command '{cmd}'.\n\n{HelpText}");
            return 2;
    }
}
catch (HttpRequestException ex)
{
    Console.Error.WriteLine($"Jellyfin request failed: {ex.Message}");
    return 1;
}

static string Or(string? v, string fallback) => string.IsNullOrEmpty(v) ? fallback : v;

static Dictionary<string, List<string>> ParseArgs(string[] a)
{
    var d = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < a.Length; i++)
    {
        if (!a[i].StartsWith("--")) continue;
        var k = a[i][2..];
        var val = i + 1 < a.Length && !a[i + 1].StartsWith("--") ? a[++i] : "true";
        if (!d.TryGetValue(k, out var list)) d[k] = list = new();
        list.Add(val);
    }
    return d;
}
