namespace FlacForge.Core;

public enum IssueSeverity { Warning, Error }

public sealed record AuditIssue(IssueSeverity Severity, string Code, string Message);

/// <summary>
/// Structural audit suitable as a CI gate: metadata rules, STREAMINFO sanity,
/// per-frame CRC-8/CRC-16, frame-vs-STREAMINFO consistency, coded-number
/// sequence, total-sample count, PCM MD5, seektable accuracy and tag syntax.
/// </summary>
public static class Audit
{
    public static (FlacFile File, List<AuditIssue> Issues) Check(byte[] data)
    {
        var file = FlacReader.Read(data, decodeSamples: true);
        var issues = new List<AuditIssue>();
        void Error(string code, string msg) => issues.Add(new(IssueSeverity.Error, code, msg));
        void Warn(string code, string msg) => issues.Add(new(IssueSeverity.Warning, code, msg));

        StreamInfo si = file.StreamInfo;

        // ---- metadata blocks ----
        foreach (var group in file.Blocks.GroupBy(b => b.RawType))
        {
            if (group.Key is 0 or 3 or 4 or 5 && group.Count() > 1)
                Error("META-DUP", $"{group.Count()} metadata blocks of type {group.Key}; at most one is allowed");
        }
        foreach (var b in file.Blocks)
        {
            if (b.RawType == 127) Error("META-TYPE", $"invalid metadata block type 127 at byte {b.Offset}");
            else if (b.RawType >= 7) Warn("META-TYPE", $"reserved metadata block type {b.RawType} at byte {b.Offset}");
            if (b.RawType == 1 && b.Raw.Any(x => x != 0))
                Warn("META-PADDING", $"PADDING block at byte {b.Offset} contains non-zero bytes");
            if (b.RawType == 2 && b.ApplicationId != null && b.ApplicationId.Any(c => c < 0x20 || c > 0x7E))
                Warn("META-APPID", $"APPLICATION id at byte {b.Offset} is not printable ASCII");
            if (b.Picture is { MimeType.Length: 0 })
                Warn("META-PICTURE", $"PICTURE block at byte {b.Offset} has an empty MIME type");
        }

        // ---- STREAMINFO sanity ----
        if (si.SampleRate == 0) Error("SI-RATE", "STREAMINFO sample rate is 0");
        if (si.BitsPerSample < 4) Error("SI-BPS", $"STREAMINFO bits-per-sample {si.BitsPerSample} is below the minimum of 4");
        if (si.MinBlockSize > si.MaxBlockSize)
            Error("SI-BLOCK", $"STREAMINFO min block size {si.MinBlockSize} exceeds max {si.MaxBlockSize}");
        if (si.MinBlockSize < 16 && si.MaxBlockSize >= 16)
            Warn("SI-BLOCK", $"STREAMINFO min block size {si.MinBlockSize} is below the streamable-subset minimum of 16 (only a short final frame may be smaller)");
        if (si.MinFrameSize > 0 && si.MaxFrameSize > 0 && si.MinFrameSize > si.MaxFrameSize)
            Error("SI-FRAME", $"STREAMINFO min frame size {si.MinFrameSize} exceeds max {si.MaxFrameSize}");

        // ---- frames ----
        foreach (string w in file.ParseWarnings) Error("FRAME-PARSE", w);
        if (file.Frames.Count == 0 && si.TotalSamples > 0)
            Error("FRAME-NONE", $"STREAMINFO promises {si.TotalSamples} samples but no frames decode");

        bool? variable = null;
        for (int i = 0; i < file.Frames.Count; i++)
        {
            var f = file.Frames[i];
            if (!f.Crc8Ok) Error("FRAME-CRC8", $"frame {i} at byte {f.Offset}: header CRC-8 mismatch");
            if (!f.Crc16Ok) Error("FRAME-CRC16", $"frame {i} at byte {f.Offset}: CRC-16 mismatch (frame data corrupt)");
            if (f.Channels != si.Channels)
                Error("FRAME-CHANNELS", $"frame {i} has {f.Channels} channels, STREAMINFO says {si.Channels}");
            if (f.SampleRate != si.SampleRate)
                Error("FRAME-RATE", $"frame {i} sample rate {f.SampleRate} != STREAMINFO {si.SampleRate}");
            if (f.BitsPerSample != si.BitsPerSample)
                Error("FRAME-BPS", $"frame {i} bits-per-sample {f.BitsPerSample} != STREAMINFO {si.BitsPerSample}");
            if (f.BlockSize > si.MaxBlockSize)
                Error("FRAME-BLOCK", $"frame {i} block size {f.BlockSize} exceeds STREAMINFO max {si.MaxBlockSize}");
            if (f.BlockSize < si.MinBlockSize && i != file.Frames.Count - 1)
                Warn("FRAME-BLOCK", $"frame {i} block size {f.BlockSize} is below STREAMINFO min {si.MinBlockSize} but is not the last frame");
            if (si.MinFrameSize > 0 && f.Length < si.MinFrameSize)
                Warn("FRAME-SIZE", $"frame {i} length {f.Length} is below STREAMINFO min frame size {si.MinFrameSize}");
            if (si.MaxFrameSize > 0 && f.Length > si.MaxFrameSize)
                Warn("FRAME-SIZE", $"frame {i} length {f.Length} exceeds STREAMINFO max frame size {si.MaxFrameSize}");

            variable ??= f.VariableBlockSize;
            if (f.VariableBlockSize != variable)
                Warn("FRAME-NUMBERING", $"frame {i} mixes fixed/variable block-size numbering with earlier frames");
            long expected = f.VariableBlockSize ? f.FirstSample : i;
            if (f.CodedNumber != expected)
                Warn("FRAME-NUMBERING", $"frame {i} coded number is {f.CodedNumber}, expected {expected}");
        }

        // ---- totals and MD5 ----
        long decoded = file.TotalDecodedSamples;
        if (si.TotalSamples > 0 && decoded != si.TotalSamples && file.ParseWarnings.Count == 0)
            Error("TOTAL", $"decoded {decoded} samples but STREAMINFO total is {si.TotalSamples}");
        if (!si.Md5Known)
            Warn("MD5-UNKNOWN", "STREAMINFO MD5 is all zero; audio integrity cannot be verified");
        else if (si.BitsPerSample % 8 != 0)
            Warn("MD5-SKIP", $"MD5 check skipped for {si.BitsPerSample}-bit audio");
        else if (file.Samples != null && file.ParseWarnings.Count == 0)
        {
            byte[] actual = Encoder.PcmMd5(file.Samples, si.BitsPerSample);
            if (!actual.SequenceEqual(si.Md5))
                Error("MD5-MISMATCH", "decoded audio MD5 does not match STREAMINFO (audio differs from what was encoded)");
        }

        // ---- seektable ----
        var seekBlock = file.Blocks.FirstOrDefault(b => b.SeekPoints != null);
        if (seekBlock?.SeekPoints is { } points)
        {
            var frameByOffset = file.Frames.ToDictionary(f => f.Offset - file.FirstFrameOffset);
            long lastSample = -1, lastOffset = -1;
            bool seenPlaceholder = false;
            foreach (var p in points)
            {
                if (p.IsPlaceholder) { seenPlaceholder = true; continue; }
                if (seenPlaceholder) Warn("SEEK-ORDER", "non-placeholder seek point follows a placeholder");
                if (p.SampleNumber <= lastSample || p.Offset <= lastOffset)
                    Error("SEEK-ORDER", $"seek point (sample {p.SampleNumber}, offset {p.Offset}) is not strictly increasing");
                lastSample = p.SampleNumber; lastOffset = p.Offset;
                if (!frameByOffset.TryGetValue(p.Offset, out var frame))
                    Error("SEEK-OFFSET", $"seek point offset {p.Offset} does not land on a frame start");
                else
                {
                    if (frame.FirstSample != p.SampleNumber)
                        Error("SEEK-SAMPLE", $"seek point says sample {p.SampleNumber} at offset {p.Offset}, frame there starts at sample {frame.FirstSample}");
                    if (p.FrameSamples != 0 && p.FrameSamples != frame.BlockSize)
                        Warn("SEEK-FRAME", $"seek point frame-samples {p.FrameSamples} != actual block size {frame.BlockSize} at offset {p.Offset}");
                }
            }
        }

        // ---- vorbis tags ----
        foreach (var (key, _) in file.Tags)
        {
            if (key.Length == 0 || key.Any(c => c < 0x20 || c > 0x7D || c == '='))
                Error("TAG-KEY", $"invalid Vorbis comment key '{key}'");
        }

        return (file, issues);
    }
}
