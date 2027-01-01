using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Lumina.Windows;

namespace Lumina.LanguageLab;

/// <summary>One downloadable Language Lab file, pinned by size and SHA-256.</summary>
public sealed record LabAsset(string Id, string FileName, string Url, long Size, string Sha256, bool Archive = false,
    long UnpackedSize = 0, string? UnpackedSha256 = null);

/// <summary>
/// On-demand model/runtime downloads for Language Lab. Nothing large ships in the installer:
/// files land under the portable-aware cache, are checksum-verified before use, and a partial
/// download is never mistaken for a ready model.
/// </summary>
public static class LanguageLabAssets
{
    public static string Root => Path.Combine(AppPaths.Cache, "language-lab");
    public static string ModelsDir => Path.Combine(Root, "models");
    public static string RuntimeDir => Path.Combine(Root, "runtime");

    public static readonly LabAsset HyMt2Model = new(
        "hy-mt2-1.8b-q4",
        "Hy-MT2-1.8B-Q4_K_M.gguf",
        "https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF/resolve/main/Hy-MT2-1.8B-Q4_K_M.gguf",
        1_133_080_448,
        "dc5f44fcf1fa496ee7ad725982c0c8c553a4de00259b53af84c4b89fb0c06699");

    // llama.cpp b13865 is the nightly named by the v1.3.0 release. Vulkan gives GPU offload on
    // NVIDIA/AMD/Intel without a 400 MB CUDA runtime; the CPU build is the honest fallback.
    public static readonly LabAsset LlamaVulkanRuntime = new(
        "llama-runtime-vulkan-b13865", "llama-b13865-bin-win-vulkan-x64.zip",
        "https://github.com/ggml-org/llama.cpp/releases/download/b13865/llama-b13865-bin-win-vulkan-x64.zip",
        31_264_196, "de6308c8e95f087e4cd9189b1e26eb731738677f6e312f9fbd008eed10121305", Archive: true);
    public static readonly LabAsset LlamaCpuRuntime = new(
        "llama-runtime-cpu-b13865", "llama-b13865-bin-win-cpu-x64.zip",
        "https://github.com/ggml-org/llama.cpp/releases/download/b13865/llama-b13865-bin-win-cpu-x64.zip",
        27_842_406, "0cb0d604dac80efab250e732999db5bae76eb84c82a18565495156c93eb76949", Archive: true);

    // tinyasr model packs (Apache-2.0), pinned at upstream commit caecfc07cc1ebc5cc13337642ae7641c56455a6d.
    public static readonly LabAsset TinyAsrEnglish = new(
        "tinyasr-en", "en-ru-uk.tzf.gz",
        "https://huggingface.co/TelegramMessenger/TinyASR/resolve/main/models/en-ru-uk.tzf.gz",
        33_400_935, "5215d4e6c90b9c119f1267862d83833ba5b6ea9c28c5df4ebefe4265e26f2f53", Archive: true,
        UnpackedSize: 38_257_705, UnpackedSha256: "78ab8bfdf294829dcc804ec9403283bb9ce4e69483ea59812c49ea5934b7ee69");
    public static readonly LabAsset TinyAsrPersian = new(
        "tinyasr-fa", "fa.tzf.gz",
        "https://huggingface.co/TelegramMessenger/TinyASR/resolve/main/models/fa.tzf.gz",
        35_815_690, "88dce8f9af55e337f325834222808017fe5764a35e5a8ac52375b4779808e71f", Archive: true,
        UnpackedSize: 40_114_515, UnpackedSha256: "a80a02ad9ebf8d07b44ab748f7117a76406dab060b4db24d919095e4aab18d8e");
    public static readonly LabAsset TinyAsrVad = new(
        "tinyasr-vad", "silero_vad.onnx.gz",
        "https://huggingface.co/TelegramMessenger/TinyASR/resolve/main/models/silero_vad.onnx.gz",
        1_936_861, "4f4fd094f7d05a852d037c5c190c91fd2c0b87047f4f788da63ad7322e7fbc13", Archive: true,
        UnpackedSize: 2_204_103, UnpackedSha256: "f6f4407b41e05e277e7f5cfd9b9ae957b1dfe763c6076a934734c0b448e09b31");

    public static string PathFor(LabAsset asset) =>
        Path.Combine(asset.Id.Contains("runtime", StringComparison.OrdinalIgnoreCase) ? RuntimeDir : ModelsDir, asset.FileName);

    public static bool IsReady(LabAsset asset)
    {
        var path = PathFor(asset);
        return File.Exists(path) && new FileInfo(path).Length == asset.Size;
    }

    public static async Task<string> EnsureAsync(LabAsset asset, IProgress<double>? progress, CancellationToken ct)
    {
        var dest = PathFor(asset);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (IsReady(asset) && await VerifyAsync(dest, asset.Sha256, ct).ConfigureAwait(false)) return dest;
        if (File.Exists(dest)) File.Delete(dest);

        var tmp = dest + ".part";
        if (File.Exists(tmp)) File.Delete(tmp);
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NovaMedia-LanguageLab/1.0");
        using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
        {
            var buffer = new byte[1024 * 1024];
            long done = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                if (asset.Size > 0) progress?.Report(Math.Clamp((double)done / asset.Size, 0, 1));
            }
        }
        if (new FileInfo(tmp).Length != asset.Size)
        {
            File.Delete(tmp);
            throw new InvalidDataException($"{asset.FileName} downloaded with the wrong size.");
        }
        if (!await VerifyAsync(tmp, asset.Sha256, ct).ConfigureAwait(false))
        {
            File.Delete(tmp);
            throw new InvalidDataException($"{asset.FileName} failed its SHA-256 check and was deleted.");
        }
        File.Move(tmp, dest, overwrite: true);
        progress?.Report(1);
        return dest;
    }

    public static async Task<bool> VerifyAsync(string path, string expectedSha256, CancellationToken ct = default)
    {
        if (!File.Exists(path) || string.IsNullOrWhiteSpace(expectedSha256)) return false;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    public static string HumanSize(long bytes) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1_000_000_000.0:0.00} GB",
        >= 1_000_000 => $"{bytes / 1_000_000.0:0} MB",
        _ => $"{bytes} B",
    };
}
