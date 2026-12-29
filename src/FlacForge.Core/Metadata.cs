using System.Text;

namespace FlacForge.Core;

/// <summary>Metadata block parsing and serialization (everything before the first frame).</summary>
public static class Metadata
{
    public static readonly byte[] Magic = "fLaC"u8.ToArray();

    /// <summary>Parse the marker and all metadata blocks. Returns blocks and the
    /// offset of the first frame byte. Throws FlacException on structural errors.</summary>
    public static (List<MetadataBlock> Blocks, long FirstFrameOffset) Parse(byte[] data)
    {
        if (data.Length < 4 || !data.AsSpan(0, 4).SequenceEqual(Magic))
            throw new FlacException("missing fLaC stream marker", 0);

        var blocks = new List<MetadataBlock>();
        long pos = 4;
        while (true)
        {
            if (pos + 4 > data.Length) throw new FlacException("truncated metadata block header", pos);
            byte h0 = data[pos];
            bool isLast = (h0 & 0x80) != 0;
            int rawType = h0 & 0x7F;
            int length = (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3];
            if (pos + 4 + length > data.Length)
                throw new FlacException($"metadata block type {rawType} overruns file", pos);
            byte[] raw = data.AsSpan((int)pos + 4, length).ToArray();

            var block = new MetadataBlock
            {
                Type = Enum.IsDefined(typeof(MetadataBlockType), rawType) ? (MetadataBlockType)rawType : (MetadataBlockType)rawType,
                RawType = rawType,
                IsLast = isLast,
                Offset = pos,
                Length = length,
                Raw = raw,
            };
            blocks.Add(DecodePayload(block));
            pos += 4 + length;
            if (isLast) break;
            if (blocks.Count > 1024) throw new FlacException("unreasonable number of metadata blocks", pos);
        }

        if (blocks.Count == 0 || blocks[0].RawType != 0)
            throw new FlacException("first metadata block is not STREAMINFO", 4);
        return (blocks, pos);
    }

    private static MetadataBlock DecodePayload(MetadataBlock b)
    {
        switch (b.RawType)
        {
            case 0:
                if (b.Length != 34) throw new FlacException($"STREAMINFO must be 34 bytes, got {b.Length}", b.Offset);
                return Clone(b, streamInfo: ParseStreamInfo(b.Raw));
            case 2:
                if (b.Length < 4) throw new FlacException("APPLICATION block shorter than its 4-byte ID", b.Offset);
                return Clone(b, applicationId: Encoding.ASCII.GetString(b.Raw, 0, 4));
            case 3:
                if (b.Length % 18 != 0) throw new FlacException("SEEKTABLE length is not a multiple of 18", b.Offset);
                return Clone(b, seekPoints: ParseSeekTable(b.Raw));
            case 4:
                var (vendor, comments) = ParseVorbisComment(b.Raw, b.Offset);
                return Clone(b, vendor: vendor, comments: comments);
            case 5:
                return Clone(b, cueSheet: ParseCueSheet(b.Raw, b.Offset));
            case 6:
                return Clone(b, picture: ParsePicture(b.Raw, b.Offset));
            default:
                return b; // padding and reserved types kept raw
        }
    }

    private static MetadataBlock Clone(MetadataBlock b, StreamInfo? streamInfo = null, string? applicationId = null,
        List<SeekPoint>? seekPoints = null, string? vendor = null, List<KeyValuePair<string, string>>? comments = null,
        CueSheet? cueSheet = null, Picture? picture = null) => new()
    {
        Type = b.Type, RawType = b.RawType, IsLast = b.IsLast, Offset = b.Offset, Length = b.Length, Raw = b.Raw,
        StreamInfo = streamInfo, ApplicationId = applicationId, SeekPoints = seekPoints,
        Vendor = vendor, Comments = comments, CueSheet = cueSheet, Picture = picture,
    };

    public static StreamInfo ParseStreamInfo(byte[] raw)
    {
        var r = new BitReader(raw);
        int minBlock = (int)r.ReadBits(16);
        int maxBlock = (int)r.ReadBits(16);
        int minFrame = (int)r.ReadBits(24);
        int maxFrame = (int)r.ReadBits(24);
        int rate = (int)r.ReadBits(20);
        int channels = (int)r.ReadBits(3) + 1;
        int bps = (int)r.ReadBits(5) + 1;
        long total = ((long)r.ReadBits(4) << 32) | r.ReadBits(32);
        byte[] md5 = r.ReadBytes(16);
        return new StreamInfo
        {
            MinBlockSize = minBlock, MaxBlockSize = maxBlock, MinFrameSize = minFrame, MaxFrameSize = maxFrame,
            SampleRate = rate, Channels = channels, BitsPerSample = bps, TotalSamples = total, Md5 = md5,
        };
    }

