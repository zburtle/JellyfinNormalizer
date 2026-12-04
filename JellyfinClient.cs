using System.Net.Http.Headers;
using System.Text.Json;

namespace JellyfinNormalizer;

public record Library(string Name, string Id, string? CollectionType);

public record StreamInfo(int Index, string Type, string? Language, bool IsDefault, bool IsExternal, string? Title, string? DisplayTitle = null, bool IsHearingImpaired = false, string? Codec = null, string? Path = null);

public record MediaItem(string Id, string Name, string? Path, List<StreamInfo> Streams);

public sealed class JellyfinClient : IDisposable
{
    private readonly HttpClient _http;

    public JellyfinClient(string baseUrl, string apiKey)
    {
        _http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromMinutes(2) };
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("MediaBrowser", $"Token=\"{apiKey}\"");
    }

    public async Task<List<Library>> GetLibrariesAsync()
    {
        using var doc = await GetJsonAsync("Library/VirtualFolders");
        return doc.RootElement.EnumerateArray()
            .Select(e => new Library(
                e.GetProperty("Name").GetString() ?? "",
                e.GetProperty("ItemId").GetString() ?? "",
                e.TryGetProperty("CollectionType", out var ct) ? ct.GetString() : null))
            .ToList();
    }

    public async IAsyncEnumerable<MediaItem> GetItemsAsync(Library library)
    {
        const int page = 200;
        for (var start = 0; ; start += page)
        {
            var url = $"Items?ParentId={library.Id}&Recursive=true" +
                      "&IncludeItemTypes=Movie,Episode,Video,MusicVideo" +
                      $"&Fields=MediaStreams,Path&StartIndex={start}&Limit={page}";
            using var doc = await GetJsonAsync(url);
            var items = doc.RootElement.GetProperty("Items");
            var count = 0;
            foreach (var it in items.EnumerateArray())
            {
                count++;
                var streams = new List<StreamInfo>();
                if (it.TryGetProperty("MediaStreams", out var ms))
                {
                    foreach (var s in ms.EnumerateArray())
                    {
                        streams.Add(new StreamInfo(
                            s.TryGetProperty("Index", out var ix) ? ix.GetInt32() : -1,
                            s.TryGetProperty("Type", out var t) ? t.GetString() ?? "" : "",
                            s.TryGetProperty("Language", out var l) ? l.GetString() : null,
                            s.TryGetProperty("IsDefault", out var d) && d.GetBoolean(),
                            s.TryGetProperty("IsExternal", out var x) && x.GetBoolean(),
                            s.TryGetProperty("Title", out var ti) ? ti.GetString() : null,
                            s.TryGetProperty("DisplayTitle", out var dt) ? dt.GetString() : null,
                            s.TryGetProperty("IsHearingImpaired", out var hi) && hi.ValueKind == JsonValueKind.True,
                            s.TryGetProperty("Codec", out var codec) ? codec.GetString() : null,
                            s.TryGetProperty("Path", out var sp) ? sp.GetString() : null));
                    }
                }

                var name = it.GetProperty("Name").GetString() ?? "";
                if (it.TryGetProperty("SeriesName", out var sn)) name = $"{sn.GetString()} - {name}";
                yield return new MediaItem(
                    it.GetProperty("Id").GetString() ?? "",
                    name,
                    it.TryGetProperty("Path", out var p) ? p.GetString() : null,
                    streams);
            }
            if (count < page) yield break;
        }
    }

    public async Task RefreshItemAsync(string itemId)
    {
        using var resp = await _http.PostAsync(
            $"Items/{itemId}/Refresh?MetadataRefreshMode=FullRefresh&ImageRefreshMode=None&ReplaceAllMetadata=false",
            null);
        resp.EnsureSuccessStatusCode();
    }

    public async Task RefreshLibraryAsync()
    {
        using var resp = await _http.PostAsync("Library/Refresh", null);
        resp.EnsureSuccessStatusCode();
    }

    private async Task<JsonDocument> GetJsonAsync(string url)
    {
        using var resp = await _http.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
    }

    public void Dispose() => _http.Dispose();
}
