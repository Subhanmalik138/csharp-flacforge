using System.Text;
using FlacForge.Core;
using Encoder = FlacForge.Core.Encoder;

namespace FlacForge.Tests;

public class DecoderTests
{
    /// <summary>Wrap raw frame bytes in a minimal FLAC stream (STREAMINFO only).</summary>
    private static byte[] WrapInStream(byte[] frames, int channels = 1, int bps = 16, int rate = 44100, long total = 0)
    {
        var si = new StreamInfo
        {
            MinBlockSize = 16, MaxBlockSize = 65535, SampleRate = rate, Channels = channels,
            BitsPerSample = bps, TotalSamples = total, Md5 = new byte[16],
        };
        using var ms = new MemoryStream();
        ms.Write(Metadata.Magic);
        ms.Write(Metadata.WriteBlock(MetadataBlockType.StreamInfo, Metadata.WriteStreamInfo(si), true));
        ms.Write(frames);
        return ms.ToArray();
    }

    /// <summary>Build a mono frame header; caller writes subframe bits, then call FinishFrame.</summary>
    private static BitWriter StartMonoFrame(int blockSize)
    {
        var w = new BitWriter();
        w.WriteBits(0x3FFE, 14);
        w.WriteBits(0, 1);
        w.WriteBits(0, 1);
        w.WriteBits(7, 4);              // block size from 16-bit extra
        w.WriteBits(9, 4);              // 44100 Hz
        w.WriteBits(0, 4);              // mono
        w.WriteBits(4, 3);              // 16 bps
        w.WriteBits(0, 1);
        w.WriteBits(0, 8);              // frame number 0
        w.WriteBits((ulong)(blockSize - 1), 16);
        w.WriteBits(Crc.Crc8(w.ToArray()), 8);
        return w;
    }

    private static byte[] FinishFrame(BitWriter w)
    {
        w.AlignToByte();
        byte[] body = w.ToArray();
        ushort crc = Crc.Crc16(body);
        return body.Concat(new[] { (byte)(crc >> 8), (byte)crc }).ToArray();
    }

    [Fact]
    public void DecodesHandBuiltLpcSubframe()
    {
        // LPC order 2, precision 12, shift 0, coefficients [2, -1]:
        // prediction = 2*x[n-1] - x[n-2], so a linear ramp has zero residual.
        int n = 64;
        var w = StartMonoFrame(n);
        w.WriteBits(0, 1);
        w.WriteBits(0x20 | 1, 6);       // LPC, order 2
        w.WriteBits(0, 1);              // no wasted bits
        w.WriteSigned(100, 16);
        w.WriteSigned(110, 16);
        w.WriteBits(11, 4);             // precision 12
        w.WriteSigned(0, 5);            // shift
        w.WriteSigned(2, 12);
        w.WriteSigned(-1, 12);
        // Residual: Rice method 0, partition order 0, param 0 -> all zeros.
        w.WriteBits(0, 2);
        w.WriteBits(0, 4);
        w.WriteBits(0, 4);
        for (int i = 0; i < n - 2; i++) w.WriteUnary(0);

        var file = FlacReader.Read(WrapInStream(FinishFrame(w), total: n), decodeSamples: true, strict: true);
        Assert.Equal(Enumerable.Range(0, n).Select(i => 100 + 10 * i).ToArray(), file.Samples);
        Assert.Equal("lpc", file.Frames[0].Subframes[0].Kind);
        Assert.Equal(2, file.Frames[0].Subframes[0].Order);
    }

    [Fact]
    public void DecodesEscapePartition()
    {
        // Fixed order 0 with an escape (raw) residual partition.
        int[] samples = { 5, -7, 1000, -1000, 0, 42, -42, 7, 8, 9, 10, 11, 12, 13, 14, 15 };
        var w = StartMonoFrame(samples.Length);
        w.WriteBits(0, 1);
        w.WriteBits(0x08, 6);           // fixed order 0
        w.WriteBits(0, 1);
        w.WriteBits(0, 2);              // Rice method 0
        w.WriteBits(0, 4);              // partition order 0
        w.WriteBits(15, 4);             // escape
        w.WriteBits(11, 5);             // 11 raw bits per sample
        foreach (int s in samples) w.WriteSigned(s, 11);

        var file = FlacReader.Read(WrapInStream(FinishFrame(w), total: samples.Length), decodeSamples: true, strict: true);
        Assert.Equal(samples, file.Samples);
    }

    [Fact]
    public void RejectsBadMagicAndTruncation()
    {
        Assert.Throws<FlacException>(() => FlacReader.Read("NOPE...."u8.ToArray()));
        byte[] good = Encoder.Encode(new int[4096], 1, 44100, 16);
        Assert.Throws<FlacException>(() => FlacReader.Read(good[..20]));
        var truncated = FlacReader.Read(good[..^10]);
        Assert.NotEmpty(truncated.ParseWarnings);
    }

