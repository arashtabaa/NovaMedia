using System.IO;
using System.IO.Compression;
using System.Text;
using Lumina.Subtitles;
using Xunit;

namespace Lumina.Tests;

// Synthetic containers built byte by byte: no fixture files, and every field the parser reads is
// visible in the test that exercises it.
public class EmbeddedSubtitleTests
{
    static EmbeddedSubtitles.TrackHints Hints(string codec, string lang, int ordinal, int? ff = null) =>
        new(codec, lang, null, ordinal, ff);

    [Fact]
    public void ExtractsEmbeddedSubripFromMkvByOrdinalAndFfIndex()
    {
        var mkv = Mkv(
            tracks: new[]
            {
                TrackEntry(1, 1, "V_MPEG4/ISO/AVC"),
                TrackEntry(2, 17, "S_TEXT/UTF8", lang: "fas"),
                TrackEntry(3, 17, "S_TEXT/UTF8", lang: "eng"),
            },
            cluster: Cluster(60_000,
                SimpleBlock(1, 0, new byte[64]),                       // video payload, must be skipped
                SimpleBlock(2, 1_500, Utf8("- هی آروم باش!\r\n- آروم!")),
                SimpleBlock(3, 1_500, Utf8("Hey, calm down!")),
                SimpleBlock(2, 5_000, Utf8("یه چیزی میخوام بگم"))));

        var fa = EmbeddedSubtitles.Extract(new MemoryStream(mkv), Hints("subrip", "fa", 0, ff: 1));
        Assert.NotNull(fa);
        Assert.Equal(2, fa!.Count);
        Assert.Equal(61.5, fa[0].Start);
        Assert.Equal("- هی آروم باش! - آروم!", fa[0].Text);
        Assert.Equal(65.0, fa[1].Start);
        Assert.True(fa[0].End > fa[0].Start);   // no stored duration: end borrowed from the next cue

        var en = EmbeddedSubtitles.Extract(new MemoryStream(mkv), Hints("subrip", "en", 1, ff: 2));
        Assert.Equal("Hey, calm down!", Assert.Single(en!).Text);
    }

    [Fact]
    public void ExtractsEmbeddedAssWithBlockDurationFromMkv()
    {
        var header = "[Script Info]\nTitle: t\n\n[V4+ Styles]\nFormat: Name\nStyle: Default\n\n"
            + "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n";
        var mkv = Mkv(
            tracks: new[] { TrackEntry(1, 17, "S_TEXT/ASS", lang: "eng", codecPrivate: Utf8(header)) },
            cluster: Cluster(10_000,
                BlockGroup(1, 500, Utf8("0,0,Default,,0,0,0,,{\\pos(960,900)}Wait, what?\\NReally?"), duration: 2_500)));

        var cues = EmbeddedSubtitles.Extract(new MemoryStream(mkv), Hints("ass", "en", 0));
        var cue = Assert.Single(cues!);
        Assert.Equal(10.5, cue.Start);
        Assert.Equal(13.0, cue.End);
        Assert.Equal("Wait, what? Really?", cue.Text);
    }

    [Fact]
    public void ExtractsZlibCompressedLacedSubripFromMkv()
    {
        var first = Zlib(Utf8("first line"));
        var second = Zlib(Utf8("second line"));
        var laced = new List<byte> { 1, (byte)first.Length };   // Xiph lacing: frame count-1, first size
        laced.AddRange(first);
        laced.AddRange(second);
        var mkv = Mkv(
            tracks: new[] { TrackEntry(1, 17, "S_TEXT/UTF8", lang: "eng", zlib: true) },
            cluster: Cluster(0, SimpleBlock(1, 2_000, laced.ToArray(), flags: 0x02)));

        var cues = EmbeddedSubtitles.Extract(new MemoryStream(mkv), Hints("subrip", "en", 0));
        Assert.NotNull(cues);
        Assert.Equal(2, cues!.Count);
        Assert.Equal("first line", cues[0].Text);
        Assert.Equal("second line", cues[1].Text);
        Assert.Equal(2.0, cues[0].Start);
    }

