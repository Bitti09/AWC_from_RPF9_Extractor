using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;

namespace Awc.Audio;

/// <summary>The raw sample encoding of a <c>0x55</c> data chunk.</summary>
public enum PcmSampleFormat
{
    /// <summary>Signed 16-bit little-endian (AWC codec 0x00).</summary>
    S16Le,

    /// <summary>32-bit IEEE float little-endian (AWC codec 0x02).</summary>
    F32Le,
}

/// <summary>
/// Native <see cref="ISoundDataProvider"/> for the raw PCM streams (AWC codecs 0x00 PCM16 and
/// 0x02 Float32): decodes the <c>0x55</c> payload straight into the 48 kHz stereo float pipeline,
/// upmixing mono and linear-resampling when the source rate differs. No FFmpeg, no decode loss on
/// the sample values themselves — the lossless export path writes the source bytes directly.
/// </summary>
public sealed class PcmStreamDataProvider : ISoundDataProvider
{
    private const int OutputRate = AudioPipelineConfig.DefaultSampleRate;

    private readonly float[] _samples;     // interleaved source samples at the source rate
    private readonly int _sourceRate;
    private readonly int _sourceChannels;
    private readonly double _ratio;        // output frames per source frame
    private long _outputFrames;
    private long _readFrames;              // output frames already delivered
    private bool _eofFired;

    public int SampleRate => OutputRate;
    public SampleFormat SampleFormat => SampleFormat.F32;
    public bool CanSeek => true;
    public int Length => (int)Math.Min(int.MaxValue, _outputFrames * 2);
    public int Position => (int)Math.Min(int.MaxValue, _readFrames * 2);
    public bool IsDisposed { get; private set; }
    public SoundFormatInfo? FormatInfo { get; }

    public event EventHandler<EventArgs>? EndOfStreamReached;
    public event EventHandler<PositionChangedEventArgs>? PositionChanged;

    /// <summary>Duration of the source in seconds at its native rate.</summary>
    public double SourceSeconds { get; }

    public PcmStreamDataProvider(
        byte[] rawData,
        PcmSampleFormat sampleFormat,
        int sourceRate,
        int sourceChannels,
        float extraGainLinear = 1.0f)
    {
        if (sourceRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceRate));
        }

        _sourceRate = sourceRate;
        _sourceChannels = Math.Clamp(sourceChannels, 1, 2);

        int bytesPerSample = sampleFormat == PcmSampleFormat.S16Le ? 2 : 4;
        long sampleCount = rawData.Length / (bytesPerSample * _sourceChannels);
        _samples = new float[Math.Max(0, sampleCount) * _sourceChannels];
        int written = 0;
        for (int i = 0; i + bytesPerSample * _sourceChannels <= rawData.Length && written < _samples.Length; i += bytesPerSample * _sourceChannels)
        {
            for (int c = 0; c < _sourceChannels; c++)
            {
                int at = i + c * bytesPerSample;
                _samples[written++] = sampleFormat == PcmSampleFormat.S16Le
                    ? BitConverter.ToInt16(rawData, at) / 32768f * extraGainLinear
                    : BitConverter.ToSingle(rawData, at) * extraGainLinear;
            }
        }

        SourceSeconds = SourceFrames / (double)sourceRate;
        _ratio = sourceRate == OutputRate ? 1.0 : OutputRate / (double)sourceRate;
        _outputFrames = (long)Math.Floor(SourceFrames * _ratio);
        FormatInfo = new SoundFormatInfo
        {
            FormatName = sampleFormat == PcmSampleFormat.S16Le ? "PCM16" : "Float32",
            FormatIdentifier = sampleFormat == PcmSampleFormat.S16Le ? "pcm_s16le" : "pcm_f32le",
            ChannelCount = 2,
            SampleRate = OutputRate,
            Duration = TimeSpan.FromSeconds(SourceSeconds),
        };
    }

    /// <summary>Interleaved sample count of the source payload.</summary>
    public int SourceSampleCount => _samples.Length;

    /// <summary>Frames (per channel) of the source payload.</summary>
    public int SourceFrames => _sourceChannels > 0 ? _samples.Length / _sourceChannels : 0;

    public int ReadBytes(Span<float> buffer)
    {
        if (IsDisposed || buffer.IsEmpty)
        {
            return 0;
        }

        int framesWanted = buffer.Length / 2; // stereo interleaved output
        long remaining = _outputFrames - _readFrames;
        int frames = (int)Math.Min(framesWanted, Math.Max(0, remaining));
        for (int k = 0; k < frames; k++)
        {
            // Linear interpolation between the surrounding source frames (exact when the rates match).
            double p = (_readFrames + k) / _ratio;
            long i0 = (long)p;
            double t = p - i0;
            i0 = Math.Min(i0, SourceFrames - 1);
            long i1 = Math.Min(i0 + 1, SourceFrames - 1);
            for (int c = 0; c < 2; c++)
            {
                float a = c < _sourceChannels ? _samples[i0 * _sourceChannels + c] : (_sourceChannels == 1 ? _samples[i0] : 0f);
                float b = c < _sourceChannels ? _samples[i1 * _sourceChannels + c] : (_sourceChannels == 1 ? _samples[i1] : 0f);
                buffer[k * 2 + c] = (float)(a + (b - a) * t);
            }
        }

        _readFrames += frames;
        int written = frames * 2;
        if (written > 0)
        {
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(Position));
        }

        if (written == 0 && !_eofFired)
        {
            _eofFired = true;
            EndOfStreamReached?.Invoke(this, EventArgs.Empty);
        }

        return written;
    }

    public void Seek(int offset)
    {
        if (IsDisposed)
        {
            return;
        }

        long frame = Math.Clamp(offset, 0, Length) / 2;
        _readFrames = frame;
        _eofFired = false;
        PositionChanged?.Invoke(this, new PositionChangedEventArgs((int)(frame * 2)));
    }

    public void Dispose()
    {
        IsDisposed = true;
    }
}
