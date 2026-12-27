using System.IO;
using System.IO.Compression;
using System.Text;

namespace Lumina.Subtitles;

/// <summary>
/// Reads a whole embedded text subtitle track straight out of the media container, so dialogue
/// search works when the subtitle lives inside the video file instead of beside it. mpv only
/// exposes the cue currently on screen, so the container is parsed here: Matroska/WebM (EBML)
/// and MP4/MOV (ISO boxes), streamed with seeks so multi-gigabyte files are never loaded whole.
/// No ffmpeg is bundled with the app, and none is needed for text tracks. Image subtitles
/// (PGS, VobSub, DVB) carry pictures, not text, and stay unsearchable by nature.
/// </summary>
public static partial class EmbeddedSubtitles
{
    /// <summary>What mpv reports about the selected track, used to find that track in the container.</summary>
    /// <param name="Codec">mpv codec name, e.g. "subrip", "ass", "mov_text".</param>
    /// <param name="Lang">mpv language tag, e.g. "fa" or "fas".</param>
    /// <param name="Title">mpv track title, when the file carries one.</param>
    /// <param name="SubtitleOrdinal">Index among the file's embedded subtitle tracks, in mpv's order.</param>
    /// <param name="FfIndex">mpv's ff-index: the stream's index across all streams, when reported.</param>
    public sealed record TrackHints(string? Codec, string? Lang, string? Title, int SubtitleOrdinal, int? FfIndex);

    const int MaxCues = 20000;
    const int MaxFrameBytes = 1024 * 1024;