    public static byte[] WriteStreamInfo(StreamInfo si)
    {
        var w = new BitWriter();
        w.WriteBits((ulong)si.MinBlockSize, 16);
        w.WriteBits((ulong)si.MaxBlockSize, 16);
        w.WriteBits((ulong)si.MinFrameSize, 24);
        w.WriteBits((ulong)si.MaxFrameSize, 24);
        w.WriteBits((ulong)si.SampleRate, 20);
        w.WriteBits((ulong)(si.Channels - 1), 3);
        w.WriteBits((ulong)(si.BitsPerSample - 1), 5);
        w.WriteBits((ulong)(si.TotalSamples >> 32), 4);
        w.WriteBits((ulong)(si.TotalSamples & 0xFFFFFFFF), 32);
        w.WriteBytes(si.Md5);
        return w.ToArray();
    }

    private static List<SeekPoint> ParseSeekTable(byte[] raw)
    {
        var points = new List<SeekPoint>();
        for (int i = 0; i < raw.Length; i += 18)
        {
            points.Add(new SeekPoint
            {
                SampleNumber = unchecked((long)ReadU64Be(raw, i)),
                Offset = unchecked((long)ReadU64Be(raw, i + 8)),
                FrameSamples = (raw[i + 16] << 8) | raw[i + 17],
            });
        }
        return points;
    }

    public static (string Vendor, List<KeyValuePair<string, string>> Comments) ParseVorbisComment(byte[] raw, long baseOffset = 0)
    {
        int pos = 0;
        string ReadString()
        {
            if (pos + 4 > raw.Length) throw new FlacException("truncated Vorbis comment length", baseOffset + pos);
            uint len = ReadU32Le(raw, pos); pos += 4;
            if (pos + len > raw.Length) throw new FlacException("Vorbis comment overruns block", baseOffset + pos);
            string s = Encoding.UTF8.GetString(raw, pos, (int)len);
            pos += (int)len;
            return s;
        }
        string vendor = ReadString();
        if (pos + 4 > raw.Length) throw new FlacException("truncated Vorbis comment count", baseOffset + pos);
        uint count = ReadU32Le(raw, pos); pos += 4;
        if (count > 100_000) throw new FlacException("unreasonable Vorbis comment count", baseOffset + pos);
        var comments = new List<KeyValuePair<string, string>>();
        for (uint i = 0; i < count; i++)
        {
            string entry = ReadString();
            int eq = entry.IndexOf('=');
            comments.Add(eq < 0
                ? new KeyValuePair<string, string>(entry, "")
                : new KeyValuePair<string, string>(entry[..eq], entry[(eq + 1)..]));
        }
        return (vendor, comments);
    }

