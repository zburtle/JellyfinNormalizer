namespace JellyfinNormalizer;

/// <summary>
/// Language identifiers in media files are not standardized. A track may be tagged "eng", "en",
/// "en-US", "ENU", "english" and so on. Configuration always uses the three-letter code; every
/// code found in a file (and every configured code) is mapped to one canonical three-letter code
/// before comparing, so they all match.
///
/// To teach the program a new alternative, add it to the right row of <see cref="Table"/>.
/// The first entry of a row is the canonical code; the rest are known alternatives.
/// Region/script suffixes ("en-US", "pt_BR", "zh-Hant") are stripped automatically.
/// </summary>
public static class Languages
{
    private static readonly string[][] Table =
    {
        //            canonical, alternatives (2-letter, ISO 639-2/B, names, common non-standard tags)
        new[] { "eng", "en", "english", "enu" },
        new[] { "fra", "fr", "fre", "french", "francais", "français", "fra" },
        new[] { "deu", "de", "ger", "german", "deutsch", "deu" },
        new[] { "spa", "es", "esp", "spanish", "espanol", "español", "castellano" },
        new[] { "ita", "it", "italian", "italiano" },
        new[] { "jpn", "ja", "jp", "jap", "japanese" },
        new[] { "kor", "ko", "kr", "korean" },
        new[] { "zho", "zh", "chi", "cn", "chs", "cht", "zhs", "zht", "cmn", "yue", "chinese", "mandarin", "cantonese" },
        new[] { "rus", "ru", "russian" },
        new[] { "por", "pt", "ptb", "portuguese" },
        new[] { "nld", "nl", "dut", "dutch", "flemish" },
        new[] { "swe", "sv", "swedish" },
        new[] { "nor", "no", "nb", "nob", "nn", "nno", "norwegian" },
        new[] { "dan", "da", "dk", "danish", "dansk" },
        new[] { "fin", "fi", "finnish", "suomi" },
        new[] { "pol", "pl", "polish", "polski" },
        new[] { "ces", "cs", "cze", "cz", "czech" },
        new[] { "ell", "el", "gre", "gr", "greek" },
        new[] { "heb", "he", "iw", "hebrew" },
        new[] { "ara", "ar", "arabic" },
        new[] { "hin", "hi", "hindi" },
        new[] { "tur", "tr", "turkish" },
        new[] { "hun", "hu", "hungarian", "magyar" },
        new[] { "tha", "th", "thai" },
        new[] { "ukr", "uk", "ua", "ukrainian" },
        new[] { "ron", "ro", "rum", "mol", "mo", "romanian", "moldavian", "moldovan" },
        new[] { "vie", "vi", "vietnamese" },
        new[] { "ind", "id", "in", "indonesian" },
        new[] { "msa", "ms", "may", "malay" },
        new[] { "fas", "fa", "per", "persian", "farsi" },
        new[] { "bul", "bg", "bulgarian" },
        new[] { "hrv", "hr", "croatian" },
        new[] { "srp", "sr", "serbian" },
        new[] { "slk", "sk", "slo", "slovak" },
        new[] { "slv", "sl", "slovenian", "slovene" },
        new[] { "cat", "ca", "catalan" },
        new[] { "eus", "eu", "baq", "basque" },
        new[] { "glg", "gl", "galician" },
        new[] { "isl", "is", "ice", "icelandic" },
        new[] { "lit", "lt", "lithuanian" },
        new[] { "lav", "lv", "latvian" },
        new[] { "est", "et", "estonian" },
        new[] { "tam", "ta", "tamil" },
        new[] { "tel", "te", "telugu" },
        new[] { "ben", "bn", "bengali" },
        new[] { "urd", "ur", "urdu" },
        new[] { "fil", "tl", "tgl", "filipino", "tagalog" },
        new[] { "lat", "la", "latin" },
        // Languages whose ISO 639-2/B code differs from the /T code: ffmpeg writes B ("alb"), Jellyfin reports T ("sqi").
        new[] { "sqi", "sq", "alb", "albanian" },
        new[] { "mkd", "mk", "mac", "macedonian" },
        new[] { "hye", "hy", "arm", "armenian" },
        new[] { "kat", "ka", "geo", "georgian" },
        new[] { "mya", "my", "bur", "burmese" },
        new[] { "mri", "mi", "mao", "maori" },
        new[] { "bod", "bo", "tib", "tibetan" },
        new[] { "cym", "cy", "wel", "welsh" },
        new[] { "mar", "mr", "marathi" },
        new[] { "mal", "ml", "malayalam" },
        new[] { "kan", "kn", "kannada" },
        new[] { "guj", "gu", "gujarati" },
        new[] { "pan", "pa", "punjabi", "panjabi" },
        new[] { "sin", "si", "sinhala", "sinhalese" },
        new[] { "nep", "ne", "nepali" },
        new[] { "afr", "af", "afrikaans" },
        new[] { "swa", "sw", "swahili" },
        new[] { "bos", "bs", "bosnian" },
        new[] { "mlt", "mt", "maltese" },
        new[] { "gle", "ga", "irish" },
    };