    static readonly HashSet<string> ImageCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle", "xsub", "pgssub", "vobsub",
    };

    /// <summary>True when the mpv codec is picture-based and has no text to search.</summary>
    public static bool IsImageCodec(string? mpvCodec) => mpvCodec != null && ImageCodecs.Contains(mpvCodec);

    /// <summary>
    /// Extracts the selected embedded track's cues, or null when the container or codec cannot be
    /// read as text (unknown container, image subtitle, unsupported compression). A matched track
    /// with no lines returns an empty list, which is a different answer from null.
    /// </summary>
    public static List<DialogueSearch.Cue>? Extract(Stream stream, TrackHints hints)
    {
        if (!stream.CanSeek || stream.Length < 12) return null;
        Span<byte> head = stackalloc byte[12];
        stream.Seek(0, SeekOrigin.Begin);
        if (!ReadExact(stream, head)) return null;
        stream.Seek(0, SeekOrigin.Begin);
        List<DialogueSearch.Cue>? cues;
        if (head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3)
            cues = Mkv.Extract(stream, hints);
        else if (head[4] == (byte)'f' && head[5] == (byte)'t' && head[6] == (byte)'y' && head[7] == (byte)'p')
            cues = Mp4.Extract(stream, hints);
        else
            return null;
        if (cues == null) return null;
        cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        if (cues.Count > MaxCues) cues.RemoveRange(MaxCues, cues.Count - MaxCues);
        // Containers do not always store a cue end; borrow the next start, capped, so rows and
        // any end-based logic still see a sane interval. Search itself only needs the start.
        for (int i = 0; i < cues.Count; i++)
        {
            if (cues[i].End > cues[i].Start) continue;
            double next = i + 1 < cues.Count ? cues[i + 1].Start : cues[i].Start + 2;
            cues[i] = cues[i] with { End = Math.Max(cues[i].Start, Math.Min(next, cues[i].Start + 4)) };
        }
        return cues;
    }

    // ---- shared track model and matching ----

    internal sealed class Track
    {
        public bool IsSubtitle;
        public string Codec = "";          // container codec id: "S_TEXT/UTF8", "tx3g", ...
        public string? Lang;
        public string? Title;
        // Matroska
        public ulong Number;
        public byte[]? CodecPrivate;
        public ulong DefaultDurationNs;
        public int CompressionAlgo = -1;   // -1 none, 0 zlib, 3 header stripping; others unsupported
        public byte[]? CompressionSettings;
        // MP4
        public uint Timescale;
        public List<(uint Count, uint Delta)> Stts = new();
        public List<(uint Count, int Offset)> Ctts = new();
        public List<(uint FirstChunk, uint SamplesPerChunk)> Stsc = new();
        public List<uint> Sizes = new();
        public List<long> ChunkOffsets = new();
    }

    /// <summary>
    /// Finds the container track mpv has selected. ff-index is the strongest signal: ffmpeg lists
    /// streams in container order, so it normally points straight at the track. The ordinal among
    /// embedded subtitle tracks is next. Language/title/codec only break ties or rescue a mismatch,
    /// because tags are spelled inconsistently across muxers (fa vs fas vs per) while order is not.
    /// Known limit: a file whose stream order ffmpeg rearranged, with several same-language
    /// subtitle tracks and no titles, could match a neighbouring track; nothing better is exposed.
    /// </summary>
    internal static Track? ChooseTrack(List<Track> tracks, TrackHints hints, Func<string, string?, bool> codecMatches)
    {
        var subs = tracks.Where(t => t.IsSubtitle).ToList();
        if (subs.Count == 0) return null;
        if (hints.FfIndex is { } ff && ff >= 0 && ff < tracks.Count
            && tracks[ff].IsSubtitle && codecMatches(tracks[ff].Codec, hints.Codec))
            return tracks[ff];
        Track? byOrdinal = hints.SubtitleOrdinal >= 0 && hints.SubtitleOrdinal < subs.Count
            ? subs[hints.SubtitleOrdinal] : null;
        if (byOrdinal != null)
        {
            // Trust the ordinal unless its title clearly disagrees and exactly one other track
            // matches the title mpv reports; then order was rearranged and the title is truth.
            if (!string.IsNullOrWhiteSpace(hints.Title) && !string.IsNullOrWhiteSpace(byOrdinal.Title)
                && !TitleEquals(byOrdinal.Title, hints.Title))
            {
                var titled = subs.Where(t => TitleEquals(t.Title, hints.Title)).ToList();
                if (titled.Count == 1) return titled[0];
            }
            return byOrdinal;
        }
        var scored = subs
            .Select(t => (Track: t, Score: (codecMatches(t.Codec, hints.Codec) ? 2 : 0)
                + (LangEquals(t.Lang, hints.Lang) ? 2 : 0) + (TitleEquals(t.Title, hints.Title) ? 3 : 0)))
            .OrderByDescending(x => x.Score).ToList();
        if (scored[0].Score > 0 && (scored.Count == 1 || scored[0].Score > scored[1].Score)) return scored[0].Track;
        return subs.Count == 1 ? subs[0] : null;
    }

    static bool TitleEquals(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    // ISO 639-1 vs 639-2/B spellings for the languages most likely to be searched; unknown tags
    // compare by their first subtag, which still separates fa from en and the like.
    static readonly Dictionary<string, string> LangAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fas"] = "fa", ["per"] = "fa", ["ara"] = "ar", ["eng"] = "en", ["heb"] = "he",
        ["urd"] = "ur", ["pus"] = "ps", ["kur"] = "ku", ["tur"] = "tr", ["fra"] = "fr",
        ["fre"] = "fr", ["deu"] = "de", ["ger"] = "de", ["spa"] = "es", ["rus"] = "ru",
        ["zho"] = "zh", ["chi"] = "zh", ["jpn"] = "ja", ["kor"] = "ko", ["hin"] = "hi",
        ["ita"] = "it", ["por"] = "pt", ["nld"] = "nl", ["dut"] = "nl",
    };

    internal static string NormalizeLang(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return "";
        var first = lang.Trim().Split('-', '_')[0].ToLowerInvariant();
        return LangAliases.TryGetValue(first, out var alias) ? alias : first;
    }

    static bool LangEquals(string? a, string? b)
    {
        var x = NormalizeLang(a);
        return x.Length > 0 && x == NormalizeLang(b);
    }

    internal static bool ReadExact(Stream s, Span<byte> buffer)
    {
        int done = 0;
        while (done < buffer.Length)
        {
            int n = s.Read(buffer[done..]);
            if (n <= 0) return false;
            done += n;
        }
        return true;
    }

    internal static byte[]? ReadBytes(Stream s, long count)
    {
        if (count < 0 || count > MaxFrameBytes * 4L || s.Position + count > s.Length) return null;
        var bytes = new byte[count];
        return ReadExact(s, bytes) ? bytes : null;
    }

    /// <summary>Decodes subtitle payload text, reusing the app's UTF-8/UTF-16/Windows-1256 detection.</summary>
    internal static string DecodeText(byte[] bytes) => SubtitleBidi.DecodeBytes(bytes);

    /// <summary>Plain searchable text from a cue payload: markup stripped, line breaks folded.</summary>
    internal static string PlainCue(string raw) =>
        DialogueSearch.PlainText(raw.Replace("\\N", " ").Replace("\\n", " ").Replace("\\h", " ")
            .Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' '));
}

// Matroska / WebM: a small streaming EBML reader. The segment's children are indexed by seeking
// over their payloads, Info and Tracks are read wherever they sit, then each Cluster is walked
// block by block, seeking over video/audio payloads and reading only the chosen track's frames.
public static partial class EmbeddedSubtitles
{
    static class Mkv
    {
        // Element ids (marker bits kept, as stored).
        const uint IdSegment = 0x18538067, IdInfo = 0x1549A966, IdTimestampScale = 0x2AD7B1;
        const uint IdTracks = 0x1654AE6B, IdTrackEntry = 0xAE, IdTrackNumber = 0xD7, IdTrackType = 0x83;
        const uint IdLanguage = 0x22B59C, IdLanguageIetf = 0x22B59D, IdName = 0x536E, IdCodecId = 0x86;
        const uint IdCodecPrivate = 0x63A2, IdDefaultDuration = 0x23E383;
        const uint IdContentEncodings = 0x6D80, IdContentEncoding = 0x6240, IdContentEncodingType = 0x5032;
        const uint IdContentCompression = 0x5034, IdContentCompAlgo = 0x4254, IdContentCompSettings = 0x4255;
        const uint IdCluster = 0x1F43B675, IdClusterTimestamp = 0xE7;
        const uint IdSimpleBlock = 0xA3, IdBlockGroup = 0xA0, IdBlock = 0xA1, IdBlockDuration = 0x9B;

