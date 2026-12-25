using Awc.Core.Games;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Awc.Audio;

namespace Awc.Tool.App;

/// <summary>One part of the piece shown as a section pad.</summary>
public sealed class LivePartRow
{
    public int Index { get; }
    public string Title { get; }
    public string DurationText { get; }
    public ScorePart Part { get; }

    public LivePartRow(int index, ScorePart part, string? title = null)
    {
        Index = index;
        Part = part;
        Title = title ?? $"Part {index + 1}";
        int s = Math.Max(0, (int)Math.Round(part.DurationSeconds));
        DurationText = $"{s / 60}:{s % 60:D2}   {Math.Round(part.Bpm):0.#} BPM";
    }
}

/// <summary>One stem strip: the mixer's live controls plus its meter.</summary>
public sealed class LiveStemRow : INotifyPropertyChanged
{
    private readonly LiveStem _stem;
    private double _meter;

    public string Name => _stem.Name;
    public string Label => string.IsNullOrEmpty(_stem.Group) ? _stem.Name : $"{_stem.Group} · {_stem.Name}";

    public double Depth
    {
        get => _stem.Depth;
        set
        {
            _stem.Depth = (float)value;
            Raise();
        }
    }

    public double Pan
    {
        get => _stem.Pan;
        set
        {
            _stem.Pan = (float)value;
            Raise();
        }
    }

    public bool Muted
    {
        get => _stem.Muted;
        set
        {
            _stem.Muted = value;
            Raise();
        }
    }

    public bool Soloed
    {
        get => _stem.Soloed;
        set
        {
            _stem.Soloed = value;
            Raise();
        }
    }

    public double Gain
    {
        get => _stem.Gain;
        set
        {
            _stem.Gain = (float)value;
            Raise();
        }
    }

    public double Meter
    {
        get => _meter;
        set
        {
            _meter = value;
            Raise();
        }
    }

    public LiveStemRow(LiveStem stem) => _stem = stem;

