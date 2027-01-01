using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Lumina.LanguageLab;

/// <summary>
/// tinyasr through its C API. The native DLL is built in CI from the pinned upstream commit and
/// ships beside NovaMedia.exe; language packs download on first use into the shared cache, so
/// voice commands and Language Lab shadowing reuse the same downloaded pack and loaded model.
/// </summary>
public sealed class TinyAsrService : IDisposable
{
    readonly SemaphoreSlim _gate = new(1, 1);
    IntPtr _models;
    bool _disposed;

    public async Task<IReadOnlyList<ShadowingScore.HeardWord>> TranscribeAsync(
        float[] samples, string language, IProgress<string>? status, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _models = await TinyAsrModelCache.EnsureAsync(language, status, ct).ConfigureAwait(false);
            status?.Report("Listening back with tinyasr...");
            return await Task.Run(() => Transcribe(samples, language), ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    IReadOnlyList<ShadowingScore.HeardWord> Transcribe(float[] samples, string language)
    {
        var err = new byte[512];
        var file = TinyAsrNative.tinyasr_file_new(_models, TinyAsrNative.Utf8(language), 4, err, (nuint)err.Length);
        if (file == IntPtr.Zero)
            throw new InvalidOperationException("tinyasr could not start: " + TinyAsrNative.ErrorText(err));
        try
        {
            // Deliberately no expected-line context bias: the score must judge what was
            // actually said, not nudge tinyasr toward the subtitle answer.
            var words = new List<ShadowingScore.HeardWord>();
            const int chunk = 16000; // one second at a time; tinyasr keeps a bounded window
            var pin = GCHandle.Alloc(samples, GCHandleType.Pinned);
            try
            {
                var basePtr = pin.AddrOfPinnedObject();
                for (int offset = 0; offset < samples.Length; offset += chunk)
                {
                    int count = Math.Min(chunk, samples.Length - offset);
                    TinyAsrNative.tinyasr_file_push(file, IntPtr.Add(basePtr, offset * sizeof(float)), (nuint)count);
                    Drain(file, words);
                }
            }
            finally { pin.Free(); }
            TinyAsrNative.tinyasr_file_finish(file);
            Drain(file, words);
            return words;
        }
        finally { TinyAsrNative.tinyasr_file_free(file); }
    }

    static void Drain(IntPtr file, List<ShadowingScore.HeardWord> words)
    {
        while (true)
        {
            var ptr = TinyAsrNative.tinyasr_file_next(file);
            if (ptr == IntPtr.Zero) return;
            var json = Marshal.PtrToStringUTF8(ptr);
            if (string.IsNullOrWhiteSpace(json)) continue;
            words.AddRange(ParseWords(json));
        }
    }

    public static IReadOnlyList<ShadowingScore.HeardWord> ParseWords(string json)
    {
        var result = new List<ShadowingScore.HeardWord>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("text", out var text)) continue;
            var value = text.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(value) || value is "\n" or "\n\n") continue;
            double start = item.TryGetProperty("start", out var s) && s.TryGetDouble(out var sv) ? sv : 0;
            double end = item.TryGetProperty("end", out var e) && e.TryGetDouble(out var ev) ? ev : start;
            result.Add(new ShadowingScore.HeardWord(value, start, Math.Max(start, end)));
        }
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // The loaded model belongs to TinyAsrModelCache and is shared with voice commands;
        // freeing it here could pull it from under a live command session.
        _models = IntPtr.Zero;
        _gate.Dispose();
    }
}

/// <summary>
/// Process-wide tinyasr model cache. One loaded model per language serves both voice commands
/// and shadowing; the downloaded pack and voice detector are the same verified files either way,
/// so enabling commands after Language Lab (or the reverse) downloads nothing again.
/// </summary>
public static class TinyAsrModelCache
{
    static readonly SemaphoreSlim Gate = new(1, 1);
    static readonly Dictionary<string, IntPtr> Loaded = new(StringComparer.OrdinalIgnoreCase);

    public static string NormalizeLanguage(string? language) =>
        string.Equals(language, "fa", StringComparison.OrdinalIgnoreCase) ? "fa" : "en";