    [Fact]
    public void ImageSubtitleTrackHasNoTextToExtract()
    {
        var mkv = Mkv(
            tracks: new[] { TrackEntry(1, 17, "S_HDMV/PGS", lang: "eng") },
            cluster: Cluster(0, SimpleBlock(1, 0, new byte[16])));
        Assert.True(EmbeddedSubtitles.IsImageCodec("hdmv_pgs_subtitle"));
        Assert.Null(EmbeddedSubtitles.Extract(new MemoryStream(mkv), Hints("hdmv_pgs_subtitle", "en", 0)));
        Assert.Null(EmbeddedSubtitles.Extract(new MemoryStream(new byte[64]), Hints("subrip", "en", 0)));
    }

    [Fact]
    public void ExtractsMovTextFromMp4()
    {
        var samples = new[] { Tx3gSample("سلام، حالت خوبه؟"), Tx3gSample("Second line") };
        var mp4 = Mp4("tx3g", samples, timescale: 1000, deltas: new uint[] { 2000, 1500 });

        var cues = EmbeddedSubtitles.Extract(new MemoryStream(mp4), Hints("mov_text", "fa", 0, ff: 1));
        Assert.NotNull(cues);
        Assert.Equal(2, cues!.Count);
        Assert.Equal(0.0, cues[0].Start);
        Assert.Equal(2.0, cues[0].End);
        Assert.Equal("سلام، حالت خوبه؟", cues[0].Text);
        Assert.Equal(2.0, cues[1].Start);
        Assert.Equal("Second line", cues[1].Text);
    }

    [Fact]
    public void ExtractsWebVttFromMp4()
    {
        var sample = Box("vttc", Box("payl", Utf8("Hello <b>there</b>.")));
        var mp4 = Mp4("wvtt", new[] { sample }, timescale: 90000, deltas: new uint[] { 180000 });

        var cues = EmbeddedSubtitles.Extract(new MemoryStream(mp4), Hints("webvtt", "en", 0));
        var cue = Assert.Single(cues!);
        Assert.Equal(2.0, cue.End);
        Assert.Equal("Hello there.", cue.Text);
    }

    // ---- Matroska builder ----