        public static List<DialogueSearch.Cue>? Extract(Stream s, TrackHints hints)
        {
            // Find the Segment (usually right after the EBML header), then index its children.
            long segmentStart = -1, segmentEnd = s.Length;
            s.Seek(0, SeekOrigin.Begin);
            while (TryReadHeader(s, out var id, out var size))
            {
                long dataStart = s.Position;
                if (id == IdSegment) { segmentStart = dataStart; segmentEnd = size < 0 ? s.Length : Math.Min(s.Length, dataStart + size); break; }
                if (size < 0) return null;
                s.Seek(dataStart + size, SeekOrigin.Begin);
                if (s.Position >= s.Length) return null;
            }
            if (segmentStart < 0) return null;

            var children = new List<(uint Id, long Start, long End)>();
            s.Seek(segmentStart, SeekOrigin.Begin);
            while (s.Position < segmentEnd && TryReadHeader(s, out var id, out var size))
            {
                long dataStart = s.Position;
                long end = size < 0 ? segmentEnd : Math.Min(segmentEnd, dataStart + size);
                children.Add((id, dataStart, end));
                if (size < 0) break;   // unknown-size element (streaming mux): nothing beyond is indexable
                s.Seek(end, SeekOrigin.Begin);
            }

            ulong timestampScale = 1_000_000;   // nanoseconds per tick, the Matroska default
            var tracks = new List<Track>();
            foreach (var (id, start, end) in children)
            {
                if (id == IdInfo) timestampScale = ReadInfo(s, start, end);
                else if (id == IdTracks) tracks = ReadTracks(s, start, end);
            }
            if (tracks.Count == 0) return null;

            var track = ChooseTrack(tracks, hints, CodecMatches);
            if (track == null || !IsTextCodec(track.Codec)) return null;
            if (track.CompressionAlgo is not (-1 or 0 or 3)) return null;   // bzip2/LZO: not worth a decoder

            var cues = new List<DialogueSearch.Cue>();
            foreach (var (id, start, end) in children)
            {
                if (id != IdCluster) continue;
                ReadCluster(s, start, end, track, timestampScale, cues);
                if (cues.Count >= MaxCues) break;
            }
            return cues;
        }

        static bool IsTextCodec(string codec) => codec is "S_TEXT/UTF8" or "S_TEXT/ASS" or "S_TEXT/SSA" or "S_TEXT/WEBVTT";

        static bool CodecMatches(string containerCodec, string? mpvCodec) => mpvCodec?.ToLowerInvariant() switch
        {
            null or "" => true,
            "subrip" or "srt" => containerCodec == "S_TEXT/UTF8",
            "ass" => containerCodec is "S_TEXT/ASS" or "S_TEXT/SSA",
            "ssa" => containerCodec is "S_TEXT/SSA" or "S_TEXT/ASS",
            "webvtt" => containerCodec == "S_TEXT/WEBVTT",
            "hdmv_pgs_subtitle" => containerCodec == "S_HDMV/PGS",
            "dvd_subtitle" => containerCodec == "S_VOBSUB",
            _ => false,
        };

        static ulong ReadInfo(Stream s, long start, long end)
        {
            ulong scale = 1_000_000;
            EachChild(s, start, end, (id, dataStart, childEnd) =>
            {
                if (id == IdTimestampScale && ReadUInt(s, dataStart, childEnd) is { } v && v > 0) scale = v;
            });
            return scale;
        }

        static List<Track> ReadTracks(Stream s, long start, long end)
        {
            var tracks = new List<Track>();
            EachChild(s, start, end, (id, dataStart, childEnd) =>
            {
                if (id != IdTrackEntry) return;
                var track = new Track();
                EachChild(s, dataStart, childEnd, (fid, fStart, fEnd) =>
                {
                    switch (fid)
                    {
                        case IdTrackNumber: track.Number = ReadUInt(s, fStart, fEnd) ?? 0; break;
                        case IdTrackType: track.IsSubtitle = ReadUInt(s, fStart, fEnd) == 17; break;
                        case IdLanguage: track.Lang ??= ReadString(s, fStart, fEnd); break;
                        case IdLanguageIetf: track.Lang = ReadString(s, fStart, fEnd); break;
                        case IdName: track.Title = ReadString(s, fStart, fEnd); break;
                        case IdCodecId: track.Codec = ReadString(s, fStart, fEnd) ?? ""; break;
                        case IdCodecPrivate:
                            s.Seek(fStart, SeekOrigin.Begin);
                            track.CodecPrivate = ReadBytes(s, fEnd - fStart);
                            break;
                        case IdDefaultDuration: track.DefaultDurationNs = ReadUInt(s, fStart, fEnd) ?? 0; break;
                        case IdContentEncodings: ReadContentEncodings(s, fStart, fEnd, track); break;
                    }
                });
                tracks.Add(track);
            });
            return tracks;
        }