    public static LabAsset AssetForLanguage(string? language) =>
        NormalizeLanguage(language) == "fa" ? LanguageLabAssets.TinyAsrPersian : LanguageLabAssets.TinyAsrEnglish;

    public static async Task<IntPtr> EnsureAsync(string? language, IProgress<string>? status, CancellationToken ct)
    {
        var lang = NormalizeLanguage(language);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Loaded.TryGetValue(lang, out var ready) && ready != IntPtr.Zero) return ready;
            var pack = AssetForLanguage(lang);
            status?.Report($"Preparing tinyasr {lang} model ({LanguageLabAssets.HumanSize(pack.Size)}, first use only)...");
            var packGz = await LanguageLabAssets.EnsureAsync(pack,
                new Progress<double>(p => status?.Report($"Downloading tinyasr {lang} model {p:P0}...")), ct).ConfigureAwait(false);
            var vadGz = await LanguageLabAssets.EnsureAsync(LanguageLabAssets.TinyAsrVad,
                new Progress<double>(p => status?.Report($"Downloading tinyasr voice detector {p:P0}...")), ct).ConfigureAwait(false);
            var modelPath = await DecompressAsync(pack, packGz, ct).ConfigureAwait(false);
            var vadPath = await DecompressAsync(LanguageLabAssets.TinyAsrVad, vadGz, ct).ConfigureAwait(false);
            var err = new byte[512];
            var models = TinyAsrNative.tinyasr_load_file(TinyAsrNative.Utf8(modelPath), TinyAsrNative.Utf8(vadPath), err, (nuint)err.Length);
            if (models == IntPtr.Zero)
                throw new InvalidOperationException("tinyasr could not load its model: " + TinyAsrNative.ErrorText(err));
            TinyAsrNative.tinyasr_set_threads(models, (uint)Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
            Loaded[lang] = models;
            return models;
        }
        finally { Gate.Release(); }
    }

    static async Task<string> DecompressAsync(LabAsset asset, string gzPath, CancellationToken ct)
    {
        var dest = gzPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? gzPath[..^3] : gzPath + ".raw";
        if (File.Exists(dest) && await IsUnpackedValidAsync(asset, dest, ct).ConfigureAwait(false)) return dest;
        if (File.Exists(dest)) File.Delete(dest);
        var tmp = dest + ".part";
        if (File.Exists(tmp)) File.Delete(tmp);
        try
        {
            await using (var input = File.OpenRead(gzPath))
            await using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
                await gzip.CopyToAsync(output, ct).ConfigureAwait(false);
            if (!await IsUnpackedValidAsync(asset, tmp, ct).ConfigureAwait(false))
                throw new InvalidDataException($"{asset.FileName} unpacked with the wrong size or SHA-256 and was deleted.");
            File.Move(tmp, dest, overwrite: true);
            return dest;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
            throw;
        }
    }

    static async Task<bool> IsUnpackedValidAsync(LabAsset asset, string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        if (asset.UnpackedSize > 0 && new FileInfo(path).Length != asset.UnpackedSize) return false;
        return asset.UnpackedSha256 == null ||
               await LanguageLabAssets.VerifyAsync(path, asset.UnpackedSha256, ct).ConfigureAwait(false);
    }
}

/// <summary>One live tinyasr session for voice commands, biased toward the command phrases.</summary>
public sealed class TinyAsrCommandSession : IDisposable
{
    IntPtr _session;
    readonly List<string> _committed = new();
    bool _disposed;

    public TinyAsrCommandSession(IntPtr models, string language, string context)
    {
        var err = new byte[512];
        // Beam 1 (greedy) is the fastest decode; commands are short and context-biased.
        _session = TinyAsrNative.tinyasr_session_new(models, TinyAsrNative.Utf8(language), IntPtr.Zero, 1, 0, err, (nuint)err.Length);
        if (_session == IntPtr.Zero)
            throw new InvalidOperationException("tinyasr could not start a command session: " + TinyAsrNative.ErrorText(err));
        if (!string.IsNullOrWhiteSpace(context))
            TinyAsrNative.tinyasr_session_set_context(_session, TinyAsrNative.Utf8(context), null, null, 1.5f);
    }

