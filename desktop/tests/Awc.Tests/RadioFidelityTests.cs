using System.Text.Json;
using Awc.Audio;
using Awc.Core.Games;
using Awc.Plugin.Rage.GameData;
using Awc.Core.Storage;
using Awc.Radio.Engine.Radio;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;
using Xunit;

namespace Awc.Tests;

public sealed class RadioFidelityTests
{
    [Fact]
    public void Crc32Hash_MatchesStandardIeeeCrc32()
    {
        // Standard IEEE CRC32("123456789") == 0xCBF43926
        Assert.Equal(0xCBF43926u, RadioStationSchedule.Crc32Hash("123456789"));
    }

    [Fact]
    public void RuleCurve_EvaluatesPiecewiseLinearAndCountTable()
    {
        var linear = new RuleCurve
        {
            Points = [[0.0, 0.0], [10.0, 1.0], [20.0, 0.5]],
        };
        Assert.Equal(0.0, linear.Evaluate(-5.0), 4);
        Assert.Equal(0.5, linear.Evaluate(5.0), 4);
        Assert.Equal(0.75, linear.Evaluate(15.0), 4);
        Assert.Equal(0.5, linear.Evaluate(99.0), 4);

        var countTable = new RuleCurve { Table = [1.0, 0.5, 0.0] };
        Assert.Equal(1.0, countTable.Evaluate(1));
        Assert.Equal(0.5, countTable.Evaluate(2));
        Assert.Equal(0.0, countTable.Evaluate(5));
    }

