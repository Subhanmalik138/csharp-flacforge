using System.Text.Json;
using FlacForge.Core;

// flacforge — FLAC inspector, auditor, decoder and encoder.
// Exit codes: 0 ok, 1 check found problems, 2 usage / IO / parse error.

var argsList = args.ToList();
bool json = argsList.Remove("--json");
bool strict = argsList.Remove("--strict");

if (argsList.Count == 0) return Usage();
string command = argsList[0];
var rest = argsList.Skip(1).ToList();

try
{
    return command switch
    {
        "info" => Info(rest),
        "tags" => Tags(rest),
        "frames" => Frames(rest),
        "check" => Check(rest),
        "decode" => Decode(rest),
        "encode" => Encode(rest),
        "demo" => Demo(rest),
        "-h" or "--help" or "help" => Usage(),
        _ => Usage($"unknown command '{command}'"),
    };
}
catch (FlacException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 2;
}
catch (IOException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 2;
}

int Usage(string? problem = null)
{
    if (problem != null) Console.Error.WriteLine($"error: {problem}");
    Console.Error.WriteLine("""
        flacforge — FLAC inspector, auditor, decoder and encoder

        Usage:
          flacforge info   <file.flac|-> [--json]
          flacforge tags   <file.flac|-> [--json]
          flacforge frames <file.flac|-> [--json]
          flacforge check  <file.flac|-> [--json] [--strict]
          flacforge decode <in.flac> <out.wav>
          flacforge encode <in.wav> <out.flac> [--block-size N] [--seek-every N]
                           [--padding N] [--tag KEY=VALUE ...]
          flacforge demo   [out.flac] [--json]

        Exit codes: 0 ok, 1 check found problems, 2 usage/IO/parse error.
        """);
    return problem == null ? 0 : 2;
}

byte[] ReadInput(List<string> a)
{
    if (a.Count < 1) throw new FlacException("missing input file");
    if (a[0] == "-")
    {
        using var ms = new MemoryStream();
        Console.OpenStandardInput().CopyTo(ms);
        return ms.ToArray();
    }
    return File.ReadAllBytes(a[0]);
}

void PrintJson(object value) => Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));

int Info(List<string> a)
{
    var file = FlacReader.Read(ReadInput(a));
    var si = file.StreamInfo;
    if (json)
    {
        PrintJson(new
        {
            sampleRate = si.SampleRate,
            channels = si.Channels,
            bitsPerSample = si.BitsPerSample,
            totalSamples = si.TotalSamples,
            durationSeconds = si.DurationSeconds,
            minBlockSize = si.MinBlockSize,
            maxBlockSize = si.MaxBlockSize,
            minFrameSize = si.MinFrameSize,
            maxFrameSize = si.MaxFrameSize,
            md5 = Convert.ToHexString(si.Md5).ToLowerInvariant(),
            metadataBlocks = file.Blocks.Select(b => new { type = b.RawType, name = b.Type.ToString(), offset = b.Offset, length = b.Length }),
            frames = file.Frames.Count,
            decodedSamples = file.TotalDecodedSamples,
            fileBytes = file.Data.Length,
            warnings = file.ParseWarnings,
        });
        return 0;
    }
    Console.WriteLine($"Sample rate:    {si.SampleRate} Hz");
    Console.WriteLine($"Channels:       {si.Channels}");
    Console.WriteLine($"Bits/sample:    {si.BitsPerSample}");
    Console.WriteLine($"Total samples:  {(si.TotalSamples > 0 ? si.TotalSamples.ToString() : "unknown")}" +
        (si.DurationSeconds is { } d ? $" ({d:F2} s)" : ""));
    Console.WriteLine($"Block size:     {si.MinBlockSize}..{si.MaxBlockSize}");
    Console.WriteLine($"Frame size:     {(si.MinFrameSize > 0 ? $"{si.MinFrameSize}..{si.MaxFrameSize} bytes" : "unknown")}");
    Console.WriteLine($"Audio MD5:      {(si.Md5Known ? Convert.ToHexString(si.Md5).ToLowerInvariant() : "(unset)")}");
    Console.WriteLine($"Metadata:       {string.Join(", ", file.Blocks.Select(b => $"{b.Type}({b.Length}B)"))}");
    Console.WriteLine($"Frames:         {file.Frames.Count} ({file.TotalDecodedSamples} samples decoded)");
    foreach (string w in file.ParseWarnings) Console.WriteLine($"warning: {w}");
    return 0;
}

