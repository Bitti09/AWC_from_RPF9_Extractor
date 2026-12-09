using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Interfaces;

namespace Awc.Audio;

public sealed record DeviceSupportedFormatInfo(string Format, int Channels, uint SampleRate, uint Flags);

public sealed record AudioDebugSnapshot(
    string Backend,
    string DeviceName,
    bool IsDefaultDevice,
    bool IsDeviceRunning,
    string PipelineFormat,
    string PlaybackState,
    string ProviderName,
    int ActiveDeckCount,
    int PositionSamples,
    int LengthSamples,
    float Volume,
    int LastCallbackFrames,
    float PeakLeft,
    float PeakRight,
    float RmsLeftDb,
    float RmsRightDb,
    bool Clipped,
    IReadOnlyList<DeviceSupportedFormatInfo> SupportedFormats);

/// <summary>
/// Cross-platform native audio host powered by SoundFlow (<see cref="MiniAudioEngine"/>):
/// WASAPI on Windows, CoreAudio on macOS, PipeWire/PulseAudio/ALSA on Linux.
/// Runs a 32-bit float, 48 kHz stereo master output with zero external player processes.
/// </summary>
public sealed class NativeAudioHost : IDisposable
{
    private readonly AudioPipelineConfig _config;
    private readonly Lock _sync = new();
    private MiniAudioEngine? _engine;
    private AudioPlaybackDevice? _device;
    private SoundPlayer? _player;
    private ISoundDataProvider? _currentProvider;
    private bool _ownsCurrentProvider;
    private string? _preferredDeviceName;
    private float _volume = 0.8f;
    private float _peakLeft;
    private float _peakRight;
    private float _rmsLeft;
    private float _rmsRight;
    private int _lastCallbackFrames;
    private int _clippedFlag;
    private bool _disposed;

    public event EventHandler? PlaybackEnded;

    public bool IsPlaying => _player?.State == PlaybackState.Playing;
    public bool IsPaused => _player?.State == PlaybackState.Paused;
    public bool HasTrack => _currentProvider is not null;

    public double PositionSeconds
    {
        get
        {
            var p = _currentProvider;
            return p is null ? 0.0 : p.Position / (2.0 * p.SampleRate);
        }
    }

