namespace FlacForge.Core;

public enum MetadataBlockType
{
    StreamInfo = 0,
    Padding = 1,
    Application = 2,
    SeekTable = 3,
    VorbisComment = 4,
    CueSheet = 5,
    Picture = 6,
    Invalid = 127,
}

public sealed class StreamInfo
{
    public int MinBlockSize { get; init; }
    public int MaxBlockSize { get; init; }
    public int MinFrameSize { get; init; }   // 0 = unknown
    public int MaxFrameSize { get; init; }   // 0 = unknown
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int BitsPerSample { get; init; }
    public long TotalSamples { get; init; }  // 0 = unknown, per interchannel sample
    public byte[] Md5 { get; init; } = new byte[16];

    public bool Md5Known => Md5.Any(b => b != 0);
    public double? DurationSeconds => SampleRate > 0 && TotalSamples > 0 ? (double)TotalSamples / SampleRate : null;
}

public sealed class SeekPoint
{
    public long SampleNumber { get; init; }
    public long Offset { get; init; }        // from first frame byte
    public int FrameSamples { get; init; }
    public bool IsPlaceholder => SampleNumber == -1; // 0xFFFF... stored as signed -1
}

public sealed class Picture
{
    public uint Type { get; init; }
    public string MimeType { get; init; } = "";
    public string Description { get; init; } = "";
    public uint Width { get; init; }
    public uint Height { get; init; }
    public uint ColorDepth { get; init; }
    public uint IndexedColors { get; init; }
    public byte[] Data { get; init; } = Array.Empty<byte>();
}

public sealed class CueSheetTrack
{
    public long Offset { get; init; }
    public int Number { get; init; }
    public string Isrc { get; init; } = "";
    public bool IsAudio { get; init; }
    public bool PreEmphasis { get; init; }
    public List<(long Offset, int Number)> Indexes { get; init; } = new();
}

public sealed class CueSheet
{
    public string CatalogNumber { get; init; } = "";
    public long LeadInSamples { get; init; }
    public bool IsCompactDisc { get; init; }
    public List<CueSheetTrack> Tracks { get; init; } = new();
}

public sealed class MetadataBlock
{
    public MetadataBlockType Type { get; init; }
    public int RawType { get; init; }
    public bool IsLast { get; init; }
    public long Offset { get; init; }        // header offset in file
    public int Length { get; init; }         // payload length
    public byte[] Raw { get; init; } = Array.Empty<byte>();

    // Decoded payloads; exactly one is set for known types.
    public StreamInfo? StreamInfo { get; init; }
    public string? ApplicationId { get; init; }
    public List<SeekPoint>? SeekPoints { get; init; }
    public string? Vendor { get; init; }
    public List<KeyValuePair<string, string>>? Comments { get; init; }
    public CueSheet? CueSheet { get; init; }
    public Picture? Picture { get; init; }
}

public enum ChannelMode
{
    Independent,
    LeftSide,
    RightSide,
    MidSide,
}

public sealed class SubframeInfo
{
    public string Kind { get; init; } = "";  // constant | verbatim | fixed | lpc
    public int Order { get; init; }
    public int WastedBits { get; init; }
    public int BitsPerSample { get; init; }  // effective, before wasted-bits shift
    public int? RicePartitionOrder { get; init; }
}

public sealed class FrameInfo
{
    public long Offset { get; init; }
    public int Length { get; init; }             // bytes including CRC-16
    public int BlockSize { get; init; }          // interchannel samples
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int BitsPerSample { get; init; }
    public ChannelMode ChannelMode { get; init; }
    public bool VariableBlockSize { get; init; }
    public long CodedNumber { get; init; }       // frame number, or sample number if variable
    public long FirstSample { get; init; }       // cumulative, filled by reader
    public List<SubframeInfo> Subframes { get; init; } = new();
    public bool Crc8Ok { get; init; }
    public bool Crc16Ok { get; init; }
}

public sealed class FlacFile
{
    public required byte[] Data { get; init; }
    public required List<MetadataBlock> Blocks { get; init; }
    public required long FirstFrameOffset { get; init; }
    public List<FrameInfo> Frames { get; init; } = new();
    /// <summary>Interleaved decoded samples when decoding was requested; null otherwise.</summary>
    public int[]? Samples { get; set; }
    /// <summary>Non-fatal problems noticed while parsing frames (bad CRCs, trailing bytes...).</summary>
    public List<string> ParseWarnings { get; init; } = new();

    public StreamInfo StreamInfo => Blocks[0].StreamInfo!;
    public IEnumerable<KeyValuePair<string, string>> Tags =>
        Blocks.Where(b => b.Comments != null).SelectMany(b => b.Comments!);
    public long TotalDecodedSamples => Frames.Sum(f => (long)f.BlockSize);
}
