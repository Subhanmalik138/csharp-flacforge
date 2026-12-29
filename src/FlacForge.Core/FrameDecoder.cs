namespace FlacForge.Core;

/// <summary>
/// Frame decoding: header (with CRC-8), one subframe per channel
/// (constant / verbatim / fixed / LPC predictors, wasted bits, partitioned
/// Rice residuals with escape partitions), interchannel decorrelation and
/// the trailing CRC-16. Strict: reserved codes and malformed values throw
/// FlacException with the byte offset; CRC mismatches are reported on the
/// FrameInfo instead of throwing, so `check` can audit a damaged file.
/// </summary>
public static class FrameDecoder
{
    private static readonly int[] SampleRates = { 0, 88200, 176400, 192000, 8000, 16000, 22050, 24000, 32000, 44100, 48000, 96000 };
    private static readonly int[] SampleSizes = { 0, 8, 12, 0, 16, 20, 24, 0 };

    public static bool HasSync(byte[] data, long offset)
        => offset + 1 < data.Length && data[offset] == 0xFF && (data[offset + 1] & 0xFE) == 0xF8;

    /// <summary>Decode one frame starting at <paramref name="offset"/>.
    /// Returns frame info and per-channel samples (already decorrelated).</summary>
    public static (FrameInfo Info, int[][] Channels) DecodeFrame(byte[] data, long offset, StreamInfo si)
    {
        var r = new BitReader(data, offset);
        long headerStart = offset;

        uint sync = r.ReadBits(14);
        if (sync != 0x3FFE) throw new FlacException($"frame sync not found (got 0x{sync:X4})", offset);
        uint reserved = r.ReadBits(1);
        if (reserved != 0) throw new FlacException("reserved frame-header bit is set", offset);
        bool variableBlockSize = r.ReadBits(1) == 1;

        int blockSizeCode = (int)r.ReadBits(4);
        int sampleRateCode = (int)r.ReadBits(4);
        int channelAssign = (int)r.ReadBits(4);
        int sampleSizeCode = (int)r.ReadBits(3);
        if (r.ReadBits(1) != 0) throw new FlacException("reserved frame-header bit is set", offset);

        long codedNumber = ReadUtf8Number(r, offset);

        int blockSize = blockSizeCode switch
        {
            0 => si.MaxBlockSize, // reserved in spec; fall back to STREAMINFO
            1 => 192,
            >= 2 and <= 5 => 576 << (blockSizeCode - 2),
            6 => (int)r.ReadBits(8) + 1,
            7 => (int)r.ReadBits(16) + 1,
            _ => 256 << (blockSizeCode - 8),
        };
        if (blockSize <= 0 || blockSize > 65535) throw new FlacException($"invalid block size {blockSize}", offset);

        int sampleRate = sampleRateCode switch
        {
            <= 11 => SampleRates[sampleRateCode] == 0 ? si.SampleRate : SampleRates[sampleRateCode],
            12 => (int)r.ReadBits(8) * 1000,
            13 => (int)r.ReadBits(16),
            14 => (int)r.ReadBits(16) * 10,
            _ => throw new FlacException("invalid sample-rate code 15", offset),
        };

        ChannelMode mode;
        int channels;
        switch (channelAssign)
        {
            case <= 7: mode = ChannelMode.Independent; channels = channelAssign + 1; break;
            case 8: mode = ChannelMode.LeftSide; channels = 2; break;
            case 9: mode = ChannelMode.RightSide; channels = 2; break;
            case 10: mode = ChannelMode.MidSide; channels = 2; break;
            default: throw new FlacException($"reserved channel assignment {channelAssign}", offset);
        }

        int bps = SampleSizes[sampleSizeCode];
        if (sampleSizeCode is 3 or 7) throw new FlacException($"reserved sample-size code {sampleSizeCode}", offset);
        if (bps == 0) bps = si.BitsPerSample;
        if (bps < 4 || bps > 32) throw new FlacException($"invalid bits-per-sample {bps}", offset);

        long crcPos = r.BytePosition;
        byte storedCrc8 = (byte)r.ReadBits(8);
        bool crc8Ok = Crc.Crc8(data.AsSpan((int)headerStart, (int)(crcPos - headerStart))) == storedCrc8;

        var subframes = new List<SubframeInfo>();
        var channelData = new int[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            int chBps = bps + (IsSideChannel(mode, ch) ? 1 : 0);
            if (chBps > 32) throw new FlacException("side channel exceeds 32 bits", offset);
            channelData[ch] = DecodeSubframe(r, blockSize, chBps, offset, out SubframeInfo info);
            subframes.Add(info);
        }

        r.AlignToByte();
        long crc16Pos = r.BytePosition;
        if (crc16Pos + 2 > data.Length) throw new FlacException("truncated frame CRC-16", crc16Pos);
        ushort storedCrc16 = (ushort)((data[crc16Pos] << 8) | data[crc16Pos + 1]);
        bool crc16Ok = Crc.Crc16(data.AsSpan((int)offset, (int)(crc16Pos - offset))) == storedCrc16;

        Decorrelate(mode, channelData);

        var frame = new FrameInfo
        {
            Offset = offset,
            Length = (int)(crc16Pos + 2 - offset),
            BlockSize = blockSize,
            SampleRate = sampleRate,
            Channels = channels,
            BitsPerSample = bps,
            ChannelMode = mode,
            VariableBlockSize = variableBlockSize,
            CodedNumber = codedNumber,
            Subframes = subframes,
            Crc8Ok = crc8Ok,
            Crc16Ok = crc16Ok,
        };
        return (frame, channelData);
    }