    public double DurationSeconds
    {
        get
        {
            var p = _currentProvider;
            return p is null ? 0.0 : p.Length / (2.0 * p.SampleRate);
        }
    }

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0.0f, 1.0f);
            lock (_sync)
            {
                if (_player is not null)
                {
                    _player.Volume = _volume;
                }
            }
        }
    }

    public NativeAudioHost(AudioPipelineConfig? config = null)
    {
        _config = config ?? new AudioPipelineConfig();
    }

    public IReadOnlyList<string> GetPlaybackDeviceNames()
    {
        lock (_sync)
        {
            _engine ??= new MiniAudioEngine();
            _engine.UpdateAudioDevicesInfo();
            return _engine.PlaybackDevices.Select(d => d.Name).ToList();
        }
    }

    public void SetPreferredDevice(string? deviceName)
    {
        lock (_sync)
        {
            _preferredDeviceName = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName;
            if (_engine is not null && _device is not null)
            {
                _engine.UpdateAudioDevicesInfo();
                var match = _engine.PlaybackDevices.FirstOrDefault(d =>
                    d.Name.Equals(_preferredDeviceName, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(match.Name))
                {
                    _device.OnAudioProcessed -= OnDeviceAudioProcessed;
                    _device = _engine.SwitchDevice(_device, match);
                    _device.OnAudioProcessed += OnDeviceAudioProcessed;
                    _device.Start();
                }
            }
        }
    }

    private void EnsureInitializedLocked()
    {
        if (_engine is not null && _device is not null)
        {
            return;
        }

        _engine ??= new MiniAudioEngine();
        _engine.UpdateAudioDevicesInfo();
        SoundFlow.Structs.DeviceInfo? chosen = null;
        if (!string.IsNullOrEmpty(_preferredDeviceName))
        {
            var match = _engine.PlaybackDevices.FirstOrDefault(d =>
                d.Name.Equals(_preferredDeviceName, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(match.Name))
            {
                chosen = match;
            }
        }

        _device = _engine.InitializePlaybackDevice(chosen, _config.ToAudioFormat());
        _device.OnAudioProcessed += OnDeviceAudioProcessed;
        _device.Start();
    }

    private void OnDeviceAudioProcessed(Span<float> samples, Capability capability)
    {
        if (samples.Length < 2) return;
        int frames = samples.Length / 2;
        Volatile.Write(ref _lastCallbackFrames, frames);

        float pL = 0f, pR = 0f;
        double sumL = 0, sumR = 0;
        bool clip = false;
        for (int i = 0; i + 1 < samples.Length; i += 2)
        {
            float l = MathF.Abs(samples[i]);
            float r = MathF.Abs(samples[i + 1]);
            if (l > pL) pL = l;
            if (r > pR) pR = r;
            if (l >= 0.999f || r >= 0.999f) clip = true;
            sumL += l * l;
            sumR += r * r;
        }

        Volatile.Write(ref _peakLeft, pL);
        Volatile.Write(ref _peakRight, pR);
        Volatile.Write(ref _rmsLeft, (float)Math.Sqrt(sumL / frames));
        Volatile.Write(ref _rmsRight, (float)Math.Sqrt(sumR / frames));
        if (clip) Volatile.Write(ref _clippedFlag, 1);
    }

    public AudioDebugSnapshot GetDebugSnapshot()
    {
        lock (_sync)
        {
            string rawBackend = _engine?.ActiveBackend.ToString() ?? string.Empty;
            string backend = _engine is null
                ? "Not initialized"
                : string.IsNullOrEmpty(rawBackend) || rawBackend.Equals("Null", StringComparison.OrdinalIgnoreCase)
                    ? (OperatingSystem.IsWindows() ? "MiniAudio (WASAPI)"
                        : OperatingSystem.IsMacOS() ? "MiniAudio (CoreAudio)"
                        : "MiniAudio (PipeWire / PulseAudio / ALSA)")
                    : $"MiniAudio ({rawBackend})";
            var devInfo = _device?.Info;
            if (devInfo is null && _engine is not null)
            {
                _engine.UpdateAudioDevicesInfo();
                devInfo = !string.IsNullOrEmpty(_preferredDeviceName)
                    ? _engine.PlaybackDevices.FirstOrDefault(d => d.Name.Equals(_preferredDeviceName, StringComparison.OrdinalIgnoreCase))
                    : _engine.PlaybackDevices.FirstOrDefault(d => d.IsDefault);
            }
            string devName = !string.IsNullOrWhiteSpace(devInfo?.Name)
                ? devInfo.Value.Name
                : (!string.IsNullOrWhiteSpace(_preferredDeviceName) ? _preferredDeviceName : "System Default");
            bool isDefault = devInfo?.IsDefault ?? true;
            bool isRunning = _device?.IsRunning ?? false;
            var fmt = _device?.Format ?? _config.ToAudioFormat();
            string fmtStr = $"{fmt.SampleRate} Hz • {fmt.Channels} ch • {fmt.Format}";
            string state = _player?.State.ToString() ?? "Stopped";
            string providerName = _currentProvider?.GetType().Name ?? "None";
            int decks = _currentProvider is DualDeckRadioProvider dd ? dd.ActiveDeckCount : (_currentProvider is not null ? 1 : 0);
            int pos = _currentProvider?.Position ?? 0;
            int len = _currentProvider?.Length ?? 0;

            float pL = Volatile.Read(ref _peakLeft);
            float pR = Volatile.Read(ref _peakRight);
            float rL = Volatile.Read(ref _rmsLeft);
            float rR = Volatile.Read(ref _rmsRight);
            bool clipped = Interlocked.Exchange(ref _clippedFlag, 0) != 0;

            var supported = new List<DeviceSupportedFormatInfo>();
            if (devInfo?.SupportedDataFormats is { Length: > 0 } formats)
            {
                foreach (var f in formats)
                {
                    supported.Add(new DeviceSupportedFormatInfo(f.Format.ToString(), (int)f.Channels, f.SampleRate, f.Flags));
                }
            }
            else if (_engine is not null)
            {
                _engine.UpdateAudioDevicesInfo();
                var fallbackDev = _engine.PlaybackDevices.FirstOrDefault(d => d.IsDefault);
                if (fallbackDev.SupportedDataFormats is { Length: > 0 } f2)
                {
                    foreach (var f in f2)
                    {
                        supported.Add(new DeviceSupportedFormatInfo(f.Format.ToString(), (int)f.Channels, f.SampleRate, f.Flags));
                    }
                }
            }

            static float ToDb(float lin) => lin <= 1e-6f ? -96.0f : (float)(20.0 * Math.Log10(lin));

            return new AudioDebugSnapshot(
                backend,
                devName,
                isDefault,
                isRunning,
                fmtStr,
                state,
                providerName,
                decks,
                pos,
                len,
                _volume,
                Volatile.Read(ref _lastCallbackFrames),
                pL,
                pR,
                ToDb(rL),
                ToDb(rR),
                clipped,
                supported);
        }
    }

    public void Play(ISoundDataProvider provider, double startSeconds = 0.0, bool ownsProvider = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            StopLocked();
            EnsureInitializedLocked();

            _currentProvider = provider;
            _ownsCurrentProvider = ownsProvider;
            if (startSeconds > 0.0 && provider.CanSeek)
            {
                int sampleOffset = ((int)Math.Round(startSeconds * provider.SampleRate) * 2) & ~1;
                provider.Seek(sampleOffset);
            }

            _player = new SoundPlayer(_engine!, _config.ToAudioFormat(), provider)
            {
                Volume = _volume,
            };
            _player.PlaybackEnded += OnPlayerEnded;
            _device!.MasterMixer.AddComponent(_player);
            _player.Play();
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            _player?.Pause();
        }
    }

    public void Resume()
    {
        lock (_sync)
        {
            _player?.Play();
        }
    }

    public void Seek(double seconds)
    {
        lock (_sync)
        {
            if (_currentProvider is not null && _currentProvider.CanSeek)
            {
                int sampleOffset = ((int)Math.Round(Math.Max(0.0, seconds) * _currentProvider.SampleRate) * 2) & ~1;
                if (_player is not null)
                {
                    _player.Seek(sampleOffset);
                }
                else
                {
                    _currentProvider.Seek(sampleOffset);
                }
            }
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        if (_player is not null)
        {
            _player.PlaybackEnded -= OnPlayerEnded;
            // Detach from the audio callback mixer BEFORE stopping/disposing to avoid callback contention.
            _device?.MasterMixer.RemoveComponent(_player);
            _player.Stop();
            _player.Dispose();
            _player = null;
        }

        if (_currentProvider is not null)
        {
            if (_ownsCurrentProvider)
            {
                _currentProvider.Dispose();
            }
            _currentProvider = null;
        }
    }

    private void OnPlayerEnded(object? sender, EventArgs e) => PlaybackEnded?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_sync)
        {
            StopLocked();
            if (_device is not null)
            {
                _device.OnAudioProcessed -= OnDeviceAudioProcessed;
                _device.Stop();
                _device.Dispose();
                _device = null;
            }
            _engine?.Dispose();
            _engine = null;
        }
    }
}
