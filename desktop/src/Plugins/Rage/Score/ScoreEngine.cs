using System.Text;
using System.Text.Json;
using Awc.Plugin.Rage.Metadata;
using Awc.Core.Storage;
using Awc.Core.Localization;

namespace Awc.Plugin.Rage.Score;

/// <summary>
/// One placed clip entry inside a <see cref="ScorePart"/> (exact 1:1 port of <c>score.json</c> <c>parts[].clips[]</c>).
/// </summary>
public sealed class ScoreClip
{
    public long Pos { get; set; }
    public long Size { get; set; }
    public long Frames { get; set; }
    public int Channels { get; set; } = 2;
    public bool IsLoop { get; set; }
    public string StemName { get; set; } = string.Empty;
    public double FromSeconds { get; set; }
    public double UntilSeconds { get; set; }
    public int FadeInMs { get; set; }
    public int FadeOutMs { get; set; }
    public uint StreamId { get; set; }
    public int? StreamNumber { get; set; }
    public long? BankAt { get; set; }
    public uint? BankHash { get; set; }
    public short Headroom { get; set; }
    /// <summary>
    /// Linear gain of the stem's mix level from the music chunk (SparkIV <c>MusicStem.TotalDb</c> → 10^(dB/20)).
    /// 1.0 when the catalog has no stem levels (older caches).
    /// </summary>
    public float StemGain { get; set; } = 1.0f;
    /// <summary>The AWC loop start in frames: -1 none, 0 the whole track, n an intro then from n (SparkIV).</summary>
    public long LoopStart { get; set; } = -1;
    /// <summary>The clip's play-state object (SparkIV MusicClip.Handle), used by the story conditions.</summary>
    public uint Handle { get; set; }
    /// <summary>The clip's own T107 object hash in music_common.dat86.rel (0 in older caches).</summary>
    public uint ClipHash { get; set; }
}

public sealed class ScorePart
{
    public string Name { get; set; } = string.Empty;
    public double DurationSeconds { get; set; }
    /// <summary>The section's tempo, so parts of one piece can differ (BIL House: 128 and 119.5).</summary>
    public double Bpm { get; set; }
    /// <summary>The section's metre (4 in every section SparkIV checked).</summary>
    public int BeatsPerBar { get; set; } = 4;
    /// <summary>The part that follows this one (a section's follow), or -1.</summary>
    public int FollowIndex { get; set; } = -1;
    public List<ScoreClip> Clips { get; set; } = [];
}

public sealed record PlacedScoreClip(double BeginSeconds, double LengthSeconds, ScoreClip Clip);

/// <summary>
/// A single audio stem/layer belonging to an interactive Score piece.
/// </summary>
public sealed class ScoreStemInfo
{
    public int? Number { get; set; }
    public string StreamIdHex { get; set; } = string.Empty;
    public string StemName { get; set; } = string.Empty;
    public int Channels { get; set; } = 2;
    public string ChannelsLabel => Channels == 1 ? "Mono" : "Stereo";
    public double DurationSeconds { get; set; }
    public string DurationText
    {
        get
        {
            int s = Math.Max(0, (int)Math.Round(DurationSeconds));
            return $"{s / 60}:{s % 60:D2}";
        }
    }
    public string BankName { get; set; } = string.Empty;
    public string BankHash { get; set; } = string.Empty;
    public long BaseOffset { get; set; }
    public long Length { get; set; }
    public int StreamIndex { get; set; }
    public bool IsRawBankStream { get; set; }
    public short Headroom { get; set; }
}

