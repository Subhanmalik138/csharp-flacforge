namespace FlacForge.Core;

/// <summary>Whole-file reader: metadata blocks plus every frame in order.</summary>
public static class FlacReader
{
    /// <param name="decodeSamples">Also return interleaved PCM samples.</param>
    /// <param name="strict">Throw on the first frame problem instead of
    /// recording it in ParseWarnings and stopping at that frame.</param>
    public static FlacFile Read(byte[] data, bool decodeSamples = false, bool strict = false)
    {
        var (blocks, firstFrame) = Metadata.Parse(data);
        var file = new FlacFile { Data = data, Blocks = blocks, FirstFrameOffset = firstFrame };
        StreamInfo si = file.StreamInfo;

        long pos = firstFrame;
        long firstSample = 0;
        List<int>? interleaved = decodeSamples ? new List<int>() : null;

        while (pos < data.Length)
        {
            if (!FrameDecoder.HasSync(data, pos))
            {
                string msg = $"{data.Length - pos} trailing byte(s) after last frame at byte {pos} (no frame sync)";
                if (strict) throw new FlacException(msg, pos);
                file.ParseWarnings.Add(msg);
                break;
            }
            FrameInfo info;
            int[][] channels;
            try
            {
                (info, channels) = FrameDecoder.DecodeFrame(data, pos, si);
            }
            catch (FlacException e)
            {
                if (strict) throw;
                file.ParseWarnings.Add($"frame at byte {pos} could not be decoded: {e.Message}");
                break;
            }
            info = WithFirstSample(info, firstSample);
            file.Frames.Add(info);
            if (interleaved != null)
            {
                for (int i = 0; i < info.BlockSize; i++)
                    for (int ch = 0; ch < info.Channels; ch++)
                        interleaved.Add(channels[ch][i]);
            }
            firstSample += info.BlockSize;
            pos += info.Length;
        }

        file.Samples = interleaved?.ToArray();
        return file;
    }

    private static FrameInfo WithFirstSample(FrameInfo f, long firstSample) => new()
    {
        Offset = f.Offset, Length = f.Length, BlockSize = f.BlockSize, SampleRate = f.SampleRate,
        Channels = f.Channels, BitsPerSample = f.BitsPerSample, ChannelMode = f.ChannelMode,
        VariableBlockSize = f.VariableBlockSize, CodedNumber = f.CodedNumber, FirstSample = firstSample,
        Subframes = f.Subframes, Crc8Ok = f.Crc8Ok, Crc16Ok = f.Crc16Ok,
    };
}