int Tags(List<string> a)
{
    var file = FlacReader.Read(ReadInput(a));
    var vendor = file.Blocks.FirstOrDefault(b => b.Vendor != null)?.Vendor;
    if (json)
    {
        PrintJson(new
        {
            vendor,
            tags = file.Tags.Select(t => new { key = t.Key, value = t.Value }),
        });
        return 0;
    }
    if (vendor != null) Console.WriteLine($"vendor: {vendor}");
    foreach (var (key, value) in file.Tags) Console.WriteLine($"{key}={value}");
    if (vendor == null && !file.Tags.Any()) Console.WriteLine("(no Vorbis comment block)");
    return 0;
}

int Frames(List<string> a)
{
    var file = FlacReader.Read(ReadInput(a));
    if (json)
    {
        PrintJson(file.Frames.Select((f, i) => new
        {
            index = i, offset = f.Offset, length = f.Length, blockSize = f.BlockSize,
            firstSample = f.FirstSample, codedNumber = f.CodedNumber, variableBlockSize = f.VariableBlockSize,
            channelMode = f.ChannelMode.ToString(), crc8Ok = f.Crc8Ok, crc16Ok = f.Crc16Ok,
            subframes = f.Subframes.Select(s => new { kind = s.Kind, order = s.Order, wastedBits = s.WastedBits, ricePartitionOrder = s.RicePartitionOrder }),
        }));
        return 0;
    }
    for (int i = 0; i < file.Frames.Count; i++)
    {
        var f = file.Frames[i];
        string subs = string.Join(" + ", f.Subframes.Select(s =>
            s.Kind == "fixed" || s.Kind == "lpc" ? $"{s.Kind}{s.Order}" : s.Kind));
        Console.WriteLine($"#{i} @{f.Offset} len={f.Length} block={f.BlockSize} sample={f.FirstSample} " +
            $"mode={f.ChannelMode} [{subs}] crc8={(f.Crc8Ok ? "ok" : "BAD")} crc16={(f.Crc16Ok ? "ok" : "BAD")}");
    }
    foreach (string w in file.ParseWarnings) Console.WriteLine($"warning: {w}");
    return 0;
}

int Check(List<string> a)
{
    var (file, issues) = Audit.Check(ReadInput(a));
    int errors = issues.Count(i => i.Severity == IssueSeverity.Error);
    int warnings = issues.Count - errors;
    if (json)
    {
        PrintJson(new
        {
            ok = errors == 0 && (!strict || warnings == 0),
            errors,
            warnings,
            frames = file.Frames.Count,
            decodedSamples = file.TotalDecodedSamples,
            issues = issues.Select(i => new { severity = i.Severity.ToString().ToLowerInvariant(), code = i.Code, message = i.Message }),
        });
    }
    else
    {
        foreach (var i in issues)
            Console.WriteLine($"{(i.Severity == IssueSeverity.Error ? "ERROR" : "warn ")} [{i.Code}] {i.Message}");
        Console.WriteLine(issues.Count == 0
            ? $"OK: {file.Frames.Count} frames, {file.TotalDecodedSamples} samples, MD5 verified"
            : $"{errors} error(s), {warnings} warning(s) across {file.Frames.Count} frames");
    }
    return errors > 0 || (strict && warnings > 0) ? 1 : 0;
}

int Decode(List<string> a)
{
    if (a.Count < 2) return Usage("decode needs <in.flac> <out.wav>");
    var file = FlacReader.Read(File.ReadAllBytes(a[0]), decodeSamples: true, strict: true);
    var si = file.StreamInfo;
    int targetBps = si.BitsPerSample <= 8 ? 8 : si.BitsPerSample <= 16 ? 16 : 24;
    int shift = targetBps - si.BitsPerSample;
    int[] samples = file.Samples!;
    if (shift > 0) samples = samples.Select(s => s << shift).ToArray();
    File.WriteAllBytes(a[1], Wav.Write(samples, si.Channels, si.SampleRate, targetBps));
    Console.WriteLine($"decoded {file.TotalDecodedSamples} samples ({si.Channels}ch, {si.SampleRate} Hz, {si.BitsPerSample}-bit" +
        (shift > 0 ? $" -> {targetBps}-bit WAV" : "") + $") to {a[1]}");
    return 0;
}

