using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Awc.Audio;
using Awc.Core.Containers;
using Awc.Core.GameData;
using Awc.Core.Localization;
using Awc.Core.Storage;
using Awc.Radio.Engine;
using Awc.Radio.Engine.Music;
using Awc.Radio.Engine.Packs;
using Awc.Radio.Engine.Podcasts;
using Awc.Radio.Engine.Radio;
using Awc.UI.Common.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Awc.Radio.App.ViewModels;

public enum TimeDisplayMode
{
    ElapsedOverTotal,
    RemainingOverTotal,
    ElapsedOnly,
}

public sealed record MetadataRow(string Label, string Value, bool IsMonospace = false);

public sealed partial class TrackRowItem : ObservableObject
{
    public RadioTrackEntry Track { get; }
    public string Artist => Track.Artist;
    public string Title => Track.Title;
    public string Station => Track.Station;
    public double DurationSeconds => Track.DurationSeconds;
    public string DurationText => Track.DurationText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayingGlyph))]
    private bool _isNowPlaying;

    [ObservableProperty] private string _episodeStatus = string.Empty;

    public string PlayingGlyph => IsNowPlaying ? "▶" : string.Empty;

    public TrackRowItem(RadioTrackEntry track, bool isNowPlaying = false, string episodeStatus = "")
    {
        Track = track;
        _isNowPlaying = isNowPlaying;
        _episodeStatus = episodeStatus;
    }
}

public sealed class StationListItem
{
    public RadioStationDefinition Definition { get; }
    public string Name => Definition.Name;
    public int TrackCount => Definition.Songs.Count;
    public Bitmap? Logo { get; }
    public Color AccentColor { get; }

    public StationListItem(RadioStationDefinition definition, Bitmap? logo, Color accent)
    {
        Definition = definition;
        Logo = logo;
        AccentColor = accent;
    }
}

public sealed partial class RadioMainViewModel : ObservableObject, IDisposable
{
    private readonly AppPaths _paths;
    private readonly RadioSettingsDto _settings;
    private readonly NativeAudioHost _audioHost = new();
    private DualDeckRadioProvider? _liveDualDeck;
    private RadioIndexDocument _radioIndex = new();
    private readonly PodcastPositionStore _podcastStore;
    private readonly MusicQueue _musicQueue = new();
    private readonly DispatcherTimer _clockTimer;
    private CancellationTokenSource? _workCts;
    private RadioStationSchedule? _activeSchedule;
    private enum ActivePlaybackMode { None, LiveRadio, OnDemand, Podcast }

    private ActivePlaybackMode _activeMode = ActivePlaybackMode.None;
    private RadioTrackEntry? _activePodcastEpisode;
    private string _activePodcastShowName = string.Empty;
    private DateTimeOffset _lastPodcastAutoSaveUtc = DateTimeOffset.MinValue;
    private string _currentLiveTrackKey = string.Empty;
    private double _currentLiveDurationSeconds = 1.0;

    public LocalizationProxy Loc => LocalizationProxy.Instance;

    public ObservableCollection<StationListItem> Stations { get; } = [];
    public ObservableCollection<LiveEpgEntry> LiveEpg { get; } = [];
    public ObservableCollection<OnDemandPlaylist> OnDemandPlaylists { get; } = [];
    public ObservableCollection<TrackRowItem> OnDemandTracks { get; } = [];
    public ObservableCollection<PodcastDefinition> Podcasts { get; } = [];
    public ObservableCollection<TrackRowItem> PodcastEpisodes { get; } = [];
    public ObservableCollection<MetadataRow> DrawerTrackRows { get; } = [];
    public ObservableCollection<MetadataRow> DrawerMixingRows { get; } = [];
    public ObservableCollection<MetadataRow> DebugPipelineRows { get; } = [];
    public ObservableCollection<DeviceSupportedFormatInfo> DebugSupportedFormats { get; } = [];
    public ObservableCollection<SelectablePackItem> AvailablePacks { get; } = [];

