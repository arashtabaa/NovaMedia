using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Lumina.Discover;
using Lumina.Library;
using Lumina.Metadata;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Lumina.Tests;

[Collection("db")]
public class DiscoverTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "lumina-disc-" + Guid.NewGuid().ToString("N"));
    readonly string _dbPath;
    readonly string _cfgPath;
    readonly string _artDir;
    readonly string _discArtDir;

    readonly string? _oldDb = Environment.GetEnvironmentVariable("LUMINA_DB");
    readonly string? _oldCfg = Environment.GetEnvironmentVariable("LUMINA_CONFIG");
    readonly string? _oldArt = Environment.GetEnvironmentVariable("LUMINA_ART");
    readonly string? _oldDiscArt = Environment.GetEnvironmentVariable("LUMINA_DISCOVER_ART");
    readonly string? _oldTmdb = Environment.GetEnvironmentVariable("LUMINA_TMDB_API");
    readonly string? _oldTmdbTimeout = Environment.GetEnvironmentVariable("LUMINA_TMDB_TIMEOUT_MS");
    readonly string? _oldCine = Environment.GetEnvironmentVariable("LUMINA_CINEMETA_API");

    public DiscoverTests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "lumina.db");
        _cfgPath = Path.Combine(_dir, "config.json");
        _artDir = Path.Combine(_dir, "art");
        _discArtDir = Path.Combine(_dir, "discover-art");
        Directory.CreateDirectory(_artDir);
        Directory.CreateDirectory(_discArtDir);

        File.WriteAllText(_cfgPath, "{}");
        Environment.SetEnvironmentVariable("LUMINA_DB", _dbPath);
        Environment.SetEnvironmentVariable("LUMINA_CONFIG", _cfgPath);
        Environment.SetEnvironmentVariable("LUMINA_ART", _artDir);
        Environment.SetEnvironmentVariable("LUMINA_DISCOVER_ART", _discArtDir);
        Environment.SetEnvironmentVariable("LUMINA_TMDB_TIMEOUT_MS", "800");
        CatalogService.ResetStateForTests();
        Db.Init();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Environment.SetEnvironmentVariable("LUMINA_DB", _oldDb);
        Environment.SetEnvironmentVariable("LUMINA_CONFIG", _oldCfg);
        Environment.SetEnvironmentVariable("LUMINA_ART", _oldArt);
        Environment.SetEnvironmentVariable("LUMINA_DISCOVER_ART", _oldDiscArt);
        Environment.SetEnvironmentVariable("LUMINA_TMDB_API", _oldTmdb);
        Environment.SetEnvironmentVariable("LUMINA_TMDB_TIMEOUT_MS", _oldTmdbTimeout);
        Environment.SetEnvironmentVariable("LUMINA_CINEMETA_API", _oldCine);
        CatalogService.ResetStateForTests();
        try { Directory.Delete(_dir, true); } catch { }
    }

    sealed class LocalServer : IDisposable
    {
        readonly HttpListener _listener;
        readonly CancellationTokenSource _cts = new();
        readonly Task _loop;
        public string BaseUrl { get; }
        public int Hits;

        public LocalServer(Func<HttpListenerRequest, (int Status, string ContentType, byte[] Body)> handler)
        {
            (_listener, BaseUrl) = TestNet.StartListener();
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; }
                    Interlocked.Increment(ref Hits);
                    try
                    {
                        var (status, ct, body) = handler(ctx.Request);
                        ctx.Response.StatusCode = status;
                        ctx.Response.ContentType = ct;
                        ctx.Response.ContentLength64 = body.Length;
                        await ctx.Response.OutputStream.WriteAsync(body);
                    }
                    catch { }
                    finally { try { ctx.Response.Close(); } catch { } }
                }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            _cts.Dispose();
        }
    }

    static byte[] Json(string s) => Encoding.UTF8.GetBytes(s);

    // Valid minimal 12+ byte JPEG magic bytes payload for image cache validation tests.
    static byte[] FakeJpeg(int size)
    {
        var b = new byte[Math.Max(16, size)];
        b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[3] = 0xE0;
        return b;
    }

    static (int, string, byte[]) CinemetaHandler(HttpListenerRequest req)
    {
        var path = req.Url!.AbsolutePath;
        if (path.EndsWith("/manifest.json"))
            return (200, "application/json", Json("""
                {"catalogs":[
                  {"type":"movie","id":"top","extra":[{"name":"genre","options":["Action","Drama"]}]},
                  {"type":"series","id":"top","extra":[{"name":"genre","options":["Sci-Fi","Drama"]}]}
                ]}
                """));
        if (path.Contains("/catalog/movie/"))
            return (200, "application/json", Json("""
                {"metas":[{"id":"tt1375666","name":"Inception","releaseInfo":"2010","imdbRating":"8.8","poster":"https://example.test/p.jpg","moviedb_id":27205}]}
                """));
        if (path.Contains("/catalog/series/"))
            return (200, "application/json", Json("""
                {"metas":[{"id":"tt0903747","name":"Breaking Bad","releaseInfo":"2008","imdbRating":"9.5","poster":"https://example.test/bb.jpg"}]}
                """));
        if (path.Contains("/meta/series/tt0903747.json"))
            return (200, "application/json", Json("""
                {"meta":{"id":"tt0903747","name":"Breaking Bad","description":"Chemistry teacher.","genres":["Crime","Drama"],"imdbRating":"9.5",
                  "videos":[
                    {"season":1,"episode":1,"name":"Pilot","overview":"First ep.","released":"2008-01-20T00:00:00.000Z"},
                    {"season":1,"episode":2,"name":"Cat's in the Bag","released":"2008-01-27T00:00:00.000Z"},
                    {"season":2,"episode":1,"name":"Seven Thirty-Seven","released":"2009-03-08T00:00:00.000Z"}
                  ]}}
                """));
        return (404, "application/json", Json("{}"));
    }

    static (int, string, byte[]) TmdbHealthyHandler(HttpListenerRequest req)
    {
        var path = req.Url!.AbsolutePath;
        if (path.Contains("/genre/"))
            return (200, "application/json", Json("""{"genres":[{"id":28,"name":"Action"}]}"""));
        if (path.Contains("/trending/movie") || path.Contains("/movie/popular") || path.Contains("/movie/top_rated") || path.Contains("/search/movie") || path.Contains("/discover/movie"))
            return (200, "application/json", Json("""{"page":1,"total_pages":3,"results":[{"id":27205,"title":"Inception TMDB","release_date":"2010-07-16","vote_average":8.4,"poster_path":"/p.jpg"}]}"""));
        if (path.Contains("/trending/tv") || path.Contains("/tv/popular") || path.Contains("/tv/top_rated") || path.Contains("/search/tv"))
            return (200, "application/json", Json("""{"page":1,"total_pages":2,"results":[{"id":1396,"name":"Breaking Bad TMDB","first_air_date":"2008-01-20","vote_average":8.9,"poster_path":"/bb.jpg"}]}"""));
        if (path.Contains("/search/multi"))
            return (200, "application/json", Json("""{"page":1,"total_pages":1,"results":[{"id":27205,"media_type":"movie","title":"Inception TMDB","release_date":"2010-07-16","vote_average":8.4}]}"""));
        if (path.Contains("/tv/1396/season/1"))
            return (200, "application/json", Json("""{"episodes":[{"episode_number":1,"name":"Pilot","overview":"Start","air_date":"2008-01-20","runtime":58}]}"""));
        if (path.Contains("/tv/1396"))
            return (200, "application/json", Json("""{"id":1396,"name":"Breaking Bad TMDB","first_air_date":"2008-01-20","vote_average":8.9,"external_ids":{"imdb_id":"tt0903747"},"genres":[{"id":18,"name":"Drama"}],"seasons":[{"season_number":1,"name":"Season 1","episode_count":7}]}"""));
        return (404, "application/json", Json("{}"));
    }

    [Fact]
    public async Task WithoutApiKey_UsesCinemetaAndDoesNotFakeTrending()
    {
        using var cine = new LocalServer(CinemetaHandler);
        Environment.SetEnvironmentVariable("LUMINA_CINEMETA_API", cine.BaseUrl);
        File.WriteAllText(_cfgPath, "{}");

        var home = await CatalogService.LoadHomeAsync();
        Assert.Equal(CatalogSource.Cinemeta, home.Source);
        Assert.Equal(FallbackReason.NoApiKey, home.FallbackReason);
        Assert.DoesNotContain(home.Rows, r => r.Title.Contains("Trending", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(home.Rows, r => r.Title == "Popular movies");
        Assert.Contains(home.MovieGenres, g => g.Name == "Action");
    }

    [Fact]
    public async Task WithApiKey_UsesTmdbPrimary()
    {
        using var tmdb = new LocalServer(TmdbHealthyHandler);
        using var cine = new LocalServer(CinemetaHandler);
        Environment.SetEnvironmentVariable("LUMINA_TMDB_API", tmdb.BaseUrl);
        Environment.SetEnvironmentVariable("LUMINA_CINEMETA_API", cine.BaseUrl);
        File.WriteAllText(_cfgPath, """{"tmdbKey":"validkey123"}""");

        var home = await CatalogService.LoadHomeAsync();
        Assert.Equal(CatalogSource.Tmdb, home.Source);
        Assert.Equal(FallbackReason.None, home.FallbackReason);
        Assert.Contains(home.Rows, r => r.RowKey == "trending_movie");
        Assert.Equal(0, cine.Hits);
    }

    [Fact]
    public async Task TmdbOutage_FallsBackToCinemeta_AndRecoversAfterReset()
    {
        bool failTmdb = true;
        using var tmdb = new LocalServer(req => failTmdb
            ? (503, "application/json", Json("{}"))
            : TmdbHealthyHandler(req));
        using var cine = new LocalServer(CinemetaHandler);

        Environment.SetEnvironmentVariable("LUMINA_TMDB_API", tmdb.BaseUrl);
        Environment.SetEnvironmentVariable("LUMINA_CINEMETA_API", cine.BaseUrl);
        File.WriteAllText(_cfgPath, """{"tmdbKey":"validkey123"}""");

        var fbHome = await CatalogService.LoadHomeAsync();
        Assert.Equal(CatalogSource.Cinemeta, fbHome.Source);
        Assert.Equal(FallbackReason.ServiceError, fbHome.FallbackReason);

        // TMDB recovers and cooldown is cleared -> switches back to TMDB automatically.
        failTmdb = false;
        CatalogService.ForceRetryTmdb();
        var recovered = await CatalogService.LoadHomeAsync();
        Assert.Equal(CatalogSource.Tmdb, recovered.Source);
        Assert.Equal(FallbackReason.None, recovered.FallbackReason);
    }

    [Fact]
    public async Task CallerCancellation_NeverTriggersFallback()
    {
        using var tmdb = new LocalServer(req =>
        {
            Thread.Sleep(500);
            return TmdbHealthyHandler(req);
        });
        using var cine = new LocalServer(CinemetaHandler);
        Environment.SetEnvironmentVariable("LUMINA_TMDB_API", tmdb.BaseUrl);
        Environment.SetEnvironmentVariable("LUMINA_CINEMETA_API", cine.BaseUrl);
        File.WriteAllText(_cfgPath, """{"tmdbKey":"validkey123"}""");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CatalogService.SearchAsync("inception", ct: cts.Token));
        Assert.Equal(0, cine.Hits);
        Assert.Equal(CatalogSource.Tmdb, CatalogService.GetCurrentSourceState().Preferred);
    }

    [Fact]
    public async Task Tmdb404_DoesNotTriggerFallback()
    {
        using var tmdb = new LocalServer(_ => (404, "application/json", Json("{}")));
        using var cine = new LocalServer(CinemetaHandler);
        Environment.SetEnvironmentVariable("LUMINA_TMDB_API", tmdb.BaseUrl);
        Environment.SetEnvironmentVariable("LUMINA_CINEMETA_API", cine.BaseUrl);
        File.WriteAllText(_cfgPath, """{"tmdbKey":"validkey123"}""");

        await Assert.ThrowsAsync<HttpRequestException>(() => CatalogService.SearchAsync("missing", ct: CancellationToken.None));
        Assert.Equal(0, cine.Hits);
        Assert.Equal(CatalogSource.Tmdb, CatalogService.GetCurrentSourceState().Preferred);
    }

    [Fact]
    public async Task DetailAndSeasons_LoadCorrectly_AndSaveExternalId()
    {
        using var cine = new LocalServer(CinemetaHandler);
        Environment.SetEnvironmentVariable("LUMINA_CINEMETA_API", cine.BaseUrl);
        var item = new CatalogItem { Source = CatalogSource.Cinemeta, Kind = CatalogKind.Show, ImdbId = "tt0903747", Title = "Breaking Bad" };

        var detail = await CatalogService.LoadDetailAsync(item);
        Assert.NotNull(detail);
        Assert.Equal(2, detail!.Seasons.Count);
        var s1 = await CatalogService.LoadSeasonEpisodesAsync(detail, 1);
        Assert.Equal(2, s1.Count);
        Assert.Equal("S01E01", s1[0].Code);

        // Save combined mapping and verify lookup works both ways without touching local meta rows.
        Db.SaveExternalId("show", 1396, "tt0903747");
        Assert.Equal("tt0903747", Db.FindImdbId("show", 1396));
        Assert.Equal(1396L, Db.FindTmdbId("show", "tt0903747"));
    }

    [Fact]
    public void ExternalIds_MigrationAndNullableUniqueness_WorkSafely()
    {
        // Schema v15 includes external_ids with partial unique indexes.
        Assert.True(Db.SchemaVersion() >= 15);
        Db.SaveExternalId("movie", null, "tt0000001");
        Db.SaveExternalId("movie", null, "tt0000002"); // multiple NULL tmdb_id rows allowed
        Db.SaveExternalId("movie", 101, null);
        Db.SaveExternalId("movie", 102, null);         // multiple NULL imdb_id rows allowed
        Db.SaveExternalId("movie", 101, "tt0000001");  // merges cleanly

        Assert.Equal("tt0000001", Db.FindImdbId("movie", 101));
        Assert.Equal(101L, Db.FindTmdbId("movie", "tt0000001"));
    }

    [Fact]
    public async Task LocalLibraryMatch_FindsMovieByTitleAndYearOrTmdbId()
    {
        using var c = new SqliteConnection("Data Source=" + _dbPath);
        c.Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO media(path,kind,title,year,tmdb_id,size,mtime,added_at) VALUES('D:\\Movies\\Inception.mkv','movie','Inception',2010,27205,1000,1,1)";
            cmd.ExecuteNonQuery();
        }
        var match = Db.FindLocalEntry("movie", 27205, null, "Inception", 2010);
        Assert.NotNull(match);
        Assert.Equal("Inception", match!.Title);
        Assert.Equal(27205, match.TmdbId);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ImageCache_EnforcesCap_Deduplicates_AndLeavesLibraryArtUntouched()
    {
        // Place a sentinel file in the main library art dir.
        var libSentinel = Path.Combine(_artDir, "library-poster.jpg");
        File.WriteAllBytes(libSentinel, FakeJpeg(1024));

        int hits = 0;
        using var imgServer = new LocalServer(req =>
        {
            Interlocked.Increment(ref hits);
            if (req.Url!.AbsolutePath.EndsWith("/bad.jpg"))
                return (200, "text/html", Encoding.UTF8.GetBytes("<html>not an image</html>"));
            Thread.Sleep(60);
            return (200, "image/jpeg", FakeJpeg(400 * 1024)); // 400 KiB each
        });

        // 1 MiB test cap verifies LRU eviction deterministically (local HTTP enabled explicitly for test server only).
        var cache = new DiscoverImageCache(_discArtDir, maxBytes: 1024 * 1024, allowLocalHttpForTests: true);

        // Exact production constant check: 150 MiB = 157,286,400 bytes.
        Assert.Equal(157_286_400L, DiscoverImageCache.MaxBytes);

        // Deduplication: 4 concurrent requests for the same URL perform 1 HTTP fetch.
        var url1 = imgServer.BaseUrl + "one.jpg";
        var results = await Task.WhenAll(
            cache.GetOrDownloadAsync(url1),
            cache.GetOrDownloadAsync(url1),
            cache.GetOrDownloadAsync(url1),
            cache.GetOrDownloadAsync(url1));
        Assert.All(results, Assert.NotNull);
        Assert.Equal(1, hits);

        // Invalid HTML body rejected.
        Assert.Null(await cache.GetOrDownloadAsync(imgServer.BaseUrl + "bad.jpg"));

        // Download 3 more 400 KiB images => total > 1 MiB => TrimToCap evicts oldest LRU.
        await cache.GetOrDownloadAsync(imgServer.BaseUrl + "two.jpg");
        await cache.GetOrDownloadAsync(imgServer.BaseUrl + "three.jpg");
        await cache.GetOrDownloadAsync(imgServer.BaseUrl + "four.jpg");
        cache.TrimToCap();
        Assert.True(cache.TotalBytes() <= 1024 * 1024);

        // Main library art sentinel is completely untouched.
        Assert.True(File.Exists(libSentinel));
    }

    [Fact]
    public async Task Tmdb_429RetryAndInvalidJson_BehaveProperly()
    {
        int calls = 0;
        using var tmdb = new LocalServer(req =>
        {
            calls++;
            if (calls == 1) return (429, "application/json", Json("{}"));
            return (200, "application/json", Json("{bad-json"));
        });
        using var cine = new LocalServer(CinemetaHandler);
        Environment.SetEnvironmentVariable("LUMINA_TMDB_API", tmdb.BaseUrl);
        Environment.SetEnvironmentVariable("LUMINA_CINEMETA_API", cine.BaseUrl);
        File.WriteAllText(_cfgPath, """{"tmdbKey":"validkey123"}""");

        // 429 retries once -> gets invalid JSON -> falls back cleanly to Cinemeta.
        var res = await CatalogService.SearchAsync("inception");
        Assert.Equal(CatalogSource.Cinemeta, res.Source);
        Assert.Equal(FallbackReason.ServiceError, res.FallbackReason);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("::ffff:192.168.0.5", true)]
    [InlineData("13.107.21.200", false)]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", false)]
    public void ImageCache_BlocksNonPublicIpAddresses(string ipText, bool shouldBlock)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(shouldBlock, DiscoverImageCache.IsBlockedAddress(ip));
    }

    [Theory]
    [InlineData("http://image.tmdb.org/t/p/w342/a.jpg", false)]
    [InlineData("file:///C:/Windows/win.ini", false)]
    [InlineData("https://localhost/p.jpg", false)]
    [InlineData("https://127.0.0.1/p.jpg", false)]
    [InlineData("https://[::1]/p.jpg", false)]
    [InlineData("https://[::ffff:127.0.0.1]/p.jpg", false)]
    [InlineData("https://169.254.169.254/latest/meta-data/", false)]
    [InlineData("https://192.168.1.1/admin.png", false)]
    [InlineData("https://printer.local/img.png", false)]
    [InlineData("https://image.tmdb.org/t/p/w342/a.jpg", true)]
    [InlineData("https://images.metahub.space/poster/small/tt1375666/img", true)]
    public void ImageCache_UrlAllowList_EnforcesHttpsAndPublicHosts(string url, bool expectedAllowed)
    {
        Assert.Equal(expectedAllowed, DiscoverImageCache.IsAllowedUrl(url, allowLocalHttpForTests: false));
    }

    sealed class RedirectHandler : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public int Calls;
        public RedirectHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(_responder(request));
        }
    }

    [Fact]
    public async Task ImageCache_BlocksRedirectToInternalTarget_AndTooManyRedirects()
    {
        // Production mode: redirect from public HTTPS to loopback must be blocked before fetching target.
        using var handler1 = new RedirectHandler(req =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Redirect);
            r.Headers.Location = new Uri("http://127.0.0.1/secret.jpg");
            return r;
        });
        using var client1 = new HttpClient(handler1);
        var prodCache = new DiscoverImageCache(_discArtDir, http: client1, maxBytes: 1024 * 1024, allowLocalHttpForTests: false);
        Assert.Null(await prodCache.GetOrDownloadAsync("https://image.tmdb.org/t/p/w342/start.jpg"));
        Assert.Equal(1, handler1.Calls);

        // Excess redirect hops (> 3) must abort cleanly.
        using var handler2 = new RedirectHandler(req =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Redirect);
            r.Headers.Location = new Uri($"https://image.tmdb.org/t/p/w342/hop{handler2Count(req)}.jpg");
            return r;
        });
        static int handler2Count(HttpRequestMessage req) => req.RequestUri!.AbsolutePath.Length;
        using var client2 = new HttpClient(handler2);
        var hopCache = new DiscoverImageCache(_discArtDir, http: client2, maxBytes: 1024 * 1024, allowLocalHttpForTests: false);
        Assert.Null(await hopCache.GetOrDownloadAsync("https://image.tmdb.org/t/p/w342/hop0.jpg"));
        Assert.Equal(4, handler2.Calls); // initial + 3 hops max
    }

    [Fact]
    public void ImageCache_TrimToCap_PreservesActivePartFiles_RemovesStaleOnes()
    {
        var cache = new DiscoverImageCache(_discArtDir, maxBytes: 512, allowLocalHttpForTests: true);
        var freshPart = Path.Combine(_discArtDir, "active.part");
        var stalePart = Path.Combine(_discArtDir, "stale.part");
        File.WriteAllBytes(freshPart, FakeJpeg(200));
        File.WriteAllBytes(stalePart, FakeJpeg(200));
        File.SetLastWriteTimeUtc(stalePart, DateTime.UtcNow.AddMinutes(-10));

        cache.TrimToCap();

        Assert.True(File.Exists(freshPart));
        Assert.False(File.Exists(stalePart));
    }

    [Fact]
    public void Tmdb_ClampRetryAfter_CapsHugeDelays()
    {
        var huge = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3600));
        Assert.Equal(TimeSpan.FromSeconds(10), Tmdb.ClampRetryAfter(huge));

        var past = new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(-30));
        Assert.Equal(TimeSpan.Zero, Tmdb.ClampRetryAfter(past));

        var small = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
        Assert.Equal(TimeSpan.FromSeconds(3), Tmdb.ClampRetryAfter(small));
    }

    [Fact]
    public async Task ReadBoundedJsonAsync_RejectsOversizedStreamingResponseWithoutContentLength()
    {
        var bigBytes = Encoding.UTF8.GetBytes("{\"data\":\"" + new string('a', 4096) + "\"}");
        using var content = new StreamContent(new MemoryStream(bigBytes));
        // Explicitly ensure Content-Length is absent to simulate chunked streaming response.
        content.Headers.ContentLength = null;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Tmdb.ReadBoundedJsonAsync(content, maxBytes: 1024, CancellationToken.None));
    }

    [Fact]
    public async Task LoadHomeAsync_FailFastProbe_SendsSingleTmdbRequestOnOutage()
    {
        using var tmdb = new LocalServer(_ => (503, "application/json", Json("{}")));
        using var cine = new LocalServer(CinemetaHandler);
        Environment.SetEnvironmentVariable("LUMINA_TMDB_API", tmdb.BaseUrl);
        Environment.SetEnvironmentVariable("LUMINA_CINEMETA_API", cine.BaseUrl);
        File.WriteAllText(_cfgPath, """{"tmdbKey":"validkey123"}""");

        var home = await CatalogService.LoadHomeAsync();
        Assert.Equal(CatalogSource.Cinemeta, home.Source);
        Assert.Equal(FallbackReason.ServiceError, home.FallbackReason);
        Assert.Equal(1, tmdb.Hits); // probe failed fast instead of firing 8 parallel requests!
    }

    [Fact]
    public async Task WarmUpHomeAsync_WarmsFirst3RowsAndCoalescesConcurrentLoads()
    {
        var fetched = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var imgServer = new LocalServer(req =>
        {
            fetched.Add(req.Url!.AbsolutePath);
            return (200, "image/jpeg", FakeJpeg(1024));
        });

        using var cine = new LocalServer(req =>
        {
            var p = req.Url!.AbsolutePath;
            if (p.EndsWith("/manifest.json"))
                return (200, "application/json", Json("""{"catalogs":[]}"""));
            if (p.Contains("/catalog/movie/top.json"))
                return (200, "application/json", Json($$"""{"metas":[{"id":"tt1","name":"M1","poster":"{{imgServer.BaseUrl}}r1_1.jpg"},{"id":"tt2","name":"M2","poster":"{{imgServer.BaseUrl}}r1_2.jpg"}]}"""));
            if (p.Contains("/catalog/series/top.json"))
                return (200, "application/json", Json($$"""{"metas":[{"id":"tt3","name":"S1","poster":"{{imgServer.BaseUrl}}r2_1.jpg"}]}"""));
            if (p.Contains("/catalog/movie/imdbRating.json"))
                return (200, "application/json", Json($$"""{"metas":[{"id":"tt4","name":"F1","poster":"{{imgServer.BaseUrl}}r3_1.jpg"}]}"""));
            if (p.Contains("/catalog/series/imdbRating.json"))
                return (200, "application/json", Json($$"""{"metas":[{"id":"tt5","name":"FS1","poster":"{{imgServer.BaseUrl}}r4_1.jpg"}]}"""));
            return (404, "application/json", Json("{}"));
        });

        Environment.SetEnvironmentVariable("LUMINA_CINEMETA_API", cine.BaseUrl);
        File.WriteAllText(_cfgPath, "{}");

        var cache = new DiscoverImageCache(_discArtDir, maxBytes: 1024 * 1024, allowLocalHttpForTests: true);

        // Warm up first 3 rows, up to 8 posters each.
        await CatalogService.WarmUpHomeAsync(rows: 3, perRow: 8, imageCache: cache);

        // Rows 1, 2, and 3 warmed; row 4 NOT warmed!
        Assert.Contains("/r1_1.jpg", fetched);
        Assert.Contains("/r1_2.jpg", fetched);
        Assert.Contains("/r2_1.jpg", fetched);
        Assert.Contains("/r3_1.jpg", fetched);
        Assert.DoesNotContain("/r4_1.jpg", fetched);

        // Second call is a no-op (runs at most once per session).
        int countAfterFirst = fetched.Count;
        await CatalogService.WarmUpHomeAsync(rows: 3, perRow: 8, imageCache: cache);
        Assert.Equal(countAfterFirst, fetched.Count);

        // Subsequent LoadHomeAsync hits the warmed MemoryCache instantly with zero extra HTTP hits.
        int cineHitsBefore = cine.Hits;
        var home = await CatalogService.LoadHomeAsync();
        Assert.Equal(4, home.Rows.Count);
        Assert.Equal(cineHitsBefore, cine.Hits);
    }
}