    private static readonly Dictionary<string, string> Map = Build();

    private static Dictionary<string, string> Build()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Table)
        {
            foreach (var alias in row)
            {
                if (d.TryGetValue(alias, out var existing) && existing != row[0])
                    throw new InvalidOperationException($"Language alias '{alias}' maps to both '{existing}' and '{row[0]}'.");
                d[alias] = row[0];
            }
        }
        return d;
    }

    /// <summary>Tags meaning "not specified".</summary>
    private static readonly HashSet<string> Unknown =
        new(StringComparer.OrdinalIgnoreCase) { "", "und", "unk", "unknown", "undefined", "null", "none", "n/a", "??", "?" };

    /// <summary>Canonical three-letter code for any known identifier; unknown ones are lowercased as-is.</summary>
    public static string Normalize(string? code)
    {
        if (code == null) return "und";
        var c = code.Trim();
        if (Unknown.Contains(c)) return "und";
        if (Map.TryGetValue(c, out var whole)) return whole;       // e.g. "english", "zh-cn" never listed, so fall through
        var dash = c.IndexOfAny(new[] { '-', '_' });               // "en-US" -> "en", "zh-Hant" -> "zh"
        if (dash > 0) c = c[..dash];
        return Map.TryGetValue(c, out var canon) ? canon : c.ToLowerInvariant();
    }

    public static bool Matches(string? streamLang, IEnumerable<string> wanted)
    {
        var n = Normalize(streamLang);
        return wanted.Any(w => Normalize(w) == n);
    }

    // Words that are real languages' names/codes but too likely to be something else in a track title.
    private static readonly HashSet<string> TitleStoplist = new(StringComparer.OrdinalIgnoreCase)
        { "latin", "cat", "est", "tam", "ben", "lat", "ind", "fil", "tel", "dan", "nor", "fin", "pol", "lit", "per" };

    /// <summary>
    /// Canonical codes of languages named in free text such as a track title ("English 5.1", "Français").
    /// Conservative: only full names and canonical three-letter codes count, never short ambiguous tags.
    /// </summary>
    public static HashSet<string> FindInText(string? text)
    {
        var found = new HashSet<string>();
        if (string.IsNullOrWhiteSpace(text)) return found;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"\p{L}+"))
        {
            var w = m.Value;
            if (TitleStoplist.Contains(w) || !Map.TryGetValue(w, out var canon)) continue;
            if (w.Length >= 4 || (w.Length == 3 && w.Equals(canon, StringComparison.OrdinalIgnoreCase)))
                found.Add(canon);
        }
        return found;
    }

    /// <summary>True if the identifier is one the table knows.</summary>
    public static bool IsKnown(string code) => Map.ContainsKey(code.Trim());

    /// <summary>Configuration takes exactly three letters, e.g. "eng".</summary>
    public static bool IsThreeLetterCode(string code) =>
        code.Length == 3 && code.All(char.IsAsciiLetter);

    /// <summary>For display: each canonical code with its known alternatives.</summary>
    public static IEnumerable<(string Code, string[] Alternatives)> Rows() =>
        Table.Select(r => (r[0], r.Skip(1).Distinct().Where(a => a != r[0]).ToArray()));
}
