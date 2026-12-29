using System.Security.Cryptography;

namespace FlacForge.Core;

public sealed class EncodeOptions
{
    public int BlockSize { get; init; } = 4096;
    public string Vendor { get; init; } = "FlacForge 1.0";
    public List<KeyValuePair<string, string>> Tags { get; init; } = new();
    /// <summary>Emit a SEEKTABLE point every N frames (0 = no seektable).</summary>
    public int SeekEveryFrames { get; init; }
    public int PaddingBytes { get; init; }
}

/// <summary>
/// FLAC encoder. Per frame it tries every legal channel assignment (for
/// stereo: independent, left/side, right/side, mid/side) and, per subframe,
/// constant, verbatim and fixed predictors of order 0-4, each with the
/// cheapest partitioned-Rice residual (both 4- and 5-bit parameter methods,
/// escape partitions included) and wasted-bits shifting. The cheapest
/// combination by exact bit count wins. LPC is decode-only; fixed
/// predictors already compress smooth audio well.
/// </summary>
public static class Encoder
{
    public static byte[] Encode(int[] interleaved, int channels, int sampleRate, int bitsPerSample, EncodeOptions? options = null)
    {
        options ??= new EncodeOptions();
        if (channels < 1 || channels > 8) throw new FlacException($"channels must be 1..8, got {channels}");
        if (sampleRate < 1 || sampleRate > 0xFFFFF) throw new FlacException($"sample rate out of range: {sampleRate}");
        if (bitsPerSample is not (8 or 16 or 20 or 24)) throw new FlacException($"encoder supports 8/16/20/24 bps, got {bitsPerSample}");
        if (interleaved.Length % channels != 0) throw new FlacException("sample count is not a multiple of channels");
        if (options.BlockSize < 16 || options.BlockSize > 65535) throw new FlacException("block size must be 16..65535");

        int totalSamples = interleaved.Length / channels;
        long minVal = -(1L << (bitsPerSample - 1)), maxVal = (1L << (bitsPerSample - 1)) - 1;
        foreach (int s in interleaved)
            if (s < minVal || s > maxVal) throw new FlacException($"sample {s} does not fit in {bitsPerSample} bits");

        // Encode frames first: STREAMINFO and SEEKTABLE need their sizes/offsets.
        var frames = new List<byte[]>();
        var frameStarts = new List<(long Sample, long Offset, int BlockSize)>();
        long offset = 0;
        for (int start = 0, frameNo = 0; start < totalSamples; start += options.BlockSize, frameNo++)
        {
            int n = Math.Min(options.BlockSize, totalSamples - start);
            var channelData = new int[channels][];
            for (int ch = 0; ch < channels; ch++)
            {
                channelData[ch] = new int[n];
                for (int i = 0; i < n; i++) channelData[ch][i] = interleaved[(start + i) * channels + ch];
            }
            byte[] frame = EncodeFrame(channelData, bitsPerSample, frameNo);
            frameStarts.Add((start, offset, n));
            offset += frame.Length;
            frames.Add(frame);
        }

        int streamBlock = totalSamples == 0 ? options.BlockSize : Math.Min(options.BlockSize, totalSamples);
        var si = new StreamInfo
        {
            MinBlockSize = streamBlock,
            MaxBlockSize = streamBlock,
            MinFrameSize = frames.Count > 0 ? frames.Min(f => f.Length) : 0,
            MaxFrameSize = frames.Count > 0 ? frames.Max(f => f.Length) : 0,
            SampleRate = sampleRate,
            Channels = channels,
            BitsPerSample = bitsPerSample,
            TotalSamples = totalSamples,
            Md5 = bitsPerSample % 8 == 0 ? PcmMd5(interleaved, bitsPerSample) : new byte[16],
        };

        var blocks = new List<(MetadataBlockType Type, byte[] Payload)>
        {
            (MetadataBlockType.StreamInfo, Metadata.WriteStreamInfo(si)),
        };
        if (options.SeekEveryFrames > 0 && frameStarts.Count > 0)
        {
            var points = frameStarts.Where((_, i) => i % options.SeekEveryFrames == 0)
                .Select(f => new SeekPoint { SampleNumber = f.Sample, Offset = f.Offset, FrameSamples = f.BlockSize });
            blocks.Add((MetadataBlockType.SeekTable, Metadata.WriteSeekTable(points)));
        }
        blocks.Add((MetadataBlockType.VorbisComment, Metadata.WriteVorbisComment(options.Vendor, options.Tags)));
        if (options.PaddingBytes > 0)
            blocks.Add((MetadataBlockType.Padding, new byte[options.PaddingBytes]));

        using var ms = new MemoryStream();
        ms.Write(Metadata.Magic);
        for (int i = 0; i < blocks.Count; i++)
            ms.Write(Metadata.WriteBlock(blocks[i].Type, blocks[i].Payload, i == blocks.Count - 1));
        foreach (byte[] frame in frames) ms.Write(frame);
        return ms.ToArray();
    }