        static void ReadContentEncodings(Stream s, long start, long end, Track track)
        {
            EachChild(s, start, end, (id, dataStart, childEnd) =>
            {
                if (id != IdContentEncoding) return;
                ulong type = 0;
                EachChild(s, dataStart, childEnd, (fid, fStart, fEnd) =>
                {
                    if (fid == IdContentEncodingType) type = ReadUInt(s, fStart, fEnd) ?? 0;
                    else if (fid == IdContentCompression)
                        EachChild(s, fStart, fEnd, (cid, cStart, cEnd) =>
                        {
                            if (cid == IdContentCompAlgo) track.CompressionAlgo = (int)(ReadUInt(s, cStart, cEnd) ?? 0);
                            else if (cid == IdContentCompSettings)
                            {
                                s.Seek(cStart, SeekOrigin.Begin);
                                track.CompressionSettings = ReadBytes(s, cEnd - cStart);
                            }
                        });
                });
                if (type != 0) track.CompressionAlgo = 99;   // encryption etc.: give up on this track
            });
        }

        static void ReadCluster(Stream s, long start, long end, Track track, ulong timestampScale,
            List<DialogueSearch.Cue> cues)
        {
            long clusterTimestamp = 0;
            EachChild(s, start, end, (id, dataStart, childEnd) =>
            {
                switch (id)
                {
                    case IdClusterTimestamp:
                        clusterTimestamp = (long)(ReadUInt(s, dataStart, childEnd) ?? 0);
                        break;
                    case IdSimpleBlock:
                        if (ReadBlock(s, dataStart, childEnd, track) is { } simple)
                            AddFrames(simple.Frames, clusterTimestamp + simple.Relative, null, track, timestampScale, cues);
                        break;
                    case IdBlockGroup:
                        (List<byte[]> Frames, short Relative)? block = null;
                        ulong? duration = null;
                        EachChild(s, dataStart, childEnd, (gid, gStart, gEnd) =>
                        {
                            if (gid == IdBlock) block = ReadBlock(s, gStart, gEnd, track);
                            else if (gid == IdBlockDuration) duration = ReadUInt(s, gStart, gEnd);
                        });
                        if (block is { } grouped)
                            AddFrames(grouped.Frames, clusterTimestamp + grouped.Relative, duration, track, timestampScale, cues);
                        break;
                }
            });
        }

        // Reads one Block/SimpleBlock payload when it belongs to the chosen track; other tracks'
        // payloads are never read, the caller seeks past them. Null when not ours or unreadable.
        static (List<byte[]> Frames, short Relative)? ReadBlock(Stream s, long start, long end, Track track)
        {
            s.Seek(start, SeekOrigin.Begin);
            int first = s.ReadByte();
            if (first < 0) return null;
            int vintLength = VintLength((byte)first);
            if (vintLength == 0 || start + vintLength + 3 > end) return null;
            ulong number = (ulong)(first & (0xFF >> vintLength));
            for (int i = 1; i < vintLength; i++)
            {
                int b = s.ReadByte();
                if (b < 0) return null;
                number = (number << 8) | (uint)b;
            }
            Span<byte> tail = stackalloc byte[3];
            if (!ReadExact(s, tail)) return null;
            short relative = (short)((tail[0] << 8) | tail[1]);
            int flags = tail[2];
            if (number != track.Number) return null;
            long payloadLength = end - s.Position;
            if (payloadLength < 0 || payloadLength > MaxFrameBytes * 4L) return null;
            var payload = ReadBytes(s, payloadLength);
            if (payload == null) return null;
            var frames = SplitLacedFrames(payload, (flags >> 1) & 0x3);
            return frames == null ? null : (frames, relative);
        }

        // Lacing packs several frames into one block: Xiph (255-run sizes), fixed (equal sizes),
        // or EBML (first size unsigned, the rest signed deltas). Subtitles rarely lace, but a
        // laced cluster must not derail parsing of the frames that follow.
        static List<byte[]>? SplitLacedFrames(byte[] payload, int lacing)
        {
            if (lacing == 0) return new List<byte[]> { payload };
            if (payload.Length < 1) return null;
            int count = payload[0] + 1;
            int pos = 1;
            var sizes = new List<int>();
            if (lacing == 2)   // fixed-size: every frame the same length
            {
                int each = (payload.Length - 1) / count;
                for (int i = 0; i < count; i++) sizes.Add(each);
            }
            else if (lacing == 1)   // Xiph
            {
                for (int i = 0; i < count - 1; i++)
                {
                    int size = 0, b;
                    do
                    {
                        if (pos >= payload.Length) return null;
                        b = payload[pos++];
                        size += b;
                    } while (b == 255);
                    sizes.Add(size);
                }
            }
            else   // EBML
            {
                if (!TryReadVint(payload, ref pos, signed: false, out var firstSize)) return null;
                sizes.Add((int)firstSize);
                for (int i = 1; i < count - 1; i++)
                {
                    if (!TryReadVint(payload, ref pos, signed: true, out var delta)) return null;
                    sizes.Add(sizes[^1] + (int)delta);
                }
            }
            int known = sizes.Sum();
            if (known < 0 || pos + known > payload.Length) return null;
            if (lacing != 2) sizes.Add(payload.Length - pos - known);
            var frames = new List<byte[]>();
            foreach (var size in sizes)
            {
                if (size < 0 || pos + size > payload.Length) return null;
                frames.Add(payload.AsSpan(pos, size).ToArray());
                pos += size;
            }
            return frames;
        }