int Encode(List<string> a)
{
    if (a.Count < 2) return Usage("encode needs <in.wav> <out.flac>");
    int blockSize = 4096, seekEvery = 0, padding = 0;
    var tags = new List<KeyValuePair<string, string>>();
    for (int i = 2; i < a.Count; i++)
    {
        string Next() => i + 1 < a.Count ? a[++i] : throw new FlacException($"missing value for {a[i]}");
        switch (a[i])
        {
            case "--block-size": blockSize = int.Parse(Next()); break;
            case "--seek-every": seekEvery = int.Parse(Next()); break;
            case "--padding": padding = int.Parse(Next()); break;
            case "--tag":
                string kv = Next();
                int eq = kv.IndexOf('=');
                if (eq < 1) throw new FlacException($"--tag expects KEY=VALUE, got '{kv}'");
                tags.Add(new(kv[..eq], kv[(eq + 1)..]));
                break;
            default: return Usage($"unknown encode option '{a[i]}'");
        }
    }
    var wav = Wav.Read(File.ReadAllBytes(a[0]));
    byte[] flac = Encoder.Encode(wav.Samples, wav.Channels, wav.SampleRate, wav.BitsPerSample,
        new EncodeOptions { BlockSize = blockSize, SeekEveryFrames = seekEvery, PaddingBytes = padding, Tags = tags });
    File.WriteAllBytes(a[1], flac);
    double ratio = wav.Samples.Length == 0 ? 0 : (double)flac.Length / (wav.Samples.Length * (wav.BitsPerSample / 8));
    Console.WriteLine($"encoded {wav.Samples.Length / wav.Channels} samples ({wav.Channels}ch, {wav.SampleRate} Hz, {wav.BitsPerSample}-bit) " +
        $"to {a[1]}: {flac.Length} bytes ({ratio:P1} of raw PCM)");
    return 0;
}

int Demo(List<string> a)
{
    // Two seconds of stereo: a 220->880 Hz sweep left, a quieter chord right.
    const int rate = 44100, seconds = 2;
    var samples = new int[rate * seconds * 2];
    for (int i = 0; i < rate * seconds; i++)
    {
        double t = (double)i / rate;
        double freq = 220 * Math.Pow(2, t); // one octave per second
        double phase = 2 * Math.PI * 220 * (Math.Pow(2, t) - 1) / Math.Log(2);
        samples[2 * i] = (int)(12000 * Math.Sin(phase));
        samples[2 * i + 1] = (int)(6000 * Math.Sin(2 * Math.PI * 330 * t) + 4000 * Math.Sin(2 * Math.PI * 495 * t));
        _ = freq;
    }
    byte[] flac = Encoder.Encode(samples, 2, rate, 16, new EncodeOptions
    {
        SeekEveryFrames = 4,
        Tags = new() { new("TITLE", "FlacForge demo sweep"), new("ARTIST", "FlacForge") },
    });
    var decoded = FlacReader.Read(flac, decodeSamples: true, strict: true);
    bool exact = decoded.Samples!.SequenceEqual(samples);
    var (_, issues) = Audit.Check(flac);
    if (a.Count > 0) File.WriteAllBytes(a[0], flac);

    if (json)
    {
        PrintJson(new
        {
            samplesPerChannel = rate * seconds, channels = 2, sampleRate = rate, bitsPerSample = 16,
            flacBytes = flac.Length, rawPcmBytes = samples.Length * 2,
            ratio = Math.Round((double)flac.Length / (samples.Length * 2), 4),
            frames = decoded.Frames.Count, roundTripExact = exact, auditIssues = issues.Count,
            writtenTo = a.Count > 0 ? a[0] : null,
        });
    }
    else
    {
        Console.WriteLine($"demo: {seconds}s stereo sweep, {rate} Hz 16-bit");
        Console.WriteLine($"  FLAC: {flac.Length} bytes vs {samples.Length * 2} raw PCM ({(double)flac.Length / (samples.Length * 2):P1})");
        Console.WriteLine($"  frames: {decoded.Frames.Count}, round-trip exact: {exact}, audit issues: {issues.Count}");
        if (a.Count > 0) Console.WriteLine($"  written to {a[0]}");
    }
    return exact && issues.Count == 0 ? 0 : 1;
}
