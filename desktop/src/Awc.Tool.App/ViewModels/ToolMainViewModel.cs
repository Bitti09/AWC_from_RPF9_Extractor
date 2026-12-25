using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Avalonia.Threading;
using Awc.Audio;
using Awc.Core.Audio;
using Awc.Core.Games;
using Awc.Core.Localization;
using Awc.Core.Storage;
using Awc.UI.Common.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoundFlow.Interfaces;

namespace Awc.Tool.App.ViewModels;

public sealed record GamePickerOption(string GameId, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record ToolDebugRow(string Label, string Value);
public sealed record StreamMarkerRow(string Name, string Value, string Seconds);
public sealed record StreamInfoRow(
    string CodecText,
    string ChannelsText,
    string RateText,
    string SamplesText,
    string DurationText,
    string KindText,
    List<AudioInfoRow> PluginRows,
    List<StreamMarkerRow> Markers);

public sealed partial class PluginSettingRow : ObservableObject
{
    private readonly IPluginSettingsProvider _provider;
    private readonly AppPaths _paths;

    public PluginSettingDescriptor Descriptor { get; }
    public string Key => Descriptor.Key;
    public string Label => Descriptor.Label;
    public string? Description => Descriptor.Description;
    public bool IsBool => string.Equals(Descriptor.Kind, "bool", StringComparison.OrdinalIgnoreCase);
    public bool IsFile => string.Equals(Descriptor.Kind, "file", StringComparison.OrdinalIgnoreCase);
    public bool IsPath => string.Equals(Descriptor.Kind, "path", StringComparison.OrdinalIgnoreCase);

    [ObservableProperty] private bool _boolValue;
    [ObservableProperty] private string _textValue = string.Empty;

    public PluginSettingRow(IPluginSettingsProvider provider, PluginSettingDescriptor descriptor, AppPaths paths)
    {
        _provider = provider;
        _paths = paths;
        Descriptor = descriptor;

        object? current = provider.GetSettingValue(descriptor.Key, paths);
        if (current is bool b) _boolValue = b;
        else if (current is string s) _textValue = s;
    }

    partial void OnBoolValueChanged(bool value)
    {
        if (IsBool) _provider.SetSettingValue(Key, value, _paths);
    }

    partial void OnTextValueChanged(string value)
    {
        if (!IsBool) _provider.SetSettingValue(Key, value, _paths);
    }
}

public sealed class StreamRowItem
{
    public required IGamePlugin Plugin { get; init; }
    public required IGameDataArchive Archive { get; init; }
    public required IAudioEntryHandle Handle { get; init; }
    public string GroupLabel { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string IdHex { get; init; } = string.Empty;
    public string Codec { get; init; } = string.Empty;
    public string CodecBadge { get; init; } = string.Empty;
    public string ChannelsLabel { get; init; } = string.Empty;
    public double DurationSeconds { get; init; }
    public string DurationText => FormatClock(DurationSeconds);
    public long SizeBytes { get; init; }
    public string SizeText => SizeBytes > 0 ? $"{SizeBytes / 1024.0 / 1024.0:F2} MB" : "—";
    public AwcCodecSupport Support { get; init; } = AwcCodecSupport.Supported;

    public static string FormatClock(double sec)
    {
        int s = Math.Max(0, (int)Math.Round(sec));
        return $"{s / 60}:{s % 60:D2}";
    }
}

public sealed partial class StreamGroupNode : ObservableObject
{
    public string Name { get; }
    public ObservableCollection<StreamRowItem> Children { get; } = [];
    public string CountText => Children.Count == 1 ? "1 item" : $"{Children.Count} items";
    [ObservableProperty] private bool _isExpanded = true;

    public StreamGroupNode(string name) => Name = name;
}

/// <summary>
/// Game-agnostic main ViewModel for Game Audio Tool. Routes scanning, playback, info drawer,
/// and exporting exclusively through <see cref="IGamePlugin"/>, <see cref="IGameDataArchive"/>,
/// <see cref="IGameAudioPlugin"/>, and capability interfaces gated by <see cref="GameCapabilities"/>.
/// </summary>
public sealed partial class ToolMainViewModel : ObservableObject, IDisposable
{
    private readonly AppPaths _paths;
    private readonly ToolSettingsDto _settings;
    private readonly NativeAudioHost _audioHost;
    private readonly DispatcherTimer _uiTimer;
    private readonly List<IGameDataArchive> _openArchives = [];
    private readonly List<StreamRowItem> _allStreams = [];
    private readonly string? _ffmpegPath;
    private CancellationTokenSource? _workCts;

    public LocalizationProxy Loc { get; } = LocalizationProxy.Instance;
    public ScoreTabViewModel Score { get; }
    public MissionFlowViewModel Mission { get; }
    public RawArchiveViewModel RawArchive { get; }

    public ObservableCollection<GamePickerOption> GameOptions { get; } = [];
    public ObservableCollection<string> GroupingModes { get; } = ["Group"];
    public ObservableCollection<string> CodecFilterOptions { get; } = ["All"];
    public ObservableCollection<string> ExportFormats { get; } =
    [
        "Opus (lossless)",
        "WAV (native)",
        "FLAC (FFmpeg)",
        "MP3 (FFmpeg)",
    ];
    public ObservableCollection<string> AudioDevices { get; } = [];
    public ObservableCollection<string> Languages { get; } = ["en", "de"];
    public ObservableCollection<StreamGroupNode> StreamTreeNodes { get; } = [];
    public ObservableCollection<ToolDebugRow> DebugPipelineRows { get; } = [];
    public ObservableCollection<NameImportAction> NameImportActions { get; } = [];
    public ObservableCollection<PluginSettingRow> PluginSettingsRows { get; } = [];

    public IGamePlugin? ActivePlugin { get; private set; }
    public bool HasInteractiveScore => Score.IsAvailable;
    public bool HasMissionFlow => Mission.IsAvailable;
    public bool HasRawArchiveBrowser => RawArchive.IsAvailable;
    public bool HasDirectorySource => ActivePlugin.HasCapability(GameCapabilities.DirectorySource) || GameRegistry.FindWithCapability(GameCapabilities.DirectorySource).Count > 0;
    public bool HasLogoExtraction => ActivePlugin.HasCapability(GameCapabilities.LogoExtraction) && ActivePlugin is ILogoProvider;
    public bool HasNameImport => ActivePlugin.HasCapability(GameCapabilities.NameImport) && ActivePlugin is INameImportProvider;
    public bool HasPackExport => ActivePlugin.HasCapability(GameCapabilities.PackExport) && ActivePlugin is IPackExportProvider;
    public bool HasPluginSettings => PluginSettingsRows.Count > 0;
    public string PrimarySourceLabel => ActivePlugin?.SourceLabel ?? "game files";
    public string WindowTitle => ActivePlugin is { } p ? $"Game Audio Tool — {p.DisplayName}" : I18n.Tr("app_tool_title");
    public string AppVersionLabel => "Game Audio Tool • .NET 11";
    public string RuntimeInfoLabel => $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} • {System.Runtime.InteropServices.RuntimeInformation.OSDescription}";
    public string FfmpegStatusText => _ffmpegPath is not null ? $"FFmpeg: {_ffmpegPath}" : "FFmpeg: not found (XMA2 / MS-ADPCM / xWMA decode and FLAC/MP3 export disabled).";
    public string MergedCreditsText
    {
        get
        {
            var lines = GameRegistry.Plugins.SelectMany(p => p.CreditsLines).Distinct().ToList();
            return lines.Count > 0 ? string.Join("\n\n", lines) : "No game plugins registered.";
        }
    }

    [ObservableProperty] private GamePickerOption? _selectedGameOption;
    [ObservableProperty] private string _selectedGroupingMode = "Group";
    [ObservableProperty] private string _selectedCodecFilter = "All";
    [ObservableProperty] private string _streamSearch = string.Empty;
    [ObservableProperty] private double _minDurationSeconds;
    [ObservableProperty] private bool _useScanCache = true;
    [ObservableProperty] private string _outputFolder = string.Empty;
    [ObservableProperty] private bool _writeM3u8 = true;
    [ObservableProperty] private string _selectedExportFormat = "Opus (lossless)";
    [ObservableProperty] private bool _exportJsonSidecar;
    [ObservableProperty] private bool _applyHeadroom = true;
    [ObservableProperty] private bool _verboseLogging = true;
    [ObservableProperty] private string _selectedAudioDevice = string.Empty;
    [ObservableProperty] private string _selectedLanguage = "en";
    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private string _statusText = "Ready.";
    [ObservableProperty] private string _streamSummaryText = "0 streams";
    [ObservableProperty] private bool _isInfoDrawerOpen = true;
    [ObservableProperty] private object? _selectedStreamNode;
    [ObservableProperty] private StreamRowItem? _selectedStream;
    [ObservableProperty] private StreamInfoRow? _selectedStreamInfo;
    [ObservableProperty] private bool _hasNowPlaying;
    [ObservableProperty] private string _nowPlayingText = string.Empty;
    [ObservableProperty] private string _playButtonText = "Play";
    [ObservableProperty] private string _timeDisplay = "0:00 / 0:00";
    [ObservableProperty] private double _seekPosition;
    [ObservableProperty] private double _seekMaximum = 1.0;
    [ObservableProperty] private double _volume = 0.8;
    [ObservableProperty] private double _playbackSpeed = 1.0;
    [ObservableProperty] private double _pan = 0.5;
    [ObservableProperty] private bool _nightModeCompressor;
    [ObservableProperty] private string _loopLabel = string.Empty;
    [ObservableProperty] private string _eqSummaryText = "EQ off";
    [ObservableProperty] private string _spectrumText = string.Empty;
    [ObservableProperty] private string _logText = string.Empty;
    [ObservableProperty] private double _debugPeakLeft;
    [ObservableProperty] private double _debugPeakRight;
    [ObservableProperty] private string _debugMeterLeftText = "-inf dB";
    [ObservableProperty] private string _debugMeterRightText = "-inf dB";
    [ObservableProperty] private string _debugDeviceHeader = string.Empty;

    public float[] WaveformPeaks { get; private set; } = [];
    public double[] MarkerSeconds { get; private set; } = [];
    public byte[] MarkerKinds { get; private set; } = [];
    public bool HasLoopRegion { get; private set; }
    public double LoopRegionStart { get; private set; }
    public double LoopRegionEnd { get; private set; }
    public bool IsDraggingSeek { get; set; }

    private int _timeMode;
    private double? _loopA;
    private double? _loopB;
    private readonly double[] _eqGains = new double[NativeAudioHost.EqFrequencies.Length];

    public ToolMainViewModel(AppPaths? paths = null)
    {
        _paths = paths ?? AppPaths.Default;
        _paths.EnsureDirectories();
        LegacyDataMigrator.RunIfNeeded(_paths);
        _settings = NextJson.LoadOrDefault(_paths.ToolSettingsFile, () => new ToolSettingsDto());
        _ffmpegPath = FfmpegLocator.FindFfmpeg();

        _audioHost = new NativeAudioHost();
        _audioHost.Volume = (float)_settings.Volume;
        _audioHost.PlaybackEnded += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            PlayButtonText = I18n.Tr("btn_play");
            SeekPosition = 0;
        });

        Score = new ScoreTabViewModel(_paths, s => StatusText = s, p => ProgressValue = p, BeginWork, EndWork);
        Mission = new MissionFlowViewModel(_paths, Score, s => StatusText = s, p => ProgressValue = p, BeginWork, EndWork);
        RawArchive = new RawArchiveViewModel(s => StatusText = s, p => ProgressValue = p, BeginWork, EndWork);

        _outputFolder = _settings.LastOutputDir;
        _useScanCache = _settings.UseScanCache;
        _writeM3u8 = _settings.WriteM3u8;
        _selectedExportFormat = _settings.SelectedExportFormat;
        _exportJsonSidecar = _settings.ExportJsonSidecar;
        _applyHeadroom = _settings.ApplyHeadroom;
        _verboseLogging = _settings.VerboseLogging;
        _volume = _settings.Volume;
        _playbackSpeed = _settings.PlaybackSpeed;
        _pan = _settings.Pan;
        _nightModeCompressor = _settings.NightModeCompressor;
        _selectedLanguage = _settings.Language;
        I18n.CurrentLanguage = _settings.Language;
        ThemeService.Apply(_settings.Theme);

        for (int i = 0; i < Math.Min(_eqGains.Length, _settings.EqGains.Count); i++)
        {
            _eqGains[i] = _settings.EqGains[i];
        }

        foreach (var dev in _audioHost.GetPlaybackDeviceNames())
        {
            AudioDevices.Add(dev);
        }
        _selectedAudioDevice = !string.IsNullOrWhiteSpace(_settings.AudioDeviceName) && AudioDevices.Contains(_settings.AudioDeviceName)
            ? _settings.AudioDeviceName
            : AudioDevices.FirstOrDefault() ?? string.Empty;

        RebuildGameOptions();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _uiTimer.Tick += (_, _) => OnUiTick();
        _uiTimer.Start();
    }

    public void RebuildGameOptions()
    {
        GameOptions.Clear();
        GameOptions.Add(new GamePickerOption(string.Empty, I18n.Tr("game_auto")));
        foreach (var p in GameRegistry.Plugins)
        {
            GameOptions.Add(new GamePickerOption(p.GameId, p.DisplayName));
        }

        SelectedGameOption = GameOptions.FirstOrDefault(o => string.Equals(o.GameId, _settings.LastGameId, StringComparison.OrdinalIgnoreCase))
                             ?? GameOptions.FirstOrDefault(o => !string.IsNullOrEmpty(o.GameId))
                             ?? GameOptions.FirstOrDefault();
    }

    partial void OnSelectedGameOptionChanged(GamePickerOption? value)
    {
        var plugin = value is not null && !string.IsNullOrEmpty(value.GameId)
            ? GameRegistry.FindByGameId(value.GameId)
            : GameRegistry.Plugins.FirstOrDefault();
        SetActivePlugin(plugin);
        if (value is not null)
        {
            _settings.LastGameId = value.GameId;
            SaveSettings();
        }
    }

    public void SetActivePlugin(IGamePlugin? plugin)
    {
        ActivePlugin = plugin;
        Score.SetPlugin(plugin);
        Mission.SetPlugin(plugin);
        RawArchive.SetPlugin(plugin);

        GroupingModes.Clear();
        foreach (var mode in plugin?.GroupingModes ?? ["Group"])
        {
            GroupingModes.Add(mode);
        }
        SelectedGroupingMode = GroupingModes.FirstOrDefault() ?? "Group";

        NameImportActions.Clear();
        if (plugin is INameImportProvider names && plugin.HasCapability(GameCapabilities.NameImport))
        {
            foreach (var action in names.GetActions())
            {
                NameImportActions.Add(action);
            }
        }

        PluginSettingsRows.Clear();
        foreach (var p in GameRegistry.Plugins.OfType<IPluginSettingsProvider>())
        {
            foreach (var desc in p.GetSettings())
            {
                PluginSettingsRows.Add(new PluginSettingRow(p, desc, _paths));
            }
        }

        OnPropertyChanged(nameof(HasInteractiveScore));
        OnPropertyChanged(nameof(HasMissionFlow));
        OnPropertyChanged(nameof(HasRawArchiveBrowser));
        OnPropertyChanged(nameof(HasDirectorySource));
        OnPropertyChanged(nameof(HasLogoExtraction));
        OnPropertyChanged(nameof(HasNameImport));
        OnPropertyChanged(nameof(HasPackExport));
        OnPropertyChanged(nameof(HasPluginSettings));
        OnPropertyChanged(nameof(PrimarySourceLabel));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(MergedCreditsText));
    }

    partial void OnSelectedStreamNodeChanged(object? value)
    {
        if (value is StreamRowItem item)
        {
            SelectedStream = item;
        }
    }

    partial void OnSelectedStreamChanged(StreamRowItem? value)
    {
        if (value is null)
        {
            SelectedStreamInfo = null;
            MarkerSeconds = [];
            MarkerKinds = [];
            OnPropertyChanged(nameof(MarkerSeconds));
            OnPropertyChanged(nameof(MarkerKinds));
            return;
        }

        var entry = value.Handle.Entry;
        var rows = value.Archive.GetInfoRows(value.Handle).ToList();
        var markers = value.Archive.GetMarkers(value.Handle);
        var markerRows = markers
            .Select(m => new StreamMarkerRow(
                m.Name ?? $"0x{m.NameHash:X8}",
                m.Value.ToString("0.###", CultureInfo.InvariantCulture),
                $"{m.SampleOffset / (double)Math.Max(1, entry.SampleRate):0.000} s"))
            .ToList();

        SelectedStreamInfo = new StreamInfoRow(
            CodecText: value.CodecBadge,
            ChannelsText: value.ChannelsLabel,
            RateText: $"{entry.SampleRate:N0} Hz",
            SamplesText: entry.HeaderSamples.ToString("N0", CultureInfo.InvariantCulture),
            DurationText: StreamRowItem.FormatClock(entry.EstimatedSeconds),
            KindText: value.Handle.Kind,
            PluginRows: rows,
            Markers: markerRows);

        MarkerSeconds = markers.Select(m => m.SampleOffset / (double)Math.Max(1, entry.SampleRate)).ToArray();
        MarkerKinds = markers.Select(_ => (byte)4).ToArray();
        OnPropertyChanged(nameof(MarkerSeconds));
        OnPropertyChanged(nameof(MarkerKinds));
    }

    partial void OnStreamSearchChanged(string value) => RefreshFilteredStreams();
    partial void OnMinDurationSecondsChanged(double value) => RefreshFilteredStreams();
    partial void OnSelectedCodecFilterChanged(string value) => RefreshFilteredStreams();
    partial void OnSelectedGroupingModeChanged(string value) => RefreshFilteredStreams();
    partial void OnVolumeChanged(double value) { _audioHost.Volume = (float)value; _settings.Volume = value; SaveSettings(); }
    partial void OnPlaybackSpeedChanged(double value) { _audioHost.PlaybackSpeed = (float)value; _settings.PlaybackSpeed = value; SaveSettings(); }
    partial void OnPanChanged(double value) { _audioHost.Pan = (float)value; _settings.Pan = value; SaveSettings(); }
    partial void OnNightModeCompressorChanged(bool value) { _audioHost.NightModeCompressor = value; _settings.NightModeCompressor = value; SaveSettings(); }
    partial void OnSelectedLanguageChanged(string value) { I18n.CurrentLanguage = value; _settings.Language = value; SaveSettings(); }
    partial void OnOutputFolderChanged(string value) { _settings.LastOutputDir = value; SaveSettings(); }
    partial void OnSelectedExportFormatChanged(string value) { _settings.SelectedExportFormat = value; SaveSettings(); }
    partial void OnWriteM3u8Changed(bool value) { _settings.WriteM3u8 = value; SaveSettings(); }
    partial void OnExportJsonSidecarChanged(bool value) { _settings.ExportJsonSidecar = value; SaveSettings(); }
    partial void OnApplyHeadroomChanged(bool value) { _settings.ApplyHeadroom = value; SaveSettings(); }
    partial void OnUseScanCacheChanged(bool value) { _settings.UseScanCache = value; SaveSettings(); }
    partial void OnVerboseLoggingChanged(bool value) { CrashLogger.VerboseEnabled = value; _settings.VerboseLogging = value; SaveSettings(); }
    partial void OnSelectedAudioDeviceChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            _audioHost.SetPreferredDevice(value);
            _settings.AudioDeviceName = value;
            SaveSettings();
        }
    }

    public void ApplyCommandLineArgs(string[] args)
    {
        var paths = args.Where(a => File.Exists(a) || Directory.Exists(a)).ToList();
        if (paths.Count > 0)
        {
            _ = ScanPathsAsync(paths);
        }
    }

    public async Task ScanPathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || IsBusy) return;
        _settings.LastScanPaths = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        SaveSettings();

        var ct = BeginWork("Scanning game sources…");
        try
        {
            var targets = new List<(string Path, IGamePlugin Plugin)>();
            var preferred = SelectedGameOption is { GameId.Length: > 0 } opt ? GameRegistry.FindByGameId(opt.GameId) : null;

            foreach (string raw in paths)
            {
                if (Directory.Exists(raw))
                {
                    var dirPlugin = (preferred is not null && preferred.CanOpen(raw))
                        ? preferred
                        : GameRegistry.FindAllForPath(raw).FirstOrDefault(p => p.HasCapability(GameCapabilities.DirectorySource));
                    if (dirPlugin is not null)
                    {
                        targets.Add((raw, dirPlugin));
                        continue;
                    }

                    foreach (string file in Directory.EnumerateFiles(raw, "*.*", SearchOption.AllDirectories))
                    {
                        var fp = (preferred is not null && preferred.CanOpen(file)) ? preferred : GameRegistry.FindForPath(file);
                        if (fp is not null) targets.Add((file, fp));
                    }
                }
                else if (File.Exists(raw))
                {
                    var fp = (preferred is not null && preferred.CanOpen(raw)) ? preferred : GameRegistry.FindForPath(raw);
                    if (fp is not null) targets.Add((raw, fp));
                }
            }

            if (targets.Count == 0)
            {
                StatusText = "No compatible game files or folders found.";
                return;
            }

            ClearArchives();
            var codecs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (path, plugin) = targets[i];
                if (i == 0)
                {
                    SetActivePlugin(plugin);
                    if (plugin.HasCapability(GameCapabilities.RawArchiveBrowser)) RawArchive.ArchivePath = path;
                    if (plugin.HasCapability(GameCapabilities.InteractiveScore)) Score.ArchivePath = path;
                }

                StatusText = $"Opening {Path.GetFileName(path)} ({i + 1}/{targets.Count})…";
                bool useCache = UseScanCache;
                var archive = await Task.Run(() => plugin.Open(path, useCache), ct);
                _openArchives.Add(archive);

                var rows = await Task.Run(() =>
                {
                    var list = new List<StreamRowItem>();
                    foreach (var handle in archive.EnumerateAudio(
                                 (p, msg) => Dispatcher.UIThread.Post(() =>
                                 {
                                     ProgressValue = p;
                                     StatusText = $"{Path.GetFileName(path)} — {msg}";
                                 }),
                                 ct))
                    {
                        var e = handle.Entry;
                        var support = AwcCodecs.Support(e, _ffmpegPath);
                        string badge = support switch
                        {
                            AwcCodecSupport.NeedsFfmpeg => $"{e.CodecName} ⚠FF",
                            AwcCodecSupport.NeedsOodle => $"{e.CodecName} ⚠Oodle",
                            AwcCodecSupport.Unsupported => $"{e.CodecName} ✗",
                            _ => e.CodecName,
                        };
                        codecs.Add(e.CodecName);
                        string title = !string.IsNullOrWhiteSpace(e.Title) ? e.Title : e.Name;
                        string group = !string.IsNullOrWhiteSpace(e.GroupPath) ? e.GroupPath : Path.GetFileName(handle.Source);
                        list.Add(new StreamRowItem
                        {
                            Plugin = plugin,
                            Archive = archive,
                            Handle = handle,
                            GroupLabel = group,
                            Title = title,
                            Artist = e.Artist ?? string.Empty,
                            IdHex = e.Id != 0 ? $"{e.Id:X8}" : string.Empty,
                            Codec = e.CodecName,
                            CodecBadge = badge,
                            ChannelsLabel = e.Channels == 1 ? "Mono" : e.Channels == 2 ? "Stereo" : $"{e.Channels}ch",
                            DurationSeconds = e.EstimatedSeconds,
                            SizeBytes = handle.PayloadSize,
                            Support = support,
                        });
                    }

                    return list;
                }, ct);

                _allStreams.AddRange(rows);
            }

            CodecFilterOptions.Clear();
            CodecFilterOptions.Add("All");
            foreach (string c in codecs.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) CodecFilterOptions.Add(c);
            SelectedCodecFilter = "All";

            RefreshFilteredStreams();
            StatusText = $"Loaded {_allStreams.Count:N0} audio entry/entries from {targets.Count} source(s).";
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ScanPathsAsync", ex);
            StatusText = $"Scan failed: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    private void RefreshFilteredStreams()
    {
        StreamTreeNodes.Clear();
        string q = StreamSearch.Trim();
        var filtered = _allStreams.Where(s =>
        {
            if (s.DurationSeconds < MinDurationSeconds) return false;
            if (!string.Equals(SelectedCodecFilter, "All", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(s.Codec, SelectedCodecFilter, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(q)
                && !s.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !s.Artist.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !s.GroupLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !s.IdHex.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }).ToList();

        var mode = SelectedGroupingMode;
        string KeyFor(StreamRowItem s) =>
            string.Equals(mode, "Container", StringComparison.OrdinalIgnoreCase)
                ? (s.Handle.BaseOffset > 0
                    ? $"{Path.GetFileName(s.Handle.Source)} @ 0x{s.Handle.BaseOffset:X}"
                    : Path.GetFileName(s.Handle.Source))
                : s.GroupLabel;

        foreach (var grp in filtered.GroupBy(KeyFor, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key))
        {
            var node = new StreamGroupNode(string.IsNullOrEmpty(grp.Key) ? "Ungrouped" : grp.Key);
            foreach (var item in grp) node.Children.Add(item);
            StreamTreeNodes.Add(node);
        }

        StreamSummaryText = $"{filtered.Count:N0} / {_allStreams.Count:N0} streams";
    }

    [RelayCommand]
    private void ClearList()
    {
        StopPlayback();
        ClearArchives();
        StreamTreeNodes.Clear();
        StreamSummaryText = "0 streams";
        StatusText = "Ready.";
    }

    [RelayCommand] private void ExpandAllStreams() { foreach (var g in StreamTreeNodes) g.IsExpanded = true; }
    [RelayCommand] private void CollapseAllStreams() { foreach (var g in StreamTreeNodes) g.IsExpanded = false; }
    [RelayCommand] private void ToggleInfoDrawer() => IsInfoDrawerOpen = !IsInfoDrawerOpen;
    [RelayCommand] private void CancelWork() => _workCts?.Cancel();

    [RelayCommand]
    private async Task PlaySelectedStreamAsync()
    {
        if (SelectedStream is not { } item)
        {
            StatusText = "Select an audio entry first.";
            return;
        }

        try
        {
            var entry = item.Handle.Entry;
            if (item.Support == AwcCodecSupport.NeedsOodle)
            {
                StatusText = "Oodle library required. Configure its path in Settings.";
                return;
            }

            ISoundDataProvider? provider = null;
            if (entry.Codec == AudioCodec.Opus && item.Plugin is IGameAudioPlugin audioPlugin)
            {
                var pkt = await Task.Run(() => audioPlugin.OpenOpusPackets(item.Archive, item.Handle, ApplyHeadroom));
                if (pkt is not null)
                {
                    provider = new AwcOpusDataProvider(pkt, ownsSource: true);
                }
            }
            else if (AwcCodecs.PcmFormat(entry.Codec) is { } pcmFmt)
            {
                byte[] pcmBytes = await Task.Run(() =>
                {
                    using var s = item.Archive.OpenAudio(item.Handle);
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    return ms.ToArray();
                });
                WaveformPeaks = ComputeWaveformPeaks(pcmBytes, pcmFmt, 96);
                OnPropertyChanged(nameof(WaveformPeaks));
                provider = new PcmStreamDataProvider(pcmBytes, pcmFmt, entry.SampleRate, entry.Channels);
            }
            else if (_ffmpegPath is not null && entry.Codec is AudioCodec.Xma2 or AudioCodec.MsAdpcm or AudioCodec.Xwma)
            {
                StatusText = $"Decoding {entry.CodecName} via FFmpeg…";
                byte[] wavBytes = await Task.Run(async () =>
                {
                    using var s = item.Archive.OpenAudio(item.Handle);
                    using var ms = new MemoryStream();
                    await s.CopyToAsync(ms);
                    string tmpSrc = Path.Combine(Path.GetTempPath(), $"gas_in_{Guid.NewGuid():N}.bin");
                    string tmpDst = Path.Combine(Path.GetTempPath(), $"gas_out_{Guid.NewGuid():N}.wav");
                    try
                    {
                        byte[] wrapped = entry.Codec == AudioCodec.Xma2
                            ? ms.ToArray()
                            : AwcPcmExporter.BuildWrappedContainer(entry.Codec, entry, ms.ToArray());
                        await File.WriteAllBytesAsync(tmpSrc, wrapped);
                        await FfmpegLocator.ConvertWithFfmpegAsync(_ffmpegPath, tmpSrc, tmpDst, ExportFormat.Wav);
                        return await File.ReadAllBytesAsync(tmpDst);
                    }
                    finally
                    {
                        TryDelete(tmpSrc);
                        TryDelete(tmpDst);
                    }
                });
                int dataStart = wavBytes.Length > 44 ? 44 : 0;
                byte[] decoded = wavBytes[dataStart..];
                WaveformPeaks = ComputeWaveformPeaks(decoded, PcmSampleFormat.S16Le, 96);
                OnPropertyChanged(nameof(WaveformPeaks));
                provider = new PcmStreamDataProvider(decoded, PcmSampleFormat.S16Le, Math.Max(1, entry.SampleRate), Math.Max(1, entry.Channels));
            }

            if (provider is null)
            {
                StatusText = item.Support == AwcCodecSupport.NeedsFfmpeg
                    ? $"Codec {entry.CodecName} requires FFmpeg."
                    : $"No decoder available for {entry.CodecName}.";
                return;
            }

            _audioHost.Play(provider, 0.0, ownsProvider: true);
            HasNowPlaying = true;
            NowPlayingText = string.IsNullOrEmpty(item.Artist) ? item.Title : $"{item.Artist} — {item.Title}";
            PlayButtonText = I18n.Tr("btn_pause");
            StatusText = I18n.Tr("st_playing");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("PlaySelectedStreamAsync", ex);
            StatusText = $"Playback failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void TogglePlayPause()
    {
        if (!_audioHost.HasTrack)
        {
            _ = PlaySelectedStreamAsync();
            return;
        }

        if (_audioHost.IsPlaying)
        {
            _audioHost.Pause();
            PlayButtonText = I18n.Tr("btn_play");
        }
        else
        {
            _audioHost.Resume();
            PlayButtonText = I18n.Tr("btn_pause");
        }
    }

    [RelayCommand]
    private void StopPlayback()
    {
        _audioHost.Stop();
        HasNowPlaying = false;
        PlayButtonText = I18n.Tr("btn_play");
        SeekPosition = 0;
    }

    public void SeekTo(double seconds) => _audioHost.Seek(seconds);
    public void SeekToMarker(double seconds) => _audioHost.Seek(seconds);

    [RelayCommand]
    private void CycleTimeDisplayMode() => _timeMode = (_timeMode + 1) % 3;

    [RelayCommand]
    private void SetLoopA() { _loopA = _audioHost.PositionSeconds; UpdateLoopLabel(); }
    [RelayCommand]
    private void SetLoopB() { _loopB = _audioHost.PositionSeconds; UpdateLoopLabel(); }
    [RelayCommand]
    private void ClearLoop() { _loopA = null; _loopB = null; UpdateLoopLabel(); }

    private void UpdateLoopLabel()
    {
        HasLoopRegion = _loopA.HasValue && _loopB.HasValue && _loopB > _loopA;
        LoopRegionStart = _loopA ?? 0;
        LoopRegionEnd = _loopB ?? 0;
        LoopLabel = HasLoopRegion ? $"A {LoopRegionStart:0.0}s – B {LoopRegionEnd:0.0}s" : string.Empty;
        OnPropertyChanged(nameof(HasLoopRegion));
        OnPropertyChanged(nameof(LoopRegionStart));
        OnPropertyChanged(nameof(LoopRegionEnd));
    }

    public double GetEqBand(int index) => index >= 0 && index < _eqGains.Length ? _eqGains[index] : 0.0;
    public void ApplyEqBand(int index, double gainDb)
    {
        if (index < 0 || index >= _eqGains.Length) return;
        _eqGains[index] = gainDb;
        _audioHost.SetEqBand(index, (float)gainDb);
        _settings.EqGains = _eqGains.ToList();
        EqSummaryText = _eqGains.Any(g => Math.Abs(g) > 0.05) ? I18n.Tr("eq_on") : I18n.Tr("eq_flat");
        SaveSettings();
    }

    private ExportFormat ParseSelectedFormat() => SelectedExportFormat switch
    {
        var s when s.Contains("WAV", StringComparison.OrdinalIgnoreCase) => ExportFormat.Wav,
        var s when s.Contains("FLAC", StringComparison.OrdinalIgnoreCase) => ExportFormat.Flac,
        var s when s.Contains("MP3", StringComparison.OrdinalIgnoreCase) => ExportFormat.Mp3,
        _ => ExportFormat.Opus,
    };

    public async Task ExtractSelectedAsync(ExportFormat? overrideFormat = null)
    {
        if (SelectedStream is null || IsBusy) return;
        await ExportItemsAsync([SelectedStream], overrideFormat ?? ParseSelectedFormat());
    }

    [RelayCommand]
    private async Task ExtractAllFilteredStreamsAsync()
    {
        var items = StreamTreeNodes.SelectMany(g => g.Children).ToList();
        if (items.Count == 0 || IsBusy) return;
        await ExportItemsAsync(items, ParseSelectedFormat());
    }

    private async Task ExportItemsAsync(List<StreamRowItem> items, ExportFormat fmt)
    {
        if (string.IsNullOrWhiteSpace(OutputFolder))
        {
            StatusText = "Choose an output folder first.";
            return;
        }

        var ct = BeginWork($"Exporting {items.Count} item(s)…");
        try
        {
            Directory.CreateDirectory(OutputFolder);
            int exported = 0;
            var playlistByDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = items[i];
                var entry = item.Handle.Entry;
                string folder = Path.Combine(OutputFolder, ExportHelpers.SafeFileName(item.GroupLabel, "Audio"));
                Directory.CreateDirectory(folder);
                string stem = ExportHelpers.SafeFileName(item.Title, $"track_{i + 1}");

                var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["TITLE"] = item.Title,
                    ["ALBUM"] = item.GroupLabel,
                };
                if (!string.IsNullOrWhiteSpace(item.Artist)) tags["ARTIST"] = item.Artist;

                string dst = await Task.Run(() => ExportSingle(item, folder, stem, fmt, tags, ct), ct);
                if (dst.Length > 0)
                {
                    exported++;
                    if (ExportJsonSidecar && item.Plugin is IExportMetadataProvider sidecar)
                    {
                        sidecar.WriteSidecar(dst, item.Archive, item.Handle, tags);
                    }
                    if (!playlistByDir.TryGetValue(folder, out var pl))
                    {
                        pl = [];
                        playlistByDir[folder] = pl;
                    }
                    pl.Add(Path.GetFileName(dst));
                }

                ProgressValue = (i + 1) / (double)items.Count;
                StatusText = $"Exported {exported}/{items.Count}: {stem}";
            }

            if (WriteM3u8)
            {
                foreach (var (dir, files) in playlistByDir)
                {
                    await File.WriteAllLinesAsync(Path.Combine(dir, "playlist.m3u8"), files, Encoding.UTF8, ct);
                }
            }

            StatusText = $"Exported {exported} / {items.Count} item(s) to {OutputFolder}.";
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ExportItemsAsync", ex);
            StatusText = $"Export failed: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    private string ExportSingle(StreamRowItem item, string folder, string stem, ExportFormat fmt, Dictionary<string, string> tags, CancellationToken ct)
    {
        if (item.Support == AwcCodecSupport.NeedsOodle)
        {
            return string.Empty;
        }
        var entry = item.Handle.Entry;
        if (entry.Codec == AudioCodec.Opus && item.Plugin is IGameAudioPlugin audioPlugin)
        {
            using var pkt = audioPlugin.OpenOpusPackets(item.Archive, item.Handle, ApplyHeadroom);
            if (pkt is null) return string.Empty;
            string oggPath = Path.Combine(folder, stem + ".opus");
            using (var writer = new OggOpusWriter(oggPath, entry.Id != 0 ? entry.Id : 1u, pkt.SampleRate, tags, pkt.OutputGainQ78, pkt.PreSkipSamples, item.Plugin.DisplayName))
            {
                var buf = new byte[4096];
                for (int p = 0; p < pkt.PacketCount; p++)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = pkt.ReadPacket(p, buf);
                    if (n > 0) writer.Add(buf.AsSpan(0, n));
                }
            }
            if (fmt != ExportFormat.Opus && _ffmpegPath is not null)
            {
                string ext = fmt switch { ExportFormat.Wav => ".wav", ExportFormat.Flac => ".flac", ExportFormat.Mp3 => ".mp3", _ => ".opus" };
                string finalPath = Path.Combine(folder, stem + ext);
                FfmpegLocator.ConvertWithFfmpegAsync(_ffmpegPath, oggPath, finalPath, fmt, tags, cancellationToken: ct).GetAwaiter().GetResult();
                TryDelete(oggPath);
                return finalPath;
            }
            return oggPath;
        }

        using var s = item.Archive.OpenAudio(item.Handle);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        byte[] raw = ms.ToArray();

        if (AwcCodecs.PcmFormat(entry.Codec) is { } pcmFmt)
        {
            string wavPath = Path.Combine(folder, stem + ".wav");
            AwcPcmExporter.WriteLosslessWav(wavPath, raw, pcmFmt, Math.Max(1, entry.Channels), Math.Max(1, entry.SampleRate), tags);
            if (fmt is ExportFormat.Flac or ExportFormat.Mp3 && _ffmpegPath is not null)
            {
                string dst = Path.Combine(folder, stem + (fmt == ExportFormat.Flac ? ".flac" : ".mp3"));
                FfmpegLocator.ConvertWithFfmpegAsync(_ffmpegPath, wavPath, dst, fmt, tags, cancellationToken: ct).GetAwaiter().GetResult();
                TryDelete(wavPath);
                return dst;
            }
            return wavPath;
        }

        if (entry.Codec is AudioCodec.MsAdpcm or AudioCodec.Xwma)
        {
            string nativeExt = entry.Codec == AudioCodec.Xwma ? ".xwma" : ".wav";
            string wrappedPath = Path.Combine(folder, stem + nativeExt);
            AwcPcmExporter.WriteWrappedContainer(wrappedPath, entry.Codec, entry, raw);
            bool needsTranscode = _ffmpegPath is not null
                                  && (fmt is ExportFormat.Flac or ExportFormat.Mp3
                                      || (fmt == ExportFormat.Wav && entry.Codec == AudioCodec.Xwma));
            if (needsTranscode)
            {
                string dstExt = fmt switch { ExportFormat.Wav => ".wav", ExportFormat.Flac => ".flac", ExportFormat.Mp3 => ".mp3", _ => nativeExt };
                string finalPath = Path.Combine(folder, stem + dstExt);
                FfmpegLocator.ConvertWithFfmpegAsync(_ffmpegPath!, wrappedPath, finalPath, fmt, tags, cancellationToken: ct).GetAwaiter().GetResult();
                TryDelete(wrappedPath);
                return finalPath;
            }
            return wrappedPath;
        }

        string binPath = Path.Combine(folder, stem + ".bin");
        File.WriteAllBytes(binPath, raw);
        return binPath;
    }

    public async Task ExecuteNameImportActionAsync(NameImportAction action, string? pickedPath)
    {
        if (ActivePlugin is not INameImportProvider provider) return;
        var ct = BeginWork(action.Label);
        try
        {
            string msg = await provider.ExecuteActionAsync(action.Id, pickedPath, RawArchive.ArchivePath, _paths, ct);
            if (!string.IsNullOrEmpty(msg)) StatusText = msg;
        }
        catch (Exception ex)
        {
            StatusText = $"Name action failed: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    [RelayCommand]
    private async Task ExtractLogosAsync()
    {
        if (ActivePlugin is not ILogoProvider logos) return;
        var ct = BeginWork("Extracting logos…");
        try
        {
            int count = await Task.Run(() => logos.ExtractMissingLogos(RawArchive.ArchivePath, _paths), ct);
            StatusText = count > 0 ? $"Extracted {count} logo(s)." : "All logos already extracted.";
        }
        catch (Exception ex)
        {
            StatusText = $"Logo extraction failed: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    [RelayCommand] private void OpenOutputFolder() { if (!string.IsNullOrWhiteSpace(OutputFolder)) PlatformLauncher.OpenPathOrUrl(OutputFolder); }
    [RelayCommand] private void OpenDataFolder() => PlatformLauncher.OpenPathOrUrl(_paths.NextRoot);
    [RelayCommand] private void OpenLogFile() => PlatformLauncher.OpenPathOrUrl(CrashLogger.LogFilePath);
    [RelayCommand] private void ClearLog() { CrashLogger.ClearBuffer(); LogText = string.Empty; }
    [RelayCommand] private void ToggleTheme() { _settings.Theme = _settings.Theme == "Dark" ? "Light" : "Dark"; ThemeService.Apply(_settings.Theme); SaveSettings(); }
    [RelayCommand] private void ReimportLegacyData()
    {
        var rec = LegacyDataMigrator.RunIfNeeded(_paths, force: true);
        StatusText = rec is { MigratedItems.Count: > 0 } ? $"Migrated {rec.MigratedItems.Count} item(s)." : "Nothing to migrate.";
    }
    [RelayCommand] private void OpenCreditsFile()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "CREDITS.md");
        if (File.Exists(path)) PlatformLauncher.OpenPathOrUrl(path);
    }

    public void RefreshSupportBadges()
    {
        for (int i = 0; i < _allStreams.Count; i++)
        {
            var s = _allStreams[i];
            var e = s.Handle.Entry;
            var support = AwcCodecs.Support(e, _ffmpegPath);
            if (support == s.Support) continue;
            string badge = support switch
            {
                AwcCodecSupport.NeedsFfmpeg => $"{e.CodecName} ⚠FF",
                AwcCodecSupport.NeedsOodle => $"{e.CodecName} ⚠Oodle",
                AwcCodecSupport.Unsupported => $"{e.CodecName} ✗",
                _ => e.CodecName,
            };
            _allStreams[i] = new StreamRowItem
            {
                Plugin = s.Plugin,
                Archive = s.Archive,
                Handle = s.Handle,
                GroupLabel = s.GroupLabel,
                Title = s.Title,
                Artist = s.Artist,
                IdHex = s.IdHex,
                Codec = s.Codec,
                CodecBadge = badge,
                ChannelsLabel = s.ChannelsLabel,
                DurationSeconds = s.DurationSeconds,
                SizeBytes = s.SizeBytes,
                Support = support,
            };
        }

        RefreshFilteredStreams();
    }

    public void RefreshAudioDebug()
    {
        var snap = _audioHost.GetDebugSnapshot();
        DebugPeakLeft = snap.PeakLeft;
        DebugPeakRight = snap.PeakRight;
        DebugMeterLeftText = snap.PeakLeft > 1e-5f ? $"{20 * Math.Log10(snap.PeakLeft):+0.0;-0.0;0.0} dB" : "-inf dB";
        DebugMeterRightText = snap.PeakRight > 1e-5f ? $"{20 * Math.Log10(snap.PeakRight):+0.0;-0.0;0.0} dB" : "-inf dB";
        DebugDeviceHeader = snap.DeviceName;
        DebugPipelineRows.Clear();
        DebugPipelineRows.Add(new ToolDebugRow("ACTIVE PLUGIN", ActivePlugin?.DisplayName ?? "None"));
        DebugPipelineRows.Add(new ToolDebugRow("CAPABILITIES", ActivePlugin?.Capabilities.ToString() ?? "None"));
        DebugPipelineRows.Add(new ToolDebugRow("PIPELINE", snap.PipelineFormat));
    }

    public void RefreshLogText() => LogText = string.Join(Environment.NewLine, CrashLogger.GetRecentLines());

    private void OnUiTick()
    {
        if (!_audioHost.HasTrack)
        {
            if (!string.IsNullOrEmpty(SpectrumText)) SpectrumText = string.Empty;
            return;
        }
        double pos = _audioHost.PositionSeconds;
        double dur = Math.Max(0.1, _audioHost.DurationSeconds);
        SeekMaximum = dur;
        if (!IsDraggingSeek) SeekPosition = Math.Clamp(pos, 0, dur);
        TimeDisplay = _timeMode switch
        {
            1 => $"-{StreamRowItem.FormatClock(Math.Max(0, dur - pos))} / {StreamRowItem.FormatClock(dur)}",
            2 => StreamRowItem.FormatClock(pos),
            _ => $"{StreamRowItem.FormatClock(pos)} / {StreamRowItem.FormatClock(dur)}",
        };
        var spectrum = _audioHost.GetSpectrum(12);
        SpectrumText = spectrum is { Count: > 0 }
            ? string.Join(' ', spectrum.Select(v => new[] { '▁', '▂', '▃', '▄', '▅', '▆', '▇', '█' }[Math.Clamp((int)(v * 7.99f), 0, 7)]))
            : string.Empty;
        if (HasLoopRegion && pos >= LoopRegionEnd) _audioHost.Seek(LoopRegionStart);
    }

    private CancellationToken BeginWork(string message)
    {
        _workCts?.Cancel();
        _workCts = new CancellationTokenSource();
        IsBusy = true;
        ProgressValue = 0;
        StatusText = message;
        return _workCts.Token;
    }

    private void EndWork()
    {
        IsBusy = false;
        ProgressValue = 0;
    }

    private void ClearArchives()
    {
        foreach (var a in _openArchives) a.Dispose();
        _openArchives.Clear();
        _allStreams.Clear();
    }

    private void SaveSettings() => NextJson.Save(_paths.ToolSettingsFile, _settings);
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    private static float[] ComputeWaveformPeaks(byte[] pcm, PcmSampleFormat format, int buckets)
    {
        int sampleSize = format == PcmSampleFormat.F32Le ? 4 : 2;
        int totalSamples = pcm.Length / sampleSize;
        if (totalSamples == 0 || buckets <= 0) return [];
        int count = Math.Min(buckets, totalSamples);
        var peaks = new float[count];
        int step = Math.Max(1, totalSamples / count);
        int stride = Math.Max(1, step / 16);

        for (int b = 0; b < count; b++)
        {
            int start = b * step;
            int end = b == count - 1 ? totalSamples : Math.Min(totalSamples, start + step);
            float max = 0f;
            for (int i = start; i < end; i += stride)
            {
                int off = i * sampleSize;
                float amp = format == PcmSampleFormat.F32Le
                    ? Math.Abs(System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(pcm.AsSpan(off, 4)))
                    : Math.Abs(System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(off, 2)) / 32768f);
                if (amp > max) max = amp;
            }
            peaks[b] = Math.Clamp(max, 0f, 1f);
        }

        return peaks;
    }

    public void Dispose()
    {
        _uiTimer.Stop();
        _workCts?.Cancel();
        ClearArchives();
        _audioHost.Dispose();
    }
}
