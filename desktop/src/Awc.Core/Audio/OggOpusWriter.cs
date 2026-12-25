using System.Buffers.Binary;
using System.Text;

namespace Awc.Core.Audio;

/// <summary>
/// Writes raw Opus packets 1:1 into an Ogg Opus stream (RFC 7845) without re-encoding.
/// </summary>
public sealed class OggOpusWriter : IDisposable
{
    private static readonly uint[] OggCrcTable = BuildOggCrcTable();

    private readonly Stream _output;
    private readonly bool _leaveOpen;
    private readonly uint _serial;
    private readonly int _sampleRate;
    private readonly short _outputGain;
    private readonly IReadOnlyDictionary<string, string>? _tags;
    private readonly string _vendor;
    private readonly List<byte[]> _pending = new(40);

    private uint _sequence;
    private long _granule;
    private bool _started;
    private bool _disposed;

    public int PacketCount { get; private set; }
    public double Seconds => _granule / (double)_sampleRate;

    /// <summary>
    /// Absolute granule the closing EOS page must carry (pre-skip + declared sample count), so
    /// players trim the decoded audio to the exact declared length. When set, packet
    /// contributions are clamped so no page granule exceeds it (the crossing packet of a budget
    /// cut may decode slightly past the declared end; its surplus is trimmed by the player).
    /// </summary>
    public long? FinalGranule { get; set; }

    public OggOpusWriter(
        string path,
        uint serial,
        int sampleRate = AwcConstants.OpusSampleRate,
        IReadOnlyDictionary<string, string>? tags = null,
        short outputGain = 0,
        int preSkip = AwcConstants.OpusPreSkip,
        string vendor = "AWCTool")
        : this(File.Create(path), serial, sampleRate, tags, outputGain, leaveOpen: false, preSkip, vendor)
    {
    }

    public OggOpusWriter(
        Stream output,
        uint serial,
        int sampleRate = AwcConstants.OpusSampleRate,
        IReadOnlyDictionary<string, string>? tags = null,
        short outputGain = 0,
        bool leaveOpen = false,
        int preSkip = AwcConstants.OpusPreSkip,
        string vendor = "AWCTool")
    {
        _output = output;
        _leaveOpen = leaveOpen;
        _serial = serial;
        _sampleRate = sampleRate > 0 ? sampleRate : AwcConstants.OpusSampleRate;
        _outputGain = outputGain;
        _tags = tags;
        _preSkip = Math.Max(0, preSkip);
        _vendor = string.IsNullOrEmpty(vendor) ? "AWCTool" : vendor;
    }

    private readonly int _preSkip;

    /// <summary>
    /// Converts RAGE AWC signed i16 headroom (centibels) to RFC 7845 OpusHead output_gain (Q7.8 dB).
    /// </summary>
    public static short HeadroomToOpusGain(short headroom)
    {
        if (headroom == 0)
        {
            return 0;
        }

        var gain = (int)Math.Round(-headroom / 100.0 * 256.0, MidpointRounding.ToEven);
        return (short)Math.Clamp(gain, short.MinValue, short.MaxValue);
    }

    /// <summary>
    /// Returns the number of 48 kHz samples encoded in an Opus packet from its TOC byte.
    /// </summary>
    public static int OpusPacketSamples(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty)
        {
            return 0;
        }

        byte toc = packet[0];
        int cfg = toc >> 3;
        double ms = cfg switch
        {
            < 12 => (cfg & 3) switch { 0 => 10.0, 1 => 20.0, 2 => 40.0, _ => 60.0 },
            < 16 => (cfg & 1) == 0 ? 10.0 : 20.0,
            _ => (cfg & 3) switch { 0 => 2.5, 1 => 5.0, 2 => 10.0, _ => 20.0 },
        };

        int code = toc & 3;
        int frames = code switch
        {
            0 => 1,
            1 or 2 => 2,
            _ => packet.Length > 1 ? (packet[1] & 0x3F) : 1,
        };