    static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    static byte[] Zlib(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionMode.Compress, leaveOpen: true))
            zlib.Write(data);
        return output.ToArray();
    }

    static byte[] Size(int value)
    {
        for (int length = 1; length <= 4; length++)
        {
            if (value >= (1 << (7 * length)) - 1) continue;
            var bytes = new byte[length];
            for (int i = length - 1; i >= 0; i--) { bytes[i] = (byte)value; value >>= 8; }
            bytes[0] |= (byte)(0x80 >> (length - 1));
            return bytes;
        }
        throw new ArgumentOutOfRangeException(nameof(value));
    }

    static byte[] El(byte[] id, params byte[][] payload)
    {
        var body = payload.SelectMany(p => p).ToArray();
        return id.Concat(Size(body.Length)).Concat(body).ToArray();
    }

    static byte[] UIntEl(byte[] id, ulong value)
    {
        var bytes = new List<byte>();
        do { bytes.Insert(0, (byte)value); value >>= 8; } while (value > 0);
        return El(id, bytes.ToArray());
    }

    static byte[] StrEl(byte[] id, string value) => El(id, Utf8(value));

    static byte[] TrackEntry(int number, int type, string codec, string? lang = null,
        byte[]? codecPrivate = null, bool zlib = false)
    {
        var fields = new List<byte[]>
        {
            UIntEl(new byte[] { 0xD7 }, (ulong)number),
            UIntEl(new byte[] { 0x83 }, (ulong)type),
            StrEl(new byte[] { 0x86 }, codec),
        };
        if (lang != null) fields.Add(StrEl(new byte[] { 0x22, 0xB5, 0x9C }, lang));
        if (codecPrivate != null) fields.Add(El(new byte[] { 0x63, 0xA2 }, codecPrivate));
        if (zlib)
            fields.Add(El(new byte[] { 0x6D, 0x80 },
                El(new byte[] { 0x62, 0x40 },
                    UIntEl(new byte[] { 0x50, 0x32 }, 0),
                    El(new byte[] { 0x50, 0x34 }, UIntEl(new byte[] { 0x42, 0x54 }, 0)))));
        return El(new byte[] { 0xAE }, fields.ToArray());
    }

    static byte[] BlockPayload(int track, short relative, byte flags, byte[] payload) =>
        new[] { (byte)(0x80 | track), (byte)(relative >> 8), (byte)relative, flags }.Concat(payload).ToArray();

    static byte[] SimpleBlock(int track, short relative, byte[] payload, byte flags = 0) =>
        El(new byte[] { 0xA3 }, BlockPayload(track, relative, flags, payload));

    static byte[] BlockGroup(int track, short relative, byte[] payload, ulong duration) =>
        El(new byte[] { 0xA0 },
            El(new byte[] { 0xA1 }, BlockPayload(track, relative, 0, payload)),
            UIntEl(new byte[] { 0x9B }, duration));

    static byte[] Cluster(ulong timestamp, params byte[][] blocks) =>
        El(new byte[] { 0x1F, 0x43, 0xB6, 0x75 },
            new[] { UIntEl(new byte[] { 0xE7 }, timestamp) }.Concat(blocks).ToArray());

    static byte[] Mkv(byte[][] tracks, byte[] cluster)
    {
        var ebmlHeader = El(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }, StrEl(new byte[] { 0x42, 0x82 }, "matroska"));
        var info = El(new byte[] { 0x15, 0x49, 0xA9, 0x66 },
            UIntEl(new byte[] { 0x2A, 0xD7, 0xB1 }, 1_000_000));   // 1 tick = 1 ms
        var tracksEl = El(new byte[] { 0x16, 0x54, 0xAE, 0x6B }, tracks);
        var segment = El(new byte[] { 0x18, 0x53, 0x80, 0x67 }, info, tracksEl, cluster);
        return ebmlHeader.Concat(segment).ToArray();
    }

    // ---- MP4 builder ----

    static byte[] Box(string type, params byte[][] payload)
    {
        var body = payload.SelectMany(p => p).ToArray();
        return U32((uint)(body.Length + 8)).Concat(Encoding.ASCII.GetBytes(type)).Concat(body).ToArray();
    }

    static byte[] FullBox(string type, params byte[][] payload) =>
        Box(type, new[] { new byte[4] }.Concat(payload).ToArray());

    static byte[] U32(uint value) => new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };

    static byte[] U16(int value) => new[] { (byte)(value >> 8), (byte)value };

    static byte[] Tx3gSample(string text)
    {
        var bytes = Utf8(text);
        return U16(bytes.Length).Concat(bytes).ToArray();
    }

    // ftyp + mdat + moov(video trak, subtitle trak); one chunk holding every subtitle sample.
    static byte[] Mp4(string format, byte[][] samples, uint timescale, uint[] deltas)
    {
        var ftyp = Box("ftyp", Encoding.ASCII.GetBytes("isom"), U32(512), Encoding.ASCII.GetBytes("isomiso2"));
        var mdat = Box("mdat", samples);
        uint chunkOffset = (uint)(ftyp.Length + 8);

        byte[] Trak(string handler, string sampleFormat, byte[] stbl)
        {
            int packedLang = (6 << 10) | (1 << 5) | 19;   // "fas"
            var mdhd = FullBox("mdhd", U32(0), U32(0), U32(timescale), U32(0), U16(packedLang), U16(0));
            var hdlr = FullBox("hdlr", U32(0), Encoding.ASCII.GetBytes(handler), new byte[12], Utf8("handler\0"));
            return Box("trak", Box("mdia", mdhd, hdlr, Box("minf", stbl)));
        }

        var videoStbl = Box("stbl",
            FullBox("stsd", U32(1), Box("avc1", new byte[28])));
        var stts = FullBox("stts", U32(1), U32((uint)deltas.Length), U32(deltas[0]));
        if (deltas.Distinct().Count() > 1)
            stts = FullBox("stts", U32((uint)deltas.Length),
                deltas.SelectMany(d => new[] { U32(1), U32(d) }).SelectMany(b => b).ToArray());
        var subStbl = Box("stbl",
            FullBox("stsd", U32(1), Box(format, new byte[28])),
            stts,
            FullBox("stsc", U32(1), U32(1), U32((uint)samples.Length), U32(1)),
            FullBox("stsz", U32(0), U32((uint)samples.Length),
                samples.Select(s => U32((uint)s.Length)).SelectMany(b => b).ToArray()),
            FullBox("stco", U32(1), U32(chunkOffset)));
        var moov = Box("moov", Trak("vide", "avc1", videoStbl), Trak("sbtl", format, subStbl));
        return ftyp.Concat(mdat).Concat(moov).ToArray();
    }
}
