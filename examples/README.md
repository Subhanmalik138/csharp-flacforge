# Examples

Generate the demo file and inspect it:

```bash
flacforge demo demo.flac
flacforge info demo.flac
flacforge frames demo.flac | head
flacforge check demo.flac
flacforge decode demo.flac demo.wav
```

Encode your own WAV with tags and a seek table:

```bash
flacforge encode song.wav song.flac \
  --tag TITLE="My Song" --tag ARTIST="Me" \
  --seek-every 10 --padding 4096
flacforge check song.flac --strict
```

Use it as a CI gate over a music library:

```bash
for f in *.flac; do flacforge check "$f" --json > "$f.audit.json" || echo "BAD: $f"; done
```
