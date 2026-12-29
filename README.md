# FlacForge

A zero-dependency FLAC codec, inspector and auditor in C# / .NET 8 — no
NuGet packages, just the BCL. It decodes real-world FLAC files (including
LPC subframes produced by the reference encoder), encodes WAV to FLAC with
fixed predictors and partitioned Rice residuals, and audits files for the
kind of damage that makes players choke: bad CRCs, lying STREAMINFO,
broken seek tables and MD5 mismatches.

## What it does

- **Decode** — full frame decoder: constant, verbatim, fixed (order 0–4)
  and LPC (order 1–32) subframes, wasted-bits shifting, partitioned Rice
  residuals with escape partitions, and all four channel assignments
  (independent, left/side, right/side, mid/side). Metadata blocks decoded:
  STREAMINFO, SEEKTABLE, Vorbis comments, CUESHEET, PICTURE, APPLICATION,
  PADDING. Verified byte-identical PCM against ffmpeg on ffmpeg-encoded
  stereo LPC and 24-bit noise files.
- **Encode** — WAV (8/16/24-bit PCM, 1–8 channels) to FLAC. For every
  frame it tries each legal channel assignment and, per subframe, constant,
  verbatim and fixed predictors of order 0–4, each with the cheapest
  partitioned-Rice residual (4- and 5-bit parameter methods, escape
  partitions) and wasted-bits shifting, then keeps the winner by exact bit
  count. Writes STREAMINFO with a real PCM MD5, Vorbis tags, an optional
  SEEKTABLE and optional PADDING. ffmpeg decodes the output cleanly.
- **Audit** — a `check` command suitable as a CI gate: metadata rules
  (duplicate blocks, reserved types, non-zero padding), STREAMINFO sanity,
  per-frame CRC-8/CRC-16, frame-vs-STREAMINFO consistency, coded-number
  sequence, total-sample count, PCM MD5 verification, seektable accuracy
  (offsets must land on frame starts with matching sample numbers) and
  Vorbis key syntax. Errors and warnings carry stable codes.

## Design decisions

- **Exact-cost encoder search instead of heuristics.** The encoder does not
  guess a predictor or Rice parameter; it prices every candidate in bits —
  header, warm-up samples, partition parameters, unary quotients — and
  picks the minimum. That is slower than libFLAC but simple, deterministic
  and surprisingly competitive on smooth audio (the demo sweep lands at
  ~20% of raw PCM).
- **LPC is decode-only.** Decoding LPC is a few lines of arithmetic;
  *encoding* it well needs autocorrelation and Levinson–Durbin, which is a
  different project. Fixed predictors cover the encode side honestly.
- **CRC failures are data, not exceptions.** A damaged frame still parses
  so `check` can report every problem in one pass; structural impossibilities
  (reserved codes, overruns) throw with a byte offset. `decode` runs strict
  and refuses damaged input.
- **No silent sample mangling.** 20-bit FLAC decodes to 24-bit WAV with an
  explicit shift, 8-bit WAV unsigned samples are converted at the WAV
  boundary, and the encoder rejects samples that do not fit the declared
  bit depth instead of clipping them.

## Usage

```bash
dotnet build src/FlacForge.Cli
alias flacforge="dotnet src/FlacForge.Cli/bin/Debug/net8.0/flacforge.dll"

flacforge demo demo.flac                 # synthesize, encode, verify round-trip
flacforge info demo.flac                 # stream summary
flacforge tags demo.flac                 # Vorbis comments
flacforge frames demo.flac               # per-frame table (mode, subframes, CRCs)
flacforge check demo.flac                # audit; exit 1 on problems
flacforge check demo.flac --json --strict
flacforge encode in.wav out.flac --tag TITLE=Song --seek-every 10 --padding 4096
flacforge decode in.flac out.wav
cat in.flac | flacforge info -           # stdin for read-only commands
```

Exit codes: `0` ok, `1` check found problems (or warnings with `--strict`),
`2` usage / IO / parse error. Read-only commands accept `--json`.

## Tests

```bash
dotnet test tests/FlacForge.Tests
```

26 xUnit tests: CRC check values, round-trips (mono/stereo/4/8 channels,
8/16/20/24-bit, silence, noise, sub-block files, empty file), wasted-bits
and stereo-mode selection, hand-built LPC and escape-partition frames,
corruption detection (flipped frame byte, bad MD5, trailing garbage,
duplicate Vorbis block), PICTURE/CUESHEET parsing and WAV round-trips.
Interop with ffmpeg was verified manually in both directions.

## Layout

```
src/FlacForge.Core/   BitIo, Metadata, FrameDecoder, Encoder, FlacReader, Audit, Wav
src/FlacForge.Cli/    Program.cs — info/tags/frames/check/decode/encode/demo
tests/FlacForge.Tests/
examples/             sample session
```

## Tech stack

C# 12 / .NET 8, xUnit for tests. No third-party runtime dependencies.

MIT licensed.
