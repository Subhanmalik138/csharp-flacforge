namespace FlacForge.Core;

/// <summary>Minimal RIFF/WAVE PCM interchange: reads 8/16/24-bit integer PCM
/// (including WAVE_FORMAT_EXTENSIBLE wrapping PCM) and writes 8/16/24-bit PCM.
/// 8-bit WAV samples are unsigned; conversion to/from FLAC's signed samples
/// happens here.</summary>
public static class Wav
{
    public sealed record WavData(int[] Samples, int Channels, int SampleRate, int BitsPerSample);

    public static WavData Read(byte[] data)
    {
        if (data.Length < 44 || !data.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !data.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new FlacException("not a RIFF/WAVE file", 0);

        int channels = 0, sampleRate = 0, bps = 0, audioFormat = 0;
        byte[]? pcm = null;
        long pos = 12;
        while (pos + 8 <= data.Length)
        {
            string id = System.Text.Encoding.ASCII.GetString(data, (int)pos, 4);
            uint size = Metadata.ReadU32Le(data, (int)pos + 4);
            long body = pos + 8;
            if (body + size > data.Length) throw new FlacException($"WAV chunk '{id}' overruns file", pos);
            switch (id)
            {
                case "fmt ":
                    if (size < 16) throw new FlacException("WAV fmt chunk too short", pos);
                    audioFormat = data[body] | (data[body + 1] << 8);
                    channels = data[body + 2] | (data[body + 3] << 8);
                    sampleRate = (int)Metadata.ReadU32Le(data, (int)body + 4);
                    bps = data[body + 14] | (data[body + 15] << 8);
                    if (audioFormat == 0xFFFE && size >= 40)
                        audioFormat = data[body + 24] | (data[body + 25] << 8); // SubFormat GUID starts with format tag
                    break;
                case "data":
                    pcm = data.AsSpan((int)body, (int)size).ToArray();
                    break;
            }
            pos = body + size + (size % 2);
        }

        if (channels == 0) throw new FlacException("WAV file has no fmt chunk");
        if (pcm == null) throw new FlacException("WAV file has no data chunk");
        if (audioFormat != 1) throw new FlacException($"unsupported WAV audio format {audioFormat} (only integer PCM)");
        if (bps is not (8 or 16 or 24)) throw new FlacException($"unsupported WAV bits-per-sample {bps} (only 8/16/24)");

        int bytesPer = bps / 8;
        int count = pcm.Length / bytesPer;
        var samples = new int[count];
        for (int i = 0; i < count; i++)
        {
            samples[i] = bps switch
            {
                8 => pcm[i] - 128,
                16 => (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8)),
                _ => (pcm[3 * i] | (pcm[3 * i + 1] << 8) | (pcm[3 * i + 2] << 16)) << 8 >> 8,
            };
        }
        return new WavData(samples, channels, sampleRate, bps);
    }

    public static byte[] Write(int[] interleaved, int channels, int sampleRate, int bitsPerSample)
    {
        if (bitsPerSample is not (8 or 16 or 24)) throw new FlacException($"WAV writer supports 8/16/24 bps, got {bitsPerSample}");
        int bytesPer = bitsPerSample / 8;
        int dataBytes = interleaved.Length * bytesPer;
        int blockAlign = channels * bytesPer;

        using var ms = new MemoryStream();
        void Tag(string s) => ms.Write(System.Text.Encoding.ASCII.GetBytes(s));
        void U32(uint v) => Metadata.WriteU32Le(ms, v);
        void U16(int v) { ms.WriteByte((byte)v); ms.WriteByte((byte)(v >> 8)); }

        Tag("RIFF"); U32((uint)(36 + dataBytes)); Tag("WAVE");
        Tag("fmt "); U32(16); U16(1); U16(channels); U32((uint)sampleRate);
        U32((uint)(sampleRate * blockAlign)); U16(blockAlign); U16(bitsPerSample);
        Tag("data"); U32((uint)dataBytes);
        foreach (int s in interleaved)
        {
            if (bitsPerSample == 8) ms.WriteByte((byte)(s + 128));
            else for (int b = 0; b < bytesPer; b++) ms.WriteByte((byte)(s >> (8 * b)));
        }
        if (dataBytes % 2 == 1) ms.WriteByte(0);
        return ms.ToArray();
    }
}
