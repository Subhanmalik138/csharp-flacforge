using FlacForge.Core;

namespace FlacForge.Tests;

public class CodecTests
{
    private static int[] Sine(int n, int channels, double freq = 440, int rate = 44100, int amplitude = 12000)
    {
        var s = new int[n * channels];
        for (int i = 0; i < n; i++)
            for (int ch = 0; ch < channels; ch++)
                s[i * channels + ch] = (int)(amplitude * Math.Sin(2 * Math.PI * (freq + 110 * ch) * i / rate));
        return s;
    }

    private static void AssertRoundTrip(int[] samples, int channels, int rate, int bps, EncodeOptions? options = null)
    {
        byte[] flac = Encoder.Encode(samples, channels, rate, bps, options);
        var decoded = FlacReader.Read(flac, decodeSamples: true, strict: true);
        Assert.Equal(samples, decoded.Samples);
        Assert.Equal(samples.Length / channels, decoded.TotalDecodedSamples);
        var (_, issues) = Audit.Check(flac);
        Assert.Empty(issues);
    }

    [Fact]
    public void CrcCheckValues()
    {
        // Standard check values for "123456789": CRC-8/SMBUS and CRC-16/BUYPASS.
        Assert.Equal(0xF4, Crc.Crc8("123456789"u8));
        Assert.Equal(0xFEE8, Crc.Crc16("123456789"u8));
    }

    [Fact] public void MonoSineRoundTrip() => AssertRoundTrip(Sine(44100, 1), 1, 44100, 16);
    [Fact] public void StereoSineRoundTrip() => AssertRoundTrip(Sine(44100, 2), 2, 44100, 16);
    [Fact] public void FourChannelRoundTrip() => AssertRoundTrip(Sine(10000, 4), 4, 48000, 16);
    [Fact] public void EightChannelRoundTrip() => AssertRoundTrip(Sine(5000, 8), 8, 48000, 16);

    [Fact]
    public void SilenceUsesConstantSubframes()
    {
        var samples = new int[8192 * 2];
        byte[] flac = Encoder.Encode(samples, 2, 44100, 16);
        var file = FlacReader.Read(flac, decodeSamples: true, strict: true);
        Assert.Equal(samples, file.Samples);
        Assert.All(file.Frames, f => Assert.All(f.Subframes, s => Assert.Equal("constant", s.Kind)));
        Assert.True(flac.Length < 500, $"silence should compress tiny, got {flac.Length} bytes");
    }

    [Fact]
    public void NoiseRoundTrip24Bit()
    {
        var rng = new Random(42);
        var samples = new int[20000 * 2];
        for (int i = 0; i < samples.Length; i++) samples[i] = rng.Next(-(1 << 23), 1 << 23);
        AssertRoundTrip(samples, 2, 96000, 24);
    }

    [Fact]
    public void EightBitRoundTrip()
    {
        var samples = Sine(8000, 1, amplitude: 100);
        AssertRoundTrip(samples, 1, 8000, 8);
    }

    [Fact]
    public void TwentyBitRoundTrip()
    {
        var samples = Sine(8000, 2, amplitude: 400_000);
        byte[] flac = Encoder.Encode(samples, 2, 44100, 20);
        var decoded = FlacReader.Read(flac, decodeSamples: true, strict: true);
        Assert.Equal(samples, decoded.Samples);
    }

    [Fact]
    public void ShortFileSmallerThanOneBlock()
    {
        AssertRoundTrip(Sine(100, 2), 2, 44100, 16);
        AssertRoundTrip(Sine(1, 1), 1, 44100, 16);
        AssertRoundTrip(Sine(17, 1), 1, 44100, 16);
    }

    [Fact]
    public void EmptyFileRoundTrip()
    {
        byte[] flac = Encoder.Encode(Array.Empty<int>(), 2, 44100, 16);
        var file = FlacReader.Read(flac, decodeSamples: true, strict: true);
        Assert.Empty(file.Frames);
        Assert.Empty(file.Samples!);
    }

    [Fact]
    public void WastedBitsDetected()
    {
        // Samples are all multiples of 16 -> at least 4 wasted bits.
        var samples = Sine(4096, 1).Select(s => s & ~15).ToArray();
        byte[] flac = Encoder.Encode(samples, 1, 44100, 16);
        var file = FlacReader.Read(flac, decodeSamples: true, strict: true);
        Assert.Equal(samples, file.Samples);
        Assert.True(file.Frames[0].Subframes[0].WastedBits >= 4);
    }

    [Fact]
    public void CorrelatedStereoPicksSideMode()
    {
        int n = 44100;
        var samples = new int[n * 2];
        for (int i = 0; i < n; i++)
        {
            int v = (int)(12000 * Math.Sin(2 * Math.PI * 440 * i / 44100.0));
            samples[2 * i] = v;
            samples[2 * i + 1] = v + (i % 7) - 3; // near-identical right channel
        }
        byte[] flac = Encoder.Encode(samples, 2, 44100, 16);
        var file = FlacReader.Read(flac, decodeSamples: true, strict: true);
        Assert.Equal(samples, file.Samples);
        Assert.Contains(file.Frames, f => f.ChannelMode != ChannelMode.Independent);
    }

    [Fact]
    public void TagsSeekTableAndPaddingSurvive()
    {
        var options = new EncodeOptions
        {
            SeekEveryFrames = 2,
            PaddingBytes = 128,
            Tags = new() { new("TITLE", "Test Tone"), new("ARTIST", "FlacForge"), new("TITLE", "Second Title") },
        };
        byte[] flac = Encoder.Encode(Sine(44100, 2), 2, 44100, 16, options);
        var file = FlacReader.Read(flac, strict: true);
        Assert.Equal(3, file.Tags.Count());
        Assert.Contains(file.Tags, t => t.Key == "ARTIST" && t.Value == "FlacForge");
        var seek = file.Blocks.Single(b => b.SeekPoints != null).SeekPoints!;
        Assert.True(seek.Count >= 3);
        Assert.Equal(0, seek[0].SampleNumber);
        Assert.Equal(0, seek[0].Offset);
        Assert.Contains(file.Blocks, b => b.Type == MetadataBlockType.Padding && b.Length == 128);
        Assert.Empty(Audit.Check(flac).Issues);
    }

    [Fact]
    public void SmallBlockSizeRoundTrip()
    {
        AssertRoundTrip(Sine(10000, 2), 2, 44100, 16, new EncodeOptions { BlockSize = 256 });
        AssertRoundTrip(Sine(10000, 2), 2, 44100, 16, new EncodeOptions { BlockSize = 192 });
        AssertRoundTrip(Sine(10000, 2), 2, 44100, 16, new EncodeOptions { BlockSize = 1000 });
    }

    [Fact]
    public void EncoderRejectsBadInput()
    {
        Assert.Throws<FlacException>(() => Encoder.Encode(new[] { 40000 }, 1, 44100, 16));
        Assert.Throws<FlacException>(() => Encoder.Encode(new int[10], 9, 44100, 16));
        Assert.Throws<FlacException>(() => Encoder.Encode(new int[10], 2, 44100, 12));
        Assert.Throws<FlacException>(() => Encoder.Encode(new int[9], 2, 44100, 16));
    }

    [Fact]
    public void CompressionBeatsRawOnSine()
    {
        var samples = Sine(44100, 2);
        byte[] flac = Encoder.Encode(samples, 2, 44100, 16);
        Assert.True(flac.Length < samples.Length * 2 / 2, $"expected <50% of PCM, got {flac.Length}");
    }
}