/// <summary>
/// An interactive Score piece (Open world, Missions, Compounds, Activities, Music in places, or Menu &amp; loading screens).
/// </summary>
public sealed class ScorePiece
{
    public string Id { get; set; } = string.Empty;
    public string Group { get; set; } = "openworld";
    public string Subgroup { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>The score (project) the piece belongs to; the live player's section list is keyed by it.</summary>
    public uint Project { get; set; }
    public double DurationSeconds { get; set; }
    public string DurationText
    {
        get
        {
            int s = Math.Max(0, (int)Math.Round(DurationSeconds));
            return $"{s / 60}:{s % 60:D2}";
        }
    }
    public double Bpm { get; set; }
    public int PartCount { get; set; }
    public bool IsDirectCopy { get; set; }
    public List<ScorePart> Parts { get; set; } = [];
    public List<ScoreStemInfo> Stems { get; set; } = [];
}

public sealed class ScoreStemDef
{
    public uint Key { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Parent { get; set; } = string.Empty;
    public float VolumeDb { get; set; }
}

public sealed class ScoreSectionDef
{
    public uint Key { get; set; }
    public int Number { get; set; }
    public string Name { get; set; } = string.Empty;
    public double Bpm { get; set; }
    public int BeatsPerBar { get; set; } = 4;
    public uint FollowKey { get; set; }
    public double FollowBeats { get; set; }
    public List<ScoreClip> Clips { get; set; } = [];
    public MusicScoreDef? Score { get; set; }
    public ScoreSectionDef? Follow { get; set; }
    public List<string> Events { get; } = [];
    public string Title => Events.Count > 0 ? Events[0] : (string.IsNullOrEmpty(Name) ? $"#{Number}" : Name);
    public override string ToString() => Title;
}

public sealed class MusicScoreDef
{
    public uint Project { get; set; }
    public string Name { get; set; } = string.Empty;
    public List<ScoreStemDef> Stems { get; set; } = [];
    public List<ScoreSectionDef> Sections { get; set; } = [];
    /// <summary>Event name -> section number (the score's own event table).</summary>
    public List<(string Name, int Number)> Events { get; set; } = [];
    public override string ToString() => Name;
}

/// <summary>The score as sections and events (the live player's pads and the story's targets).</summary>
public sealed class MusicModel
{
    public List<MusicScoreDef> Scores { get; } = [];
    public Dictionary<uint, ScoreSectionDef> ByKey { get; } = [];
    public Dictionary<uint, ScoreClip> ByHandle { get; } = [];
    public Dictionary<uint, uint[]> Sets { get; } = [];
    public Dictionary<uint, (int Cycle, int At)> Syncs { get; } = [];
    public ScoreSectionDef? SectionOf(uint key) => ByKey.TryGetValue(key, out var s) ? s : null;
    public (int Cycle, int At)? SyncOf(uint key) => Syncs.TryGetValue(key, out var s) ? s : null;
    public ScoreClip? ClipOfHandle(uint handle) => ByHandle.TryGetValue(handle, out var c) ? c : null;

    /// <summary>The play-state objects of a set (type 2), its nested sets resolved; null when the key is no set.</summary>
    public IReadOnlyCollection<uint>? HandlesOfSet(uint key)
    {
        if (!Sets.ContainsKey(key)) return null;
        var result = new HashSet<uint>();
        var todo = new Stack<uint>();
        var seen = new HashSet<uint>();
        todo.Push(key);
        while (todo.Count > 0)
        {
            uint k = todo.Pop();
            if (!seen.Add(k)) continue;
            if (Sets.TryGetValue(k, out var members))
            {
                foreach (var m in members) todo.Push(m);
            }
            else
            {
                result.Add(k);
            }
        }

        return result;
    }
}

public sealed class ScoreCacheDocument
{
    public int SchemaVersion { get; set; } = NextJson.CurrentSchemaVersion;
    public string ArchivePath { get; set; } = string.Empty;
    public List<ScorePiece> Pieces { get; set; } = [];
    public MusicModel Music { get; set; } = new();
}

/// <summary>
/// Port of <c>extractor/awc_score.py</c>: Score piece cache loading (both new .NET schema and legacy Python <c>score.json</c>),
/// CSV name export, and Audacity label/project helpers.
/// </summary>
public static class ScoreEngine
{
    public static readonly string[] Groups = ["openworld", "mission", "compound", "activity", "places", "menu"];

    public static string NormalizeGroup(string? group) => (group ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "open_world" or "openworld" => "openworld",
        "missions" or "mission" => "mission",
        "compounds" or "compound" => "compound",
        "activities" or "activity" => "activity",
        "places" or "place" => "places",
        "menu" => "menu",
        var other => string.IsNullOrEmpty(other) ? "openworld" : other,
    };