    public IReadOnlyList<string> Languages { get; } = ["en", "de"];
    public IReadOnlyList<double> CrossfadeOptions { get; } = [0, 1, 2, 3, 4, 5, 6, 8, 10, 12];
    public ObservableCollection<string> AudioDevices { get; } = [];
    public string FfmpegStatusText => FfmpegLocator.FindFfmpeg() is { } p ? $"FFmpeg detected: {p}" : "FFmpeg not found (native Opus/WAV playback & export work without FFmpeg).";
    public string AppVersionLabel
    {
        get
        {
            var v = typeof(RadioMainViewModel).Assembly.GetName().Version;
            return v is not null ? $"Version {v.Major}.{v.Minor}.{v.Build}" : "Version 1.0.0";
        }
    }
    public string RuntimeInfoLabel =>
        $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}  •  {System.Runtime.InteropServices.RuntimeInformation.OSDescription}";

    // Setup & Navigation
    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private string _rpfPath = string.Empty;
    [ObservableProperty] private string _ttpfPath = string.Empty;
    [ObservableProperty] private string _selectedLanguage = "en";

    // Live Radio & 248px Gradient Banner
    [ObservableProperty] private StationListItem? _selectedStation;
    [ObservableProperty] private Bitmap? _bannerLogo;
    [ObservableProperty] private IBrush _bannerBackground = new LinearGradientBrush
    {
        StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
        EndPoint = new Avalonia.RelativePoint(1, 1, Avalonia.RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#1F3A5F"), 0),
            new GradientStop(Color.Parse("#0F172A"), 1),
        },
    };
    [ObservableProperty] private string _nowPlayingTitle = "Select a station";
    [ObservableProperty] private string _nowPlayingArtist = string.Empty;
    [ObservableProperty] private string _nowPlayingMeta = string.Empty;
    [ObservableProperty] private string _liveKindBadge = "LIVE ON AIR";
    [ObservableProperty] private string _upNextText = string.Empty;
    [ObservableProperty] private string _utcClockDisplay = string.Empty;
    [ObservableProperty] private bool _canSeekCurrentTrack = true;

    // 5 Content switches, Crossfade, DJ over songs
    [ObservableProperty] private bool _contentAdverts;
    [ObservableProperty] private bool _contentNews;
    [ObservableProperty] private bool _contentDjTalk = true;
    [ObservableProperty] private bool _contentTalkShows;
    [ObservableProperty] private bool _contentJingles = true;
    [ObservableProperty] private double _crossfadeSeconds = 3.0;
    [ObservableProperty] private bool _djOverSongs;
    [ObservableProperty] private bool _applyHeadroom = true;
    [ObservableProperty] private string _selectedAudioDevice = "System Default";

    // Slide-in Metadata Drawer
    [ObservableProperty] private bool _isInfoDrawerOpen;
    [ObservableProperty] private string _drawerArchivePath = string.Empty;

    // On-Demand
    [ObservableProperty] private OnDemandPlaylist? _selectedPlaylist;
    [ObservableProperty] private TrackRowItem? _selectedOnDemandTrack;
    [ObservableProperty] private string _onDemandSearch = string.Empty;
    [ObservableProperty] private string _onDemandSummaryText = string.Empty;
    [ObservableProperty] private bool _showStationColumn = true;
    [ObservableProperty] private bool _shuffleEnabled;
    [ObservableProperty] private bool _repeatEnabled;
    [ObservableProperty] private string _repeatModeLabel = "Repeat: Off";

    // Podcasts
    [ObservableProperty] private PodcastDefinition? _selectedPodcast;
    [ObservableProperty] private TrackRowItem? _selectedPodcastEpisode;
    [ObservableProperty] private string _podcastShowSummary = string.Empty;
    public bool NeedsSetup => Stations.Count == 0;

    // Android Pack Exporter
    [ObservableProperty] private string _packOutputFolder = string.Empty;

    // Audio Debug Telemetry
    [ObservableProperty] private double _debugPeakLeft;
    [ObservableProperty] private double _debugPeakRight;
    [ObservableProperty] private string _debugMeterLeftText = "-96.0 dBFS";
    [ObservableProperty] private string _debugMeterRightText = "-96.0 dBFS";
    [ObservableProperty] private string _debugDeviceHeader = string.Empty;
    [ObservableProperty] private string _logText = string.Empty;
    [ObservableProperty] private bool _verboseLogging = true;

    // Playback & Status
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _playButtonLabel = "Play";
    [ObservableProperty] private string _playerStatusPrefix = string.Empty;
    [ObservableProperty] private string _playerNowPlaying = string.Empty;
    [ObservableProperty] private double _volume = 0.8;

    // SoundFlow playback features (speed, balance, EQ, night mode, A-B loop, spectrum)
    [ObservableProperty] private double _playbackSpeed = 1.0;
    [ObservableProperty] private double _pan = 0.5;
    [ObservableProperty] private bool _eqEnabled;
    [ObservableProperty] private string _eqSummaryText = "EQ off";
    [ObservableProperty] private bool _nightModeCompressor;
    [ObservableProperty] private string _loopLabel = string.Empty;
    [ObservableProperty] private string _spectrumText = string.Empty;
    private readonly double[] _eqGains = new double[NativeAudioHost.EqFrequencies.Length];
    [ObservableProperty] private double _seekPosition;
    [ObservableProperty] private double _seekMaximum = 1.0;
    [ObservableProperty] private string _timeDisplay = "0:00 / 0:00";
    private TimeDisplayMode _timeDisplayMode = TimeDisplayMode.ElapsedOverTotal;
    private string _activePlayingKey = string.Empty;
    public bool IsDraggingSeek { get; set; }
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private string _statusText = "Ready.";

    public RadioMainViewModel(AppPaths? paths = null)
    {
        _paths = paths ?? AppPaths.Default;
        _paths.EnsureDirectories();
        LegacyDataMigrator.RunIfNeeded(_paths);

        _settings = NextJson.LoadOrDefault(_paths.RadioSettingsFile, () => new RadioSettingsDto());
        _podcastStore = new PodcastPositionStore(_settings.PodcastPositions, _settings.PodcastHeard, _settings.PodcastLastEpisode);

        _rpfPath = _settings.RpfPath;
        _ttpfPath = _settings.TtpfPath;
        _selectedLanguage = _settings.Language;
        I18n.CurrentLanguage = _settings.Language;
        ThemeService.Apply(_settings.Theme);

        _contentAdverts = _settings.ContentAdverts;
        _contentNews = _settings.ContentNews;
        _contentDjTalk = _settings.ContentDjTalk;
        _contentTalkShows = _settings.ContentTalkShows;
        _contentJingles = _settings.ContentJingles;
        _crossfadeSeconds = _settings.CrossfadeSeconds;
        _djOverSongs = _settings.DjOverSongs;
        _applyHeadroom = _settings.ApplyHeadroom;
        _selectedTabIndex = _settings.LastTabIndex;
        _shuffleEnabled = _settings.ShuffleEnabled;
        _repeatEnabled = _settings.RepeatEnabled;
        _musicQueue.Shuffle = _shuffleEnabled;
        _musicQueue.RepeatMode = _settings.RepeatMode switch
        {
            "one" => RepeatMode.One,
            "all" => RepeatMode.All,
            _ => _repeatEnabled ? RepeatMode.All : RepeatMode.Off,
        };
        _repeatModeLabel = FormatRepeatLabel(_musicQueue.RepeatMode);
        _verboseLogging = _settings.VerboseLogging;
        _timeDisplayMode = _settings.TimeDisplayMode switch
        {
            "remaining" => TimeDisplayMode.RemainingOverTotal,
            "elapsedOnly" => TimeDisplayMode.ElapsedOnly,
            _ => TimeDisplayMode.ElapsedOverTotal,
        };
        _volume = _settings.Volume;
        _audioHost.Volume = (float)_volume;
        _playbackSpeed = _settings.PlaybackSpeed;
        _audioHost.PlaybackSpeed = (float)_playbackSpeed;
        _pan = _settings.Pan;
        _audioHost.Pan = (float)_pan;
        _eqEnabled = _settings.EqEnabled;
        _audioHost.EqEnabled = _eqEnabled;
        for (int i = 0; i < NativeAudioHost.EqFrequencies.Length; i++)
        {
            double g = i < _settings.EqGains.Count ? _settings.EqGains[i] : 0.0;
            _eqGains[i] = g;
            _audioHost.SetEqBand(i, (float)g);
        }

        _nightModeCompressor = _settings.NightModeCompressor;
        _audioHost.NightModeCompressor = _nightModeCompressor;
        UpdateEqSummary();
        LoadAudioDevices();
        _packOutputFolder = !string.IsNullOrWhiteSpace(_settings.PackOutputFolder)
            ? _settings.PackOutputFolder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AWC-Radio-Packs");

        _audioHost.PlaybackEnded += (_, _) => Dispatcher.UIThread.Post(OnAudioTrackEnded);

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _clockTimer.Tick += OnClockTick;
        _clockTimer.Start();

        LoadInitialStationIndex();
        if (Stations.Count == 0 && !string.IsNullOrWhiteSpace(RpfPath) && File.Exists(RpfPath))
        {
            _ = LoadOrBuildIndexAsync();
        }
    }

    public RadioContentFlags CurrentContentFlags
    {
        get
        {
            var flags = RadioContentFlags.None;
            if (ContentAdverts) flags |= RadioContentFlags.Adverts;
            if (ContentNews) flags |= RadioContentFlags.News;
            if (ContentDjTalk) flags |= RadioContentFlags.DjTalk;
            if (ContentTalkShows) flags |= RadioContentFlags.TalkShows;
            if (ContentJingles) flags |= RadioContentFlags.Jingles;
            return flags;
        }
    }

    partial void OnIsPlayingChanged(bool value)
    {
        PlayButtonLabel = value ? I18n.Tr("btn_pause") : I18n.Tr("btn_play");
        PlayerStatusPrefix = string.IsNullOrEmpty(PlayerNowPlaying)
            ? string.Empty
            : (value ? "Now Playing:" : "Paused:");
    }

    partial void OnSelectedLanguageChanged(string value)
    {
        I18n.CurrentLanguage = value;
        PlayButtonLabel = IsPlaying ? I18n.Tr("btn_pause") : I18n.Tr("btn_play");
        _settings.Language = value;
        SaveSettings();
    }

    partial void OnVolumeChanged(double value)
    {
        _audioHost.Volume = (float)Math.Clamp(value, 0.0, 1.0);
        _settings.Volume = value;
        SaveSettings();
    }

    partial void OnPlaybackSpeedChanged(double value)
    {
        _audioHost.PlaybackSpeed = (float)Math.Clamp(value, 0.25, 2.0);
        _settings.PlaybackSpeed = value;
        SaveSettings();
    }

    partial void OnPanChanged(double value)
    {
        _audioHost.Pan = (float)Math.Clamp(value, 0.0, 1.0);
        _settings.Pan = value;
        SaveSettings();
    }

    partial void OnEqEnabledChanged(bool value)
    {
        _audioHost.EqEnabled = value;
        _settings.EqEnabled = value;
        UpdateEqSummary();
        SaveSettings();
    }

    partial void OnNightModeCompressorChanged(bool value)
    {
        _audioHost.NightModeCompressor = value;
        _settings.NightModeCompressor = value;
        SaveSettings();
    }

    /// <summary>Sets one EQ band from the UI slider (index 0–9, gain −12…+12 dB).</summary>
    public void ApplyEqBand(int index, double gainDb)
    {
        _eqGains[Math.Clamp(index, 0, _eqGains.Length - 1)] = gainDb;
        _audioHost.SetEqBand(index, (float)gainDb);
        _settings.EqGains = _eqGains.Select(g => g).ToList();
        UpdateEqSummary();
        SaveSettings();
    }

    public double GetEqBand(int index) => _eqGains[Math.Clamp(index, 0, _eqGains.Length - 1)];

    private void UpdateEqSummary()
    {
        EqSummaryText = !EqEnabled
            ? I18n.Tr("eq_disabled")
            : _eqGains.All(g => Math.Abs(g) < 0.05) ? I18n.Tr("eq_flat") : I18n.Tr("eq_on");
    }

    [RelayCommand]
    private void SetLoopA()
    {
        _loopA = _audioHost.PositionSeconds;
        ApplyLoopPoints();
    }

    [RelayCommand]
    private void SetLoopB()
    {
        _loopB = _audioHost.PositionSeconds;
        ApplyLoopPoints();
    }

    [RelayCommand]
    private void ClearLoop()
    {
        _loopA = null;
        _loopB = null;
        _audioHost.ClearLoopPoints();
        LoopLabel = string.Empty;
    }

    private double? _loopA;
    private double? _loopB;

    private void ApplyLoopPoints()
    {
        if (_loopA is not { } a) return;
        if (_loopB is not { } b)
        {
            _audioHost.SetLoopPoints(a, 0.0);
            LoopLabel = $"{I18n.Tr("loop_from")} {TimeSpan.FromSeconds(a):mm\\:ss}";
            return;
        }

        double start = Math.Min(a, b), end = Math.Max(a, b);
        _audioHost.SetLoopPoints(start, end);
        LoopLabel = $"{I18n.Tr("loop_ab")} {TimeSpan.FromSeconds(start):mm\\:ss}–{TimeSpan.FromSeconds(end):mm\\:ss}";
    }

    partial void OnContentAdvertsChanged(bool value) => UpdateScheduleSettings();
    partial void OnContentNewsChanged(bool value) => UpdateScheduleSettings();
    partial void OnContentDjTalkChanged(bool value) => UpdateScheduleSettings();
    partial void OnContentTalkShowsChanged(bool value) => UpdateScheduleSettings();
    partial void OnContentJinglesChanged(bool value) => UpdateScheduleSettings();
    partial void OnCrossfadeSecondsChanged(double value) => UpdateScheduleSettings();
    partial void OnDjOverSongsChanged(bool value) => UpdateScheduleSettings();

    partial void OnSelectedTabIndexChanged(int value)
    {
        _settings.LastTabIndex = value;
        SaveSettings();
    }

    partial void OnApplyHeadroomChanged(bool value)
    {
        _settings.ApplyHeadroom = value;
        SaveSettings();
    }

    partial void OnSelectedAudioDeviceChanged(string value)
    {
        string? dev = value == "System Default" ? null : value;
        _audioHost.SetPreferredDevice(dev);
        _settings.AudioDeviceName = dev ?? string.Empty;
        SaveSettings();
    }

    partial void OnShuffleEnabledChanged(bool value)
    {
        _musicQueue.Shuffle = value;
        _settings.ShuffleEnabled = value;
        SaveSettings();
    }

    partial void OnRpfPathChanged(string value)
    {
        if (_settings.RpfPath != value)
        {
            _settings.RpfPath = value;
            SaveSettings();
        }
    }

    partial void OnTtpfPathChanged(string value)
    {
        if (_settings.TtpfPath != value)
        {
            _settings.TtpfPath = value;
            SaveSettings();
        }
    }

    partial void OnPackOutputFolderChanged(string value)
    {
        _settings.PackOutputFolder = value;
        SaveSettings();
        RefreshAvailablePacks();
    }

    partial void OnRepeatEnabledChanged(bool value)
    {
        _musicQueue.RepeatMode = value ? RepeatMode.All : RepeatMode.Off;
        RepeatModeLabel = FormatRepeatLabel(_musicQueue.RepeatMode);
        _settings.RepeatEnabled = value;
        _settings.RepeatMode = value ? "all" : "off";
        SaveSettings();
    }

    [RelayCommand]
    private void CycleRepeatMode()
    {
        _musicQueue.RepeatMode = _musicQueue.RepeatMode switch
        {
            RepeatMode.Off => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            _ => RepeatMode.Off,
        };
        RepeatModeLabel = FormatRepeatLabel(_musicQueue.RepeatMode);
        _settings.RepeatEnabled = _musicQueue.RepeatMode != RepeatMode.Off;
        _settings.RepeatMode = _musicQueue.RepeatMode switch
        {
            RepeatMode.One => "one",
            RepeatMode.All => "all",
            _ => "off",
        };
        SaveSettings();
    }

    private static string FormatRepeatLabel(RepeatMode mode) => mode switch
    {
        RepeatMode.All => "Repeat: All",
        RepeatMode.One => "Repeat: One",
        _ => "Repeat: Off",
    };

    partial void OnSelectedStationChanged(StationListItem? value)
    {
        if (value is null) return;
        _settings.LastStation = value.Name;
        SaveSettings();

        BannerLogo = value.Logo;
        BannerBackground = new LinearGradientBrush
        {
            StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
            EndPoint = new Avalonia.RelativePoint(1, 1, Avalonia.RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(value.AccentColor, 0),
                new GradientStop(Color.Parse("#0F172A"), 1),
            },
        };

        _activeSchedule = new RadioStationSchedule(
            value.Definition,
            newsPool: _radioIndex.News,
            contentFlags: CurrentContentFlags,
            clubCrossfadeSeconds: CrossfadeSeconds,
            djOverSongs: DjOverSongs);

        _currentLiveTrackKey = string.Empty;
        RefreshLiveEpg();
        TuneLiveStation(playAudio: IsPlaying);
    }

    partial void OnSelectedPlaylistChanged(OnDemandPlaylist? value)
    {
        ShowStationColumn = value is null || !value.IsSingleStation;
        RefreshOnDemandTracks();
    }

    partial void OnOnDemandSearchChanged(string value) => RefreshOnDemandTracks();

    [RelayCommand]
    private void ClearOnDemandSearch() => OnDemandSearch = string.Empty;

    partial void OnSelectedPodcastChanged(PodcastDefinition? value)
    {
        PodcastEpisodes.Clear();
        if (value is null)
        {
            PodcastShowSummary = string.Empty;
            return;
        }
        foreach (var ep in value.Episodes)
        {
            PodcastEpisodes.Add(new TrackRowItem(ep, ep.Key == _activePlayingKey, _podcastStore.FormatEpisodeStatus(ep)));
        }
        int totalMin = (int)Math.Round(value.Episodes.Sum(e => e.DurationSeconds) / 60.0);
        PodcastShowSummary = $"{value.Episodes.Count} episodes · {totalMin} min";
        var resumeEp = _podcastStore.PickResumeEpisode(value);
        if (resumeEp is not null)
        {
            SelectedPodcastEpisode = PodcastEpisodes.FirstOrDefault(r => r.Track.Key == resumeEp.Key);
        }
    }

    [RelayCommand]
    private void CycleTimeDisplayMode()
    {
        _timeDisplayMode = _timeDisplayMode switch
        {
            TimeDisplayMode.ElapsedOverTotal => TimeDisplayMode.RemainingOverTotal,
            TimeDisplayMode.RemainingOverTotal => TimeDisplayMode.ElapsedOnly,
            _ => TimeDisplayMode.ElapsedOverTotal,
        };
        _settings.TimeDisplayMode = _timeDisplayMode switch
        {
            TimeDisplayMode.RemainingOverTotal => "remaining",
            TimeDisplayMode.ElapsedOnly => "elapsedOnly",
            _ => "elapsed",
        };
        SaveSettings();
        UpdateTimeDisplay(SeekPosition, SeekMaximum);
    }

    [RelayCommand]
    private void ToggleInfoDrawer() => IsInfoDrawerOpen = !IsInfoDrawerOpen;

    [RelayCommand]
    private void ToggleTheme()
    {
        _settings.Theme = ThemeService.Toggle();
        SaveSettings();
    }

    [RelayCommand]
    private void OpenDataFolder() => PlatformLauncher.OpenPathOrUrl(_paths.NextRoot);

    [RelayCommand]
    private void OpenUpstreamRepo() =>
        PlatformLauncher.OpenPathOrUrl("https://github.com/Albotterin/AWC_from_RPF9_Extractor");

    [RelayCommand]
    private void OpenCreditsFile()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            string cand = Path.Combine(dir, "CREDITS.md");
            if (File.Exists(cand))
            {
                PlatformLauncher.OpenPathOrUrl(cand);
                return;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        PlatformLauncher.OpenPathOrUrl("https://github.com/Albotterin/AWC_from_RPF9_Extractor");
    }

    [RelayCommand]
    private async Task ExtractMissingLogosAsync()
    {
        if (string.IsNullOrWhiteSpace(TtpfPath) || !File.Exists(TtpfPath))
        {
            StatusText = "Select ttdb_ui.ttpf first.";
            return;
        }
        IsBusy = true;
        StatusText = "Extracting station logos from ttdb_ui.ttpf…";
        try
        {
            int count = await Task.Run(() => Awc.Core.Textures.StationLogoCatalog.ExtractMissingLogos(
                TtpfPath, _paths, p => Dispatcher.UIThread.Post(() => ProgressValue = p)));
            ApplyRadioIndex(_radioIndex);
            StatusText = count > 0 ? $"Extracted {count} station logo(s)." : "All station logos are already extracted.";
        }
        catch (Exception ex)
        {
            StatusText = $"Logo extraction error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ReimportLegacyData()
    {
        var rec = LegacyDataMigrator.RunIfNeeded(_paths, force: true);
        LoadInitialStationIndex();
        if (rec is { MigratedItems.Count: > 0 })
        {
            string details = string.Join(", ", rec.MigratedItems);
            CrashLogger.LogInfo($"Legacy migration completed: {details}");
            StatusText = $"Migrated {rec.MigratedItems.Count} file group(s): {details}";
        }
        else
        {
            StatusText = "No legacy Python AWC-Tool data found.";
        }
    }

    private void PersistCurrentPodcastPosition()
    {
        if (_activePodcastEpisode is not null && _activeMode == ActivePlaybackMode.Podcast && _audioHost.HasTrack)
        {
            _podcastStore.SetPosition(_activePodcastEpisode, _audioHost.PositionSeconds, _activePodcastShowName);
            _podcastStore.SaveTo(_settings, _paths);
        }
    }

    [RelayCommand]
    private void TogglePlayPause()
    {
        if (IsPlaying)
        {
            PersistCurrentPodcastPosition();
            _audioHost.Pause();
            IsPlaying = false;
            StatusText = I18n.Tr("st_paused");
            return;
        }

        if (SelectedTabIndex == 0)
        {
            // Live Radio always resumes live at the current UTC programme position
            TuneLiveStation(playAudio: true);
        }
        else if (_audioHost.IsPaused && ((SelectedTabIndex == 1 && _activeMode == ActivePlaybackMode.OnDemand) || (SelectedTabIndex == 2 && _activeMode == ActivePlaybackMode.Podcast)))
        {
            _audioHost.Resume();
            IsPlaying = true;
            StatusText = I18n.Tr("st_playing");
        }
        else if (SelectedTabIndex == 1 && SelectedOnDemandTrack is not null)
        {
            PlayOnDemandTrack(SelectedOnDemandTrack.Track);
        }
        else if (SelectedTabIndex == 2 && SelectedPodcastEpisode is not null)
        {
            PlayPodcastEpisode(SelectedPodcastEpisode.Track);
        }
    }

    [RelayCommand]
    private void PreviousStation() => StepStation(-1);

    [RelayCommand]
    private void NextStation() => StepStation(1);

    public void StepStation(int delta)
    {
        if (Stations.Count == 0) return;
        int idx = SelectedStation is null ? 0 : Stations.IndexOf(SelectedStation);
        int next = (idx + delta + Stations.Count) % Stations.Count;
        SelectedStation = Stations[next];
    }

    public void PlayOnDemandTrack(RadioTrackEntry track)
    {
        PersistCurrentPodcastPosition();
        _activePodcastEpisode = null;
        _activeMode = ActivePlaybackMode.OnDemand;
        CanSeekCurrentTrack = true;
        var entries = OnDemandTracks.Select(r => r.Track).ToList();
        int idx = entries.IndexOf(track);
        _musicQueue.SetQueue(entries, Math.Max(0, idx));
        var nextUp = _musicQueue.PeekNext();
        UpNextText = nextUp is not null ? $"Up next: {nextUp.Artist} — {nextUp.Title}" : string.Empty;
        PlayTrackDirectly(track, startSeconds: 0.0, isSpeech: false, fadeIn: null, fadeOut: null);
    }

    [RelayCommand]
    private void NextOnDemandTrack() => AdvanceOnDemandTrack(manual: true);

    private void AdvanceOnDemandTrack(bool manual)
    {
        var next = _musicQueue.Next(manual);
        if (next is not null)
        {
            _activeMode = ActivePlaybackMode.OnDemand;
            CanSeekCurrentTrack = true;
            SelectedOnDemandTrack = OnDemandTracks.FirstOrDefault(r => r.Track.Key == next.Key);
            var up = _musicQueue.PeekNext();
            UpNextText = up is not null ? $"Up next: {up.Artist} — {up.Title}" : string.Empty;
            PlayTrackDirectly(next, 0.0, false, null, null);
        }
        else
        {
            IsPlaying = false;
        }
    }

    [RelayCommand]
    private void PreviousOnDemandTrack()
    {
        // Match Python awc_radio_music.py:285-287: restart current track if > 3s into playback
        if (_activeMode == ActivePlaybackMode.OnDemand && _audioHost.HasTrack && _audioHost.PositionSeconds > 3.0)
        {
            SeekTo(0.0);
            return;
        }

        var prev = _musicQueue.Previous();
        if (prev is not null)
        {
            _activeMode = ActivePlaybackMode.OnDemand;
            CanSeekCurrentTrack = true;
            SelectedOnDemandTrack = OnDemandTracks.FirstOrDefault(r => r.Track.Key == prev.Key);
            var up = _musicQueue.PeekNext();
            UpNextText = up is not null ? $"Up next: {up.Artist} — {up.Title}" : string.Empty;
            PlayTrackDirectly(prev, 0.0, false, null, null);
        }
    }

    public void PlayPodcastEpisode(RadioTrackEntry episode)
    {
        PersistCurrentPodcastPosition();
        _activePodcastEpisode = episode;
        _activePodcastShowName = SelectedPodcast?.Name ?? string.Empty;
        _activeMode = ActivePlaybackMode.Podcast;
        CanSeekCurrentTrack = true;
        _lastPodcastAutoSaveUtc = DateTimeOffset.UtcNow;
        double resume = _podcastStore.GetResumePosition(episode);
        PlayTrackDirectly(episode, resume, isSpeech: true, fadeIn: null, fadeOut: null);
    }

    [RelayCommand]
    private void PreviousPodcastEpisode()
    {
        if (SelectedPodcast is null || SelectedPodcast.Episodes.Count == 0) return;
        int idx = _activePodcastEpisode is not null
            ? SelectedPodcast.Episodes.FindIndex(e => e.Key == _activePodcastEpisode.Key)
            : (SelectedPodcastEpisode is not null ? PodcastEpisodes.IndexOf(SelectedPodcastEpisode) : 0);
        if (idx > 0)
        {
            var ep = SelectedPodcast.Episodes[idx - 1];
            SelectedPodcastEpisode = PodcastEpisodes.FirstOrDefault(r => r.Track.Key == ep.Key);
            PlayPodcastEpisode(ep);
        }
    }

    [RelayCommand]
    private void NextPodcastEpisode()
    {
        if (SelectedPodcast is null || SelectedPodcast.Episodes.Count == 0) return;
        int idx = _activePodcastEpisode is not null
            ? SelectedPodcast.Episodes.FindIndex(e => e.Key == _activePodcastEpisode.Key)
            : (SelectedPodcastEpisode is not null ? PodcastEpisodes.IndexOf(SelectedPodcastEpisode) : -1);
        if (idx >= 0 && idx + 1 < SelectedPodcast.Episodes.Count)
        {
            var ep = SelectedPodcast.Episodes[idx + 1];
            SelectedPodcastEpisode = PodcastEpisodes.FirstOrDefault(r => r.Track.Key == ep.Key);
            PlayPodcastEpisode(ep);
        }
    }

    [RelayCommand]
    private void PodcastJumpBack() => JumpPodcast(PodcastPositionStore.JumpBackSeconds);

    [RelayCommand]
    private void PodcastJumpForward() => JumpPodcast(PodcastPositionStore.JumpForwardSeconds);

    public void SeekTo(double seconds)
    {
        if (!CanSeekCurrentTrack) return;
        _audioHost.Seek(seconds);
        if (_activePodcastEpisode is not null && _activeMode == ActivePlaybackMode.Podcast)
        {
            _podcastStore.SetPosition(_activePodcastEpisode, seconds, _activePodcastShowName);
            _podcastStore.SaveTo(_settings, _paths);
        }
    }

    [RelayCommand]
    private void SelectAllPacks()
    {
        foreach (var p in AvailablePacks) p.IsSelected = true;
    }

    [RelayCommand]
    private void SelectNoPacks()
    {
        foreach (var p in AvailablePacks) p.IsSelected = false;
    }

    [RelayCommand]
    private void SelectNewAndChangedPacks()
    {
        foreach (var p in AvailablePacks) p.IsSelected = !p.Status.Equals("up to date", StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshAvailablePacks()
    {
        AvailablePacks.Clear();
        var scoreCache = Awc.Core.Score.ScoreEngine.LoadCache(_paths);
        foreach (var desc in AndroidPackExporter.InspectPacks(_radioIndex, scoreCache, PackOutputFolder))
        {
            AvailablePacks.Add(new SelectablePackItem(desc, !desc.Status.Equals("up to date", StringComparison.OrdinalIgnoreCase)));
        }
    }

    [RelayCommand]
    private async Task ExportAndroidPacksAsync()
    {
        if (IsBusy || string.IsNullOrWhiteSpace(PackOutputFolder))
        {
            return;
        }

        var selectedIds = AvailablePacks.Count > 0
            ? AvailablePacks.Where(p => p.IsSelected).Select(p => p.Id).ToHashSet(StringComparer.Ordinal)
            : null;
        if (selectedIds is { Count: 0 })
        {
            StatusText = "Select at least one pack to export.";
            return;
        }

        _workCts?.Cancel();
        _workCts = new CancellationTokenSource();
        var ct = _workCts.Token;
        IsBusy = true;
        ProgressValue = 0;
        StatusText = "Exporting Android AWCPACK1 packs…";

        try
        {
            var scoreCache = Awc.Core.Score.ScoreEngine.LoadCache(_paths);
            int written = await Task.Run(() =>
                AndroidPackExporter.ExportAll(
                    RpfPath,
                    _radioIndex,
                    scoreCache,
                    PackOutputFolder,
                    _paths,
                    (p, msg) => Dispatcher.UIThread.Post(() =>
                    {
                        ProgressValue = p;
                        StatusText = msg;
                    }),
                    ct,
                    selectedIds), ct);

            RefreshAvailablePacks();
            StatusText = $"Exported {written} Android pack(s) to {PackOutputFolder}.";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            StatusText = $"Pack export error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CancelWork() => _workCts?.Cancel();

    private void JumpPodcast(double deltaSeconds)
    {
        if (_activePodcastEpisode is null) return;
        double next = PodcastPositionStore.ClampJump(_audioHost.PositionSeconds, deltaSeconds, _audioHost.DurationSeconds);
        SeekTo(next);
    }

    private void TuneLiveStation(bool playAudio, bool crossfadeHandover = false)
    {
        if (_activeSchedule is null) return;
        var (item, offset) = _activeSchedule.GetCurrentItem(DateTimeOffset.UtcNow);
        if (item is null) return;

        var activeSeg = RadioStationSchedule.GetSegmentAt(item.Track, offset);
        NowPlayingTitle = activeSeg?.Title ?? (string.IsNullOrWhiteSpace(item.Track.Title) ? item.Track.Key : item.Track.Title);
        NowPlayingArtist = activeSeg?.Artist ?? item.Track.Artist;
        LiveKindBadge = item.Kind.ToUpperInvariant() switch
        {
            "AD" => "ADVERT",
            var k => k,
        };
        _currentLiveDurationSeconds = Math.Max(1.0, item.OnAirSeconds);
        var voices = _activeSchedule.GetVoices(item);
        var talkOver = _activeSchedule.GetTalkOverSpans(item);
        var bedTrack = _activeSchedule.GetMusicBed(item);

        NowPlayingMeta = $"{SelectedStation?.Name}  •  {LiveKindBadge}  •  Cue {item.Track.CueInSeconds:F2}s";
        UpdateMetadataDrawer(item, voices, talkOver, bedTrack);

        if (!playAudio)
        {
            if (item.Track.Headroom == 0 && !string.IsNullOrWhiteSpace(RpfPath) && File.Exists(RpfPath))
            {
                string rpf = RpfPath;
                _ = Task.Run(() =>
                {
                    try
                    {
                        long? len = item.Track.Length > 0 ? item.Track.Length : null;
                        var awc = new AwcFile(rpf, item.Track.BaseOffset, len);
                        if (item.Track.StreamIndex < awc.Streams.Count)
                        {
                            short hr = awc.Streams[item.Track.StreamIndex].Headroom;
                            if (hr != 0)
                            {
                                item.Track.Headroom = hr;
                                Dispatcher.UIThread.Post(() => UpdateMetadataDrawer(item, voices, talkOver, bedTrack));
                            }
                        }
                    }
                    catch { /* ignore preview header read error */ }
                });
            }
            return;
        }
        PersistCurrentPodcastPosition();
        _activePodcastEpisode = null;
        _activeMode = ActivePlaybackMode.LiveRadio;
        CanSeekCurrentTrack = false;
        _currentLiveTrackKey = item.Track.Key;

        FadeSpec? fi = item.FadeIn is { } f1 ? new FadeSpec(f1.StartSeconds, f1.DurationSeconds, f1.CurveShape) : null;
        FadeSpec? fo = item.FadeOut is { } f2 ? new FadeSpec(f2.StartSeconds, f2.DurationSeconds, f2.CurveShape) : null;
        var extraDucks = talkOver.Select(s => new DuckWindow(s.StartSeconds, s.EndSeconds)).ToList();

        _ = PlayLiveDeckItemAsync(item, offset, fi, fo, voices, bedTrack, extraDucks, talkOver, crossfadeHandover);
    }

    private void UpdateMetadataDrawer(
        ScheduledRadioItem item,
        List<ScheduledVoiceOverlay> voices,
        List<(double StartSeconds, double EndSeconds)> talkOver,
        RadioTrackEntry? bedTrack)
    {
        DrawerTrackRows.Clear();
        DrawerTrackRows.Add(new MetadataRow("STATION", SelectedStation?.Name ?? "—"));
        DrawerTrackRows.Add(new MetadataRow("TITLE", NowPlayingTitle));
        if (!string.IsNullOrWhiteSpace(NowPlayingArtist))
            DrawerTrackRows.Add(new MetadataRow("ARTIST", NowPlayingArtist));
        DrawerTrackRows.Add(new MetadataRow("CATEGORY", $"{item.Kind} ({item.Category})"));

        double gainDb = -item.Track.Headroom / 100.0;
        DrawerMixingRows.Clear();
        DrawerMixingRows.Add(new MetadataRow("STREAM ID", $"0x{item.Track.StreamId:X8}", IsMonospace: true));
        DrawerMixingRows.Add(new MetadataRow("BASE OFFSET", $"0x{item.Track.BaseOffset:X}", IsMonospace: true));
        DrawerMixingRows.Add(new MetadataRow("HEADROOM", $"{item.Track.Headroom} cB ({gainDb:+0.00;-0.00;0.00} dB)", IsMonospace: true));
        DrawerMixingRows.Add(new MetadataRow("CUE-IN", $"{item.Track.CueInSeconds:F2} s", IsMonospace: true));
        if (item.FadeIn is { } fi)
            DrawerMixingRows.Add(new MetadataRow("FADE IN", $"{fi.DurationSeconds:F2}s @ {fi.StartSeconds:F2}s", IsMonospace: true));
        if (item.FadeOut is { } fo)
            DrawerMixingRows.Add(new MetadataRow("FADE OUT", $"{fo.DurationSeconds:F2}s @ {fo.StartSeconds:F2}s", IsMonospace: true));
        DrawerMixingRows.Add(new MetadataRow("LIVE WINDOW", $"{DateTimeOffset.FromUnixTimeSeconds((long)item.UnixStartSeconds).ToLocalTime():HH:mm:ss} → {DateTimeOffset.FromUnixTimeSeconds((long)(item.UnixStartSeconds + item.OnAirSeconds)).ToLocalTime():HH:mm:ss}", IsMonospace: true));
        DrawerMixingRows.Add(new MetadataRow("DJ OVERLAYS", voices.Count > 0 ? $"{voices.Count} scheduled" : "None"));
        DrawerMixingRows.Add(new MetadataRow("TALK-OVER DUCK", talkOver.Count > 0 ? $"{talkOver.Count} span(s)" : "None"));
        DrawerMixingRows.Add(new MetadataRow("MUSIC BED", bedTrack is not null ? (string.IsNullOrWhiteSpace(bedTrack.Title) ? bedTrack.Key : bedTrack.Title) : "None"));
        if (item.Track.Chapters.Count > 0)
            DrawerMixingRows.Add(new MetadataRow("CUES / CHAPTERS", $"{item.Track.Chapters.Count} markers"));
        DrawerArchivePath = RpfPath;
    }

    public string BuildDrawerJson()
    {
        var payload = new Dictionary<string, object?>
        {
            ["track"] = DrawerTrackRows.ToDictionary(r => r.Label, r => r.Value),
            ["mixing"] = DrawerMixingRows.ToDictionary(r => r.Label, r => r.Value),
            ["archive"] = DrawerArchivePath,
        };
        return System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private void UpdateMetadataDrawerForTrack(RadioTrackEntry track, string modeLabel)
    {
        DrawerTrackRows.Clear();
        if (!string.IsNullOrWhiteSpace(track.Station))
            DrawerTrackRows.Add(new MetadataRow("STATION / SHOW", track.Station));
        DrawerTrackRows.Add(new MetadataRow("TITLE", string.IsNullOrWhiteSpace(track.Title) ? track.Key : track.Title));
        if (!string.IsNullOrWhiteSpace(track.Artist))
            DrawerTrackRows.Add(new MetadataRow("ARTIST", track.Artist));
        DrawerTrackRows.Add(new MetadataRow("MODE", modeLabel));

        double gainDb = -track.Headroom / 100.0;
        DrawerMixingRows.Clear();
        DrawerMixingRows.Add(new MetadataRow("STREAM ID", $"0x{track.StreamId:X8}", IsMonospace: true));
        DrawerMixingRows.Add(new MetadataRow("HEADROOM", $"{track.Headroom} cB ({gainDb:+0.00;-0.00;0.00} dB)", IsMonospace: true));
        DrawerMixingRows.Add(new MetadataRow("LENGTH", track.DurationText, IsMonospace: true));
        DrawerMixingRows.Add(new MetadataRow("CUE-IN", $"{track.CueInSeconds:F2} s", IsMonospace: true));
        DrawerArchivePath = RpfPath;
    }

    private async Task PlayLiveDeckItemAsync(
        ScheduledRadioItem item,
        double startSeconds,
        FadeSpec? fadeIn,
        FadeSpec? fadeOut,
        List<ScheduledVoiceOverlay> scheduledVoices,
        RadioTrackEntry? bedTrack,
        List<DuckWindow> extraDuckWindows,
        List<(double StartSeconds, double EndSeconds)> talkOver,
        bool queueOntoExistingDualDeck)
    {
        if (string.IsNullOrWhiteSpace(RpfPath) || !File.Exists(RpfPath))
        {
            StatusText = "Configure audio.rpf in Settings to play audio from the archive.";
            return;
        }

        string rpf = RpfPath;
        bool useHeadroom = ApplyHeadroom;
        try
        {
            var (mixed, realHeadroom) = await Task.Run(() =>
            {
                var (opus, hr) = CreateTrackAudioProvider(rpf, item.Track, useHeadroom);

                AwcOpusDataProvider? bedProvider = null;
                if (bedTrack is not null)
                {
                    try
                    {
                        long? bedLen = bedTrack.Length > 0 ? bedTrack.Length : null;
                        var bedAwc = new AwcFile(rpf, bedTrack.BaseOffset, bedLen);
                        var bedPkt = new MusicOpusPacketSource(bedAwc, bedTrack.StreamIndex, applyHeadroom: useHeadroom);
                        bedProvider = new AwcOpusDataProvider(bedPkt, ownsSource: true);
                    }
                    catch { /* ignore unreadable bed */ }
                }

                var overlays = new List<VoiceOverlay>();
                foreach (var sv in scheduledVoices)
                {
                    try
                    {
                        var spPkt = new SpeechClipOpusPacketSource(rpf, sv.Clip.BankOffset, sv.Clip.StreamIndex, applyHeadroom: useHeadroom);
                        var spProv = new AwcOpusDataProvider(spPkt, ownsSource: true);
                        overlays.Add(new VoiceOverlay(sv.StartInItemSeconds, spProv, ownsProvider: true));
                    }
                    catch { /* ignore unreadable speech clip */ }
                }

                var provider = new RadioItemMixProvider(
                    opus,
                    isSpeech: item.IsSpeech,
                    fadeIn: fadeIn,
                    fadeOut: fadeOut,
                    voiceOverlays: overlays,
                    musicBed: bedProvider,
                    maxDurationSeconds: item.OnAirSeconds,
                    ownsPrimary: true,
                    ownsBed: true,
                    extraDuckWindows: extraDuckWindows);

                return (provider, hr);
            });

            item.Track.Headroom = realHeadroom;
            UpdateMetadataDrawer(item, scheduledVoices, talkOver, bedTrack);

            if (!queueOntoExistingDualDeck || _liveDualDeck is null || _liveDualDeck.IsDisposed)
            {
                _liveDualDeck = new DualDeckRadioProvider();
                _liveDualDeck.ReplaceAll(mixed, startSeconds, ownsProvider: true);
                _audioHost.Play(_liveDualDeck, 0.0, ownsProvider: true);
            }
            else
            {
                _liveDualDeck.QueueDeck(mixed, startSeconds, ownsProvider: true);
            }

            SeekMaximum = Math.Max(1.0, item.OnAirSeconds);
            SetActivePlayingKey(item.Track.Key);
            PlayerNowPlaying = string.IsNullOrWhiteSpace(NowPlayingArtist)
                ? $"{NowPlayingTitle}  •  {SelectedStation?.Name}"
                : $"{NowPlayingArtist} – {NowPlayingTitle}  •  {SelectedStation?.Name}";
            PlayerStatusPrefix = "Now Playing:";
            IsPlaying = true;
            StatusText = string.Empty;
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("PlayLiveDeckItemAsync", ex);
            StatusText = $"Playback error: {ex.Message}";
        }
    }

    private void PlayTrackDirectly(RadioTrackEntry track, double startSeconds, bool isSpeech, FadeSpec? fadeIn, FadeSpec? fadeOut) =>
        _ = PlayTrackDirectlyAsync(track, startSeconds, isSpeech, fadeIn, fadeOut);

    private static (SoundFlow.Interfaces.ISoundDataProvider Provider, short Headroom) CreateTrackAudioProvider(
        string rpfPath,
        RadioTrackEntry track,
        bool useHeadroom)
    {
        if (track.Parts.Count > 1)
        {
            var segs = new List<BranchSegment>(track.Parts.Count);
            short firstHr = 0;
            for (int i = 0; i < track.Parts.Count; i++)
            {
                var pt = track.Parts[i];
                var awc = new AwcFile(rpfPath, pt.BaseOffset, null);
                if (i == 0 && pt.StreamIndex < awc.Streams.Count) firstHr = awc.Streams[pt.StreamIndex].Headroom;
                var pkt = new MusicOpusPacketSource(awc, pt.StreamIndex, applyHeadroom: useHeadroom);
                segs.Add(new BranchSegment($"Part {i + 1}", new AwcOpusDataProvider(pkt, ownsSource: true), ownsProvider: true));
            }
            return (new SequentialBranchDataProvider(segs), firstHr);
        }

        long? sliceLen = track.Length > 0 ? track.Length : null;
        var mainAwc = new AwcFile(rpfPath, track.BaseOffset, sliceLen);
        short hr = track.StreamIndex < mainAwc.Streams.Count ? mainAwc.Streams[track.StreamIndex].Headroom : (short)0;

        if (track.Stems.Count > 1)
        {
            var stemChannels = new List<StemChannel>(track.Stems.Count);
            for (int idx = 0; idx < track.Stems.Count; idx++)
            {
                var pkt = new MusicOpusPacketSource(mainAwc, track.Stems[idx], applyHeadroom: useHeadroom);
                stemChannels.Add(new StemChannel($"Layer {idx + 1}", new AwcOpusDataProvider(pkt, ownsSource: true)));
            }
            return (new MultiStemDataProvider(stemChannels), hr);
        }

        var mainPkt = new MusicOpusPacketSource(mainAwc, track.StreamIndex, applyHeadroom: useHeadroom);
        return (new AwcOpusDataProvider(mainPkt, ownsSource: true), hr);
    }

    private async Task PlayTrackDirectlyAsync(RadioTrackEntry track, double startSeconds, bool isSpeech, FadeSpec? fadeIn, FadeSpec? fadeOut)
    {
        if (string.IsNullOrWhiteSpace(RpfPath) || !File.Exists(RpfPath))
        {
            StatusText = "Configure audio.rpf in Settings to play audio from the archive.";
            return;
        }

        string rpf = RpfPath;
        bool useHeadroom = ApplyHeadroom;
        double effectiveStart = track.Cut.Count >= 2 && track.Cut[1] > track.Cut[0]
            ? track.Cut[0] + startSeconds
            : startSeconds;
        try
        {
            var (mixed, realHeadroom) = await Task.Run(() =>
            {
                var (primary, hr) = CreateTrackAudioProvider(rpf, track, useHeadroom);
                var prov = new RadioItemMixProvider(primary, isSpeech: isSpeech, fadeIn: fadeIn, fadeOut: fadeOut, ownsPrimary: true);
                return (prov, hr);
            });

            track.Headroom = realHeadroom;
            UpdateMetadataDrawerForTrack(track, isSpeech ? "podcast" : "on-demand");
            _audioHost.Play(mixed, effectiveStart, ownsProvider: true);
            SeekMaximum = Math.Max(1.0, _audioHost.DurationSeconds);
            SetActivePlayingKey(track.Key);
            string label = string.IsNullOrWhiteSpace(track.Artist)
                ? track.Title
                : $"{track.Artist} – {track.Title}";
            PlayerNowPlaying = string.IsNullOrWhiteSpace(track.Station)
                ? label
                : $"{label}  •  {track.Station}";
            PlayerStatusPrefix = "Now Playing:";
            IsPlaying = true;
            StatusText = string.Empty;
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("PlayTrackDirectlyAsync", ex);
            StatusText = $"Playback error: {ex.Message}";
        }
    }

    partial void OnVerboseLoggingChanged(bool value)
    {
        CrashLogger.VerboseEnabled = value;
        _settings.VerboseLogging = value;
        SaveSettings();
    }

    [RelayCommand]
    private void OpenLogFile()
    {
        if (!string.IsNullOrEmpty(CrashLogger.LogFilePath) && File.Exists(CrashLogger.LogFilePath))
            PlatformLauncher.OpenPathOrUrl(CrashLogger.LogFilePath);
        else
            PlatformLauncher.OpenPathOrUrl(_paths.LogsDir);
    }

    [RelayCommand]
    private void ClearLog()
    {
        CrashLogger.ClearBuffer();
        LogText = string.Empty;
    }

    public void RefreshLogText() =>
        LogText = string.Join(Environment.NewLine, CrashLogger.GetRecentLines());

    public void RefreshAudioDebug()
    {
        var snap = _audioHost.GetDebugSnapshot();
        DebugPeakLeft = Math.Clamp(snap.PeakLeft, 0.0f, 1.0f);
        DebugPeakRight = Math.Clamp(snap.PeakRight, 0.0f, 1.0f);
        DebugMeterLeftText = $"{snap.RmsLeftDb:F1} dBFS (pk {snap.PeakLeft:F2})";
        DebugMeterRightText = $"{snap.RmsRightDb:F1} dBFS (pk {snap.PeakRight:F2})";
        DebugDeviceHeader = $"{snap.DeviceName}" + (snap.IsDefaultDevice ? "  (Default)" : string.Empty);
        SpectrumText = snap.Spectrum is { Count: > 0 }
            ? string.Join(' ', snap.Spectrum.Select(v => new[] { '▁', '▂', '▃', '▄', '▅', '▆', '▇', '█' }[Math.Clamp((int)(v * 7.99), 0, 7)]))
            : string.Empty;

        DebugPipelineRows.Clear();
        DebugPipelineRows.Add(new MetadataRow("BACKEND", snap.Backend, true));
        DebugPipelineRows.Add(new MetadataRow("DEVICE STATE", snap.IsDeviceRunning ? "Running" : "Idle", true));
        DebugPipelineRows.Add(new MetadataRow("OUTPUT FORMAT", snap.PipelineFormat, true));
        DebugPipelineRows.Add(new MetadataRow("PLAYER STATE", snap.PlaybackState, true));
        DebugPipelineRows.Add(new MetadataRow("DATA PROVIDER", snap.ProviderName, true));
        DebugPipelineRows.Add(new MetadataRow("ACTIVE DECKS", snap.ActiveDeckCount.ToString(), true));
        DebugPipelineRows.Add(new MetadataRow("CALLBACK BUFFER", snap.LastCallbackFrames > 0 ? $"{snap.LastCallbackFrames} frames ({snap.LastCallbackFrames / 48.0:F1} ms)" : "—", true));
        DebugPipelineRows.Add(new MetadataRow("POSITION (SAMPLES)", $"{snap.PositionSamples:N0}", true));
        DebugPipelineRows.Add(new MetadataRow("VOLUME", $"{snap.Volume * 100:F0}%", true));
        DebugPipelineRows.Add(new MetadataRow("CLIPPING", snap.Clipped ? "YES (Soft-limited)" : "None", true));

        if (DebugSupportedFormats.Count != snap.SupportedFormats.Count)
        {
            DebugSupportedFormats.Clear();
            foreach (var f in snap.SupportedFormats)
            {
                DebugSupportedFormats.Add(f);
            }
        }
    }

    private void LoadAudioDevices()
    {
        AudioDevices.Clear();
        AudioDevices.Add("System Default");
        try
        {
            foreach (string name in _audioHost.GetPlaybackDeviceNames())
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    AudioDevices.Add(name);
                }
            }
        }
        catch
        {
            // Ignore device enumeration errors on headless hosts
        }

        if (!string.IsNullOrWhiteSpace(_settings.AudioDeviceName) && AudioDevices.Contains(_settings.AudioDeviceName))
        {
            SelectedAudioDevice = _settings.AudioDeviceName;
        }
        else
        {
            SelectedAudioDevice = "System Default";
        }
    }

    private void OnAudioTrackEnded()
    {
        if (!IsPlaying) return;
        if (_activeMode == ActivePlaybackMode.LiveRadio)
        {
            TuneLiveStation(playAudio: true);
        }
        else if (_activeMode == ActivePlaybackMode.OnDemand)
        {
            AdvanceOnDemandTrack(manual: false);
        }
        else if (_activeMode == ActivePlaybackMode.Podcast)
        {
            if (_activePodcastEpisode is not null)
            {
                _podcastStore.MarkHeard(_activePodcastEpisode, _activePodcastShowName);
                _podcastStore.SaveTo(_settings, _paths);
                // Auto-advance to next episode if available
                var show = Podcasts.FirstOrDefault(p => p.Name.Equals(_activePodcastShowName, StringComparison.OrdinalIgnoreCase));
                if (show is not null)
                {
                    int idx = show.Episodes.FindIndex(e => e.Key == _activePodcastEpisode.Key);
                    if (idx >= 0 && idx + 1 < show.Episodes.Count)
                    {
                        var nextEp = show.Episodes[idx + 1];
                        SelectedPodcastEpisode = PodcastEpisodes.FirstOrDefault(r => r.Track.Key == nextEp.Key);
                        PlayPodcastEpisode(nextEp);
                        return;
                    }
                }
            }
            IsPlaying = false;
        }
        else
        {
            IsPlaying = false;
        }
    }

    private void OnClockTick(object? sender, EventArgs e)
    {
        UtcClockDisplay = $"UTC {DateTimeOffset.UtcNow:HH:mm:ss}";

        // Periodic 5-second podcast position auto-save
        if (_activeMode == ActivePlaybackMode.Podcast && IsPlaying && _activePodcastEpisode is not null && _audioHost.HasTrack)
        {
            if ((DateTimeOffset.UtcNow - _lastPodcastAutoSaveUtc).TotalSeconds >= 5.0)
            {
                _lastPodcastAutoSaveUtc = DateTimeOffset.UtcNow;
                _podcastStore.SetPosition(_activePodcastEpisode, _audioHost.PositionSeconds, _activePodcastShowName);
                _podcastStore.SaveTo(_settings, _paths);
            }
        }

        if (_activeMode == ActivePlaybackMode.LiveRadio)
        {
            if (_activeSchedule is not null)
            {
                var (cur, offset) = _activeSchedule.GetCurrentItem(DateTimeOffset.UtcNow);
                if (cur is not null)
                {
                    double dur = Math.Max(1.0, cur.OnAirSeconds);
                    SeekMaximum = dur;
                    SeekPosition = Math.Clamp(offset, 0.0, dur);
                    UpdateTimeDisplay(SeekPosition, dur);
                }
            }
        }
        else if (_audioHost.HasTrack && !IsDraggingSeek)
        {
            double pos = _audioHost.PositionSeconds;
            double dur = _audioHost.DurationSeconds;
            SeekMaximum = Math.Max(1.0, dur);
            SeekPosition = Math.Clamp(pos, 0.0, SeekMaximum);
            UpdateTimeDisplay(pos, dur);
        }

        if (_activeSchedule is not null && (_activeMode == ActivePlaybackMode.LiveRadio || SelectedTabIndex == 0))
        {
            var (cur, offset) = _activeSchedule.GetCurrentItem(DateTimeOffset.UtcNow);
            if (cur is not null)
            {
                if (cur.Track.Key != _currentLiveTrackKey)
                {
                    RefreshLiveEpg();
                    if (IsPlaying && _activeMode == ActivePlaybackMode.LiveRadio)
                    {
                        TuneLiveStation(playAudio: true, crossfadeHandover: true);
                    }
                    else if (!IsPlaying)
                    {
                        TuneLiveStation(playAudio: false);
                    }
                }
                else if (cur.Track.Chapters.Count > 0)
                {
                    var seg = RadioStationSchedule.GetSegmentAt(cur.Track, offset);
                    if (seg is not null)
                    {
                        NowPlayingTitle = seg.Title;
                        NowPlayingArtist = seg.Artist;
                    }
                }
            }
        }
    }

    private void RefreshLiveEpg()
    {
        LiveEpg.Clear();
        if (_activeSchedule is null) return;
        foreach (var entry in _activeSchedule.GetUpcomingEpg(DateTimeOffset.Now, 25))
        {
            LiveEpg.Add(entry);
        }
    }

    private void RefreshOnDemandTracks()
    {
        OnDemandTracks.Clear();
        var source = SelectedPlaylist?.Tracks ?? [];
        var filtered = OnDemandCatalog.FilterAndSort(source, OnDemandSearch, MusicSortField.Artist);
        foreach (var t in filtered)
        {
            OnDemandTracks.Add(new TrackRowItem(t, t.Key == _activePlayingKey));
        }
        int totalMin = (int)Math.Round(filtered.Sum(t => t.DurationSeconds) / 60.0);
        OnDemandSummaryText = $"{filtered.Count} songs · {totalMin} min";
    }

    private void SetActivePlayingKey(string key)
    {
        _activePlayingKey = key;
        foreach (var row in OnDemandTracks) row.IsNowPlaying = row.Track.Key == key;
        foreach (var row in PodcastEpisodes) row.IsNowPlaying = row.Track.Key == key;
    }

    private void UpdateTimeDisplay(double pos, double dur)
    {
        double rem = Math.Max(0.0, dur - pos);
        TimeDisplay = _timeDisplayMode switch
        {
            TimeDisplayMode.RemainingOverTotal => $"-{FormatClock(rem)} / {FormatClock(dur)}",
            TimeDisplayMode.ElapsedOnly => FormatClock(pos),
            _ => $"{FormatClock(pos)} / {FormatClock(dur)}",
        };
    }

    private void UpdateScheduleSettings()
    {
        _settings.ContentAdverts = ContentAdverts;
        _settings.ContentNews = ContentNews;
        _settings.ContentDjTalk = ContentDjTalk;
        _settings.ContentTalkShows = ContentTalkShows;
        _settings.ContentJingles = ContentJingles;
        _settings.CrossfadeSeconds = CrossfadeSeconds;
        _settings.DjOverSongs = DjOverSongs;
        SaveSettings();

        if (_activeSchedule is not null)
        {
            _activeSchedule.ContentFlags = CurrentContentFlags;
            _activeSchedule.ClubCrossfadeSeconds = CrossfadeSeconds;
            _activeSchedule.DjOverSongs = DjOverSongs;
            _activeSchedule.InvalidateCache();
            RefreshLiveEpg();
            if (_activeMode == ActivePlaybackMode.LiveRadio && IsPlaying)
            {
                TuneLiveStation(playAudio: true);
            }
        }
    }

    private void LoadInitialStationIndex()
    {
        Stations.Clear();
        OnDemandPlaylists.Clear();
        Podcasts.Clear();

        _radioIndex = RadioIndexLoader.Load(_paths);
        foreach (var d in _radioIndex.Stations)
        {
            string iconPath = string.IsNullOrWhiteSpace(d.LogoPath) || !File.Exists(d.LogoPath)
                ? Awc.Core.Textures.StationLogoCatalog.ResolveIconPath(d.Name, _paths)
                : d.LogoPath;
            d.LogoPath = iconPath;
            var bmp = LogoBitmapHelper.LoadFromFile(iconPath);
            var fallback = Color.TryParse(d.AccentHex, out var c) ? c : Color.Parse("#3B2D66");
            var accent = LogoBitmapHelper.ExtractDominantColorFromBitmap(bmp, fallback);
            Stations.Add(new StationListItem(d, bmp, accent));
        }

        foreach (var pod in _radioIndex.Podcasts)
        {
            Podcasts.Add(pod);
        }

        var catalog = OnDemandCatalog.Build(_radioIndex.Stations, _radioIndex.Album, _radioIndex.Jukeboxes);
        foreach (var pl in catalog.Playlists)
        {
            OnDemandPlaylists.Add(pl);
        }
        SelectedPlaylist = OnDemandPlaylists.FirstOrDefault();

        SelectedStation = Stations.FirstOrDefault(s => s.Name.Equals(_settings.LastStation, StringComparison.OrdinalIgnoreCase))
                          ?? Stations.FirstOrDefault();
        OnPropertyChanged(nameof(NeedsSetup));
        RefreshAvailablePacks();
    }

    public void UpdateArchivePaths(string? rpf, string? ttpf)
    {
        if (!string.IsNullOrWhiteSpace(rpf))
        {
            RpfPath = rpf;
            _settings.RpfPath = rpf;
            // Auto-detect ttdb_ui.ttpf next to audio.rpf if not yet set
            if (string.IsNullOrWhiteSpace(TtpfPath))
            {
                string? dir = Path.GetDirectoryName(rpf);
                if (!string.IsNullOrEmpty(dir))
                {
                    string autoTtpf = Path.Combine(dir, "data", "ttdb", "ui", "ttdb_ui.ttpf");
                    if (File.Exists(autoTtpf))
                    {
                        TtpfPath = autoTtpf;
                        _settings.TtpfPath = autoTtpf;
                    }
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(ttpf))
        {
            TtpfPath = ttpf;
            _settings.TtpfPath = ttpf;
        }
        SaveSettings();

        if (!string.IsNullOrWhiteSpace(RpfPath) && File.Exists(RpfPath))
        {
            _ = LoadOrBuildIndexAsync();
        }
        else
        {
            StatusText = "Select audio.rpf to load stations.";
        }
    }

    [RelayCommand]
    private async Task LoadOrBuildIndexAsync() => await LoadOrBuildIndexInternalAsync(forceRebuild: true);

    private async Task LoadOrBuildIndexInternalAsync(bool forceRebuild)
    {
        if (IsBusy) return;
        if (string.IsNullOrWhiteSpace(RpfPath) || !File.Exists(RpfPath))
        {
            StatusText = "Please select a valid audio.rpf file first.";
            return;
        }

        _workCts?.Cancel();
        _workCts = new CancellationTokenSource();
        var ct = _workCts.Token;
        IsBusy = true;
        ProgressValue = 0;
        StatusText = forceRebuild ? "Rebuilding station index…" : "Loading station index…";

        try
        {
            var doc = await Task.Run(() => RadioIndexBuilder.LoadOrBuild(
                RpfPath,
                TtpfPath,
                _paths,
                (frac, msg) => Dispatcher.UIThread.Post(() =>
                {
                    ProgressValue = frac;
                    StatusText = msg;
                }),
                ct,
                forceRebuild: forceRebuild), ct);

            ApplyRadioIndex(doc);
            StatusText = doc.Stations.Count > 0
                ? $"Loaded {doc.Stations.Count} station(s), {doc.Stations.Sum(s => s.Songs.Count)} song(s)."
                : "No radio stations found in this archive.";
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("LoadOrBuildIndexAsync", ex);
            StatusText = $"Load error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyRadioIndex(RadioIndexDocument doc)
    {
        _radioIndex = doc;
        Stations.Clear();
        OnDemandPlaylists.Clear();
        Podcasts.Clear();

        foreach (var d in _radioIndex.Stations)
        {
            string iconPath = string.IsNullOrWhiteSpace(d.LogoPath) || !File.Exists(d.LogoPath)
                ? Awc.Core.Textures.StationLogoCatalog.ResolveIconPath(d.Name, _paths)
                : d.LogoPath;
            d.LogoPath = iconPath;
            var bmp = LogoBitmapHelper.LoadFromFile(iconPath);
            var fallback = Color.TryParse(d.AccentHex, out var c) ? c : Color.Parse("#3B2D66");
            var accent = LogoBitmapHelper.ExtractDominantColorFromBitmap(bmp, fallback);
            Stations.Add(new StationListItem(d, bmp, accent));
        }

        foreach (var pod in _radioIndex.Podcasts)
        {
            Podcasts.Add(pod);
        }

        var catalog = OnDemandCatalog.Build(_radioIndex.Stations, _radioIndex.Album, _radioIndex.Jukeboxes);
        foreach (var pl in catalog.Playlists)
        {
            OnDemandPlaylists.Add(pl);
        }
        SelectedPlaylist = OnDemandPlaylists.FirstOrDefault();

        SelectedStation = Stations.FirstOrDefault(s => s.Name.Equals(_settings.LastStation, StringComparison.OrdinalIgnoreCase))
                          ?? Stations.FirstOrDefault();
        OnPropertyChanged(nameof(NeedsSetup));
        RefreshAvailablePacks();
    }

    private static string FormatClock(double sec)
    {
        int s = Math.Max(0, (int)Math.Round(sec));
        return $"{s / 60}:{s % 60:D2}";
    }

    private void SaveSettings() => NextJson.Save(_paths.RadioSettingsFile, _settings);

    public void Dispose()
    {
        _clockTimer.Stop();
        _workCts?.Cancel();
        if (_activePodcastEpisode is not null && _activeMode == ActivePlaybackMode.Podcast && _audioHost.HasTrack)
        {
            _podcastStore.SetPosition(_activePodcastEpisode, _audioHost.PositionSeconds, _activePodcastShowName);
            _podcastStore.SaveTo(_settings, _paths);
        }
        _audioHost.Dispose();
    }
}

public sealed partial class SelectablePackItem : ObservableObject
{
    public string Id { get; }
    public string Name { get; }
    public string Kind { get; }
    public string FileName { get; }
    public string Status { get; }
    public int ItemCount { get; }
    public string SummaryText => $"{ItemCount} items · ~{EstimatedMb:F1} MB · {Status}";
    public double EstimatedMb { get; }

    [ObservableProperty] private bool _isSelected;

    public SelectablePackItem(PackDescriptor d, bool selected)
    {
        Id = d.Id;
        Name = d.Name;
        Kind = d.Kind;
        FileName = d.FileName;
        Status = d.Status;
        ItemCount = d.ItemCount;
        EstimatedMb = d.EstimatedMb;
        _isSelected = selected;
    }
}