    [Fact]
    public void RuledSchedule_AppliesArchiveRulesTransitionsAndTalkOverDucking()
    {
        var songA = new RadioTrackEntry { BaseOffset = 1000, StreamIndex = 0, Title = "Song A", DurationSeconds = 120, CueInSeconds = 0.5 };
        var songB = new RadioTrackEntry { BaseOffset = 2000, StreamIndex = 0, Title = "Song B", DurationSeconds = 120, CueInSeconds = 0.25 };
        var jingle = new RadioTrackEntry { BaseOffset = 3000, StreamIndex = 0, Title = "ID 1", DurationSeconds = 5, Category = RadioCategory.Jingles };

        var rules = new StationProgrammeRules
        {
            Pools = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["music"] = [songA.Key, songB.Key],
                ["jingle"] = [jingle.Key],
            },
            Table = new Dictionary<string, List<RuleRow>>(StringComparer.OrdinalIgnoreCase)
            {
                [""] = [new RuleRow { FollowerCategory = "music", Factors = [new RuleFactor { Kind = "const", ConstantValue = 1.0 }] }],
                ["music"] = [new RuleRow { FollowerCategory = "jingle", Factors = [new RuleFactor { Kind = "const", ConstantValue = 1.0 }] }],
                ["jingle"] = [new RuleRow { FollowerCategory = "music", Factors = [new RuleFactor { Kind = "const", ConstantValue = 1.0 }] }],
            },
            Transitions = new Dictionary<string, Dictionary<string, List<TransitionRule>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["music"] = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["jingle"] = [new TransitionRule(1000, MoveMs: 0, OutFadeMs: 2000, OutShape: 1, StartOffsetMs: -3000, InFadeMs: 500, InShape: 1)],
                },
            },
        };

        var station = new RadioStationDefinition
        {
            Name = "Flash FM",
            Rules = rules,
            Songs = [songA, songB],
            Jingles = [jingle],
        };

        var sched = new RadioStationSchedule(station, contentFlags: RadioContentFlags.Default);
        var dayItems = sched.GetDaySchedule(20_000);

        Assert.True(dayItems.Count > 10);
        Assert.Equal("song", dayItems[0].Kind);
        Assert.Equal("jingle", dayItems[1].Kind);
        // Jingle starts 3.0 s before song 0 ends, and speech-protection prevents jingle fade-in against song
        Assert.True(dayItems[1].DayStartSeconds < dayItems[0].DayStartSeconds + dayItems[0].OnAirSeconds);
        Assert.Null(dayItems[1].FadeIn);
        // Song 0 gets a talk_over duck span for the overlapping jingle!
        var talkOver = sched.GetTalkOverSpans(dayItems[0]);
        Assert.NotEmpty(talkOver);
    }

    [Fact]
    public void GetSegmentAt_ResolvesLiveMixChapter()
    {
        var mix = new RadioTrackEntry
        {
            Title = "Club Mix",
            Chapters =
            [
                new MixChapter(0.0, "Intro Track", "DJ A"),
                new MixChapter(180.0, "Peak Track", "DJ B"),
                new MixChapter(360.0, "Outro Track", "DJ C"),
            ],
        };

        var seg = RadioStationSchedule.GetSegmentAt(mix, 210.0);
        Assert.NotNull(seg);
        Assert.Equal("Peak Track", seg!.Title);
        Assert.Equal("DJ B", seg.Artist);
    }

    [Fact]
    public void DualDeckRadioProvider_MixesOverlappingDecksSimultaneously()
    {
        using var dual = new DualDeckRadioProvider();
        using var outgoing = new FlatProvider(0.3f, frames: 4800);
        using var incoming = new FlatProvider(0.4f, frames: 4800);

        dual.ReplaceAll(outgoing, 0.0, ownsProvider: false);
        dual.QueueDeck(incoming, 0.0, ownsProvider: false);
        Assert.Equal(2, dual.ActiveDeckCount);

        var buf = new float[100];
        dual.ReadBytes(buf);
        Assert.InRange(buf[0], 0.69f, 0.71f); // 0.3 + 0.4 summed live
    }

    [Fact]
    public void RadioIndexLoader_ParsesLegacyPythonIndexWithFullMetadata()
    {
        string legacyJson = """
        {
          "news": [
            { "base": 900, "len": 5000, "idx": 0, "sec": 30.0, "title": "News 1" }
          ],
          "stations": {
            "Flash FM": {
              "news": true,
              "songs": [
                {
                  "base": 100, "len": 10000, "idx": 0, "sid": 305419896, "sec": 210.0, "hr": -300,
                  "title": "Out of Touch", "artist": "Hall & Oates", "cue": 0.45,
                  "dj": { "i": [1.0, 9.0, [[500, 0, 6.2]]] },
                  "m": [[0.0, "Part 1", "Artist 1"], [100.0, "Part 2", "Artist 2"]]
                }
              ],
              "talk": [
                { "base": 200, "len": 4000, "idx": 0, "sec": 18.0, "bed": true, "title": "DJ Banter 1" }
              ],
              "beds": [
                { "base": 300, "len": 6000, "idx": 0, "sec": 45.0, "title": "Bed 1" }
              ],
              "toads": [[600, 1, 4.5]],
              "rules": {
                "talkradio": false,
                "history": { "music": 10 },
                "sequence": ["show"],
                "pools": { "music": ["100_0"] },
                "table": { "": [["music", [1.0, ["h", "", [[0, 1.0], [24, 1.0]]]]]] },
                "mix": { "music": { "": [[1000, -1500, 2000, 1, -1000, 500, 1]] } }
              }
            }
          },
          "podcasts": {
            "Drunk Kings": [
              { "base": 700, "len": 9000, "idx": 0, "sec": 600.0, "title": "Episode 1" }
            ]
          }
        }
        """;

        using var doc = JsonDocument.Parse(legacyJson);
        var idx = RadioIndexLoader.ParseLegacyPythonIndex(doc.RootElement, AppPaths.Default);

        Assert.Single(idx.News);
        Assert.Single(idx.Stations);
        Assert.Single(idx.Podcasts);

        var st = idx.Stations[0];
        Assert.Equal("Flash FM", st.Name);
        Assert.True(st.HasNews);
        Assert.Single(st.DjToAds);
        Assert.NotNull(st.Rules);
        Assert.Equal(10, st.Rules!.History["music"]);
        Assert.Contains("show", st.Rules.Sequence);
        Assert.Single(st.Rules.Transitions["music"][""]);

        var song = st.Songs[0];
        Assert.Equal(-300, song.Headroom);
        Assert.Equal(0.45, song.CueInSeconds);
        Assert.NotNull(song.DjIntroWindow);
        Assert.Single(song.DjIntroWindow!.Lines);
        Assert.Equal(2, song.Chapters.Count);
        Assert.True(st.Talk[0].NeedsMusicBed);
    }

    private sealed class FlatProvider(float value, int frames) : ISoundDataProvider
    {
        private int _pos;
        public int Position => _pos;
        public int Length { get; } = frames * 2;
        public bool CanSeek => true;
        public SampleFormat SampleFormat => SampleFormat.F32;
        public int SampleRate => 48_000;
        public bool IsDisposed { get; private set; }
        public SoundFormatInfo? FormatInfo => null;
        public event EventHandler<EventArgs>? EndOfStreamReached;
        public event EventHandler<PositionChangedEventArgs>? PositionChanged;
        public int ReadBytes(Span<float> buffer)
        {
            int take = Math.Min(buffer.Length, Length - _pos);
            if (take <= 0) { EndOfStreamReached?.Invoke(this, EventArgs.Empty); return 0; }
            buffer[..take].Fill(value);
            _pos += take;
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(_pos));
            return take;
        }
        public void Seek(int offset) => _pos = Math.Clamp(offset, 0, Length) & ~1;
        public void Dispose() => IsDisposed = true;
    }
}