    public static byte[] WriteVorbisComment(string vendor, IEnumerable<KeyValuePair<string, string>> comments)
    {
        using var ms = new MemoryStream();
        void WriteString(string s)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            WriteU32Le(ms, (uint)bytes.Length);
            ms.Write(bytes);
        }
        WriteString(vendor);
        var list = comments.ToList();
        WriteU32Le(ms, (uint)list.Count);
        foreach (var kv in list) WriteString($"{kv.Key}={kv.Value}");
        return ms.ToArray();
    }

    private static Picture ParsePicture(byte[] raw, long baseOffset)
    {
        int pos = 0;
        uint ReadU32()
        {
            if (pos + 4 > raw.Length) throw new FlacException("truncated PICTURE block", baseOffset + pos);
            uint v = ReadU32Be(raw, pos); pos += 4; return v;
        }
        string ReadText()
        {
            uint len = ReadU32();
            if (pos + len > raw.Length) throw new FlacException("PICTURE text overruns block", baseOffset + pos);
            string s = Encoding.UTF8.GetString(raw, pos, (int)len); pos += (int)len; return s;
        }
        uint type = ReadU32();
        string mime = ReadText();
        string desc = ReadText();
        uint w = ReadU32(), h = ReadU32(), depth = ReadU32(), indexed = ReadU32();
        uint dataLen = ReadU32();
        if (pos + dataLen > raw.Length) throw new FlacException("PICTURE data overruns block", baseOffset + pos);
        return new Picture
        {
            Type = type, MimeType = mime, Description = desc, Width = w, Height = h,
            ColorDepth = depth, IndexedColors = indexed, Data = raw.AsSpan(pos, (int)dataLen).ToArray(),
        };
    }

    private static CueSheet ParseCueSheet(byte[] raw, long baseOffset)
    {
        // 128 catalog + 8 lead-in + 1 flags + 258 reserved + 1 track count = 396 header bytes.
        if (raw.Length < 396) throw new FlacException("CUESHEET block too short", baseOffset);
        string catalog = Encoding.ASCII.GetString(raw, 0, 128).TrimEnd('\0');
        long leadIn = unchecked((long)ReadU64Be(raw, 128));
        bool isCd = (raw[136] & 0x80) != 0;
        int trackCount = raw[395];
        int pos = 396;
        var tracks = new List<CueSheetTrack>();
        for (int t = 0; t < trackCount; t++)
        {
            if (pos + 36 > raw.Length) throw new FlacException("truncated CUESHEET track", baseOffset + pos);
            long offset = unchecked((long)ReadU64Be(raw, pos));
            int number = raw[pos + 8];
            string isrc = Encoding.ASCII.GetString(raw, pos + 9, 12).TrimEnd('\0');
            byte flags = raw[pos + 21];
            int indexCount = raw[pos + 35];
            pos += 36;
            var indexes = new List<(long, int)>();
            for (int i = 0; i < indexCount; i++)
            {
                if (pos + 12 > raw.Length) throw new FlacException("truncated CUESHEET index", baseOffset + pos);
                indexes.Add((unchecked((long)ReadU64Be(raw, pos)), raw[pos + 8]));
                pos += 12;
            }
            tracks.Add(new CueSheetTrack
            {
                Offset = offset, Number = number, Isrc = isrc,
                IsAudio = (flags & 0x80) == 0, PreEmphasis = (flags & 0x40) != 0, Indexes = indexes,
            });
        }
        return new CueSheet { CatalogNumber = catalog, LeadInSamples = leadIn, IsCompactDisc = isCd, Tracks = tracks };
    }

    /// <summary>Serialize one metadata block with header.</summary>
    public static byte[] WriteBlock(MetadataBlockType type, byte[] payload, bool isLast)
    {
        if (payload.Length > 0xFFFFFF) throw new FlacException("metadata block exceeds 24-bit length");
        var outp = new byte[4 + payload.Length];
        outp[0] = (byte)((isLast ? 0x80 : 0) | (int)type);
        outp[1] = (byte)(payload.Length >> 16);
        outp[2] = (byte)(payload.Length >> 8);
        outp[3] = (byte)payload.Length;
        payload.CopyTo(outp, 4);
        return outp;
    }

    public static byte[] WriteSeekTable(IEnumerable<SeekPoint> points)
    {
        using var ms = new MemoryStream();
        foreach (var p in points)
        {
            WriteU64Be(ms, unchecked((ulong)p.SampleNumber));
            WriteU64Be(ms, unchecked((ulong)p.Offset));
            ms.WriteByte((byte)(p.FrameSamples >> 8));
            ms.WriteByte((byte)p.FrameSamples);
        }
        return ms.ToArray();
    }

    internal static uint ReadU32Be(byte[] d, int i) => ((uint)d[i] << 24) | ((uint)d[i + 1] << 16) | ((uint)d[i + 2] << 8) | d[i + 3];
    internal static uint ReadU32Le(byte[] d, int i) => d[i] | ((uint)d[i + 1] << 8) | ((uint)d[i + 2] << 16) | ((uint)d[i + 3] << 24);
    internal static ulong ReadU64Be(byte[] d, int i) => ((ulong)ReadU32Be(d, i) << 32) | ReadU32Be(d, i + 4);

    internal static void WriteU32Le(Stream s, uint v)
    {
        s.WriteByte((byte)v); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 24));
    }

    internal static void WriteU64Be(Stream s, ulong v)
    {
        for (int i = 7; i >= 0; i--) s.WriteByte((byte)(v >> (8 * i)));
    }
}