    /// <summary>MD5 of the unencoded audio as FLAC defines it: interleaved,
    /// little-endian, bps/8 bytes per sample. Requires bps divisible by 8.</summary>
    public static byte[] PcmMd5(int[] interleaved, int bitsPerSample)
    {
        if (bitsPerSample % 8 != 0) throw new FlacException("PCM MD5 needs bps divisible by 8");
        int bytesPer = bitsPerSample / 8;
        var pcm = new byte[interleaved.Length * bytesPer];
        for (int i = 0; i < interleaved.Length; i++)
            for (int b = 0; b < bytesPer; b++)
                pcm[i * bytesPer + b] = (byte)(interleaved[i] >> (8 * b));
        return MD5.HashData(pcm);
    }

    private static byte[] EncodeFrame(int[][] channels, int bps, int frameNumber)
    {
        int n = channels[0].Length;
        // Pick the cheapest channel assignment.
        var candidates = new List<(int Assign, ChannelMode Mode, int[][] Data)>();
        if (channels.Length == 2)
        {
            int[] l = channels[0], r = channels[1];
            candidates.Add((1, ChannelMode.Independent, channels));
            candidates.Add((8, ChannelMode.LeftSide, new[] { l, Zip(l, r, (a, b) => a - b) }));
            candidates.Add((9, ChannelMode.RightSide, new[] { Zip(l, r, (a, b) => a - b), r }));
            candidates.Add((10, ChannelMode.MidSide, new[] { Zip(l, r, (a, b) => (a + b) >> 1), Zip(l, r, (a, b) => a - b) }));
        }
        else
        {
            candidates.Add((channels.Length - 1, ChannelMode.Independent, channels));
        }

        (int Assign, SubframePlan[] Plans, long Cost) best = (-1, Array.Empty<SubframePlan>(), long.MaxValue);
        foreach (var (assign, mode, data) in candidates)
        {
            var plans = new SubframePlan[data.Length];
            long cost = 0;
            for (int ch = 0; ch < data.Length; ch++)
            {
                int chBps = bps + (FrameDecoder.IsSideChannel(mode, ch) ? 1 : 0);
                plans[ch] = PlanSubframe(data[ch], chBps);
                cost += plans[ch].BitCost;
            }
            if (cost < best.Cost) best = (assign, plans, cost);
        }

        var w = new BitWriter();
        w.WriteBits(0x3FFE, 14);
        w.WriteBits(0, 1); // reserved
        w.WriteBits(0, 1); // fixed-blocksize stream: coded number is frame number
        int blockCode = BlockSizeCode(n, out int extraBlockBits, out int extraBlockValue);
        w.WriteBits((ulong)blockCode, 4);
        w.WriteBits(0, 4); // sample rate from STREAMINFO
        w.WriteBits((ulong)best.Assign, 4);
        w.WriteBits(0, 3); // sample size from STREAMINFO
        w.WriteBits(0, 1); // reserved
        w.WriteBytes(FrameDecoder.WriteUtf8Number(frameNumber));
        if (extraBlockBits > 0) w.WriteBits((ulong)extraBlockValue, extraBlockBits);
        // CRC-8 over the header so far. Writer is byte-aligned here by construction.
        byte[] headerSoFar = w.ToArray();
        w.WriteBits(Crc.Crc8(headerSoFar), 8);

        foreach (var plan in best.Plans) WriteSubframe(w, plan);
        w.AlignToByte();
        byte[] withoutCrc = w.ToArray();
        ushort crc16 = Crc.Crc16(withoutCrc);
        var frame = new byte[withoutCrc.Length + 2];
        withoutCrc.CopyTo(frame, 0);
        frame[^2] = (byte)(crc16 >> 8);
        frame[^1] = (byte)crc16;
        return frame;
    }