    internal static bool IsSideChannel(ChannelMode mode, int ch) => mode switch
    {
        ChannelMode.LeftSide => ch == 1,
        ChannelMode.RightSide => ch == 0,
        ChannelMode.MidSide => ch == 1,
        _ => false,
    };

    private static void Decorrelate(ChannelMode mode, int[][] ch)
    {
        if (mode == ChannelMode.Independent) return;
        int n = ch[0].Length;
        for (int i = 0; i < n; i++)
        {
            long a = ch[0][i], b = ch[1][i];
            long left, right;
            switch (mode)
            {
                case ChannelMode.LeftSide: left = a; right = a - b; break;
                case ChannelMode.RightSide: right = b; left = a + b; break;
                default: // MidSide: a=mid, b=side; sum = (mid<<1) | (side&1)
                    long sum = (a << 1) | (b & 1);
                    left = (sum + b) / 2;
                    right = (sum - b) / 2;
                    break;
            }
            ch[0][i] = checked((int)left);
            ch[1][i] = checked((int)right);
        }
    }

    /// <summary>FLAC's extended UTF-8 coded number (up to 36 bits in 7 bytes).</summary>
    internal static long ReadUtf8Number(BitReader r, long frameOffset)
    {
        uint first = r.ReadBits(8);
        if (first < 0x80) return first;
        int extra;
        long value;
        if ((first & 0xE0) == 0xC0) { extra = 1; value = first & 0x1F; }
        else if ((first & 0xF0) == 0xE0) { extra = 2; value = first & 0x0F; }
        else if ((first & 0xF8) == 0xF0) { extra = 3; value = first & 0x07; }
        else if ((first & 0xFC) == 0xF8) { extra = 4; value = first & 0x03; }
        else if ((first & 0xFE) == 0xFC) { extra = 5; value = first & 0x01; }
        else if (first == 0xFE) { extra = 6; value = 0; }
        else throw new FlacException($"invalid coded-number leading byte 0x{first:X2}", frameOffset);

        for (int i = 0; i < extra; i++)
        {
            uint cont = r.ReadBits(8);
            if ((cont & 0xC0) != 0x80) throw new FlacException("invalid coded-number continuation byte", frameOffset);
            value = (value << 6) | (cont & 0x3F);
        }
        return value;
    }

    internal static byte[] WriteUtf8Number(long value)
    {
        if (value < 0) throw new FlacException("coded number cannot be negative");
        if (value < 0x80) return new[] { (byte)value };
        int extra = value < 0x800 ? 1 : value < 0x10000 ? 2 : value < 0x200000 ? 3
            : value < 0x4000000 ? 4 : value < 0x80000000L ? 5 : 6;
        var outp = new byte[extra + 1];
        outp[0] = extra switch
        {
            1 => (byte)(0xC0 | (value >> 6)),
            2 => (byte)(0xE0 | (value >> 12)),
            3 => (byte)(0xF0 | (value >> 18)),
            4 => (byte)(0xF8 | (value >> 24)),
            5 => (byte)(0xFC | (value >> 30)),
            _ => (byte)0xFE,
        };
        for (int i = extra; i >= 1; i--)
        {
            outp[i] = (byte)(0x80 | (value & 0x3F));
            value >>= 6;
        }
        return outp;
    }

