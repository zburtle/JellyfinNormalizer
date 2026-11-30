using System.Text;
using System.Text.Json;

namespace JellyfinNormalizer;

/// <summary>A search result from Radarr/Sonarr, reduced to what we decide on.</summary>
public sealed record Release(
    string Guid, int IndexerId, string Title, List<string> Languages, bool Allowed, List<string> Rejections,
    bool FullSeason, int EpisodeCount, int Resolution, int CustomScore, int Seeders, long Size);

/// <summary>Where a library file lives in Radarr/Sonarr.</summary>
public sealed record ArrFile(int FileId, int MediaId, List<int> EpisodeIds, string Title);

/// <summary>Minimal client for the Radarr and Sonarr v3 APIs (they share the same shape for what we need).</summary>
public sealed class ArrClient : IDisposable
{
    private readonly HttpClient _http;
    public bool IsRadarr { get; }
    public string Name => IsRadarr ? "Radarr" : "Sonarr";

    public ArrClient(bool radarr, string baseUrl, string apiKey)
    {
        IsRadarr = radarr;
        _http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/api/v3/"), Timeout = TimeSpan.FromMinutes(4) };
        _http.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
    }

    private static string FileName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var i = path.LastIndexOfAny(new[] { '/', '\\' });
        return i >= 0 ? path[(i + 1)..] : path;
    }

    /// <summary>All files known to the app, keyed by file name (names are unique enough in practice).</summary>
    public async Task<Dictionary<string, ArrFile>> IndexFilesAsync()
    {
        var map = new Dictionary<string, ArrFile>(StringComparer.OrdinalIgnoreCase);
        if (IsRadarr)
        {
            using var doc = await GetAsync("movie");
            foreach (var m in doc.RootElement.EnumerateArray())
            {
                if (!m.TryGetProperty("movieFile", out var mf) || mf.ValueKind != JsonValueKind.Object) continue;
                var name = FileName(mf.TryGetProperty("path", out var p) ? p.GetString() : mf.TryGetProperty("relativePath", out var rp) ? rp.GetString() : null);
                if (name != "") map[name] = new ArrFile(mf.GetProperty("id").GetInt32(), m.GetProperty("id").GetInt32(), new(), m.GetProperty("title").GetString() ?? "");
            }
            return map;
        }

        using var series = await GetAsync("series");
        foreach (var s in series.RootElement.EnumerateArray())
        {
            var sid = s.GetProperty("id").GetInt32();
            var title = s.GetProperty("title").GetString() ?? "";
            using var files = await GetAsync($"episodefile?seriesId={sid}");
            using var eps = await GetAsync($"episode?seriesId={sid}");
            var byFile = new Dictionary<int, List<int>>();
            foreach (var e in eps.RootElement.EnumerateArray())
            {
                if (!e.TryGetProperty("episodeFileId", out var fid) || fid.GetInt32() == 0) continue;
                if (!byFile.TryGetValue(fid.GetInt32(), out var l)) byFile[fid.GetInt32()] = l = new();
                l.Add(e.GetProperty("id").GetInt32());
            }
            foreach (var f in files.RootElement.EnumerateArray())
            {
                var id = f.GetProperty("id").GetInt32();
                var name = FileName(f.TryGetProperty("path", out var p) ? p.GetString() : null);
                if (name != "" && byFile.TryGetValue(id, out var epIds)) map[name] = new ArrFile(id, sid, epIds, title);
            }
        }
        return map;
    }

    public static string KeyFor(string? path) => FileName(path);

    /// <summary>Interactive search: asks the indexers for releases of this movie/episode. Can take a while.</summary>
    public async Task<List<Release>> SearchAsync(ArrFile file)
    {
        var query = IsRadarr ? $"release?movieId={file.MediaId}" : $"release?episodeId={file.EpisodeIds[0]}";
        using var doc = await GetAsync(query);
        var list = new List<Release>();
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            var langs = new List<string>();
            if (r.TryGetProperty("languages", out var ls) && ls.ValueKind == JsonValueKind.Array)
                foreach (var l in ls.EnumerateArray()) langs.Add(l.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "");
            else if (r.TryGetProperty("language", out var one) && one.ValueKind == JsonValueKind.Object)
                langs.Add(one.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "");

            var rej = new List<string>();
            if (r.TryGetProperty("rejections", out var rj) && rj.ValueKind == JsonValueKind.Array)
                foreach (var x in rj.EnumerateArray())
                    rej.Add(x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.TryGetProperty("reason", out var rs) ? rs.GetString() ?? "" : "");

            var res = 0;
            if (r.TryGetProperty("quality", out var q) && q.TryGetProperty("quality", out var qq) && qq.TryGetProperty("resolution", out var rv) && rv.ValueKind == JsonValueKind.Number)
                res = rv.GetInt32();

            list.Add(new Release(
                r.GetProperty("guid").GetString() ?? "",
                r.GetProperty("indexerId").GetInt32(),
                r.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                langs,
                !r.TryGetProperty("downloadAllowed", out var da) || da.ValueKind != JsonValueKind.False,
                rej,
                r.TryGetProperty("fullSeason", out var fs) && fs.ValueKind == JsonValueKind.True,
                r.TryGetProperty("episodeNumbers", out var en) && en.ValueKind == JsonValueKind.Array ? en.GetArrayLength() : 1,
                res,
                r.TryGetProperty("customFormatScore", out var cs) && cs.ValueKind == JsonValueKind.Number ? cs.GetInt32() : 0,
                r.TryGetProperty("seeders", out var sd) && sd.ValueKind == JsonValueKind.Number ? sd.GetInt32() : 0,
                r.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0));
        }
        return list;
    }

    /// <summary>Removes the current file (the app applies its own recycle-bin setting).</summary>
    public async Task DeleteFileAsync(ArrFile file)
    {
        using var resp = await _http.DeleteAsync(IsRadarr ? $"moviefile/{file.FileId}" : $"episodefile/{file.FileId}");
        resp.EnsureSuccessStatusCode();
    }

    public async Task GrabAsync(Release release)
    {
        var body = JsonSerializer.Serialize(new { guid = release.Guid, indexerId = release.IndexerId });
        using var resp = await _http.PostAsync("release", new StringContent(body, Encoding.UTF8, "application/json"));
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>Ordinary automatic search, used as a fallback when the chosen release could not be grabbed.</summary>
    public async Task AutoSearchAsync(ArrFile file)
    {
        var body = IsRadarr
            ? JsonSerializer.Serialize(new { name = "MoviesSearch", movieIds = new[] { file.MediaId } })
            : JsonSerializer.Serialize(new { name = "EpisodeSearch", episodeIds = file.EpisodeIds });
        using var resp = await _http.PostAsync("command", new StringContent(body, Encoding.UTF8, "application/json"));
        resp.EnsureSuccessStatusCode();
    }

    private async Task<JsonDocument> GetAsync(string url)
    {
        using var resp = await _http.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
    }

    public void Dispose() => _http.Dispose();
}
