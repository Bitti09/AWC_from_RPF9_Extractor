using Concentus;
using Concentus.Structs;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;

namespace Awc.Audio;

/// <summary>
/// Native in-process <see cref="ISoundDataProvider"/> decoding raw Opus packets via Concentus
/// into a 32-bit float, 48 kHz stereo pipeline with accurate seeking and OpusHead loudness normalization.
/// </summary>
public sealed class AwcOpusDataProvider : ISoundDataProvider
{
    private const int MaxOpusFrameSamples = 5760; // 120 ms at 48 kHz
    private const int MaxPacketBytes = 4096;
    private const int SeekPrerollPackets = 2;

    private readonly IAwcOpusPacketSource _source;
    private readonly bool _ownsSource;
    private readonly IOpusDecoder _decoder;
    private readonly byte[] _packetBuf = new byte[MaxPacketBytes];
    private readonly float[] _decodeBuf;
    private readonly float[] _stereoBuf = new float[MaxOpusFrameSamples * 2];
    private readonly Lock _sync = new();

    private int _stereoReadPos;
    private int _stereoAvailable;
    private int _nextPacketIndex;
    private long _decodedFramesBeforeTrim;
    private int _positionSamples; // interleaved stereo samples (2 floats per PCM frame)
    private bool _eofFired;

    public float GainLinear { get; set; }

    public int Position => Volatile.Read(ref _positionSamples);
    public int Length => (int)Math.Min(int.MaxValue, _source.TotalPcmFrames * 2L);
    public bool CanSeek => true;
    public SampleFormat SampleFormat => SampleFormat.F32;
    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    public bool IsDisposed { get; private set; }
    public SoundFormatInfo? FormatInfo { get; }

    public event EventHandler<EventArgs>? EndOfStreamReached;
    public event EventHandler<PositionChangedEventArgs>? PositionChanged;

    public AwcOpusDataProvider(IAwcOpusPacketSource source, bool ownsSource = true, float extraGainLinear = 1.0f)
    {
        _source = source;
        _ownsSource = ownsSource;
        _decoder = OpusCodecFactory.CreateDecoder(AudioPipelineConfig.DefaultSampleRate, source.SourceChannels);
        _decodeBuf = new float[MaxOpusFrameSamples * source.SourceChannels];
        GainLinear = AudioPipelineConfig.OpusGainQ78ToLinear(source.OutputGainQ78) * extraGainLinear;
        FormatInfo = new SoundFormatInfo
        {
            FormatName = "Opus",
            FormatIdentifier = "opus",
            ChannelCount = 2,
            SampleRate = AudioPipelineConfig.DefaultSampleRate,
            Duration = TimeSpan.FromSeconds(_source.TotalPcmFrames / (double)AudioPipelineConfig.DefaultSampleRate),
        };
    }

    public int ReadBytes(Span<float> buffer)
    {
        if (IsDisposed || buffer.IsEmpty)
        {
            return 0;
        }

        int totalWritten = 0;
        lock (_sync)
        {
            while (totalWritten < buffer.Length)
            {
                if (_stereoReadPos >= _stereoAvailable)
                {
                    if (!DecodeNextPacketLocked())
                    {
                        break;
                    }
                }

                int avail = _stereoAvailable - _stereoReadPos;
                int take = Math.Min(avail, buffer.Length - totalWritten);
                _stereoBuf.AsSpan(_stereoReadPos, take).CopyTo(buffer.Slice(totalWritten, take));
                _stereoReadPos += take;
                totalWritten += take;
            }

            _positionSamples += totalWritten;
        }

        if (totalWritten > 0)
        {
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(_positionSamples));
        }

        if (totalWritten == 0 && !_eofFired)
        {
            _eofFired = true;
            EndOfStreamReached?.Invoke(this, EventArgs.Empty);
        }