    private static int[] DecodeSubframe(BitReader r, int blockSize, int bps, long frameOffset, out SubframeInfo info)
    {
        if (r.ReadBits(1) != 0) throw new FlacException("subframe padding bit is set", frameOffset);
        int type = (int)r.ReadBits(6);
        int wasted = 0;
        if (r.ReadBits(1) == 1) wasted = r.ReadUnary(32) + 1;
        int effBps = bps - wasted;
        if (effBps < 1) throw new FlacException($"wasted-bits count {wasted} leaves no sample bits", frameOffset);

        var samples = new long[blockSize];
        string kind;
        int order = 0;
        int? riceOrder = null;

        if (type == 0)
        {
            kind = "constant";
            long v = r.ReadSigned(effBps);
            Array.Fill(samples, v);
        }
        else if (type == 1)
        {
            kind = "verbatim";
            for (int i = 0; i < blockSize; i++) samples[i] = r.ReadSigned(effBps);
        }
        else if ((type & 0x38) == 0x08) // 001xxx fixed
        {
            kind = "fixed";
            order = type & 0x07;
            if (order > 4) throw new FlacException($"reserved fixed-predictor order {order}", frameOffset);
            if (order > blockSize) throw new FlacException("fixed order exceeds block size", frameOffset);
            for (int i = 0; i < order; i++) samples[i] = r.ReadSigned(effBps);
            long[] residual = ReadResidual(r, blockSize, order, frameOffset, out riceOrder);
            for (int i = order; i < blockSize; i++)
                samples[i] = residual[i - order] + FixedPredict(samples, i, order);
        }
        else if ((type & 0x20) != 0) // 1xxxxx LPC
        {
            kind = "lpc";
            order = (type & 0x1F) + 1;
            if (order > blockSize) throw new FlacException("LPC order exceeds block size", frameOffset);
            for (int i = 0; i < order; i++) samples[i] = r.ReadSigned(effBps);
            int precision = (int)r.ReadBits(4) + 1;
            if (precision == 16) throw new FlacException("invalid LPC coefficient precision", frameOffset);
            int shift = r.ReadSigned(5);
            var coeff = new long[order];
            for (int i = 0; i < order; i++) coeff[i] = r.ReadSigned(precision);
            long[] residual = ReadResidual(r, blockSize, order, frameOffset, out riceOrder);
            for (int i = order; i < blockSize; i++)
            {
                long pred = 0;
                for (int k = 0; k < order; k++) pred += coeff[k] * samples[i - 1 - k];
                samples[i] = residual[i - order] + (pred >> shift);
            }
        }
        else
        {
            throw new FlacException($"reserved subframe type 0b{Convert.ToString(type, 2).PadLeft(6, '0')}", frameOffset);
        }

        info = new SubframeInfo { Kind = kind, Order = order, WastedBits = wasted, BitsPerSample = bps, RicePartitionOrder = riceOrder };
        var outp = new int[blockSize];
        for (int i = 0; i < blockSize; i++)
        {
            long v = samples[i] << wasted;
            if (v < int.MinValue || v > int.MaxValue)
                throw new FlacException("decoded sample overflows 32 bits", frameOffset);
            outp[i] = (int)v;
        }
        return outp;
    }

    internal static long FixedPredict(long[] x, int i, int order) => order switch
    {
        0 => 0,
        1 => x[i - 1],
        2 => 2 * x[i - 1] - x[i - 2],
        3 => 3 * x[i - 1] - 3 * x[i - 2] + x[i - 3],
        4 => 4 * x[i - 1] - 6 * x[i - 2] + 4 * x[i - 3] - x[i - 4],
        _ => throw new ArgumentOutOfRangeException(nameof(order)),
    };

    internal static long FixedPredict(int[] x, int i, int order) => order switch
    {
        0 => 0,
        1 => x[i - 1],
        2 => 2L * x[i - 1] - x[i - 2],
        3 => 3L * x[i - 1] - 3L * x[i - 2] + x[i - 3],
        4 => 4L * x[i - 1] - 6L * x[i - 2] + 4L * x[i - 3] - x[i - 4],
        _ => throw new ArgumentOutOfRangeException(nameof(order)),
    };

    private static long[] ReadResidual(BitReader r, int blockSize, int predictorOrder, long frameOffset, out int? partitionOrder)
    {
        int method = (int)r.ReadBits(2);
        if (method > 1) throw new FlacException($"reserved residual coding method {method}", frameOffset);
        int paramBits = method == 0 ? 4 : 5;
        int escape = (1 << paramBits) - 1;
        int order = (int)r.ReadBits(4);
        partitionOrder = order;
        int partitions = 1 << order;
        if (blockSize % partitions != 0)
            throw new FlacException($"block size {blockSize} not divisible by {partitions} Rice partitions", frameOffset);
        int perPartition = blockSize >> order;
        if (perPartition < predictorOrder && order > 0)
            throw new FlacException("Rice partition smaller than predictor order", frameOffset);

        var residual = new long[blockSize - predictorOrder];
        int idx = 0;
        for (int p = 0; p < partitions; p++)
        {
            int count = perPartition - (p == 0 ? predictorOrder : 0);
            int param = (int)r.ReadBits(paramBits);
            if (param == escape)
            {
                int rawBits = (int)r.ReadBits(5);
                for (int i = 0; i < count; i++)
                    residual[idx++] = rawBits == 0 ? 0 : r.ReadSigned(rawBits);
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    long q = r.ReadUnary(int.MaxValue); // bounded by remaining bits
                    long u = (q << param) | (param > 0 ? r.ReadBits(param) : 0);
                    residual[idx++] = (u & 1) == 0 ? u / 2 : -(u + 1) / 2;
                }
            }
        }
        return residual;
    }
}
