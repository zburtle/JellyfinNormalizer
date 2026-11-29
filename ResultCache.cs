using System.Text.Json;

namespace JellyfinNormalizer;

/// <summary>
/// Remembers what `identify` worked out (speech and subtitle-text results) so that a dry run followed by
/// --apply, or a repeat run, does not redo slow work. Entries are keyed by file path, size and modified time,
/// so a changed file is simply looked at again. An empty language means "looked, but could not tell".
/// </summary>
public static class ResultCache
{
    public sealed record Entry(string Language, double Confidence);

    private static readonly object Gate = new();
    private static Dictionary<string, Entry>? _entries;

    // Kept under its original name so results cached by earlier versions are still used.
    private static string CachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JellyfinNormalizer", "speech-cache.json");

    private static Dictionary<string, Entry> Load()
    {
        if (_entries != null) return _entries;
        try { _entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(CachePath)) ?? new(); }
        catch { _entries = new(); }
        return _entries;
    }

    public static string KeyFor(string kind, string path, int ordinal)
    {
        var fi = new FileInfo(path);
        return kind == "speech"
            ? $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{ordinal}"          // same format earlier versions used
            : $"{kind}|{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{ordinal}";
    }

    public static bool TryGet(string key, out Entry entry)
    {
        lock (Gate) return Load().TryGetValue(key, out entry!);
    }

    public static void Set(string key, Entry entry)
    {
        lock (Gate)
        {
            Load()[key] = entry;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
                File.WriteAllText(CachePath, JsonSerializer.Serialize(Load()));
            }
            catch { /* the cache is an optimization only */ }
        }
    }
}
