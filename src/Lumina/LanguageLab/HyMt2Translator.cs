using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lumina.LanguageLab;

/// <summary>
/// Offline Hy-MT2 translation through a pinned llama.cpp server sidecar. The model and runtime
/// download on first use, stay in the portable-aware cache, and the server binds to loopback only.
/// </summary>
public sealed class HyMt2Translator : IDisposable
{
    readonly SemaphoreSlim _gate = new(1, 1);
    Process? _server;
    int _port;
    string? _mode;
    bool _disposed;

    public string Mode => _mode ?? "not started";

    public async Task<string> TranslateAsync(
        IReadOnlyList<string> contextBefore,
        string line,
        IReadOnlyList<string> contextAfter,
        IProgress<string>? status,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(line)) return "";
        var cacheKey = CacheKey(contextBefore, line, contextAfter);
        if (ReadCache(cacheKey) is { } cached) return cached;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ReadCache(cacheKey) is { } again) return again;
            await EnsureServerAsync(status, ct).ConfigureAwait(false);
            status?.Report($"Translating offline with Hy-MT2 ({Mode})...");
            var prompt = BuildPrompt(contextBefore, line, contextAfter);
            var payload = new
            {
                messages = new[]
                {
                    new { role = "user", content = prompt },
                },
                temperature = 0.2,
                top_p = 0.6,
                max_tokens = 256,
                stream = false,
            };
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await http.PostAsync($"http://127.0.0.1:{_port}/v1/chat/completions", content, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Hy-MT2 server returned {(int)response.StatusCode}: {Trim(body, 300)}");
            var translated = ParseChatResponse(body);
            if (string.IsNullOrWhiteSpace(translated)) throw new InvalidOperationException("Hy-MT2 returned an empty translation.");
            WriteCache(cacheKey, translated);
            return translated;
        }
        finally { _gate.Release(); }
    }

    public static string BuildPrompt(IReadOnlyList<string> before, string line, IReadOnlyList<string> after)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Translate the following English film subtitle line into natural, colloquial Persian.");
        sb.AppendLine("Use the surrounding lines only as scene context. Translate idioms by meaning, not word by word.");
        sb.AppendLine("Keep names unchanged. Output only the Persian translation of the marked line, with no quotes or explanation.");
        if (before.Count > 0) sb.AppendLine("Previous lines: " + string.Join(" ", before.TakeLast(3)));
        sb.AppendLine("Line to translate: " + line.Trim());
        if (after.Count > 0) sb.AppendLine("Next lines: " + string.Join(" ", after.Take(2)));
        return sb.ToString();
    }

    public static string ParseChatResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var c))
                return Clean(c.GetString());
            if (first.TryGetProperty("text", out var t)) return Clean(t.GetString());
        }
        if (root.TryGetProperty("content", out var content)) return Clean(content.GetString());
        return "";
    }

    static string Clean(string? text)
    {
        var s = (text ?? "").Trim();
        foreach (var prefix in new[] { "Persian:", "Translation:", "ترجمه:" })
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) s = s[prefix.Length..].Trim();
        return s.Trim().Trim('"', '«', '»');
    }

    async Task EnsureServerAsync(IProgress<string>? status, CancellationToken ct)
    {
        if (_server is { HasExited: false }) return;
        status?.Report($"Preparing Hy-MT2 model ({LanguageLabAssets.HumanSize(LanguageLabAssets.HyMt2Model.Size)}, first use only)...");
        var model = await LanguageLabAssets.EnsureAsync(LanguageLabAssets.HyMt2Model,
            new Progress<double>(p => status?.Report($"Downloading Hy-MT2 model {p:P0}...")), ct).ConfigureAwait(false);
        _port = FreePort();

        // Vulkan first for real GPU offload, then the CPU build. A missing Vulkan loader or driver
        // exits quickly; the user still gets a working offline translator, just a slower one.
        foreach (var (asset, mode, gpuLayers) in new[]
        {
            (LanguageLabAssets.LlamaVulkanRuntime, "GPU (Vulkan)", "999"),
            (LanguageLabAssets.LlamaCpuRuntime, "CPU", "0"),
        })
        {
            status?.Report($"Preparing llama.cpp {mode} runtime...");
            string serverExe;
            try
            {
                var archive = await LanguageLabAssets.EnsureAsync(asset,
                    new Progress<double>(p => status?.Report($"Downloading llama.cpp {mode} runtime {p:P0}...")), ct).ConfigureAwait(false);
                serverExe = ExtractRuntime(archive, asset.Id);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException)
            {
                status?.Report($"{mode} runtime unavailable ({e.Message}). Trying the next option...");
                continue;
            }
            status?.Report($"Starting Hy-MT2 on {mode}...");
            var psi = new ProcessStartInfo(serverExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(serverExe)!,
            };
            foreach (var arg in new[]
            {
                "-m", model, "--host", "127.0.0.1", "--port", _port.ToString(),
                "-c", "2048", "-ngl", gpuLayers, "--no-webui",
            }) psi.ArgumentList.Add(arg);
            Process proc;
            try { proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start llama-server."); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { continue; }
            proc.OutputDataReceived += (_, _) => { };
            proc.ErrorDataReceived += (_, _) => { };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            if (await WaitHealthyAsync(proc, ct).ConfigureAwait(false))
            {
                _server = proc;
                _mode = mode;
                return;
            }
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
        }
        throw new InvalidOperationException("Hy-MT2 could not start on GPU or CPU. Check free RAM (about 2 GB) and try again.");
    }

    async Task<bool> WaitHealthyAsync(Process proc, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < deadline && !proc.HasExited)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var r = await http.GetAsync($"http://127.0.0.1:{_port}/health", ct).ConfigureAwait(false);
                if (r.IsSuccessStatusCode) return true;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        return false;
    }

    static string ExtractRuntime(string archive, string assetId)
    {
        var dest = Path.Combine(LanguageLabAssets.RuntimeDir, assetId);
        var marker = Path.Combine(dest, ".complete");
        var existing = File.Exists(marker) && Directory.Exists(dest)
            ? Directory.EnumerateFiles(dest, "llama-server.exe", SearchOption.AllDirectories).FirstOrDefault()
            : null;
        if (existing != null) return existing;
        if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
        Directory.CreateDirectory(dest);
        using var zip = ZipFile.OpenRead(archive);
        var root = Path.GetFullPath(dest) + Path.DirectorySeparatorChar;
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var target = Path.GetFullPath(Path.Combine(dest, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The llama.cpp archive contains an unsafe path.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
        var exe = Directory.EnumerateFiles(dest, "llama-server.exe", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException("llama-server.exe was not found in the pinned runtime archive.");
        File.WriteAllText(marker, assetId);
        return exe;
    }

    static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    static string CacheDir => Path.Combine(LanguageLabAssets.Root, "translations");
    static string CacheKey(IReadOnlyList<string> before, string line, IReadOnlyList<string> after)
    {
        var text = string.Join('\n', before.TakeLast(3)) + "\n>>>" + line.Trim() + "\n" + string.Join('\n', after.Take(2));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
    static string? ReadCache(string key)
    {
        try
        {
            var path = Path.Combine(CacheDir, key + ".txt");
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch (IOException) { return null; }
    }
    static void WriteCache(string key, string value)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            File.WriteAllText(Path.Combine(CacheDir, key + ".txt"), value, Encoding.UTF8);
        }
        catch (IOException) { }
    }

    static string Trim(string s, int max) => s.Length <= max ? s : s[..max];

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (_server is { HasExited: false }) _server.Kill(entireProcessTree: true); } catch { }
        _server?.Dispose();
        _gate.Dispose();
    }
}