        return (int)(ms * 48.0 * frames);
    }

    public void Add(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty)
        {
            return;
        }

        if (!_started)
        {
            byte channels = (packet[0] & 4) != 0 ? (byte)2 : (byte)1;
            WriteHeaders(channels);
            _started = true;
        }

        _pending.Add(packet.ToArray());
        PacketCount++;
        long frames = OpusPacketSamples(packet);
        if (FinalGranule is { } final && _granule + frames > final)
        {
            frames = Math.Max(0, final - _granule); // trim the overshoot of the crossing packet
        }

        _granule += frames;
        if (_pending.Count >= 40)
        {
            Flush();
        }
    }

    public void Flush()
    {
        if (_pending.Count > 0)
        {
            WritePage(_pending, _granule, 0x00);
            _pending.Clear();
        }
    }

    public void Close()
    {
        if (_disposed)
        {
            return;
        }

        if (_started)
        {
            Flush();
            WritePage([], FinalGranule ?? _granule, 0x04);
        }

        if (!_leaveOpen)
        {
            _output.Dispose();
        }

        _disposed = true;
    }

    public void Dispose() => Close();

    private void WriteHeaders(byte channels)
    {
        var head = new byte[19];
        "OpusHead"u8.CopyTo(head);
        head[8] = 1; // version
        head[9] = channels;
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), (ushort)_preSkip);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), (uint)_sampleRate);
        BinaryPrimitives.WriteInt16LittleEndian(head.AsSpan(16), _outputGain);
        head[18] = 0; // mapping family

        var tagEntries = new List<byte[]>();
        if (_tags is not null)
        {
            foreach (var (k, v) in _tags)
            {
                if (!string.IsNullOrEmpty(v))
                {
                    tagEntries.Add(Encoding.UTF8.GetBytes($"{k}={v}"));
                }
            }
        }

        byte[] vendorBytes = Encoding.UTF8.GetBytes(_vendor);
        using var ms = new MemoryStream(64);
        ms.Write("OpusTags"u8);
        WriteUInt32LE(ms, (uint)vendorBytes.Length);
        ms.Write(vendorBytes);
        WriteUInt32LE(ms, (uint)tagEntries.Count);
        foreach (var entry in tagEntries)
        {
            WriteUInt32LE(ms, (uint)entry.Length);
            ms.Write(entry);
        }

        WritePage([head], 0, 0x02);
        WritePage([ms.ToArray()], 0, 0x00);
    }

    private void WritePage(IReadOnlyList<byte[]> packets, long granule, byte flags)
    {
        var segs = new List<byte>(packets.Count * 2);
        int bodyLen = 0;
        foreach (var p in packets)
        {
            bodyLen += p.Length;
            int n = p.Length;
            while (n >= 255)
            {
                segs.Add(255);
                n -= 255;
            }
            segs.Add((byte)n);
        }

        var hdr = new byte[27 + segs.Count];
        "OggS"u8.CopyTo(hdr);
        hdr[4] = 0; // version
        hdr[5] = flags;
        BinaryPrimitives.WriteInt64LittleEndian(hdr.AsSpan(6), granule);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(14), _serial);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(18), _sequence);
        // CRC at 22..26 filled below
        hdr[26] = (byte)segs.Count;
        for (int i = 0; i < segs.Count; i++)
        {
            hdr[27 + i] = segs[i];
        }

        var body = new byte[bodyLen];
        int offset = 0;
        foreach (var p in packets)
        {
            p.CopyTo(body, offset);
            offset += p.Length;
        }

        uint crc = ComputeOggCrc(hdr, body);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(22), crc);

        _output.Write(hdr);
        if (body.Length > 0)
        {
            _output.Write(body);
        }

        _sequence++;
    }

    private static void WriteUInt32LE(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    public static uint ComputeOggCrc(ReadOnlySpan<byte> header, ReadOnlySpan<byte> body)
    {
        uint crc = 0;
        for (int i = 0; i < header.Length; i++)
        {
            crc = (crc << 8) ^ OggCrcTable[((crc >> 24) ^ header[i]) & 0xFF];
        }
        for (int i = 0; i < body.Length; i++)
        {
            crc = (crc << 8) ^ OggCrcTable[((crc >> 24) ^ body[i]) & 0xFF];
        }
        return crc;
    }

    private static uint[] BuildOggCrcTable()
    {
        const uint poly = 0x04C11DB7;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint r = i << 24;
            for (int j = 0; j < 8; j++)
            {
                r = (r & 0x80000000) != 0 ? (r << 1) ^ poly : (r << 1);
            }
            table[i] = r;
        }
        return table;
    }
}
