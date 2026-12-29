namespace FlacForge.Core;

/// <summary>Parse/encode failure carrying the byte offset where it was detected.</summary>
public sealed class FlacException : Exception
{
    public long Offset { get; }
    public FlacException(string message, long offset = -1) : base(offset >= 0 ? $"{message} (at byte {offset})" : message)
        => Offset = offset;
}

/// <summary>FLAC checksums: CRC-8 (x^8+x^2+x+1) for frame headers,
/// CRC-16 (x^16+x^15+x^2+1, poly 0x8005) for whole frames.</summary>
public static class Crc
{
    private static readonly byte[] Table8 = Build8();
    private static readonly ushort[] Table16 = Build16();

    private static byte[] Build8()
    {
        var t = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int c = i;
            for (int k = 0; k < 8; k++) c = (c & 0x80) != 0 ? (c << 1) ^ 0x07 : c << 1;
            t[i] = (byte)c;
        }
        return t;
    }

    private static ushort[] Build16()
    {
        var t = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            int c = i << 8;
            for (int k = 0; k < 8; k++) c = (c & 0x8000) != 0 ? (c << 1) ^ 0x8005 : c << 1;
            t[i] = (ushort)c;
        }
        return t;
    }

    public static byte Crc8(ReadOnlySpan<byte> data)
    {
        byte crc = 0;
        foreach (byte b in data) crc = Table8[crc ^ b];
        return crc;
    }

    public static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (byte b in data) crc = (ushort)((crc << 8) ^ Table16[((crc >> 8) ^ b) & 0xFF]);
        return crc;
    }
}

/// <summary>Big-endian bit reader over a byte buffer, MSB first as FLAC stores bits.</summary>
public sealed class BitReader
{
    private readonly byte[] _data;
    private long _bitPos;

    public BitReader(byte[] data, long startByte = 0)
    {
        _data = data;
        _bitPos = startByte * 8;
    }

    public long BitPosition => _bitPos;
    public long BytePosition => _bitPos / 8;
    public bool ByteAligned => _bitPos % 8 == 0;
    public long RemainingBits => _data.Length * 8L - _bitPos;

    public uint ReadBits(int count)
    {
        if (count < 0 || count > 32) throw new ArgumentOutOfRangeException(nameof(count));
        if (RemainingBits < count) throw new FlacException($"unexpected end of stream reading {count} bits", BytePosition);
        uint v = 0;
        for (int i = 0; i < count; i++)
        {
            v = (v << 1) | (uint)((_data[_bitPos >> 3] >> (7 - (int)(_bitPos & 7))) & 1);
            _bitPos++;
        }
        return v;
    }

    /// <summary>Read a two's-complement signed value of <paramref name="count"/> bits (1..32).</summary>
    public int ReadSigned(int count)
    {
        uint raw = ReadBits(count);
        if (count == 32) return unchecked((int)raw);
        if ((raw & (1u << (count - 1))) != 0) return unchecked((int)(raw - (1u << count)));
        return (int)raw;
    }

    /// <summary>Unary code: count of zero bits before the terminating one bit.
    /// Capped so corrupt streams cannot spin forever.</summary>
    public int ReadUnary(int max = 1_000_000)
    {
        int zeros = 0;
        while (true)
        {
            if (RemainingBits < 1) throw new FlacException("unexpected end of stream in unary code", BytePosition);
            if (ReadBits(1) == 1) return zeros;
            if (++zeros > max) throw new FlacException("unary code exceeds sanity cap", BytePosition);
        }
    }

    public void AlignToByte()
    {
        long rem = _bitPos % 8;
        if (rem != 0) _bitPos += 8 - rem;
    }

    public byte[] ReadBytes(int count)
    {
        if (!ByteAligned) throw new InvalidOperationException("ReadBytes requires byte alignment");
        if (RemainingBits < count * 8L) throw new FlacException($"unexpected end of stream reading {count} bytes", BytePosition);
        var outp = new byte[count];
        Array.Copy(_data, BytePosition, outp, 0, count);
        _bitPos += count * 8L;
        return outp;
    }
}

/// <summary>Big-endian bit writer, MSB first.</summary>
public sealed class BitWriter
{
    private readonly List<byte> _bytes = new();
    private int _cur;
    private int _curBits;

    public long BitLength => _bytes.Count * 8L + _curBits;
    public bool ByteAligned => _curBits == 0;

    public void WriteBits(ulong value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            _cur = (_cur << 1) | (int)((value >> i) & 1UL);
            if (++_curBits == 8)
            {
                _bytes.Add((byte)_cur);
                _cur = 0;
                _curBits = 0;
            }
        }
    }

    public void WriteSigned(int value, int count)
    {
        ulong mask = count >= 64 ? ulong.MaxValue : (1UL << count) - 1;
        WriteBits(unchecked((ulong)(long)value) & mask, count);
    }

    public void WriteUnary(int zeros)
    {
        for (int i = 0; i < zeros; i++) WriteBits(0, 1);
        WriteBits(1, 1);
    }

    public void AlignToByte()
    {
        if (_curBits == 0) return;
        WriteBits(0, 8 - _curBits);
    }

    public void WriteBytes(ReadOnlySpan<byte> data)
    {
        if (!ByteAligned) throw new InvalidOperationException("WriteBytes requires byte alignment");
        foreach (byte b in data) _bytes.Add(b);
    }

    public byte[] ToArray()
    {
        if (!ByteAligned) throw new InvalidOperationException("writer not byte-aligned; call AlignToByte first");
        return _bytes.ToArray();
    }
}