        static bool TryReadVint(byte[] data, ref int pos, bool signed, out long value)
        {
            value = 0;
            if (pos >= data.Length) return false;
            int length = VintLength(data[pos]);
            if (length == 0 || pos + length > data.Length) return false;
            long v = data[pos] & (0xFF >> length);
            for (int i = 1; i < length; i++) v = (v << 8) | data[pos + i];
            pos += length;
            value = signed ? v - ((1L << (7 * length - 1)) - 1) : v;
            return true;
        }

        static void AddFrames(List<byte[]> frames, long timestampTicks, ulong? durationTicks, Track track,
            ulong timestampScale, List<DialogueSearch.Cue> cues)
        {
            double start = timestampTicks * (double)timestampScale / 1e9;
            double duration = durationTicks is { } d ? d * (double)timestampScale / 1e9
                : track.DefaultDurationNs > 0 ? track.DefaultDurationNs / 1e9 : 0;
            foreach (var frame in frames)
            {
                if (cues.Count >= MaxCues) return;
                var bytes = Decompress(frame, track);
                if (bytes == null || bytes.Length == 0) continue;
                var text = FrameText(bytes, track);
                if (text.Length > 0) cues.Add(new DialogueSearch.Cue(start, start + duration, text));
            }
        }

        static byte[]? Decompress(byte[] frame, Track track)
        {
            try
            {
                switch (track.CompressionAlgo)
                {
                    case -1: return frame;
                    case 3:   // header stripping: the settings bytes were removed from every frame
                        return track.CompressionSettings is { } head ? head.Concat(frame).ToArray() : frame;
                    case 0:   // zlib, the common one (mkvmerge's default for subtitle tracks)
                        using (var input = new MemoryStream(frame))
                        using (var zlib = new ZLibStream(input, CompressionMode.Decompress))
                        using (var output = new MemoryStream())
                        {
                            zlib.CopyTo(output);
                            return output.Length <= MaxFrameBytes ? output.ToArray() : null;
                        }
                    default: return null;
                }
            }
            catch (InvalidDataException) { return null; }
        }

        static string FrameText(byte[] bytes, Track track)
        {
            var raw = DecodeText(bytes);
            if (track.Codec is "S_TEXT/ASS" or "S_TEXT/SSA")
            {
                // Block payloads omit Start/End (timing is the block's): the fields follow the
                // CodecPrivate [Events] Format minus those two, and Text is the last of them.
                int fields = AssFieldCount(track.CodecPrivate);
                var parts = raw.Split(',', fields);
                raw = parts.Length == fields ? parts[^1] : raw;
            }
            return PlainCue(raw);
        }

        static int AssFieldCount(byte[]? codecPrivate)
        {
            if (codecPrivate != null)
            {
                foreach (var line in DecodeText(codecPrivate).Split('\n'))
                {
                    var trimmed = line.Trim();
                    if (!trimmed.StartsWith("Format:", StringComparison.OrdinalIgnoreCase)) continue;
                    var names = trimmed[7..].Split(',').Select(f => f.Trim())
                        .Where(f => !f.Equals("Start", StringComparison.OrdinalIgnoreCase)
                                 && !f.Equals("End", StringComparison.OrdinalIgnoreCase)).ToList();
                    // The block prepends a ReadOrder field the Format line does not declare.
                    if (names.Count > 0 && names[^1].Equals("Text", StringComparison.OrdinalIgnoreCase))
                        return names.Count + 1;
                    break;
                }
            }
            return 9;   // ReadOrder, Layer, Style, Name, MarginL, MarginR, MarginV, Effect, Text
        }

        // ---- EBML primitives ----

        static int VintLength(byte first)
        {
            for (int i = 0; i < 8; i++)
                if ((first & (0x80 >> i)) != 0) return i + 1;
            return 0;
        }

        // Element header: id keeps its marker bits, size strips them; size -1 means unknown.
        static bool TryReadHeader(Stream s, out uint id, out long size)
        {
            id = 0;
            size = -1;
            int first = s.ReadByte();
            if (first < 0) return false;
            int idLength = VintLength((byte)first);
            if (idLength == 0 || idLength > 4) return false;
            id = (uint)first;
            for (int i = 1; i < idLength; i++)
            {
                int b = s.ReadByte();
                if (b < 0) return false;
                id = (id << 8) | (uint)b;
            }
            int sizeFirst = s.ReadByte();
            if (sizeFirst < 0) return false;
            int sizeLength = VintLength((byte)sizeFirst);
            if (sizeLength == 0) return false;
            long value = sizeFirst & (0xFF >> sizeLength);
            bool allOnes = value == (0xFF >> sizeLength);
            for (int i = 1; i < sizeLength; i++)
            {
                int b = s.ReadByte();
                if (b < 0) return false;
                value = (value << 8) | (uint)b;
                allOnes &= b == 0xFF;
            }
            size = allOnes ? -1 : value;
            return true;
        }