    public static ScoreCacheDocument LoadCache(AppPaths? paths = null)
    {
        paths ??= AppPaths.Default;
        if (!File.Exists(paths.ScoreCacheFile))
        {
            return new ScoreCacheDocument();
        }

        try
        {
            string json = File.ReadAllText(paths.ScoreCacheFile);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // If it already has schemaVersion, deserialize directly
            if (root.TryGetProperty("schemaVersion", out _))
            {
                var parsed = JsonSerializer.Deserialize<ScoreCacheDocument>(json, NextJson.Options) ?? new ScoreCacheDocument();
                foreach (var item in parsed.Pieces) item.Group = NormalizeGroup(item.Group);
                return parsed;
            }

            // Otherwise parse legacy Python score.json schema seamlessly
            var result = new ScoreCacheDocument
            {
                ArchivePath = root.TryGetProperty("path", out var p) ? (p.GetString() ?? string.Empty) : string.Empty,
            };

            if (root.TryGetProperty("pieces", out var piecesEl) && piecesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in piecesEl.EnumerateArray())
                {
                    var piece = new ScorePiece
                    {
                        Id = GetStr(el, "id"),
                        Project = (uint)GetDouble(el, "project"),
                        Group = NormalizeGroup(GetStr(el, "group", "openworld")),
                        Subgroup = GetStr(el, "sub"),
                        Title = GetStr(el, "title"),
                        Name = GetStr(el, "name"),
                        DurationSeconds = GetDouble(el, "sec"),
                        Bpm = GetDouble(el, "bpm"),
                        IsDirectCopy = el.TryGetProperty("copy", out var cp) && cp.ValueKind == JsonValueKind.Array && cp.GetArrayLength() > 0,
                    };

                    if (el.TryGetProperty("parts", out var partsEl) && partsEl.ValueKind == JsonValueKind.Array)
                    {
                        piece.PartCount = partsEl.GetArrayLength();
                        var seenPos = new HashSet<long>();
                        foreach (var partEl in partsEl.EnumerateArray())
                        {
                            var part = new ScorePart
                            {
                                Name = GetStr(partEl, "name"),
                                DurationSeconds = GetDouble(partEl, "sec"),
                                Bpm = GetDouble(partEl, "bpm"),
                                BeatsPerBar = Math.Clamp((int)GetDouble(partEl, "bb", 4), 1, 32),
                            };
                            if (partEl.TryGetProperty("clips", out var clipsEl) && clipsEl.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var clipEl in clipsEl.EnumerateArray())
                                {
                                    if (clipEl.ValueKind != JsonValueKind.Array || clipEl.GetArrayLength() < 6) continue;
                                    long pos = GetArrInt64(clipEl, 0);
                                    long size = GetArrInt64(clipEl, 1);
                                    long frames = GetArrInt64(clipEl, 2);
                                    int ch = Math.Max(1, (int)GetArrInt64(clipEl, 3, 2));
                                    bool isLoop = GetArrBool(clipEl, 4);
                                    string stemName = GetArrStr(clipEl, 5, "STEM");
                                    double fromSec = GetArrDouble(clipEl, 6);
                                    double untilSec = GetArrDouble(clipEl, 7);
                                    int fadeInMs = (int)GetArrInt64(clipEl, 8);
                                    int fadeOutMs = (int)GetArrInt64(clipEl, 9);
                                    uint? sid = clipEl.GetArrayLength() > 10 && clipEl[10].ValueKind == JsonValueKind.Number ? (uint)clipEl[10].GetInt64() : null;
                                    int? snum = clipEl.GetArrayLength() > 11 && clipEl[11].ValueKind == JsonValueKind.Number ? clipEl[11].GetInt32() : null;
                                    long? bankAt = clipEl.GetArrayLength() > 12 && clipEl[12].ValueKind == JsonValueKind.Number ? clipEl[12].GetInt64() : null;
                                    uint? bankHash = clipEl.GetArrayLength() > 13 && clipEl[13].ValueKind == JsonValueKind.Number ? (uint)clipEl[13].GetInt64() : null;
                                    int hrRaw = clipEl.GetArrayLength() > 14 && clipEl[14].ValueKind == JsonValueKind.Number ? clipEl[14].GetInt32() : 0;
                                    if (hrRaw >= 32768) hrRaw -= 65536;
                                    short hr = (short)Math.Clamp(hrRaw, short.MinValue, short.MaxValue);
                                    float stemGain = (float)Math.Clamp(GetArrDouble(clipEl, 15, 1.0), 0.0, 4.0);
                                    long loopStart = clipEl.GetArrayLength() > 16 && clipEl[16].ValueKind == JsonValueKind.Number
                                        ? clipEl[16].GetInt64()
                                        : -1;
                                    uint handle = clipEl.GetArrayLength() > 17 && clipEl[17].ValueKind == JsonValueKind.Number
                                        ? (uint)clipEl[17].GetInt64()
                                        : 0u;
                                    uint clipHash = clipEl.GetArrayLength() > 18 && clipEl[18].ValueKind == JsonValueKind.Number
                                        ? (uint)clipEl[18].GetInt64()
                                        : 0u;

                                    var sc = new ScoreClip
                                    {
                                        Pos = pos,
                                        Size = size,
                                        Frames = frames,
                                        Channels = ch,
                                        IsLoop = isLoop,
                                        StemName = string.IsNullOrWhiteSpace(stemName) ? "STEM" : stemName,
                                        FromSeconds = fromSec,
                                        UntilSeconds = untilSec,
                                        FadeInMs = fadeInMs,
                                        FadeOutMs = fadeOutMs,
                                        StreamId = sid ?? 0,
                                        StreamNumber = snum,
                                        BankAt = bankAt,
                                        BankHash = bankHash,
                                        Headroom = hr,
                                        StemGain = stemGain,
                                        LoopStart = loopStart,
                                        Handle = handle,
                                        ClipHash = clipHash,
                                    };
                                    part.Clips.Add(sc);

                                    // Exact 1:1 match of awc_score.py::piece_streams()
                                    if (seenPos.Add(pos))
                                    {
                                        piece.Stems.Add(new ScoreStemInfo
                                        {
                                            Number = snum,
                                            StreamIdHex = sid.HasValue ? $"{sid.Value:X8}" : string.Empty,
                                            StemName = sc.StemName,
                                            Channels = ch,
                                            DurationSeconds = frames > 0 ? frames / 48000.0 : part.DurationSeconds,
                                            BankName = bankAt.HasValue ? $"0x{bankAt.Value:X}" : $"0x{pos:X}",
                                            BankHash = bankHash.HasValue ? $"{bankHash.Value:X8}" : string.Empty,
                                            BaseOffset = pos,
                                            Length = size,
                                            StreamIndex = 0,
                                            IsRawBankStream = true,
                                            Headroom = hr,
                                        });
                                    }
                                }
                            }
                            piece.Parts.Add(part);
                        }
                    }

                    if (el.TryGetProperty("copy", out var copyEl) && copyEl.ValueKind == JsonValueKind.Array && copyEl.GetArrayLength() > 0)
                    {
                        ParseCopyField(copyEl, piece);
                    }

                    result.Pieces.Add(piece);
                }
            }