    public void SetGroup(string group)
    {
        _stem.Group = group;
        Raise(nameof(Label));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// The live interactive-music player: the piece's sections as pads, a transport that can switch on the next bar
/// or beat, follow on/off, and a stem mixer with mute, solo, fader and meter (SparkIV's music player).
/// </summary>
public partial class ScoreLiveWindow : Window
{
    private NativeAudioHost? _host;
    private IScoreLiveMixer? _mixer;
    private IScoreLiveAudioProvider? _scoreAudio;
    private object? _automation;
    private readonly ObservableCollection<LiveStemRow> _stemRows = [];
    private readonly DispatcherTimer? _timer;
    private CancellationTokenSource? _prepareCts;
    private bool _initialized;
    private MusicModel? _model;
    private MusicScoreDef? _score;
    private uint[]? _keyByPart;
    private IReadOnlyList<ScoreStoryItem>? _story;
    private uint _lastSectionKey;
    private string _archivePath = string.Empty;
    private bool _flatHeadroom;
    private List<ScorePart> _partsForAudio = [];
    private int _outputChannels = 2;
    private bool _restarting;
    private bool _sequentialParts = true;
    private int _startIndex;
    private int _preparedFollowPart = -1;

    // Lanes zoom/pan state
    private double _laneZoom;
    private double _laneViewStart;
    private double _laneShownFrom;
    private double _laneShownSpan = 1.0;
    private bool _laneDragging;
    private bool _laneDragged;
    private double _laneDragX;
    private double _laneDragStart;

    public ScoreLiveWindow()
    {
        InitializeComponent();
    }

    public ScoreLiveWindow(
        ScorePiece piece,
        string archivePath,
        bool flatHeadroom,
        bool sequentialParts = true,
        IScoreLiveAudioProvider? scoreAudio = null) : this()
    {
        HeaderText.Text = string.IsNullOrWhiteSpace(piece.Subgroup) ? piece.Title : $"{piece.Subgroup} — {piece.Title}";
        if (string.IsNullOrWhiteSpace(HeaderText.Text)) HeaderText.Text = "Interactive score";
        _scoreAudio = scoreAudio ?? GameRegistry.FindWithCapability(GameCapabilities.InteractiveScore).OfType<IScoreLiveAudioProvider>().FirstOrDefault();
        if (_scoreAudio is null || piece.Parts.Count == 0 || string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            PositionText.Text = "No playable sections for this piece (open the game folder first).";
            return;
        }

        _archivePath = archivePath;
        _flatHeadroom = flatHeadroom;
        _sequentialParts = sequentialParts;
        _partsForAudio = piece.Parts.ToList();
        _automation = _scoreAudio.LoadAutomation(archivePath);
        _mixer = _scoreAudio.CreateLiveMixer(archivePath, piece, flatHeadroom, channels: 2, sequentialParts: sequentialParts, automation: _automation);
        _host = new NativeAudioHost();
        _host.Play(_mixer, 0.0, ownsProvider: true);
        _host.Volume = 0.8f;

        PartsList.ItemsSource = piece.Parts.Select((p, i) => new LivePartRow(i, p, string.IsNullOrWhiteSpace(p.Name) ? null : p.Name)).ToList();
        foreach (var stem in _mixer.Stems.Values)
        {
            _stemRows.Add(new LiveStemRow(stem));
        }

        StemsList.ItemsSource = _stemRows;
        FollowBox.IsChecked = _mixer.FollowSections;
        LoopBox.IsChecked = _mixer.LoopPiece;
        FollowBox.IsCheckedChanged += (_, _) => { if (_mixer is not null) _mixer.FollowSections = FollowBox.IsChecked == true; };
        LoopBox.IsCheckedChanged += (_, _) => { if (_mixer is not null) _mixer.LoopPiece = LoopBox.IsChecked == true; };
        ZoomSlider.PropertyChanged += (_, ev) =>
        {
            if (ev.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty)
            {
                _laneZoom = ZoomSlider.Value;
                DrawLanes(_mixer?.Peek());
            }
        };
        LanesCanvas.SizeChanged += (_, _) => DrawLanes(_mixer?.Peek());

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => RefreshMeters();
        _timer.Start();
        _initialized = true;

        // Only now: the XAML's SelectedIndex="0" raises SelectionChanged while the window is still
        // populating, before the named fields exist.
        OutputBox.SelectionChanged += OnOutputChanged;

        Opened += async (_, _) => await StartPartAsync(_startIndex);
        Closed += (_, _) =>
        {
            _timer?.Stop();
            _prepareCts?.Cancel();
            _host?.Dispose();
        };
    }

    /// <summary>The every-section player of one score (the catalog's sections), with the story's mission flow.</summary>
    public ScoreLiveWindow(MusicModel model, MusicScoreDef score, string archivePath, bool flatHeadroom,
        string? displayName = null, string? startTitle = null)
        : this(new ScorePiece { Title = score.Name, Parts = BuildParts(score, OrderedSections(score)) }, archivePath, flatHeadroom, sequentialParts: false)
    {
        _model = model;
        _score = score;
        MissionFlowExpander.IsVisible = true;
        // Mission order: the type 103 event numbers, not the order the objects happen to sit in the file.
        var ordered = OrderedSections(score);
        var parts = BuildParts(score, ordered);
        _keyByPart = ordered.Select(s => s.Key).ToArray();
        string name = !string.IsNullOrWhiteSpace(displayName) ? displayName! : score.Name;
        HeaderText.Text = $"{name} · {parts.Count} sections";

        var rows = new List<LivePartRow>(parts.Count);
        for (int i = 0; i < parts.Count; i++) rows.Add(new LivePartRow(i, parts[i], ordered[i].Title));
        PartsList.ItemsSource = rows;

        string target = NormalizeName(startTitle ?? displayName ?? string.Empty);
        if (target.Length > 0)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                string section = NormalizeName(rows[i].Title);
                if (section.Length == 0) continue;
                if (section.Contains(target, StringComparison.Ordinal) || target.Contains(section, StringComparison.Ordinal))
                {
                    _startIndex = i;
                    break;
                }
            }
        }

        var parents = score.Stems.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Parent, StringComparer.OrdinalIgnoreCase);
        foreach (var row in _stemRows)
        {
            if (parents.TryGetValue(row.Name, out var parent) && !string.IsNullOrEmpty(parent)) row.SetGroup(parent);
        }

