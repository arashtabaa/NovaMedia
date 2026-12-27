using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Lumina.Discover;

/// <summary>
/// Read-only client for the public Stremio Cinemeta catalog addon (no API key required, English metadata only).
/// Used exclusively as the Discover fallback when no TMDB key is configured or TMDB is unreachable.
/// </summary>
public static class CinemetaClient
{
    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        AutomaticDecompression = DecompressionMethods.All,
    })
    { Timeout = TimeSpan.FromSeconds(20) };

    static string BaseUrl => (Environment.GetEnvironmentVariable("LUMINA_CINEMETA_API") is { Length: > 0 } env
        ? env
        : "https://v3-cinemeta.strem.io/").TrimEnd('/') + "/";

    static string ToCinemetaType(string kind) => CatalogKind.Normalize(kind) == CatalogKind.Show ? "series" : "movie";

    static async Task<JsonDocument> GetJsonAsync(string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var timeoutMs = int.TryParse(Environment.GetEnvironmentVariable("LUMINA_CINEMETA_TIMEOUT_MS"), out var ms) ? ms : 20000;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeoutMs);
        using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + relativePath.TrimStart('/'));
        req.Headers.UserAgent.ParseAdd("NovaMedia/2.0");
        using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        long maxBytes = relativePath.StartsWith("meta/", StringComparison.OrdinalIgnoreCase)
            ? Lumina.Metadata.Tmdb.MaxDetailJsonBytes
            : Lumina.Metadata.Tmdb.MaxCatalogJsonBytes;
        return await Lumina.Metadata.Tmdb.ReadBoundedJsonAsync(res.Content, maxBytes, linked.Token).ConfigureAwait(false);
    }

    public static async Task<(IReadOnlyList<CatalogGenre> MovieGenres, IReadOnlyList<CatalogGenre> ShowGenres)> GetGenresAsync(CancellationToken ct = default)
    {
        using var doc = await GetJsonAsync("manifest.json", ct).ConfigureAwait(false);
        return ParseManifestGenres(doc.RootElement);
    }

    public static async Task<CatalogPage> GetCatalogAsync(string kind, string catalogId, string? genre = null, string? search = null, int skip = 0, CancellationToken ct = default)
    {
        var type = ToCinemetaType(kind);
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(genre)) parts.Add("genre=" + Uri.EscapeDataString(genre.Trim()));
        if (!string.IsNullOrWhiteSpace(search)) parts.Add("search=" + Uri.EscapeDataString(search.Trim()));
        if (skip > 0) parts.Add("skip=" + skip);
        var path = parts.Count == 0
            ? $"catalog/{type}/{catalogId}.json"
            : $"catalog/{type}/{catalogId}/{string.Join("&", parts)}.json";
        using var doc = await GetJsonAsync(path, ct).ConfigureAwait(false);
        var items = ParseCatalogMetas(doc.RootElement, CatalogKind.Normalize(kind));
        int page = (skip / 100) + 1;
        // Cinemeta returns up to 100 items per page for top/imdbRating; search typically returns <= 50.
        bool hasMore = string.IsNullOrWhiteSpace(search) && items.Count >= 50;
        return new CatalogPage(items, page, hasMore, CatalogSource.Cinemeta);
    }

    public static async Task<CatalogDetail?> GetDetailAsync(string kind, string imdbId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imdbId)) throw new ArgumentException("IMDb id is required.", nameof(imdbId));
        var type = ToCinemetaType(kind);
        using var doc = await GetJsonAsync($"meta/{type}/{Uri.EscapeDataString(imdbId.Trim())}.json", ct).ConfigureAwait(false);
        return ParseMetaDetail(doc.RootElement, CatalogKind.Normalize(kind));
    }

    // ---- Pure parsers (unit-tested) ----

    public static (IReadOnlyList<CatalogGenre> MovieGenres, IReadOnlyList<CatalogGenre> ShowGenres) ParseManifestGenres(JsonElement root)
    {
        var movies = new List<CatalogGenre>();
        var shows = new List<CatalogGenre>();
        if (!root.TryGetProperty("catalogs", out var catalogs) || catalogs.ValueKind != JsonValueKind.Array)
            return (movies, shows);

        foreach (var cat in catalogs.EnumerateArray())
        {
            if (cat.ValueKind != JsonValueKind.Object) continue;
            var id = Str(cat, "id");
            var type = Str(cat, "type");
            if (id != "top" || type is not ("movie" or "series")) continue;
            if (!cat.TryGetProperty("extra", out var extras) || extras.ValueKind != JsonValueKind.Array) continue;
            foreach (var ex in extras.EnumerateArray())
            {
                if (ex.ValueKind != JsonValueKind.Object || Str(ex, "name") != "genre") continue;
                if (!ex.TryGetProperty("options", out var opts) || opts.ValueKind != JsonValueKind.Array) continue;
                var target = type == "series" ? shows : movies;
                var normKind = type == "series" ? CatalogKind.Show : CatalogKind.Movie;
                foreach (var opt in opts.EnumerateArray())
                {
                    if (opt.ValueKind == JsonValueKind.String && opt.GetString() is { Length: > 0 } g &&
                        !target.Any(x => string.Equals(x.Name, g, StringComparison.OrdinalIgnoreCase)))
                        target.Add(new CatalogGenre(g, g, normKind, CatalogSource.Cinemeta));
                }
            }
        }
        return (movies, shows);
    }

    public static List<CatalogItem> ParseCatalogMetas(JsonElement root, string kind)
    {
        var list = new List<CatalogItem>();
        if (!root.TryGetProperty("metas", out var metas) || metas.ValueKind != JsonValueKind.Array)
            return list;

        var normKind = CatalogKind.Normalize(kind);
        foreach (var m in metas.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object) continue;
            var id = Str(m, "imdb_id") ?? Str(m, "id");
            var name = Str(m, "name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;

            long? tmdbId = LongOrNull(m, "moviedb_id");
            var poster = Str(m, "poster");
            var backdrop = Str(m, "background") ?? poster;
            var genres = ReadStringArray(m, "genres", "genre");
            list.Add(new CatalogItem
            {
                Source = CatalogSource.Cinemeta,
                Kind = normKind,
                ImdbId = id,
                TmdbId = tmdbId,
                Title = name,
                Overview = Str(m, "description"),
                PosterUrl = poster,
                BackdropUrl = backdrop,
                Rating = ParseDouble(m, "imdbRating"),
                Year = ParseYear(Str(m, "releaseInfo") ?? Str(m, "year")),
                Genres = genres,
            });
        }
        return list;
    }

    public static CatalogDetail? ParseMetaDetail(JsonElement root, string kind)
    {
        if (!root.TryGetProperty("meta", out var m) || m.ValueKind != JsonValueKind.Object)
            return null;

        var id = Str(m, "imdb_id") ?? Str(m, "id");
        var name = Str(m, "name");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) return null;

        var normKind = CatalogKind.Normalize(kind);
        var item = new CatalogItem
        {
            Source = CatalogSource.Cinemeta,
            Kind = normKind,
            ImdbId = id,
            TmdbId = LongOrNull(m, "moviedb_id"),
            Title = name,
            Overview = Str(m, "description"),
            PosterUrl = Str(m, "poster"),
            BackdropUrl = Str(m, "background") ?? Str(m, "poster"),
            Rating = ParseDouble(m, "imdbRating"),
            Year = ParseYear(Str(m, "releaseInfo") ?? Str(m, "year")),
            Genres = ReadStringArray(m, "genres", "genre"),
        };

        var cast = new List<CatalogCastMember>();
        foreach (var d in ReadStringArray(m, "director").Take(2))
            cast.Add(new CatalogCastMember(d, "Director", null));
        foreach (var a in ReadStringArray(m, "cast").Take(12))
            cast.Add(new CatalogCastMember(a, "", null));

        string? trailerKey = null;
        if (m.TryGetProperty("trailers", out var trs) && trs.ValueKind == JsonValueKind.Array)
        {
            foreach (var tr in trs.EnumerateArray())
            {
                if (tr.ValueKind == JsonValueKind.Object && Str(tr, "source") is { Length: > 0 } src)
                {
                    trailerKey = src;
                    break;
                }
            }
        }

        int? runtime = ParseRuntime(Str(m, "runtime"));
        var seasons = new List<CatalogSeason>();
        var preloaded = new Dictionary<int, IReadOnlyList<CatalogEpisode>>();

        if (normKind == CatalogKind.Show && m.TryGetProperty("videos", out var vids) && vids.ValueKind == JsonValueKind.Array)
        {
            var grouped = new Dictionary<int, List<CatalogEpisode>>();
            foreach (var v in vids.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.Object) continue;
                int season = IntOrNull(v, "season") ?? -1;
                int ep = IntOrNull(v, "episode") ?? IntOrNull(v, "number") ?? -1;
                if (season < 0 || ep <= 0) continue;
                if (!grouped.TryGetValue(season, out var list))
                {
                    list = new List<CatalogEpisode>();
                    grouped[season] = list;
                }
                list.Add(new CatalogEpisode
                {
                    Season = season,
                    Episode = ep,
                    Name = Str(v, "name") ?? $"Episode {ep}",
                    Overview = Str(v, "overview") ?? Str(v, "description"),
                    StillUrl = Str(v, "thumbnail"),
                    AirDate = FormatIsoDate(Str(v, "firstAired") ?? Str(v, "released")),
                    Rating = ParseDoubleOrNull(v, "rating"),
                });
            }

            foreach (var kv in grouped.OrderBy(k => k.Key == 0 ? int.MaxValue : k.Key))
            {
                var ordered = kv.Value.OrderBy(e => e.Episode).ToList();
                seasons.Add(new CatalogSeason(kv.Key, kv.Key == 0 ? "Specials" : $"Season {kv.Key}", ordered.Count));
                preloaded[kv.Key] = ordered;
            }
        }

        return new CatalogDetail(item, null, runtime, null, Str(m, "logo"), trailerKey, cast, seasons, preloaded.Count > 0 ? preloaded : null);
    }

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s
            : null;

    static int? IntOrNull(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var si)) return si;
        return null;
    }

    static long? LongOrNull(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) && l > 0) return l;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var sl) && sl > 0) return sl;
        return null;
    }

    static double ParseDouble(JsonElement e, string name) => ParseDoubleOrNull(e, name) ?? 0;

    static double? ParseDoubleOrNull(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d > 0) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) && sd > 0) return sd;
        return null;
    }

    static int? ParseYear(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        return s.Length >= 4 && int.TryParse(s[..4], out var y) && y is >= 1870 and <= 2100 ? y : null;
    }

    static int? ParseRuntime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var digits = new string(raw.TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var m) && m > 0 ? m : null;
    }

    static string? FormatIsoDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Length >= 10 && raw[4] == '-' && raw[7] == '-' ? raw[..10] : raw;
    }

    static IReadOnlyList<string> ReadStringArray(JsonElement e, params string[] names)
    {
        foreach (var name in names)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var arr)) continue;
            if (arr.ValueKind != JsonValueKind.Array) continue;
            var list = new List<string>();
            foreach (var el in arr.EnumerateArray())
                if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } s) list.Add(s);
            if (list.Count > 0) return list;
        }
        return Array.Empty<string>();
    }
}
