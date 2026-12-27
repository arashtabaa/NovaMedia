using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Lumina.Windows;

namespace Lumina.Discover;

/// <summary>
/// Dedicated disk cache for Discover artwork, completely isolated from the main library <c>art</c> cache.
/// Enforces a strict 150 MiB LRU cap, atomic temp writes, basic image-header validation, in-flight deduplication,
/// manual redirect validation, and DNS-rebinding-safe SSRF blocking (HTTPS only in production).
/// </summary>
public sealed class DiscoverImageCache
{
    public const long MaxBytes = 150L * 1024 * 1024; // 157,286,400 bytes
    const int MaxRedirects = 3;
    const long MaxSingleImageBytes = 25L * 1024 * 1024;

    static readonly HttpClient ProductionHttp = CreateSafeClient(allowLocalHttpForTests: false);
    static readonly HttpClient TestLocalHttp = CreateSafeClient(allowLocalHttpForTests: true);

    public static DiscoverImageCache Default { get; } = new(null, ProductionHttp, MaxBytes, allowLocalHttpForTests: false);

    readonly string? _overrideDir;
    readonly HttpClient _http;
    readonly long _maxBytes;
    readonly bool _allowLocalHttpForTests;
    readonly SemaphoreSlim _downloadGate = new(4, 4);
    readonly SemaphoreSlim _trimGate = new(1, 1);
    readonly ConcurrentDictionary<string, Task<string?>> _inflight = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, long> _lastTouchTicks = new(StringComparer.OrdinalIgnoreCase);
    long _estimatedBytes = -1;

    public DiscoverImageCache(
        string? cacheDir = null,
        HttpClient? http = null,
        long maxBytes = MaxBytes,
        bool allowLocalHttpForTests = false)
    {
        _overrideDir = cacheDir;
        _allowLocalHttpForTests = allowLocalHttpForTests;
        _http = http ?? (allowLocalHttpForTests ? TestLocalHttp : ProductionHttp);
        _maxBytes = Math.Max(0, maxBytes);
    }

