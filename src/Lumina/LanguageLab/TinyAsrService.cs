using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Lumina.LanguageLab;

/// <summary>
/// tinyasr shadowing transcription through its C API. The native DLL is built in CI from the
/// pinned upstream commit and ships beside NovaMedia.exe; language packs download on first use.
/// Vosk remains responsible for voice commands in this preview.
/// </summary>
public sealed class TinyAsrService : IDisposable
{
    readonly SemaphoreSlim _gate = new(1, 1);
    IntPtr _models;
    string? _loadedLanguage;
    bool _disposed;

    public async Task<IReadOnlyList<ShadowingScore.HeardWord>> TranscribeAsync(
        float[] samples, string language, IProgress<string>? status, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureModelAsync(language, status, ct).ConfigureAwait(false);
            status?.Report("Listening back with tinyasr...");
            return await Task.Run(() => Transcribe(samples, language), ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    async Task EnsureModelAsync(string language, IProgress<string>? status, CancellationToken ct)
    {
        if (_models != IntPtr.Zero && _loadedLanguage == language) return;
        var pack = language == "fa" ? LanguageLabAssets.TinyAsrPersian : LanguageLabAssets.TinyAsrEnglish;
        status?.Report($"Preparing tinyasr {language} model ({LanguageLabAssets.HumanSize(pack.Size)}, first use only)...");
        var packGz = await LanguageLabAssets.EnsureAsync(pack,
            new Progress<double>(p => status?.Report($"Downloading tinyasr {language} model {p:P0}...")), ct).ConfigureAwait(false);
        var vadGz = await LanguageLabAssets.EnsureAsync(LanguageLabAssets.TinyAsrVad,
            new Progress<double>(p => status?.Report($"Downloading tinyasr voice detector {p:P0}...")), ct).ConfigureAwait(false);
        var modelPath = await DecompressAsync(pack, packGz, ct).ConfigureAwait(false);
        var vadPath = await DecompressAsync(LanguageLabAssets.TinyAsrVad, vadGz, ct).ConfigureAwait(false);

        if (_models != IntPtr.Zero) { Native.tinyasr_free(_models); _models = IntPtr.Zero; }
        var err = new byte[512];
        _models = Native.tinyasr_load_file(Utf8(modelPath), Utf8(vadPath), err, (nuint)err.Length);
        if (_models == IntPtr.Zero)
            throw new InvalidOperationException("tinyasr could not load its model: " + ErrorText(err));
        Native.tinyasr_set_threads(_models, (uint)Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
        _loadedLanguage = language;
    }

    IReadOnlyList<ShadowingScore.HeardWord> Transcribe(float[] samples, string language)
    {
        var err = new byte[512];
        var file = Native.tinyasr_file_new(_models, Utf8(language), 4, err, (nuint)err.Length);
        if (file == IntPtr.Zero)
            throw new InvalidOperationException("tinyasr could not start: " + ErrorText(err));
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
                    Native.tinyasr_file_push(file, IntPtr.Add(basePtr, offset * sizeof(float)), (nuint)count);
                    Drain(file, words);
                }
            }
            finally { pin.Free(); }
            Native.tinyasr_file_finish(file);
            Drain(file, words);
            return words;
        }
        finally { Native.tinyasr_file_free(file); }
    }

    static void Drain(IntPtr file, List<ShadowingScore.HeardWord> words)
    {
        while (true)
        {
            var ptr = Native.tinyasr_file_next(file);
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

    static byte[] Utf8(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var terminated = new byte[bytes.Length + 1];
        bytes.CopyTo(terminated, 0);
        return terminated;
    }

    static string ErrorText(byte[] err)
    {
        int len = Array.IndexOf(err, (byte)0);
        return Encoding.UTF8.GetString(err, 0, len < 0 ? err.Length : len).Trim();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_models != IntPtr.Zero) Native.tinyasr_free(_models);
        _models = IntPtr.Zero;
        _gate.Dispose();
    }

    static class Native
    {
        const string Dll = "tinyasr.dll";

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr tinyasr_load_file(byte[] asrPath, byte[] vadPath, byte[] err, nuint errLen);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void tinyasr_free(IntPtr models);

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
    }
}