            try
            {
                result.Music = ReadMusic(root);
            }
            catch (Exception ex)
            {
                // never lose the pieces because the extra music model does not parse
                System.Diagnostics.Trace.WriteLine($"[ScoreEngine.LoadCache] music model failed: {ex}");
            }

            return result;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[ScoreEngine.LoadCache] Failed to parse '{paths.ScoreCacheFile}': {ex}");
            return new ScoreCacheDocument();
        }
    }

    private static MusicModel ReadMusic(JsonElement root)
    {
        var model = new MusicModel();
        if (!root.TryGetProperty("music", out var musicEl))
        {
            return model;
        }

        JsonElement scoresEl = musicEl;
        if (musicEl.ValueKind == JsonValueKind.Object)
        {
            if (musicEl.TryGetProperty("sets", out var setsEl) && setsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var set in setsEl.EnumerateArray())
                {
                    if (set.ValueKind != JsonValueKind.Array || set.GetArrayLength() < 1) continue;
                    uint key = (uint)GetArrInt64(set, 0);
                    var members = new List<uint>();
                    for (int i = 1; i < set.GetArrayLength(); i++) members.Add((uint)GetArrInt64(set, i));
                    model.Sets[key] = members.ToArray();
                }
            }

            if (musicEl.TryGetProperty("syncs", out var syncEl) && syncEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var sync in syncEl.EnumerateArray())
                {
                    if (sync.ValueKind == JsonValueKind.Array && sync.GetArrayLength() >= 3)
                    {
                        model.Syncs[(uint)GetArrInt64(sync, 0)] = ((int)GetArrInt64(sync, 1), (int)GetArrInt64(sync, 2));
                    }
                }
            }