        return totalWritten;
    }

    public void Seek(int offset)
    {
        if (IsDisposed)
        {
            return;
        }

        // Clamp and align to stereo frame boundary (2 samples per frame)
        int clamped = Math.Clamp(offset, 0, Length) & ~1;
        long targetFrame = clamped / 2L;

        lock (_sync)
        {
            _decoder.ResetState();
            _stereoReadPos = 0;
            _stereoAvailable = 0;
            _eofFired = false;

            if (_source.PacketCount == 0)
            {
                _positionSamples = 0;
                return;
            }

            int targetPacket = _source.FindPacketIndexForFrame(targetFrame);
            int startPacket = Math.Max(0, targetPacket - SeekPrerollPackets);
            _nextPacketIndex = startPacket;
            _decodedFramesBeforeTrim = _source.GetPacketInfo(startPacket).SampleStart;

            long desiredRawFrame = targetFrame + _source.PreSkipSamples;
            while (_decodedFramesBeforeTrim < desiredRawFrame && DecodeNextPacketRawLocked(out int decodedFrames))
            {
                long packetEnd = _decodedFramesBeforeTrim + decodedFrames;
                if (packetEnd > desiredRawFrame)
                {
                    int skipFrames = (int)(desiredRawFrame - _decodedFramesBeforeTrim);
                    _stereoReadPos = skipFrames * 2;
                    _decodedFramesBeforeTrim = packetEnd;
                    break;
                }

                _decodedFramesBeforeTrim = packetEnd;
                _stereoReadPos = _stereoAvailable;
            }

            _positionSamples = clamped;
        }

        PositionChanged?.Invoke(this, new PositionChangedEventArgs(clamped));
    }

    /// <summary>
    /// Computes the 5th-percentile quiet-floor RMS level in dBFS over 50 ms windows (skipping first/last 0.3 s),
    /// matching <c>awc_dj.quiet_floor</c> natively in-process without FFmpeg.
    /// </summary>
    public double ComputeQuietFloorDb()
    {
        Seek(0);
        const int windowFrames = AudioPipelineConfig.DefaultSampleRate / 20; // 50 ms = 2400 frames
        const int edgeWindows = 6; // 0.3 s
        var chunk = new float[windowFrames * 2];
        var windowLevels = new List<double>();

        while (true)
        {
            int got = ReadBytes(chunk);
            if (got < chunk.Length)
            {
                break;
            }

            double sumSq = 0;
            for (int i = 0; i < got; i += 2)
            {
                double mono = 0.5 * (chunk[i] + chunk[i + 1]);
                sumSq += mono * mono;
            }

            double meanSq = sumSq / windowFrames;
            windowLevels.Add(10.0 * Math.Log10(meanSq + 1e-10));
        }

        Seek(0);
        if (windowLevels.Count <= edgeWindows * 2 + 1)
        {
            return -100.0;
        }

        var interior = windowLevels.GetRange(edgeWindows, windowLevels.Count - edgeWindows * 2);
        interior.Sort();
        int idx = (int)(0.05 * (interior.Count - 1));
        return interior[idx];
    }

    private bool DecodeNextPacketLocked()
    {
        while (DecodeNextPacketRawLocked(out int decodedFrames))
        {
            long packetStart = _decodedFramesBeforeTrim;
            long packetEnd = packetStart + decodedFrames;
            _decodedFramesBeforeTrim = packetEnd;

            if (packetEnd <= _source.PreSkipSamples)
            {
                _stereoReadPos = _stereoAvailable;
                continue;
            }

            if (packetStart < _source.PreSkipSamples)
            {
                int trim = (int)(_source.PreSkipSamples - packetStart);
                _stereoReadPos = trim * 2;
            }
            else
            {
                _stereoReadPos = 0;
            }

            return true;
        }

        return false;
    }

    private bool DecodeNextPacketRawLocked(out int decodedFrames)
    {
        decodedFrames = 0;
        if (_nextPacketIndex >= _source.PacketCount)
        {
            return false;
        }

        int pktLen = _source.ReadPacket(_nextPacketIndex++, _packetBuf);
        if (pktLen <= 0)
        {
            return false;
        }

        decodedFrames = _decoder.Decode(
            _packetBuf.AsSpan(0, pktLen),
            _decodeBuf.AsSpan(),
            MaxOpusFrameSamples,
            false);

        if (decodedFrames <= 0)
        {
            return false;
        }

        float gain = GainLinear;
        if (_source.SourceChannels == 1)
        {
            for (int i = 0; i < decodedFrames; i++)
            {
                float s = _decodeBuf[i] * gain;
                _stereoBuf[i * 2] = s;
                _stereoBuf[i * 2 + 1] = s;
            }
        }
        else
        {
            int count = decodedFrames * 2;
            for (int i = 0; i < count; i++)
            {
                _stereoBuf[i] = _decodeBuf[i] * gain;
            }
        }

        _stereoReadPos = 0;
        _stereoAvailable = decodedFrames * 2;
        return true;
    }

    public void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        IsDisposed = true;
        if (_ownsSource)
        {
            _source.Dispose();
        }
    }
}