        // Walks a master element's children, handing each to the callback and seeking past
        // whatever the callback left unread. Unknown-size children run to the parent's end.
        static void EachChild(Stream s, long start, long end, Action<uint, long, long> visit)
        {
            s.Seek(start, SeekOrigin.Begin);
            while (s.Position < end && TryReadHeader(s, out var id, out var size))
            {
                long dataStart = s.Position;
                long childEnd = size < 0 ? end : Math.Min(end, dataStart + size);
                visit(id, dataStart, childEnd);
                if (s.Position != childEnd) s.Seek(childEnd, SeekOrigin.Begin);
            }
        }

        static ulong? ReadUInt(Stream s, long start, long end)
        {
            long length = end - start;
            if (length <= 0 || length > 8) return null;
            s.Seek(start, SeekOrigin.Begin);
            ulong value = 0;
            for (long i = 0; i < length; i++)
            {
                int b = s.ReadByte();
                if (b < 0) return null;
                value = (value << 8) | (uint)b;
            }
            return value;
        }

        static string? ReadString(Stream s, long start, long end)
        {
            s.Seek(start, SeekOrigin.Begin);
            var bytes = ReadBytes(s, end - start);
            return bytes == null ? null : Encoding.UTF8.GetString(bytes).TrimEnd('\0').Trim();
        }
    }
}

// MP4 / MOV / M4V: ISO box walking. The moov box describes every track's samples (sizes, chunk
// offsets, timing); subtitle samples are then read by seeking straight to them in mdat.
public static partial class EmbeddedSubtitles
{
    static class Mp4
    {
        public static List<DialogueSearch.Cue>? Extract(Stream s, TrackHints hints)
        {
            (long Start, long End)? moov = null;
            EachBox(s, 0, s.Length, (type, start, end) =>
            {
                if (type == "moov") moov = (start, end);
            });
            if (moov == null) return null;

            var tracks = new List<Track>();
            EachBox(s, moov.Value.Start, moov.Value.End, (type, start, end) =>
            {
                if (type == "trak") tracks.Add(ReadTrack(s, start, end));
            });
            if (tracks.Count == 0) return null;

            var track = ChooseTrack(tracks, hints, CodecMatches);
            if (track == null || !IsTextCodec(track.Codec) || track.Timescale == 0) return null;
            return ReadSamples(s, track);
        }

        static bool IsTextCodec(string codec) => codec is "tx3g" or "text" or "wvtt" or "stpp";

        static bool CodecMatches(string containerCodec, string? mpvCodec) => mpvCodec?.ToLowerInvariant() switch
        {
            null or "" => true,
            "mov_text" or "tx3g" => containerCodec is "tx3g" or "text",
            "webvtt" => containerCodec == "wvtt",
            "ttml" => containerCodec == "stpp",
            _ => false,
        };

        static Track ReadTrack(Stream s, long start, long end)
        {
            var track = new Track();
            string handler = "";
            EachBox(s, start, end, (type, boxStart, boxEnd) =>
            {
                if (type != "mdia") return;
                EachBox(s, boxStart, boxEnd, (mType, mStart, mEnd) =>
                {
                    switch (mType)
                    {
                        case "mdhd": ReadMdhd(s, mStart, mEnd, track); break;
                        case "hdlr": handler = ReadHandler(s, mStart, mEnd); break;
                        case "minf":
                            EachBox(s, mStart, mEnd, (nType, nStart, nEnd) =>
                            {
                                if (nType == "stbl") ReadSampleTable(s, nStart, nEnd, track);
                            });
                            break;
                    }
                });
            });
            // Subtitle tracks announce themselves by handler or by sample format; trust either.
            track.IsSubtitle = handler is "sbtl" or "text" or "subt" || IsTextCodec(track.Codec);
            return track;
        }

        static void ReadMdhd(Stream s, long start, long end, Track track)
        {
            var bytes = ReadBoxBytes(s, start, end, 38);
            if (bytes == null || bytes.Length < 4) return;
            int version = bytes[0];
            int timescaleAt = version == 1 ? 20 : 12;
            int languageAt = version == 1 ? 36 : 20;
            if (bytes.Length >= timescaleAt + 4) track.Timescale = U32(bytes, timescaleAt);
            if (bytes.Length >= languageAt + 2)
            {
                int packed = (bytes[languageAt] << 8) | bytes[languageAt + 1];
                // Three 5-bit letters, each offset by 0x60 ("eng", "fas", ...); 0 means unset.
                if (packed != 0 && packed != 0x7FFF)
                    track.Lang = new string(new[]
                    {
                        (char)(((packed >> 10) & 0x1F) + 0x60),
                        (char)(((packed >> 5) & 0x1F) + 0x60),
                        (char)((packed & 0x1F) + 0x60),
                    });
            }
        }