    public sealed record Event(string Kind, string Text, double EndOfTurnProbability);

    public IReadOnlyList<Event> Push(float[] samples)
    {
        if (_disposed || samples.Length == 0) return Array.Empty<Event>();
        var pin = GCHandle.Alloc(samples, GCHandleType.Pinned);
        try
        {
            var ptr = TinyAsrNative.tinyasr_session_push(_session, pin.AddrOfPinnedObject(), (nuint)samples.Length);
            return ParseEvents(Marshal.PtrToStringUTF8(ptr), _committed);
        }
        finally { pin.Free(); }
    }

    public IReadOnlyList<Event> Finish()
    {
        if (_disposed) return Array.Empty<Event>();
        var ptr = TinyAsrNative.tinyasr_session_finish(_session);
        return ParseEvents(Marshal.PtrToStringUTF8(ptr), _committed);
    }

    /// <summary>Parses tinyasr session events into committed / partial / end-of-turn text.</summary>
    public static IReadOnlyList<Event> ParseEvents(string? json, List<string> committed)
    {
        var events = new List<Event>();
        if (string.IsNullOrWhiteSpace(json)) return events;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return events;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var type = item.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "commit":
                    committed.AddRange(Words(item, "words"));
                    events.Add(new Event("commit", string.Join(' ', committed), 0));
                    break;
                case "replace":
                    committed.Clear();
                    committed.AddRange(Words(item, "words"));
                    events.Add(new Event("commit", string.Join(' ', committed), 0));
                    break;
                case "partial":
                    var partial = committed.Concat(Words(item, "open")).Concat(Words(item, "tail"))
                        .Select(w => w.TrimEnd('.')).Where(w => w.Length > 0);
                    events.Add(new Event("partial", string.Join(' ', partial), 0));
                    break;
                case "eou":
                    double p = item.TryGetProperty("p", out var pv) && pv.TryGetDouble(out var d) ? d : 0;
                    events.Add(new Event("eou", string.Join(' ', committed), p));
                    break;
            }
        }
        return events;
    }

    static IEnumerable<string> Words(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var words) || words.ValueKind != JsonValueKind.Array) yield break;
        foreach (var word in words.EnumerateArray())
        {
            var text = word.TryGetProperty("text", out var t) ? t.GetString()?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(text) && text is not ("\n" or "\n\n")) yield return text;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_session != IntPtr.Zero) TinyAsrNative.tinyasr_session_free(_session);
        _session = IntPtr.Zero;
    }
}

static class TinyAsrNative
{
    const string Dll = "tinyasr.dll";

    internal static byte[] Utf8(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var terminated = new byte[bytes.Length + 1];
        bytes.CopyTo(terminated, 0);
        return terminated;
    }

    internal static string ErrorText(byte[] err)
    {
        int len = Array.IndexOf(err, (byte)0);
        return Encoding.UTF8.GetString(err, 0, len < 0 ? err.Length : len).Trim();
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tinyasr_load_file(byte[] asrPath, byte[] vadPath, byte[] err, nuint errLen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tinyasr_set_threads(IntPtr models, uint threads);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tinyasr_file_new(IntPtr models, byte[] lang, uint beam, byte[] err, nuint errLen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tinyasr_file_push(IntPtr file, IntPtr pcm, nuint count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tinyasr_file_finish(IntPtr file);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tinyasr_file_next(IntPtr file);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tinyasr_file_free(IntPtr file);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tinyasr_session_new(IntPtr models, byte[] lang, IntPtr clock, uint beam, int lowCpu, byte[] err, nuint errLen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tinyasr_session_push(IntPtr session, IntPtr pcm, nuint count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tinyasr_session_finish(IntPtr session);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tinyasr_session_set_context(IntPtr session, byte[]? title, byte[]? description, byte[]? caption, float score);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tinyasr_session_free(IntPtr session);
}