            scoresEl = musicEl.TryGetProperty("scores", out var sc) ? sc : default;
        }

        if (scoresEl.ValueKind != JsonValueKind.Array)
        {
            return model;
        }

        foreach (var scoreEl in scoresEl.EnumerateArray())
        {
            var score = new MusicScoreDef
            {
                Project = (uint)GetDouble(scoreEl, "p"),
                Name = GetStr(scoreEl, "n"),
            };
            if (scoreEl.TryGetProperty("stems", out var stemsEl) && stemsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var st in stemsEl.EnumerateArray())
                {
                    score.Stems.Add(new ScoreStemDef
                    {
                        Key = (uint)GetDouble(st, "k"),
                        Name = GetStr(st, "n"),
                        Parent = GetStr(st, "p"),
                        VolumeDb = (float)GetDouble(st, "db"),
                    });
                }
            }

            if (scoreEl.TryGetProperty("sections", out var secEl) && secEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var se in secEl.EnumerateArray())
                {
                    var section = new ScoreSectionDef
                    {
                        Key = (uint)GetDouble(se, "k"),
                        Number = (int)GetDouble(se, "num"),
                        Name = GetStr(se, "n"),
                        Bpm = GetDouble(se, "bpm"),
                        BeatsPerBar = Math.Clamp((int)GetDouble(se, "bb", 4), 1, 32),
                        Score = score,
                    };
                    if (se.TryGetProperty("f", out var fEl) && fEl.ValueKind == JsonValueKind.Array && fEl.GetArrayLength() >= 2)
                    {
                        section.FollowBeats = GetArrDouble(fEl, 0);
                        section.FollowKey = (uint)GetArrInt64(fEl, 1);
                    }

                    if (se.TryGetProperty("clips", out var clipsEl) && clipsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var c in clipsEl.EnumerateArray())
                        {
                            var clip = ReadClip(c);
                            if (clip is not null) section.Clips.Add(clip);
                        }
                    }

                    score.Sections.Add(section);
                    if (section.Key != 0) model.ByKey.TryAdd(section.Key, section);
                }
            }

            if (scoreEl.TryGetProperty("events", out var evEl) && evEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var ev in evEl.EnumerateArray())
                {
                    if (ev.ValueKind == JsonValueKind.Array && ev.GetArrayLength() >= 2)
                    {
                        score.Events.Add((GetArrStr(ev, 0, string.Empty), (int)GetArrInt64(ev, 1)));
                    }
                }
            }

            model.Scores.Add(score);
        }

        foreach (var score in model.Scores)
        {
            foreach (var section in score.Sections)
            {
                if (section.FollowKey != 0 && model.ByKey.TryGetValue(section.FollowKey, out var follow)) section.Follow = follow;
            }

            var byNumber = new Dictionary<int, ScoreSectionDef>();
            foreach (var section in score.Sections) byNumber.TryAdd(section.Number, section);
            foreach (var (name, number) in score.Events)
            {
                if (byNumber.TryGetValue(number, out var section)) section.Events.Add(name);
            }

            foreach (var section in score.Sections)
            {
                foreach (var clip in section.Clips)
                {
                    if (clip.Handle != 0) model.ByHandle.TryAdd(clip.Handle, clip);
                }
            }
        }

        return model;
    }

    /// <summary>One clip entry array (the positional format of <c>ScoreCatalogBuilder.ClipEntry.ToList</c>).</summary>
    private static ScoreClip? ReadClip(JsonElement clipEl)
    {
        if (clipEl.ValueKind != JsonValueKind.Array || clipEl.GetArrayLength() < 6) return null;
        int hrRaw = clipEl.GetArrayLength() > 14 && clipEl[14].ValueKind == JsonValueKind.Number ? clipEl[14].GetInt32() : 0;
        if (hrRaw >= 32768) hrRaw -= 65536;
        return new ScoreClip
        {
            Pos = GetArrInt64(clipEl, 0),
            Size = GetArrInt64(clipEl, 1),
            Frames = GetArrInt64(clipEl, 2),
            Channels = Math.Max(1, (int)GetArrInt64(clipEl, 3, 2)),
            IsLoop = GetArrBool(clipEl, 4),
            StemName = GetArrStr(clipEl, 5, "STEM"),
            FromSeconds = GetArrDouble(clipEl, 6),
            UntilSeconds = GetArrDouble(clipEl, 7),
            FadeInMs = (int)GetArrInt64(clipEl, 8),
            FadeOutMs = (int)GetArrInt64(clipEl, 9),
            StreamId = clipEl.GetArrayLength() > 10 && clipEl[10].ValueKind == JsonValueKind.Number ? (uint)clipEl[10].GetInt64() : 0u,
            StreamNumber = clipEl.GetArrayLength() > 11 && clipEl[11].ValueKind == JsonValueKind.Number ? clipEl[11].GetInt32() : null,
            BankAt = clipEl.GetArrayLength() > 12 && clipEl[12].ValueKind == JsonValueKind.Number ? clipEl[12].GetInt64() : null,
            BankHash = clipEl.GetArrayLength() > 13 && clipEl[13].ValueKind == JsonValueKind.Number ? (uint)clipEl[13].GetInt64() : null,
            Headroom = (short)Math.Clamp(hrRaw, short.MinValue, short.MaxValue),
            StemGain = (float)Math.Clamp(GetArrDouble(clipEl, 15, 1.0), 0.0, 4.0),
            LoopStart = clipEl.GetArrayLength() > 16 && clipEl[16].ValueKind == JsonValueKind.Number ? clipEl[16].GetInt64() : -1,
            Handle = clipEl.GetArrayLength() > 17 && clipEl[17].ValueKind == JsonValueKind.Number ? (uint)clipEl[17].GetInt64() : 0u,
            ClipHash = clipEl.GetArrayLength() > 18 && clipEl[18].ValueKind == JsonValueKind.Number ? (uint)clipEl[18].GetInt64() : 0u,
        };
    }

    private static void ParseCopyField(JsonElement copyEl, ScorePiece piece)
    {
        // Legacy Python score.json stores "copy" as a 2-tuple: [awc_item_dict, stream_index_or_int_list]
        // where awc_item_dict has { "name", "base", "length", "streams": [{ "i", "id", "ch", "sec" }, ...] }.
        var first = copyEl[0];
        if (first.ValueKind == JsonValueKind.Object && first.TryGetProperty("streams", out var streamsEl) && streamsEl.ValueKind == JsonValueKind.Array)
        {
            string bankName = GetStr(first, "name");
            long baseOffset = (long)GetDouble(first, "base");
            long length = (long)GetDouble(first, "length");

            var wantedIndices = new HashSet<int>();
            if (copyEl.GetArrayLength() >= 2)
            {
                var idxEl = copyEl[1];
                if (idxEl.ValueKind == JsonValueKind.Number && idxEl.TryGetInt32(out int singleIdx))
                {
                    wantedIndices.Add(singleIdx);
                }
                else if (idxEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var n in idxEl.EnumerateArray())
                    {
                        if (n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int i))
                        {
                            wantedIndices.Add(i);
                        }
                    }
                }
            }

            int stemNum = 0;
            foreach (var st in streamsEl.EnumerateArray())
            {
                if (st.ValueKind != JsonValueKind.Object) continue;
                int sIdx = (int)GetDouble(st, "i", stemNum);
                if (wantedIndices.Count > 0 && !wantedIndices.Contains(sIdx)) continue;

                uint sid = (uint)(long)GetDouble(st, "id");
                stemNum++;
                piece.Stems.Add(new ScoreStemInfo
                {
                    Number = stemNum,
                    StreamIdHex = sid > 0 ? $"{sid:X8}" : string.Empty,
                    StemName = wantedIndices.Count > 1 ? $"Layer {stemNum}" : (string.IsNullOrEmpty(piece.Title) ? $"Stream {sIdx}" : piece.Title),
                    Channels = Math.Max(1, (int)GetDouble(st, "ch", 2)),
                    DurationSeconds = GetDouble(st, "sec", piece.DurationSeconds),
                    BankName = bankName,
                    BaseOffset = baseOffset,
                    Length = length,
                    StreamIndex = sIdx,
                });
            }
            if (piece.PartCount == 0 && piece.Stems.Count > 0)
            {
                piece.PartCount = 1;
            }
            return;
        }

        // Fallback: array of stem objects
        int idx = 0;
        foreach (var c in copyEl.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object) continue;
            piece.Stems.Add(new ScoreStemInfo
            {
                Number = idx + 1,
                StreamIdHex = GetStr(c, "sid"),
                StemName = GetStr(c, "stem", $"Layer {idx + 1}"),
                Channels = (int)GetDouble(c, "ch", 2),
                DurationSeconds = GetDouble(c, "sec", piece.DurationSeconds),
                BankName = GetStr(c, "name"),
                BaseOffset = (long)GetDouble(c, "base"),
                Length = (long)GetDouble(c, "len"),
                StreamIndex = (int)GetDouble(c, "idx"),
            });
            idx++;
        }
    }

    /// <summary>
    /// A score's sections as live parts: duration from the follow (beats) or the section's own end (a loop-ended
    /// section filled to its bar), and FollowIndex from the section's follow so the live player goes on as the game.
    /// </summary>
    public static List<ScorePart> PartsOf(MusicScoreDef score, IReadOnlyList<ScoreSectionDef>? sections = null)
    {
        var list = sections ?? score.Sections;
        var parts = new List<ScorePart>(list.Count);
        var index = new Dictionary<uint, int>();
        for (int i = 0; i < list.Count; i++) index.TryAdd(list[i].Key, i);
        for (int i = 0; i < list.Count; i++)
        {
            var section = list[i];
            double beat = section.Bpm > 1 ? 60.0 / section.Bpm : 0.5;
            double bar = beat * Math.Max(1, section.BeatsPerBar);
            double seconds;
            if (section.Follow is not null)
            {
                seconds = section.FollowBeats * beat;
            }
            else if (section.Clips.Count > 0)
            {
                double natural = section.Clips.Max(c => Math.Min(c.FromSeconds + c.Frames / 48000.0,
                    c.UntilSeconds > 0 ? c.UntilSeconds : 1e9));
                bool endsInLoop = section.Clips.Any(c => c.IsLoop && c.FromSeconds < natural);
                seconds = endsInLoop && bar is > 0 and <= 8.0 ? Math.Ceiling(natural / bar - 1e-9) * bar : natural;
            }
            else
            {
                seconds = Math.Max(1.0, bar);
            }

            int follow = section.Follow is not null && index.TryGetValue(section.Follow.Key, out var fi) && fi != i ? fi : -1;
            parts.Add(new ScorePart
            {
                Name = section.Title,
                DurationSeconds = Math.Round(seconds, 4),
                Bpm = section.Bpm,
                BeatsPerBar = Math.Max(1, section.BeatsPerBar),
                FollowIndex = follow,
                Clips = section.Clips,
            });
        }

        return parts;
    }

    public static void SaveCache(ScoreCacheDocument cache, AppPaths? paths = null)
    {
        paths ??= AppPaths.Default;
        NextJson.Save(paths.ScoreCacheFile, cache);
    }

    public static void ExportNamesCsv(
        IEnumerable<ScorePiece> pieces,
        string archiveName,
        NameStore? nameStore,
        string outputCsvPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("id;group;sub;title;original_name;imported_name;file;duration;bpm;streams;stream_ids");
        foreach (var p in pieces)
        {
            string imported = ResolveImportedName(p, nameStore);
            string stems = string.Join(", ", p.Stems.Select(s => s.StemName).Where(s => !string.IsNullOrEmpty(s)).Distinct());
            string sids = string.Join(", ", p.Stems.Select(s => s.StreamIdHex).Where(s => !string.IsNullOrEmpty(s)).Distinct());
            int totalSec = (int)Math.Round(p.DurationSeconds);
            string dur = $"{totalSec / 60}:{totalSec % 60:D2}";
            string bpm = p.Bpm > 0 ? $"{p.Bpm:G}" : string.Empty;
            sb.AppendLine(string.Join(';', new[]
            {
                EscapeCsv(p.Id), EscapeCsv(p.Group), EscapeCsv(p.Subgroup), EscapeCsv(p.Title),
                EscapeCsv(p.Name), EscapeCsv(imported), EscapeCsv(archiveName), dur, bpm,
                EscapeCsv(stems), EscapeCsv(sids),
            }));
        }

        File.WriteAllText(outputCsvPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    /// <summary>
    /// Python <c>awc_score_ui.group_name</c>: the localized display name of a score group
    /// (<c>tr("score_" + group)</c>), used for export folders and ALBUM tags.
    /// </summary>
    public static string GroupName(string group) =>
        I18n.Tr("score_" + (group ?? string.Empty).ToLowerInvariant());

    public static string ResolveImportedName(ScorePiece piece, NameStore? store)
    {
        if (store is null || store.Tracks.Count == 0)
        {
            return string.Empty;
        }

        if (piece.IsDirectCopy)
        {
            foreach (var s in piece.Stems)
            {
                if (uint.TryParse(s.StreamIdHex, System.Globalization.NumberStyles.HexNumber, null, out uint sid))
                {
                    var rec = store.Get(sid);
                    if (rec is not null && (!string.IsNullOrEmpty(rec.Title) || !string.IsNullOrEmpty(rec.Artist)))
                    {
                        return string.IsNullOrEmpty(rec.Artist) ? rec.Title : $"{rec.Artist} – {rec.Title}";
                    }
                }
            }
        }

        var names = new List<string>();
        foreach (var s in piece.Stems)
        {
            if (!string.IsNullOrEmpty(s.BankHash) && store.Tracks.TryGetValue(s.BankHash, out var rec) && !string.IsNullOrEmpty(rec.Title))
            {
                if (!names.Contains(rec.Title))
                {
                    names.Add(rec.Title);
                }
            }
        }
        return string.Join(", ", names);
    }

    /// <summary>
    /// Exact 1:1 port of <c>extractor/awc_score.py::timeline(parts)</c>:
    /// places every clip across sequential sections and coalesces contiguous identical looping clips
    /// across section boundaries so polymetric loops never reset to sample 0.
    /// </summary>
    public static (List<PlacedScoreClip> Placed, double TotalSeconds) BuildTimeline(IReadOnlyList<ScorePart> parts)
    {
        const double rate = 48000.0;
        var starts = new double[parts.Count + 1];
        for (int i = 0; i < parts.Count; i++)
        {
            starts[i + 1] = starts[i] + parts[i].DurationSeconds;
        }

        var raw = new List<PlacedScoreClip>();
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            foreach (var c in part.Clips)
            {
                double begin = starts[i] + c.FromSeconds;
                double length;
                if (c.IsLoop)
                {
                    double cap = c.UntilSeconds > 0 ? Math.Min(c.UntilSeconds, part.DurationSeconds) : part.DurationSeconds;
                    length = starts[i] + cap - begin;
                }
                else
                {
                    length = c.Frames / rate;
                    if (c.UntilSeconds > 0)
                    {
                        length = Math.Min(length, c.UntilSeconds - c.FromSeconds);
                    }
                    for (int j = i + 1; j < parts.Count; j++)
                    {
                        var nextOnStem = parts[j].Clips.FirstOrDefault(nc => nc.StemName == c.StemName);
                        if (nextOnStem is not null)
                        {
                            double later = starts[j] + nextOnStem.FromSeconds;
                            length = Math.Min(length, later - begin);
                            break;
                        }
                    }
                }

                if (length > 0.001 && c.Frames > 0)
                {
                    raw.Add(new PlacedScoreClip(begin, length, c));
                }
            }
        }

        // Coalesce contiguous identical looping clips on the same stem across section boundaries
        var merged = new List<PlacedScoreClip>();
        var lastLoop = new Dictionary<(string Stem, long Pos), int>();
        foreach (var item in raw)
        {
            if (item.Clip.IsLoop)
            {
                var key = (item.Clip.StemName, item.Clip.Pos);
                if (lastLoop.TryGetValue(key, out int idx))
                {
                    var prev = merged[idx];
                    if (Math.Abs((prev.BeginSeconds + prev.LengthSeconds) - item.BeginSeconds) < 0.01)
                    {
                        merged[idx] = prev with { LengthSeconds = (item.BeginSeconds + item.LengthSeconds) - prev.BeginSeconds };
                        continue;
                    }
                }
                lastLoop[key] = merged.Count;
            }
            merged.Add(item);
        }

        double total = merged.Count == 0 ? 0.0 : merged.Max(m => m.BeginSeconds + m.LengthSeconds);
        return (merged, total);
    }

    private static string EscapeCsv(string s) =>
        s.Contains(';') || s.Contains('"') || s.Contains('\n') ? $"\"{s.Replace("\"", "\"\"")}\"" : s;

    private static long GetArrInt64(JsonElement arr, int idx, long fallback = 0) =>
        idx < arr.GetArrayLength() && arr[idx].ValueKind == JsonValueKind.Number && arr[idx].TryGetInt64(out long v) ? v : fallback;

    private static double GetArrDouble(JsonElement arr, int idx, double fallback = 0.0) =>
        idx < arr.GetArrayLength() && arr[idx].ValueKind == JsonValueKind.Number && arr[idx].TryGetDouble(out double v) ? v : fallback;

    private static bool GetArrBool(JsonElement arr, int idx) =>
        idx < arr.GetArrayLength() && (arr[idx].ValueKind == JsonValueKind.True ||
            (arr[idx].ValueKind == JsonValueKind.Number && arr[idx].TryGetInt64(out long v) && v != 0));

    private static string GetArrStr(JsonElement arr, int idx, string fallback = "") =>
        idx < arr.GetArrayLength() && arr[idx].ValueKind == JsonValueKind.String ? (arr[idx].GetString() ?? fallback) : fallback;

    private static string GetStr(JsonElement el, string prop, string fallback = "") =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;

    private static double GetDouble(JsonElement el, string prop, double fallback = 0.0) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)
            ? d
            : fallback;
}