        PopulateStory(_story);
    }

    private static List<ScorePart> BuildParts(MusicScoreDef score, IReadOnlyList<ScoreSectionDef> sections)
    {
        var provider = GameRegistry.FindWithCapability(GameCapabilities.InteractiveScore).OfType<IScoreStoryProvider>().FirstOrDefault();
        return provider?.PartsOf(score, sections) ?? [];
    }

    private static List<ScoreSectionDef> OrderedSections(MusicScoreDef score) =>
        score.Sections.OrderBy(s => s.Number).ToList();

    private static string NormalizeName(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        }

        return sb.ToString().Trim();
    }

    private async void OnLoadStoryClick(object? sender, RoutedEventArgs e)
    {
        if (_model is null)
        {
            StoryStatusText.Text = "Open a section player first.";
            return;
        }

        string path = StoryPathBox.Text?.Trim() ?? string.Empty;
        if (!File.Exists(path))
        {
            StoryStatusText.Text = "Pick the game's story pack (.rpf).";
            return;
        }

        StoryStatusText.Text = "Reading…";
        try
        {
            var storyProvider = GameRegistry.FindWithCapability(GameCapabilities.InteractiveScore).OfType<IScoreStoryProvider>().FirstOrDefault();
            if (storyProvider is null)
            {
                StoryStatusText.Text = "No story provider registered.";
                return;
            }
            _story = await Task.Run(() => storyProvider.LoadStory(path, _model, m => Dispatcher.UIThread.Post(() => StoryStatusText.Text = m)));
            PopulateStory(_story);
        }
        catch (Exception ex)
        {
            StoryStatusText.Text = "Story load failed: " + ex.Message;
        }
    }

    private void PopulateStory(IReadOnlyList<ScoreStoryItem>? story)
    {
        StoryList.Children.Clear();
        if (_model is null || _score is null)
        {
            StoryStatusText.Text = "The mission flow needs the every-section player.";
            return;
        }

        if (story is null)
        {
            StoryStatusText.Text = "Load a story pack to see its mission flow.";
            return;
        }

        var storyProvider = GameRegistry.FindWithCapability(GameCapabilities.InteractiveScore).OfType<IScoreStoryProvider>().FirstOrDefault();
        if (storyProvider is null) return;

        int count = 0;
        foreach (var ev in story)
        {
            if (!ev.SectionKeys.Any(k => _model.ByKey.TryGetValue(k, out var s2) && ReferenceEquals(s2.Score, _score)))
            {
                continue;
            }

            count++;
            StoryList.Children.Add(new Avalonia.Controls.TextBlock
            {
                Text = $"{ev.Key:X8}" + (ev.Stages.Count > 0 ? $"  stage {ev.Stages[0]:X8}" : string.Empty),
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
                FontSize = 11,
                Margin = new Avalonia.Thickness(0, 4, 0, 0),
            });

            foreach (var outcome in storyProvider.EvaluateOutcomes(ev, h => _mixer?.HasPlayed(h) ?? false, _lastSectionKey))
            {
                string label = outcome.SectionKey == 0
                    ? "(music stays)"
                    : _model.ByKey.TryGetValue(outcome.SectionKey, out var sec) ? sec.Title : $"{outcome.SectionKey:X8}";
                var button = new Avalonia.Controls.Button
                {
                    Content = "→ " + label,
                    FontSize = 11,
                    Padding = new Avalonia.Thickness(6, 2),
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                };
                string tip = string.Join("\n", outcome.Why);
                if (outcome.SyncCycle > 0) tip += $"\nwaits bar {outcome.SyncAt} of {outcome.SyncCycle}";
                if (!string.IsNullOrEmpty(tip)) Avalonia.Controls.ToolTip.SetTip(button, tip);
                uint key = outcome.SectionKey;
                int syncCycle = outcome.SyncCycle;
                int syncAt = outcome.SyncAt;
                button.Click += async (_, _) => await JumpToSectionAsync(key, syncCycle, syncAt);
                StoryList.Children.Add(button);
            }
        }

        StoryStatusText.Text = count == 0 ? "No story events for this score." : $"{count} events";
    }

    private async Task JumpToSectionAsync(uint key, int syncCycle = 0, int syncAt = 0)
    {
        if (_keyByPart is null || _mixer is null) return;
        int index = Array.IndexOf(_keyByPart, key);
        if (index < 0) return;
        _lastSectionKey = key;

        _prepareCts?.Cancel();
        var cts = new CancellationTokenSource();
        _prepareCts = cts;
        try
        {
            await Task.Run(() => _mixer.Prepare(index, cts.Token), cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (cts.IsCancellationRequested) return;
        if (syncCycle > 0) _mixer.ChangeOnGrid(index, syncCycle, syncAt);
        else _mixer.Change(index, SelectedTiming);
    }

    private void OnOutputChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_restarting || OutputBox is null || _mixer is null || _host is null || _partsForAudio.Count == 0) return;
        int channels = OutputBox.SelectedIndex switch { 1 => 6, 2 => 8, _ => 2 };
        if (channels == _outputChannels) return;
        RestartAudio(channels);
    }

    private void RestartAudio(int channels)
    {
        if (_restarting || _mixer is null || _partsForAudio.Count == 0) return;
        int current = _mixer.PartIndex;
        _restarting = true;
        try
        {
            _host?.Dispose();
            _mixer.Dispose();

            var piece = new ScorePiece { Parts = _partsForAudio };
            var mixer = _scoreAudio!.CreateLiveMixer(_archivePath, piece, _flatHeadroom, channels, sequentialParts: _sequentialParts, automation: _automation);
            var host = new NativeAudioHost(new AudioPipelineConfig(Channels: channels));
            host.Play(mixer, 0.0, ownsProvider: true);
            host.Volume = 0.8f;
            _mixer = mixer;
            _host = host;
            _outputChannels = channels;
            mixer.Change(current, ScoreSwitchTiming.Now);

            _stemRows.Clear();
            foreach (var stem in mixer.Stems.Values) _stemRows.Add(new LiveStemRow(stem));
            StemsList.ItemsSource = _stemRows;
        }
        catch (Exception ex)
        {
            // the device may not offer that many channels: back to stereo, once
            _restarting = true;
            OutputBox.SelectedIndex = 0;
            _outputChannels = 2;
            try
            {
                _host?.Dispose();
                _mixer?.Dispose();
                var piece = new ScorePiece { Parts = _partsForAudio };
                var mixer = _scoreAudio!.CreateLiveMixer(_archivePath, piece, _flatHeadroom, 2, sequentialParts: _sequentialParts, automation: _automation);
                var host = new NativeAudioHost();
                host.Play(mixer, 0.0, ownsProvider: true);
                host.Volume = 0.8f;
                _mixer = mixer;
                _host = host;
                mixer.Change(current, ScoreSwitchTiming.Now);
                _stemRows.Clear();
                foreach (var stem in mixer.Stems.Values) _stemRows.Add(new LiveStemRow(stem));
                StemsList.ItemsSource = _stemRows;
                StoryStatusText.Text = $"Output {channels} failed ({ex.Message}); stereo.";
            }
            catch (Exception fallback)
            {
                StoryStatusText.Text = $"Audio output failed: {fallback.Message}";
            }
            finally
            {
                _restarting = false;
            }

            return;
        }
        finally
        {
            _restarting = false;
        }

        StoryStatusText.Text = channels == 2 ? "Stereo output." : $"{channels} channel output.";
    }

    private ScoreSwitchTiming SelectedTiming => TimingBox.SelectedIndex switch
    {
        1 => ScoreSwitchTiming.NextBeat,
        2 => ScoreSwitchTiming.Now,
        _ => ScoreSwitchTiming.NextBar,
    };

    private async Task StartPartAsync(int index)
    {
        if (_mixer is null) return;
        if (_keyByPart is not null && index >= 0 && index < _keyByPart.Length) _lastSectionKey = _keyByPart[index];
        _prepareCts?.Cancel();
        var cts = new CancellationTokenSource();
        _prepareCts = cts;
        try
        {
            await Task.Run(() => _mixer.Prepare(index, cts.Token), cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!cts.IsCancellationRequested)
        {
            _mixer.Change(index, _initialized ? SelectedTiming : ScoreSwitchTiming.Now);
        }
    }

    private void OnSectionSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (PartsList.SelectedIndex < 0) return;
        _ = StartPartAsync(PartsList.SelectedIndex);
    }

    private async void OnPlaySelectedClick(object? sender, RoutedEventArgs e)
    {
        if (PartsList.SelectedIndex >= 0)
        {
            await StartPartAsync(PartsList.SelectedIndex);
        }
    }

    private async void OnPartDoubleTapped(object? sender, RoutedEventArgs e)
    {
        if (PartsList.SelectedIndex >= 0)
        {
            await StartPartAsync(PartsList.SelectedIndex);
        }
    }

    private void OnPlayPauseClick(object? sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        if (_host.IsPlaying)
        {
            _host.Pause();
            PlayPauseButton.Content = "Play";
        }
        else if (_host.IsPaused)
        {
            _host.Resume();
            PlayPauseButton.Content = "Pause";
        }
        else
        {
            _host.Play(_mixer!, 0.0, ownsProvider: false);
            PlayPauseButton.Content = "Pause";
        }
    }

    private void OnStopClick(object? sender, RoutedEventArgs e)
    {
        _host?.Stop();
        PlayPauseButton.Content = "Play";
    }

    private void RefreshMeters()
    {
        if (_mixer is null) return;
        var moment = _mixer.Peek();
        foreach (var row in _stemRows)
        {
            row.Meter = moment.Peaks.TryGetValue(row.Name, out float peak) ? peak : 0.0;
        }

        int s = (int)moment.Seconds, total = (int)moment.PartSeconds;
        int part = moment.PartIndex + 1;
        double bpm = moment.PartIndex >= 0 && moment.PartIndex < _mixer.Parts.Count ? _mixer.Parts[moment.PartIndex].Bpm : 0;
        string title = moment.PartIndex >= 0 && PartsList.ItemsSource is IEnumerable<LivePartRow> rows
            ? rows.ElementAtOrDefault(moment.PartIndex)?.Title ?? $"Part {part}"
            : $"Part {part}";
        bool looping = total > 0 && s > total;
        string span = looping ? $"{s / 60}:{s % 60:D2} / loop" : $"{s / 60}:{s % 60:D2} / {total / 60}:{total % 60:D2}";
        PositionText.Text = $"{part}/{_mixer.Parts.Count} · {title}   {span}" +
                            (bpm > 0 ? $" · {Math.Round(bpm):0.#} BPM" : string.Empty) +
                            $" · {moment.Voices.Count} clip(s)" +
                            (moment.ChannelPeaks.Length > 2 ? $" · {moment.ChannelPeaks.Length} ch" : string.Empty);
        SectionProgress.Value = total > 0 ? Math.Clamp((looping ? s % total : s) / total, 0, 1) : 0;
        MasterL.Value = moment.PeakLeft;
        MasterR.Value = moment.PeakRight;
        DrawLanes(moment);

        // Pre-decode the follow section in the background so automatic Follow transitions never stall the audio thread.
        int nextPart = _mixer.NextPartIndex(moment.PartIndex);
        if (nextPart >= 0 && nextPart != _preparedFollowPart)
        {
            _preparedFollowPart = nextPart;
            var mixer = _mixer;
            _ = Task.Run(() => mixer.Prepare(nextPart));
        }
    }

    // ------------------------------------------------------------------ Timeline Lanes (zoom + jump)

    private (double Total, double BarSec, int BeatsPerBar) GetSectionTiming(ScorePart part)
    {
        double bpm = part.Bpm > 1 ? part.Bpm : 120.0;
        int bpb = Math.Clamp(part.BeatsPerBar, 1, 32);
        double beat = 60.0 / bpm;
        double bar = beat * bpb;
        double total = Math.Max(bar, part.DurationSeconds);
        return (total, bar, bpb);
    }

    private void ComputeLaneWindow(ScorePart part)
    {
        var (total, bar, _) = GetSectionTiming(part);
        double minSpan = Math.Min(total, Math.Max(bar, 1.0));
        double t = Math.Clamp(_laneZoom / 100.0, 0.0, 1.0);
        // Smooth exponential zoom from full section down to ~1 bar
        _laneShownSpan = total * Math.Pow(minSpan / total, t);
        _laneViewStart = Math.Clamp(_laneViewStart, 0.0, Math.Max(0.0, total - _laneShownSpan));
        _laneShownFrom = _laneViewStart;
    }

    private void DrawLanes(LiveMoment? moment)
    {
        if (LanesCanvas is null || _mixer is null) return;
        double w = LanesCanvas.Bounds.Width;
        double h = LanesCanvas.Bounds.Height;
        if (w < 20 || h < 20) return;

        LanesCanvas.Children.Clear();
        int pi = moment?.PartIndex ?? PartsList.SelectedIndex;
        if (pi < 0 || pi >= _mixer.Parts.Count) return;

        var part = _mixer.Parts[pi];
        ComputeLaneWindow(part);
        var (total, barSec, bpb) = GetSectionTiming(part);
        double beatSec = barSec / bpb;
        double endSec = _laneShownFrom + _laneShownSpan;

        const double rulerH = 18.0;
        const double labelW = 96.0;
        double trackW = Math.Max(10.0, w - labelW);
        double XOf(double sec) => labelW + (sec - _laneShownFrom) / _laneShownSpan * trackW;

        // 1. Beat & bar grid
        var gridBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
        var barBrush = new SolidColorBrush(Color.FromArgb(95, 255, 210, 130));
        var textBrush = new SolidColorBrush(Color.FromArgb(190, 220, 220, 230));
        int firstBar = Math.Max(0, (int)Math.Floor(_laneShownFrom / barSec));
        int lastBar = (int)Math.Ceiling(endSec / barSec);
        for (int bar = firstBar; bar <= lastBar; bar++)
        {
            double bx = XOf(bar * barSec);
            if (bx >= labelW && bx <= w)
            {
                LanesCanvas.Children.Add(new Line
                {
                    StartPoint = new Point(bx, 0),
                    EndPoint = new Point(bx, h),
                    Stroke = barBrush,
                    StrokeThickness = 1,
                });
                double barPx = (barSec / _laneShownSpan) * trackW;
                double barTime = bar * barSec;
                int tSec = (int)Math.Round(barTime);
                string barText = barPx >= 52 ? $"{bar + 1} ({tSec / 60}:{tSec % 60:D2})" : $"{bar + 1}";
                var lbl = new TextBlock
                {
                    Text = barText,
                    FontSize = 10,
                    Foreground = textBrush,
                };
                Canvas.SetLeft(lbl, bx + 3);
                Canvas.SetTop(lbl, 1);
                LanesCanvas.Children.Add(lbl);
            }

            if (_laneShownSpan / beatSec <= 48)
            {
                for (int bt = 1; bt < bpb; bt++)
                {
                    double tx = XOf(bar * barSec + bt * beatSec);
                    if (tx >= labelW && tx <= w)
                    {
                        LanesCanvas.Children.Add(new Line
                        {
                            StartPoint = new Point(tx, rulerH),
                            EndPoint = new Point(tx, h),
                            Stroke = gridBrush,
                            StrokeThickness = 1,
                        });
                    }
                }
            }
        }

        // 2. Stem lanes
        var stems = part.Clips
            .Where(c => c.Frames > 0)
            .GroupBy(c => string.IsNullOrWhiteSpace(c.StemName) ? "Stem" : c.StemName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (stems.Count > 0)
        {
            double laneH = Math.Clamp((h - rulerH - 4) / stems.Count, 12.0, 28.0);
            var activeClipBrush = new SolidColorBrush(Color.FromArgb(175, 255, 110, 199));
            var loopClipBrush = new SolidColorBrush(Color.FromArgb(145, 70, 210, 255));
            var mutedBrush = new SolidColorBrush(Color.FromArgb(70, 140, 140, 150));

            for (int si = 0; si < stems.Count; si++)
            {
                double y = rulerH + si * laneH;
                if (y >= h) break;
                string stemName = stems[si].Key;
                bool isMuted = _mixer.Stems.TryGetValue(stemName, out var st) && st.Muted;

                var stemLbl = new TextBlock
                {
                    Text = stemName,
                    FontSize = 10.5,
                    Width = labelW - 6,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = isMuted ? new SolidColorBrush(Color.FromArgb(120, 180, 180, 190)) : textBrush,
                };
                Canvas.SetLeft(stemLbl, 4);
                Canvas.SetTop(stemLbl, y + Math.Max(0, (laneH - 14) / 2));
                LanesCanvas.Children.Add(stemLbl);

                foreach (var clip in stems[si])
                {
                    double clipStart = clip.FromSeconds;
                    double clipDur = clip.Frames / (double)AudioPipelineConfig.DefaultSampleRate;
                    double clipEnd = clip.IsLoop ? total : Math.Min(total, clipStart + clipDur);
                    if (clipEnd < _laneShownFrom || clipStart > endSec) continue;

                    double x0 = Math.Max(labelW, XOf(clipStart));
                    double x1 = Math.Min(w, XOf(clipEnd));
                    if (x1 - x0 < 2) continue;

                    var rect = new Rectangle
                    {
                        Width = x1 - x0,
                        Height = Math.Max(6, laneH - 4),
                        RadiusX = 3,
                        RadiusY = 3,
                        Fill = isMuted ? mutedBrush : (clip.IsLoop ? loopClipBrush : activeClipBrush),
                    };
                    Canvas.SetLeft(rect, x0);
                    Canvas.SetTop(rect, y + 2);
                    LanesCanvas.Children.Add(rect);

                    // Mark loop-start inside the clip when present
                    if (clip.IsLoop && clip.LoopStart > 0)
                    {
                        double lx = XOf(clipStart + clip.LoopStart / (double)AudioPipelineConfig.DefaultSampleRate);
                        if (lx >= x0 && lx <= x1)
                        {
                            LanesCanvas.Children.Add(new Line
                            {
                                StartPoint = new Point(lx, y + 2),
                                EndPoint = new Point(lx, y + laneH - 2),
                                Stroke = Brushes.White,
                                StrokeThickness = 1.2,
                            });
                        }
                    }
                }
            }
        }

        // 3. Playhead cursor
        if (moment is not null && moment.PartIndex == pi)
        {
            double curSec = total > 0 ? moment.Seconds % total : moment.Seconds;
            double px = XOf(curSec);
            if (px >= labelW && px <= w)
            {
                LanesCanvas.Children.Add(new Line
                {
                    StartPoint = new Point(px, 0),
                    EndPoint = new Point(px, h),
                    Stroke = new SolidColorBrush(Color.FromRgb(255, 225, 110)),
                    StrokeThickness = 2,
                });
            }
        }
    }

    private void OnLanesPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_mixer is null) return;
        var pt = e.GetPosition(LanesCanvas);
        _laneDragging = true;
        _laneDragged = false;
        _laneDragX = pt.X;
        _laneDragStart = _laneViewStart;
        e.Pointer.Capture(LanesCanvas);
    }

    private void OnLanesPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_laneDragging || _mixer is null) return;
        var pt = e.GetPosition(LanesCanvas);
        double dx = pt.X - _laneDragX;
        if (Math.Abs(dx) > 4) _laneDragged = true;
        if (_laneDragged)
        {
            double trackW = Math.Max(10.0, LanesCanvas.Bounds.Width - 96.0);
            _laneViewStart = _laneDragStart - (dx / trackW) * _laneShownSpan;
            DrawLanes(_mixer.Peek());
        }
    }

    private void OnLanesPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_laneDragging) return;
        _laneDragging = false;
        e.Pointer.Capture(null);
        if (!_laneDragged && _mixer is not null)
        {
            var pt = e.GetPosition(LanesCanvas);
            double trackW = Math.Max(10.0, LanesCanvas.Bounds.Width - 96.0);
            double frac = Math.Clamp((pt.X - 96.0) / trackW, 0.0, 1.0);
            double targetSec = _laneShownFrom + frac * _laneShownSpan;
            _mixer.Jump(targetSec);
            DrawLanes(_mixer.Peek());
        }
    }

    private void OnLanesPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_mixer is null) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            double delta = e.Delta.Y > 0 ? 10.0 : -10.0;
            ZoomSlider.Value = Math.Clamp(ZoomSlider.Value + delta, 0.0, 100.0);
        }
        else
        {
            _laneViewStart -= e.Delta.Y * _laneShownSpan * 0.15;
            DrawLanes(_mixer.Peek());
        }
        e.Handled = true;
    }
}
