using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Awc.Audio;
using Awc.Core.Score;

namespace Awc.Tool.App;

/// <summary>One part of the piece shown as a section pad.</summary>
public sealed class LivePartRow
{
    public int Index { get; }
    public string Title { get; }
    public string DurationText { get; }
    public ScorePart Part { get; }

    public LivePartRow(int index, ScorePart part)
    {
        Index = index;
        Part = part;
        Title = $"Part {index + 1}";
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
    private readonly NativeAudioHost? _host;
    private readonly ScoreLiveMixer? _mixer;
    private readonly ObservableCollection<LiveStemRow> _stemRows = [];
    private readonly DispatcherTimer? _timer;
    private CancellationTokenSource? _prepareCts;
    private bool _initialized;

    public ScoreLiveWindow()
    {
        InitializeComponent();
    }

    public ScoreLiveWindow(ScorePiece piece, string archivePath, bool flatHeadroom) : this()
    {
        HeaderText.Text = string.IsNullOrWhiteSpace(piece.Subgroup) ? piece.Title : $"{piece.Subgroup} — {piece.Title}";
        if (piece.Parts.Count == 0 || string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            PositionText.Text = "No playable sections for this piece (open the game folder first).";
            return;
        }

        _mixer = new ScoreLiveMixer(archivePath, piece, flatHeadroom);
        _host = new NativeAudioHost();
        _host.Play(_mixer, 0.0, ownsProvider: true);
        _host.Volume = 0.8f;

        PartsList.ItemsSource = piece.Parts.Select((p, i) => new LivePartRow(i, p)).ToList();
        foreach (var stem in _mixer.Stems.Values)
        {
            _stemRows.Add(new LiveStemRow(stem));
        }

        StemsList.ItemsSource = _stemRows;
        FollowBox.IsChecked = _mixer.FollowSections;
        LoopBox.IsChecked = _mixer.LoopPiece;
        FollowBox.IsCheckedChanged += (_, _) => { if (_mixer is not null) _mixer.FollowSections = FollowBox.IsChecked == true; };
        LoopBox.IsCheckedChanged += (_, _) => { if (_mixer is not null) _mixer.LoopPiece = LoopBox.IsChecked == true; };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => RefreshMeters();
        _timer.Start();
        _initialized = true;

        Opened += async (_, _) => await StartPartAsync(0);
        Closed += (_, _) =>
        {
            _timer?.Stop();
            _prepareCts?.Cancel();
            _host?.Dispose();
        };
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
        PositionText.Text = $"Part {part}/{_mixer.Parts.Count}   {s / 60}:{s % 60:D2} / {total / 60}:{total % 60:D2}   " +
                            $"{moment.Voices.Count} clip(s)";
    }
}