    [Fact]
    public void AuditCatchesCorruptedFrameByte()
    {
        var samples = Enumerable.Range(0, 8192).Select(i => (int)(10000 * Math.Sin(i * 0.1))).ToArray();
        byte[] flac = Encoder.Encode(samples, 1, 44100, 16);
        var clean = FlacReader.Read(flac);
        int victim = (int)clean.Frames[0].Offset + clean.Frames[0].Length / 2;
        flac[victim] ^= 0xFF;
        var (_, issues) = Audit.Check(flac);
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error);
    }

    [Fact]
    public void AuditCatchesTrailingGarbageAndBadMd5()
    {
        byte[] flac = Encoder.Encode(new int[4096], 1, 44100, 16);
        var (_, trailing) = Audit.Check(flac.Concat(new byte[] { 1, 2, 3 }).ToArray());
        Assert.Contains(trailing, i => i.Code == "FRAME-PARSE");

        byte[] badMd5 = Encoder.Encode(new int[4096], 1, 44100, 16);
        badMd5[4 + 4 + 18] ^= 0xFF; // inside STREAMINFO MD5 field
        var (_, md5Issues) = Audit.Check(badMd5);
        Assert.Contains(md5Issues, i => i.Code == "MD5-MISMATCH");
    }

    [Fact]
    public void AuditCatchesDuplicateVorbisBlock()
    {
        byte[] flac = Encoder.Encode(new int[4096], 1, 44100, 16,
            new EncodeOptions { Tags = new() { new("TITLE", "x") } });
        var parsed = FlacReader.Read(flac);
        var vorbis = parsed.Blocks.Single(b => b.Comments != null);
        // Rebuild: metadata with the vorbis block twice, then the same frames.
        using var ms = new MemoryStream();
        ms.Write(Metadata.Magic);
        ms.Write(Metadata.WriteBlock(MetadataBlockType.StreamInfo, parsed.Blocks[0].Raw, false));
        ms.Write(Metadata.WriteBlock(MetadataBlockType.VorbisComment, vorbis.Raw, false));
        ms.Write(Metadata.WriteBlock(MetadataBlockType.VorbisComment, vorbis.Raw, true));
        ms.Write(flac.AsSpan((int)parsed.FirstFrameOffset));
        var (_, issues) = Audit.Check(ms.ToArray());
        Assert.Contains(issues, i => i.Code == "META-DUP");
    }

    [Fact]
    public void ParsesPictureAndCueSheetBlocks()
    {
        // Hand-build a PICTURE block.
        using var pic = new MemoryStream();
        void U32(Stream s, uint v) { s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
        U32(pic, 3);
        byte[] mime = "image/jpeg"u8.ToArray(); U32(pic, (uint)mime.Length); pic.Write(mime);
        byte[] desc = "cover"u8.ToArray(); U32(pic, (uint)desc.Length); pic.Write(desc);
        U32(pic, 500); U32(pic, 500); U32(pic, 24); U32(pic, 0);
        U32(pic, 4); pic.Write(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });

        // Hand-build a CUESHEET with one track, one index.
        var cue = new byte[396 + 36 + 12];
        Encoding.ASCII.GetBytes("1234567890123").CopyTo(cue, 0);
        cue[136] = 0x80;                // compact disc
        cue[395] = 1;                   // one track
        cue[396 + 8] = 1;               // track number 1
        Encoding.ASCII.GetBytes("USRC10000001").CopyTo(cue, 396 + 9);
        cue[396 + 35] = 1;              // one index point
        cue[396 + 36 + 8] = 1;          // index number 1

        byte[] frames = Encoder.Encode(new int[4096], 1, 44100, 16);
        var parsed = FlacReader.Read(frames);
        using var ms = new MemoryStream();
        ms.Write(Metadata.Magic);
        ms.Write(Metadata.WriteBlock(MetadataBlockType.StreamInfo, parsed.Blocks[0].Raw, false));
        ms.Write(Metadata.WriteBlock(MetadataBlockType.Picture, pic.ToArray(), false));
        ms.Write(Metadata.WriteBlock(MetadataBlockType.CueSheet, cue, true));
        ms.Write(frames.AsSpan((int)parsed.FirstFrameOffset));

        var file = FlacReader.Read(ms.ToArray(), strict: true);
        var picture = file.Blocks.Single(b => b.Picture != null).Picture!;
        Assert.Equal("image/jpeg", picture.MimeType);
        Assert.Equal(500u, picture.Width);
        var sheet = file.Blocks.Single(b => b.CueSheet != null).CueSheet!;
        Assert.True(sheet.IsCompactDisc);
        Assert.Equal("USRC10000001", sheet.Tracks[0].Isrc);
        Assert.Single(sheet.Tracks[0].Indexes);
    }

    [Fact]
    public void WavRoundTrips()
    {
        foreach (int bps in new[] { 8, 16, 24 })
        {
            int amp = (1 << (bps - 2));
            var samples = Enumerable.Range(0, 2000).Select(i => (int)(amp * Math.Sin(i * 0.05))).ToArray();
            byte[] wav = Wav.Write(samples, 2, 48000, bps);
            var back = Wav.Read(wav);
            Assert.Equal(samples, back.Samples);
            Assert.Equal(2, back.Channels);
            Assert.Equal(48000, back.SampleRate);
            Assert.Equal(bps, back.BitsPerSample);
        }
        Assert.Throws<FlacException>(() => Wav.Read("not a wav file at all........"u8.ToArray()));
    }

    [Fact]
    public void StreamInfoRoundTrip()
    {
        var si = new StreamInfo
        {
            MinBlockSize = 4096, MaxBlockSize = 4096, MinFrameSize = 100, MaxFrameSize = 200,
            SampleRate = 96000, Channels = 2, BitsPerSample = 24, TotalSamples = 12345678901L,
            Md5 = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray(),
        };
        var back = Metadata.ParseStreamInfo(Metadata.WriteStreamInfo(si));
        Assert.Equal(si.SampleRate, back.SampleRate);
        Assert.Equal(si.Channels, back.Channels);
        Assert.Equal(si.BitsPerSample, back.BitsPerSample);
        Assert.Equal(si.TotalSamples, back.TotalSamples);
        Assert.Equal(si.Md5, back.Md5);
    }
}
