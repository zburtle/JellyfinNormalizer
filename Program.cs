using System.Text.Json;
using JellyfinNormalizer;

const string Usage = """
jfnorm - normalize the media in Jellyfin libraries (currently: audio/subtitle languages)

Usage:
  jfnorm languages                 List known language codes and their alternative tags
  jfnorm configure                 Interactive setup; saves settings for later runs
  jfnorm libraries [--url URL] [--key KEY]
  jfnorm scan  --lang eng [--lang jpn ...] [--library NAME ...] [--report report.json]
  jfnorm fix   [--report report.json] [--apply] [--subtitles]
               [--remove-audio] [--remove-subs | --remove-subs-if-none]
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
  --report FILE    Where to write the results (default report.json).
  Passes when an item has an audio track in a wanted language and, if it has any
  subtitles, at least one in a wanted language.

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
  --remove-subs    Remove subtitle tracks not in a wanted language.
  --remove-subs-if-none
                   Remove ALL subtitles from a file when none are in a wanted language.
                   Removal needs an ffmpeg remux and checks the file still matches the scan first.
                   Tracks with unknown language (und) are kept. External subtitle files are untouched.
  --subtitles      Also move an existing default subtitle to a wanted language.
  --path-map A=B   Translate Jellyfin paths to local ones (e.g. when Jellyfin runs in Docker).
""";

Console.OutputEncoding = System.Text.Encoding.UTF8;

try
{
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help") { Console.WriteLine(Usage); return 0; }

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

    var reportPath = One("report", null, Or(cfg.Report, "report.json"));
    var json = new JsonSerializerOptions { WriteIndented = true };

    var url = One("url", "JELLYFIN_URL", cfg.Url);
    var key = One("key", "JELLYFIN_API_KEY", cfg.ApiKey);
    if (url == "" || key == "") { Console.Error.WriteLine("Need a Jellyfin URL and API key: run 'configure', or pass --url and --key."); return 2; }
    using var jf = new JellyfinClient(url, key);

    switch (cmd)
    {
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

            var report = new ScanReport { Languages = langs };
            foreach (var lib in libs)
            {
                Console.WriteLine($"Scanning {lib.Name}...");
                await foreach (var item in jf.GetItemsAsync(lib))
                {
                    var r = Scanner.Evaluate(item, lib.Name, langs);
                    report.Items.Add(r);
                    if (!r.Passed) Console.WriteLine($"  FAIL {r.Name}: {string.Join("; ", r.Problems)}");
                }
            }

            await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, json));
            var failed = report.Items.Count(i => !i.Passed);
            var fixable = report.Items.Count(i => i.AudioMatch && !i.DefaultAudioOk);
            Console.WriteLine();
            Console.WriteLine($"Scanned {report.Items.Count} items: {report.Items.Count - failed} passed, {failed} failed.");
            Console.WriteLine($"{fixable} item(s) have a wanted audio track that is not the default (fixable with 'fix').");
            Console.WriteLine($"Report: {Path.GetFullPath(reportPath)}");
            return 0;
        }

        case "fix":
        {
            if (!File.Exists(reportPath)) { Console.Error.WriteLine($"Report not found: {reportPath}. Run 'scan' first."); return 2; }
            var report = JsonSerializer.Deserialize<ScanReport>(await File.ReadAllTextAsync(reportPath))!;
            var fo = new FixOptions
            {
                Apply = opts.ContainsKey("apply"),
                Subtitles = opts.ContainsKey("subtitles") || cfg.Subtitles,
                MkvPropEdit = One("mkvpropedit", null, Or(cfg.MkvPropEdit, "mkvpropedit")),
                FFmpeg = One("ffmpeg", null, Or(cfg.FFmpeg, "ffmpeg")),
                Backup = opts.ContainsKey("backup") || cfg.Backup,
                RemoveAudio = opts.ContainsKey("remove-audio") || cfg.RemoveAudio,
                RemoveSubtitles = opts.ContainsKey("remove-subs") || cfg.RemoveSubtitles,
                RemoveSubsIfNoneSelected = opts.ContainsKey("remove-subs-if-none") || cfg.RemoveSubsIfNoneSelected,
            };
            foreach (var m in Many("path-map", cfg.PathMaps))
            {
                var eq = m.IndexOf('=');
                if (eq <= 0) { Console.Error.WriteLine($"Bad --path-map '{m}', expected FROM=TO"); return 2; }
                fo.PathMaps.Add((m[..eq], m[(eq + 1)..]));
            }
            if (fo.Apply)
            {
                // Make sure ffmpeg exists before touching anything; downloads it on first run.
                var ff = await Tools.EnsureFFmpegAsync(fo.FFmpeg);
                if (ff != null) fo.FFmpeg = ff;
                else Console.Error.WriteLine("Continuing without ffmpeg: only MKV files with mkvpropedit can be fixed.");
            }
            return await Fixer.RunAsync(report, jf, fo);
        }

        default:
            Console.Error.WriteLine($"Unknown command '{cmd}'.\n\n{Usage}");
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