    static HttpClient CreateSafeClient(bool allowLocalHttpForTests)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectCallback = async (context, ct) =>
            {
                var host = context.DnsEndPoint.Host;
                var port = context.DnsEndPoint.Port;

                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out var literal))
                {
                    addresses = new[] { literal };
                }
                else
                {
                    addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
                }

                if (addresses.Length == 0)
                    throw new HttpRequestException($"DNS returned no addresses for {host}.");

                // Validate EVERY resolved address before opening a socket (blocks DNS rebinding & mixed A/AAAA).
                IPAddress? chosen = null;
                foreach (var ip in addresses)
                {
                    if (!allowLocalHttpForTests && IsBlockedAddress(ip))
                        throw new HttpRequestException("Blocked request to non-public IP address.");
                    chosen ??= ip;
                }

                // Connect directly to the validated IP (no second DNS lookup => no TOCTOU DNS rebinding).
                var socket = new Socket(chosen!.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true,
                };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(chosen, port), ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }

    /// <summary>
    /// Returns true if the IP is loopback, private, link-local, CGNAT, multicast, unspecified, broadcast,
    /// documentation/reserved, IPv6 ULA, or an IPv4-mapped IPv6 address pointing to any of the above.
    /// </summary>
    public static bool IsBlockedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address)) return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 0) return true;                                  // 0.0.0.0/8 (unspecified / "this host")
            if (b[0] == 10) return true;                                 // 10.0.0.0/8 (RFC1918)
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return true;    // 100.64.0.0/10 (CGNAT)
            if (b[0] == 127) return true;                                // 127.0.0.0/8 (loopback)
            if (b[0] == 169 && b[1] == 254) return true;                 // 169.254.0.0/16 (link-local / cloud metadata)
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;     // 172.16.0.0/12 (RFC1918)
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true;      // 192.0.0.0/24 (IETF protocol)
            if (b[0] == 192 && b[1] == 0 && b[2] == 2) return true;      // 192.0.2.0/24 (TEST-NET-1)
            if (b[0] == 192 && b[1] == 168) return true;                 // 192.168.0.0/16 (RFC1918)
            if (b[0] == 198 && b[1] is 18 or 19) return true;            // 198.18.0.0/15 (benchmarking)
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return true;   // 198.51.100.0/24 (TEST-NET-2)
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return true;    // 203.0.113.0/24 (TEST-NET-3)
            if (b[0] >= 224) return true;                                // 224.0.0.0/4 multicast + 240.0.0.0/4 reserved + 255.255.255.255
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any)) return true;
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return true;
            var b = address.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true;                      // fc00::/7 (Unique Local Address)
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return true; // 2001:db8::/32 (documentation)
            return false;
        }

        return true;
    }

    public static bool IsAllowedUrl(string? url, bool allowLocalHttpForTests = false)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;

        if (!allowLocalHttpForTests)
        {
            if (uri.Scheme != Uri.UriSchemeHttps) return false;
            if (uri.HostNameType == UriHostNameType.IPv4 || uri.HostNameType == UriHostNameType.IPv6)
            {
                if (IPAddress.TryParse(uri.Host, out var ip) && IsBlockedAddress(ip))
                    return false;
            }
            if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        return uri.Scheme is "http" or "https";
    }

    public string CacheDir =>
        _overrideDir
        ?? (Environment.GetEnvironmentVariable("LUMINA_DISCOVER_ART") is { Length: > 0 } env ? env : Path.Combine(AppPaths.Cache, "discover-art"));

    public static string KeyForUrl(string url)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(url.Trim()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    string PathForUrl(string url) => Path.Combine(CacheDir, KeyForUrl(url) + ".img");

    /// <summary>Returns the cached file path immediately if valid and present on disk, otherwise null.</summary>
    public string? TryGetExisting(string? url)
    {
        if (!IsAllowedUrl(url, _allowLocalHttpForTests)) return null;
        var path = PathForUrl(url!);
        if (!File.Exists(path)) return null;
        try
        {
            if (new FileInfo(path).Length == 0) return null;
            TouchThrottled(path);
            return path;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Gets or downloads an image into the Discover cache, deduplicating concurrent requests for the same URL.
    /// Validates every redirect hop and blocks non-public/loopback destinations.
    /// </summary>
    public Task<string?> GetOrDownloadAsync(string? url, CancellationToken ct = default)
    {
        if (!IsAllowedUrl(url, _allowLocalHttpForTests)) return Task.FromResult<string?>(null);
        var cleanUrl = url!.Trim();
        var existing = TryGetExisting(cleanUrl);
        if (existing != null) return Task.FromResult<string?>(existing);

        var key = KeyForUrl(cleanUrl);
        var task = _inflight.GetOrAdd(key, _ => DownloadCoreAsync(cleanUrl, key));
        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    async Task<HttpResponseMessage?> SendWithValidatedRedirectsAsync(string initialUrl, CancellationToken ct)
    {
        var current = new Uri(initialUrl, UriKind.Absolute);
        for (int hops = 0; hops <= MaxRedirects; hops++)
        {
            if (!IsAllowedUrl(current.AbsoluteUri, _allowLocalHttpForTests))
                return null;

            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (res.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var location = res.Headers.Location;
                res.Dispose();
                if (location == null || hops == MaxRedirects) return null;
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!IsAllowedUrl(next.AbsoluteUri, _allowLocalHttpForTests)) return null;
                current = next;
                continue;
            }
            return res;
        }
        return null;
    }

    async Task<string?> DownloadCoreAsync(string url, string key)
    {
        var dest = Path.Combine(CacheDir, key + ".img");
        try
        {
            await _downloadGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (File.Exists(dest) && new FileInfo(dest).Length > 0)
                {
                    TouchThrottled(dest);
                    return dest;
                }

                Directory.CreateDirectory(CacheDir);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var res = await SendWithValidatedRedirectsAsync(url, cts.Token).ConfigureAwait(false);
                if (res == null || !res.IsSuccessStatusCode) return null;

                var mediaType = res.Content.Headers.ContentType?.MediaType;
                if (mediaType != null && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                    !mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                    return null;

                if (res.Content.Headers.ContentLength is > MaxSingleImageBytes) return null;

                var part = Path.Combine(CacheDir, $"{key}.{Guid.NewGuid():N}.part");
                try
                {
                    long total = 0;
                    await using (var src = await res.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
                    await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                    {
                        var buf = new byte[65536];
                        int read;
                        while ((read = await src.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
                        {
                            total += read;
                            if (total > MaxSingleImageBytes) return null;
                            await dst.WriteAsync(buf.AsMemory(0, read), cts.Token).ConfigureAwait(false);
                        }
                    }

                    if (!IsValidImageFile(part)) return null;

                    long previousSize = 0;
                    try { if (File.Exists(dest)) previousSize = new FileInfo(dest).Length; } catch { }

                    File.Move(part, dest, overwrite: true);
                    var now = DateTime.UtcNow;
                    File.SetLastWriteTimeUtc(dest, now);
                    _lastTouchTicks[dest] = now.Ticks;

                    // Keep accurate running byte count and trim synchronously under _trimGate if cap is exceeded.
                    EnsureEstimatedBytesInitialized();
                    var est = Interlocked.Add(ref _estimatedBytes, total - previousSize);
                    if (est > _maxBytes)
                    {
                        await TrimToCapAsync().ConfigureAwait(false);
                    }
                    return dest;
                }
                finally
                {
                    try { if (File.Exists(part)) File.Delete(part); } catch { }
                }
            }
            finally
            {
                _downloadGate.Release();
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            return null;
        }
        finally
        {
            _inflight.TryRemove(key, out _);
        }
    }

    void EnsureEstimatedBytesInitialized()
    {
        if (Interlocked.Read(ref _estimatedBytes) >= 0) return;
        Interlocked.CompareExchange(ref _estimatedBytes, TotalBytes(), -1);
    }

    void TouchThrottled(string path)
    {
        var now = DateTime.UtcNow;
        if (_lastTouchTicks.TryGetValue(path, out var prev) && now.Ticks - prev < TimeSpan.FromSeconds(30).Ticks)
            return;
        _lastTouchTicks[path] = now.Ticks;
        _ = Task.Run(() =>
        {
            try { File.SetLastWriteTimeUtc(path, now); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        });
    }

    async Task TrimToCapAsync()
    {
        await _trimGate.WaitAsync().ConfigureAwait(false);
        try { TrimToCapCore(); }
        finally { _trimGate.Release(); }
    }

    /// <summary>Synchronously trims the Discover cache directory to <= maxBytes using LRU order (LastWriteTimeUtc).</summary>
    public int TrimToCap()
    {
        _trimGate.Wait();
        try { return TrimToCapCore(); }
        finally { _trimGate.Release(); }
    }

    int TrimToCapCore()
    {
        if (!Directory.Exists(CacheDir))
        {
            Interlocked.Exchange(ref _estimatedBytes, 0);
            return 0;
        }

        // Only remove orphaned .part files older than 5 minutes so active downloads are never deleted.
        var cutoff = DateTime.UtcNow.AddMinutes(-5);
        foreach (var part in Directory.EnumerateFiles(CacheDir, "*.part"))
        {
            try { if (File.GetLastWriteTimeUtc(part) < cutoff) File.Delete(part); }
            catch { }
        }

        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(CacheDir).EnumerateFiles("*.img", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f.LastWriteTimeUtc)
                .ThenBy(f => f.Name, StringComparer.Ordinal)
                .ToList();
        }
        catch { return 0; }

        long total = files.Sum(f => f.Length);
        int removed = 0;
        foreach (var f in files)
        {
            if (total <= _maxBytes) break;
            try
            {
                long len = f.Length;
                f.Delete();
                total -= len;
                removed++;
                _lastTouchTicks.TryRemove(f.FullName, out _);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        Interlocked.Exchange(ref _estimatedBytes, Math.Max(0, total));
        return removed;
    }

    public long TotalBytes()
    {
        if (!Directory.Exists(CacheDir)) return 0;
        try { return new DirectoryInfo(CacheDir).EnumerateFiles("*.img", SearchOption.TopDirectoryOnly).Sum(f => f.Length); }
        catch { return 0; }
    }

    /// <summary>Minimal magic-byte check to reject HTML error pages, truncated stubs, or corrupt non-image files.</summary>
    public static bool IsValidImageFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 12) return false;
            Span<byte> h = stackalloc byte[12];
            int n = fs.Read(h);
            if (n < 12) return false;

            if (h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return true; // JPEG
            if (h[0] == 0x89 && h[1] == 0x50 && h[2] == 0x4E && h[3] == 0x47) return true; // PNG
            if (h[0] == 0x47 && h[1] == 0x49 && h[2] == 0x46 && h[3] == 0x38) return true; // GIF
            if (h[0] == 0x52 && h[1] == 0x49 && h[2] == 0x46 && h[3] == 0x46 &&
                h[8] == 0x57 && h[9] == 0x45 && h[10] == 0x42 && h[11] == 0x50) return true; // WebP
            if (h[0] == 0x42 && h[1] == 0x4D) return true; // BMP
            return false;
        }
        catch { return false; }
    }
}