    private static int[] Zip(int[] a, int[] b, Func<int, int, int> f)
    {
        var outp = new int[a.Length];
        for (int i = 0; i < a.Length; i++) outp[i] = f(a[i], b[i]);
        return outp;
    }

    internal static int BlockSizeCode(int n, out int extraBits, out int extraValue)
    {
        extraBits = 0; extraValue = 0;
        if (n == 192) return 1;
        for (int code = 2; code <= 5; code++) if (n == 576 << (code - 2)) return code;
        for (int code = 8; code <= 15; code++) if (n == 256 << (code - 8)) return code;
        if (n <= 256) { extraBits = 8; extraValue = n - 1; return 6; }
        extraBits = 16; extraValue = n - 1; return 7;
    }

    private sealed class SubframePlan
    {
        public string Kind = "";
        public int Order;
        public int Wasted;
        public int EffBps;
        public int[] Eff = Array.Empty<int>();      // samples after wasted-bits shift
        public long[] Residual = Array.Empty<long>();
        public int Method;                          // 0 = 4-bit Rice params, 1 = 5-bit
        public int PartitionOrder;
        public int[] Params = Array.Empty<int>();   // -1 = escape partition
        public int[] RawBits = Array.Empty<int>();
        public long BitCost;
    }

    private static SubframePlan PlanSubframe(int[] samples, int chBps)
    {
        int n = samples.Length;
        int wasted = CommonWastedBits(samples, chBps);
        int[] eff = wasted == 0 ? samples : samples.Select(s => s >> wasted).ToArray();
        int effBps = chBps - wasted;
        long headerCost = 8 + (wasted > 0 ? wasted : 0); // pad+type+flag, plus unary(wasted-1)+... = wasted bits

        var best = new SubframePlan { Kind = "verbatim", Wasted = wasted, EffBps = effBps, Eff = eff, BitCost = headerCost + (long)n * effBps };

        if (eff.All(s => s == eff[0]))
        {
            long cost = headerCost + effBps;
            if (cost < best.BitCost)
                best = new SubframePlan { Kind = "constant", Wasted = wasted, EffBps = effBps, Eff = eff, BitCost = cost };
            return best; // constant is unbeatable
        }

        for (int order = 0; order <= 4 && order < n; order++)
        {
            var residual = new long[n - order];
            for (int i = order; i < n; i++) residual[i - order] = eff[i] - FrameDecoder.FixedPredict(eff, i, order);
            var (cost, method, partOrder, parms, rawBits) = BestResidual(residual, n, order);
            long total = headerCost + (long)order * effBps + cost;
            if (total < best.BitCost)
            {
                best = new SubframePlan
                {
                    Kind = "fixed", Order = order, Wasted = wasted, EffBps = effBps, Eff = eff,
                    Residual = residual, Method = method, PartitionOrder = partOrder,
                    Params = parms, RawBits = rawBits, BitCost = total,
                };
            }
        }
        return best;
    }

    private static int CommonWastedBits(int[] samples, int chBps)
    {
        int wasted = chBps - 1;
        foreach (int s in samples)
        {
            if (s == 0) continue;
            int tz = System.Numerics.BitOperations.TrailingZeroCount(unchecked((uint)s));
            if (tz < wasted) wasted = tz;
            if (wasted == 0) break;
        }
        // All-zero subframe: constant coding already minimal, skip wasted bits.
        return samples.All(s => s == 0) ? 0 : wasted;
    }