        static string ReadHandler(Stream s, long start, long end)
        {
            var bytes = ReadBoxBytes(s, start, end, 12);
            return bytes is { Length: >= 12 } ? Encoding.ASCII.GetString(bytes, 8, 4) : "";
        }

        static void ReadSampleTable(Stream s, long start, long end, Track track)
        {
            EachBox(s, start, end, (type, boxStart, boxEnd) =>
            {
                switch (type)
                {
                    case "stsd":
                        // version/flags + entry count, then the first entry's size + format.
                        var head = ReadBoxBytes(s, boxStart, boxEnd, 16);
                        if (head is { Length: >= 16 }) track.Codec = Encoding.ASCII.GetString(head, 12, 4);
                        break;
                    case "stts":
                        foreach (var (count, delta) in ReadPairs(s, boxStart, boxEnd))
                            track.Stts.Add((count, delta));
                        break;
                    case "ctts":
                        foreach (var (count, offset) in ReadPairs(s, boxStart, boxEnd))
                            track.Ctts.Add((count, unchecked((int)offset)));
                        break;
                    case "stsc":
                        foreach (var (firstChunk, samplesPerChunk) in ReadTriples(s, boxStart, boxEnd))
                            track.Stsc.Add((firstChunk, samplesPerChunk));
                        break;
                    case "stsz":
                        var header = ReadBoxBytes(s, boxStart, boxEnd, 12);
                        if (header is { Length: >= 12 })
                        {
                            uint fixedSize = U32(header, 4);
                            uint count = U32(header, 8);
                            if (count > MaxCues * 2) break;
                            if (fixedSize > 0)
                                for (uint i = 0; i < count; i++) track.Sizes.Add(fixedSize);
                            else
                                foreach (var size in ReadU32s(s, boxStart + 12, boxEnd, count)) track.Sizes.Add(size);
                        }
                        break;
                    case "stco":
                        foreach (var offset in ReadU32s(s, boxStart + 8, boxEnd, uint.MaxValue))
                            track.ChunkOffsets.Add(offset);
                        break;
                    case "co64":
                        foreach (var offset in ReadU64s(s, boxStart + 8, boxEnd)) track.ChunkOffsets.Add(offset);
                        break;
                }
            });
        }

        static List<DialogueSearch.Cue> ReadSamples(Stream s, Track track)
        {
            var cues = new List<DialogueSearch.Cue>();
            var offsets = SampleOffsets(track);
            int sampleCount = Math.Min(track.Sizes.Count, offsets.Count);
            long decodeTime = 0;
            int sttsIndex = 0, cttsIndex = 0;
            uint sttsLeft = track.Stts.Count > 0 ? track.Stts[0].Count : 0;
            uint cttsLeft = track.Ctts.Count > 0 ? track.Ctts[0].Count : 0;
            for (int i = 0; i < sampleCount && cues.Count < MaxCues; i++)
            {
                uint delta = sttsIndex < track.Stts.Count ? track.Stts[sttsIndex].Delta : 0;
                int composition = cttsIndex < track.Ctts.Count ? track.Ctts[cttsIndex].Offset : 0;
                double start = (decodeTime + composition) / (double)track.Timescale;
                double end = (decodeTime + composition + delta) / (double)track.Timescale;
                decodeTime += delta;
                if (--sttsLeft == 0 && ++sttsIndex < track.Stts.Count) sttsLeft = track.Stts[sttsIndex].Count;
                if (cttsLeft > 0 && --cttsLeft == 0 && ++cttsIndex < track.Ctts.Count) cttsLeft = track.Ctts[cttsIndex].Count;

                uint size = track.Sizes[i];
                if (size == 0 || size > MaxFrameBytes) continue;
                s.Seek(offsets[i], SeekOrigin.Begin);
                var bytes = ReadBytes(s, size);
                if (bytes == null) continue;
                var text = SampleText(bytes, track.Codec);
                if (text.Length > 0) cues.Add(new DialogueSearch.Cue(start, end, text));
            }
            return cues;
        }

        // Sample file offsets from the chunk map: stsc says how many samples each chunk holds,
        // stco/co64 where each chunk starts, and samples sit back to back inside a chunk.
        static List<long> SampleOffsets(Track track)
        {
            var offsets = new List<long>();
            int sample = 0;
            for (int chunk = 0; chunk < track.ChunkOffsets.Count && sample < track.Sizes.Count; chunk++)
            {
                uint perChunk = 0;
                foreach (var (firstChunk, samplesPerChunk) in track.Stsc)
                    if (firstChunk <= chunk + 1) perChunk = samplesPerChunk;
                long at = track.ChunkOffsets[chunk];
                for (uint i = 0; i < perChunk && sample < track.Sizes.Count; i++)
                {
                    offsets.Add(at);
                    at += track.Sizes[sample++];
                }
            }
            return offsets;
        }