    /// <summary>Cheapest partitioned-Rice encoding of a residual, exact bit cost
    /// including the 2-bit method + 4-bit partition-order header.</summary>
    private static (long Cost, int Method, int PartOrder, int[] Params, int[] RawBits) BestResidual(long[] residual, int blockSize, int predictorOrder)
    {
        long bestCost = long.MaxValue;
        int bestMethod = 0, bestOrder = 0;
        int[] bestParams = Array.Empty<int>(), bestRaw = Array.Empty<int>();

        for (int method = 0; method <= 1; method++)
        {
            int paramBits = method == 0 ? 4 : 5;
            int maxParam = (1 << paramBits) - 2; // top value is the escape code
            for (int partOrder = 0; partOrder <= 8; partOrder++)
            {
                int partitions = 1 << partOrder;
                if (blockSize % partitions != 0) continue;
                int per = blockSize >> partOrder;
                if (partOrder > 0 && per <= predictorOrder) continue;
                long cost = 6;
                var parms = new int[partitions];
                var raw = new int[partitions];
                int idx = 0;
                for (int p = 0; p < partitions; p++)
                {
                    int count = per - (p == 0 ? predictorOrder : 0);
                    var slice = new ArraySegment<long>(residual, idx, count);
                    idx += count;
                    (long pcost, int param, int rawBits) = BestPartition(slice, paramBits, maxParam);
                    cost += pcost;
                    parms[p] = param;
                    raw[p] = rawBits;
                }
                if (cost < bestCost)
                {
                    bestCost = cost; bestMethod = method; bestOrder = partOrder;
                    bestParams = parms; bestRaw = raw;
                }
            }
        }
        return (bestCost, bestMethod, bestOrder, bestParams, bestRaw);
    }

    private static (long Cost, int Param, int RawBits) BestPartition(ArraySegment<long> values, int paramBits, int maxParam)
    {
        // Escape option: param field + 5-bit raw width + raw signed values.
        int rawBits = 0;
        foreach (long v in values) rawBits = Math.Max(rawBits, SignedBitsNeeded(v));
        long bestCost = paramBits + 5 + (long)values.Count * rawBits;
        int bestParam = -1;

        for (int param = 0; param <= maxParam; param++)
        {
            long cost = paramBits;
            foreach (long v in values)
            {
                ulong u = v >= 0 ? (ulong)(2 * v) : (ulong)(-2 * v - 1);
                cost += 1 + (long)(u >> param) + param;
                if (cost >= bestCost) break; // early exit, this param cannot win
            }
            if (cost < bestCost) { bestCost = cost; bestParam = param; }
        }
        return (bestCost, bestParam, rawBits);
    }

    internal static int SignedBitsNeeded(long v)
    {
        if (v == 0) return 0;
        int bits = 1;
        while (v < -(1L << (bits - 1)) || v > (1L << (bits - 1)) - 1) bits++;
        return bits;
    }

    private static void WriteSubframe(BitWriter w, SubframePlan plan)
    {
        w.WriteBits(0, 1);
        int type = plan.Kind switch
        {
            "constant" => 0,
            "verbatim" => 1,
            _ => 0x08 | plan.Order, // fixed: 001xxx
        };
        w.WriteBits((ulong)type, 6);
        if (plan.Wasted > 0)
        {
            w.WriteBits(1, 1);
            w.WriteUnary(plan.Wasted - 1);
        }
        else w.WriteBits(0, 1);

        switch (plan.Kind)
        {
            case "constant":
                w.WriteSigned(plan.Eff[0], plan.EffBps);
                break;
            case "verbatim":
                foreach (int s in plan.Eff) w.WriteSigned(s, plan.EffBps);
                break;
            default:
                for (int i = 0; i < plan.Order; i++) w.WriteSigned(plan.Eff[i], plan.EffBps);
                int paramBits = plan.Method == 0 ? 4 : 5;
                w.WriteBits((ulong)plan.Method, 2);
                w.WriteBits((ulong)plan.PartitionOrder, 4);
                int n = plan.Eff.Length;
                int per = n >> plan.PartitionOrder;
                int idx = 0;
                for (int p = 0; p < plan.Params.Length; p++)
                {
                    int count = per - (p == 0 ? plan.Order : 0);
                    int param = plan.Params[p];
                    if (param < 0)
                    {
                        w.WriteBits((ulong)((1 << paramBits) - 1), paramBits);
                        w.WriteBits((ulong)plan.RawBits[p], 5);
                        for (int i = 0; i < count; i++)
                            if (plan.RawBits[p] > 0) w.WriteSigned((int)plan.Residual[idx++], plan.RawBits[p]);
                            else idx++;
                    }
                    else
                    {
                        w.WriteBits((ulong)param, paramBits);
                        for (int i = 0; i < count; i++)
                        {
                            long v = plan.Residual[idx++];
                            ulong u = v >= 0 ? (ulong)(2 * v) : (ulong)(-2 * v - 1);
                            w.WriteUnary((int)(u >> param));
                            if (param > 0) w.WriteBits(u & ((1UL << param) - 1), param);
                        }
                    }
                }
                break;
        }
    }
}