        static string SampleText(byte[] bytes, string codec)
        {
            switch (codec)
            {
                case "tx3g":
                case "text":
                    // A 16-bit text length, then the text; style atoms may follow and are ignored.
                    if (bytes.Length < 2) return "";
                    int length = Math.Min((bytes[0] << 8) | bytes[1], bytes.Length - 2);
                    return length <= 0 ? "" : PlainCue(DecodeText(bytes.AsSpan(2, length).ToArray()));
                case "wvtt":
                    // Nested boxes; the cue text lives in payl inside vttc. vtte means empty.
                    var parts = new List<string>();
                    EachBox(new MemoryStream(bytes), 0, bytes.Length, (type, start, end) =>
                    {
                        if (type != "vttc") return;
                        var inner = bytes.AsSpan((int)start, (int)(end - start)).ToArray();
                        EachBox(new MemoryStream(inner), 0, inner.Length, (iType, iStart, iEnd) =>
                        {
                            if (iType == "payl")
                                parts.Add(DecodeText(inner.AsSpan((int)iStart, (int)(iEnd - iStart)).ToArray()));
                        });
                    });
                    return PlainCue(string.Join(" ", parts));
                case "stpp":
                    // TTML XML: dropping the tags leaves the dialogue (PlainCue decodes entities).
                    return PlainCue(DecodeText(bytes));
                default:
                    return "";
            }
        }

        // ---- ISO box primitives ----

        static void EachBox(Stream s, long start, long end, Action<string, long, long> visit)
        {
            long at = start;
            Span<byte> header = stackalloc byte[16];
            while (at + 8 <= end)
            {
                s.Seek(at, SeekOrigin.Begin);
                if (!ReadExact(s, header[..8])) return;
                long size = U32(header, 0);
                string type = Encoding.ASCII.GetString(header[4..8]);
                long headerLength = 8;
                if (size == 1)   // 64-bit largesize follows
                {
                    if (!ReadExact(s, header[8..16])) return;
                    size = (long)U64(header, 8);
                    headerLength = 16;
                }
                else if (size == 0) size = end - at;   // runs to the end of the parent
                if (size < headerLength) return;
                long boxEnd = Math.Min(end, at + size);
                visit(type, at + headerLength, boxEnd);
                at += size;
            }
        }

        static byte[]? ReadBoxBytes(Stream s, long start, long end, int max)
        {
            s.Seek(start, SeekOrigin.Begin);
            return ReadBytes(s, Math.Min(max, end - start));
        }

        // version/flags + entry count, then (count, value) u32 pairs: stts and ctts share the shape.
        static List<(uint, uint)> ReadPairs(Stream s, long start, long end)
        {
            var pairs = new List<(uint, uint)>();
            var header = ReadBoxBytes(s, start, end, 8);
            if (header is not { Length: >= 8 }) return pairs;
            uint count = Math.Min(U32(header, 4), 100000);
            var body = ReadU32s(s, start + 8, end, count * 2);
            for (int i = 0; i + 1 < body.Count; i += 2) pairs.Add((body[i], body[i + 1]));
            return pairs;
        }

        // stsc entries are triples; only (first_chunk, samples_per_chunk) matters here.
        static List<(uint, uint)> ReadTriples(Stream s, long start, long end)
        {
            var triples = new List<(uint, uint)>();
            var header = ReadBoxBytes(s, start, end, 8);
            if (header is not { Length: >= 8 }) return triples;
            uint count = Math.Min(U32(header, 4), 100000);
            var body = ReadU32s(s, start + 8, end, count * 3);
            for (int i = 0; i + 2 < body.Count; i += 3) triples.Add((body[i], body[i + 1]));
            return triples;
        }

        static List<uint> ReadU32s(Stream s, long start, long end, uint maxCount)
        {
            var values = new List<uint>();
            long available = Math.Max(0, (end - start) / 4);
            long count = Math.Min(available, maxCount);
            if (count > 200000) count = 200000;
            s.Seek(start, SeekOrigin.Begin);
            Span<byte> buf = stackalloc byte[4];
            for (long i = 0; i < count; i++)
            {
                if (!ReadExact(s, buf)) break;
                values.Add(U32(buf, 0));
            }
            return values;
        }

        static List<long> ReadU64s(Stream s, long start, long end)
        {
            var values = new List<long>();
            long count = Math.Min(Math.Max(0, (end - start) / 8), 200000);
            s.Seek(start, SeekOrigin.Begin);
            Span<byte> buf = stackalloc byte[8];
            for (long i = 0; i < count; i++)
            {
                if (!ReadExact(s, buf)) break;
                values.Add((long)U64(buf, 0));
            }
            return values;
        }

        static uint U32(ReadOnlySpan<byte> b, int at) =>
            (uint)((b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3]);

        static ulong U64(ReadOnlySpan<byte> b, int at) =>
            ((ulong)U32(b, at) << 32) | U32(b, at + 4);
    }
}
