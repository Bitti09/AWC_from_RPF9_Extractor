using System.Buffers.Binary;
using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Awc.Plugin.Rage.Containers;
using Awc.Plugin.Rage.GameData;
using Awc.Plugin.Rage.Hashing;
using Awc.Core.Json;
using Awc.Plugin.Rage.Metadata;
using Awc.Core.Storage;

namespace Awc.Plugin.Rage.Score;

/// <summary>
/// Builds the interactive score catalog from <c>audio.rpf</c>: a 1:1 port of
/// <c>extractor/awc_score.py</c> (<c>_Config</c>, <c>parse_sections</c>, <c>find_banks</c>, <c>locate</c>,
/// <c>pretty</c>/<c>classify</c>, <c>timeline</c>, <c>build_pieces</c>, <c>place_pieces</c>, <c>menu_pieces</c>,
/// <c>piece_streams</c>, <c>load</c>), extended with SparkIV's reading of the music chunks: the stems' mix levels
/// (type 105, parent bus +72 / volume dB +76), the sections' metre (+16) and the bar-aligned end of an open section.
/// Output is the Python <c>score.json</c> cache format plus those fields.
/// </summary>
public static partial class ScoreCatalogBuilder
{
    public const int Version = 19;
    public const int Rate = 48000;
    public const int Frame = 4;
    public const long Unit = 0x800;

    private static readonly uint[] BankFlags = [0xFF21, 0xFF61];

    private const byte TProject = 95;
    private const byte TNames = 103;
    private const byte TSection = 104;
    private const byte TStem = 105;
    private const byte TClip = 107;
    private const byte TFollow = 109;
    private const byte TCurveBind = 112;
    private const byte TFilter = 114;
    private const byte TFade = 68;
    private const byte SWrapper = 6;
    private const uint None = 0xFFFFFFFF;

    private static readonly string[] Groups = ["openworld", "mission", "compound", "activity", "places", "menu"];

    private static readonly (Regex Re, string Name, int N)[] Activity =
    [
        (new Regex(@"^(?:MEDITATION|MED)_"), "Meditation", 1),
        (new Regex(@"^DANCINGMINIGAME_"), "Dancing Minigame", 1),
        (new Regex(@"^DRN_RACE_"), "Drone Race", 2),
        (new Regex(@"^DRUG_"), "Drugs", 1),
        (new Regex(@"^PUZZLE_"), "Puzzle", 1),
        (new Regex(@"^SECRELM_"), "Secrelm", 1),
    ];

    private static readonly Regex Compound = new(
        @"^((?:[A-Z0-9]+_)?(?:[A-Z0-9]*COMPOU0?ND[A-Z0-9]*|CMPND[A-Z0-9]*|[A-Z0-9]+COM))(?:_|$)");

    private static readonly HashSet<string> SmallWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "at", "to", "in", "on", "of", "up", "go", "no", "is", "it", "my", "and", "for", "off", "out",
        "end", "car", "bus", "van", "run", "get", "all", "low", "hit", "new", "see", "you", "can", "day", "dog", "bar",
        "cop", "gun", "air", "sea", "ride", "raid", "boat", "talk", "map", "one", "two",
    };

    [GeneratedRegex(@"_(?:RST|RT|SKIP|RESTART)", RegexOptions.Compiled)]
    private static partial Regex RestartSuffixRegex();

    [GeneratedRegex(@"^Place \d+$", RegexOptions.Compiled)]
    private static partial Regex PlaceSubRegex();

    [GeneratedRegex(@"^Track \d+$", RegexOptions.Compiled)]
    private static partial Regex TrackTitleRegex();

    public sealed class ScoreError(string message) : Exception(message);

    private static uint U32(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(o, 4));
    private static float F32(ReadOnlySpan<byte> d, int o) => BitConverter.Int32BitsToSingle((int)U32(d, o));
    private static ushort U16(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(o, 2));
    private static short I16(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadInt16LittleEndian(d.Slice(o, 2));

    private static void Cancelled(Func<bool>? cancel)
    {
        if (cancel?.Invoke() == true) throw new OperationCanceledException();
    }

    private static string Sha1Hex(string text) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    // ------------------------------------------------------------------ Python awc_score.pretty / classify
    private static string Word(string token)
    {
        string low = token.ToLowerInvariant();
        if (SmallWords.Contains(low)) return Capitalize(token);
        if (token.Length <= 3 || token.Any(char.IsDigit)) return token.ToUpperInvariant();
        return Capitalize(token);
    }

    private static string Capitalize(string token) =>
        token.Length == 0 ? token : char.ToUpperInvariant(token[0]) + token[1..].ToLowerInvariant();

    /// <summary>1:1 port of <c>awc_score.pretty(tokens)</c>.</summary>
    public static string Pretty(IEnumerable<string> tokens) =>
        string.Join(" ", tokens.Where(t => t.Length > 0).Select(Word));

    /// <summary>1:1 port of <c>awc_score.classify(name, open_world)</c>.</summary>
    public static (string Group, string Sub, string Title) Classify(string name, bool openWorld)
    {
        var tokens = name.Split('_').Where(t => t.Length > 0).ToList();
        string? found = null;
        string group;
        int n;
        if (openWorld)
        {
            if (tokens[0] != "OWM")
            {
                return ("openworld", "Events", Pretty(tokens));
            }

            tokens = tokens.Select(t => t == "0M" ? "OM" : t).ToList();
            group = "openworld";
            n = tokens.Count <= 3 || tokens[1] == "AA" ? 2 : 3;
        }
        else
        {
            var activity = Activity.FirstOrDefault(a => a.Re.IsMatch(name));
            var m = Compound.Match(name);
            if (activity.Re is not null)
            {
                group = "activity";
                found = activity.Name;
                n = activity.N;
            }
            else if (m.Success)
            {
                group = "compound";
                n = m.Groups[1].Value.Split('_').Count(t => t.Length > 0);
            }
            else
            {
                group = "mission"; // short codes need two words ("ROB_BANK"), a long first word is a mission itself
                n = tokens[0].Length >= 6 ? 1 : Math.Min(2, Math.Max(1, tokens.Count - 1));
            }
        }

        var rest = tokens.Skip(n).ToList();
        if (rest.Count > 1 && rest[^1] == "A")
        {
            rest.RemoveAt(rest.Count - 1); // the first of the variants A, B, C ...
        }

        if (rest.Count == 1 && rest[0] == "A")
        {
            rest.Clear();
        }

        int first = group == "openworld" && n > 1 ? 1 : 0; // "OWM" says nothing inside the open world
        string title = Pretty(rest);
        return (group, found ?? Pretty(tokens.Skip(first).Take(n - first)), title.Length > 0 ? title : "Theme");
    }

    // ------------------------------------------------------------------ awc_score._Config
    public sealed class Config
    {
        public MetaFile Music { get; }
        public MetaFile Sounds { get; }
        private readonly Dictionary<uint, List<(uint Bank, uint Stream)>> _waves = [];

        public Config(string path)
        {
            var metas = new List<MetaFile>();
            foreach (var data in MetaFile.ReadConfigFiles(path))
            {
                try
                {
                    metas.Add(new MetaFile(data));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // a coalesced config block can be malformed; the other files are still good
                    System.Diagnostics.Trace.WriteLine($"[ScoreCatalogBuilder.Config] skipped a config block: {e.Message}");
                }
            }

            int best = 0;
            MetaFile? music = null;
            foreach (var m in metas)
            {
                int n = 0;
                foreach (var h in m.Index.Keys)
                {
                    var d = m.Get(h);
                    if (d.Length >= 20 && d[0] == TProject)
                    {
                        var target = m.Follow(U32(d, 16));
                        n += !target.IsEmpty && target[0] == TNames ? 1 : 0;
                    }
                }

                if (n > best)
                {
                    best = n;
                    music = m;
                }
            }

            if (music is null)
            {
                throw new ScoreError("no interactive music in the config of this file");
            }

            Music = music;
            var wanted = new HashSet<uint>();
            foreach (var h in music.Index.Keys)
            {
                var d = music.Get(h);
                if (!d.IsEmpty && d[0] == TClip && d.Length >= 29)
                {
                    var w = music.HashAt(U32(d, 5));
                    if (w is not null) wanted.Add(w.Value);
                }
            }

            Sounds = metas.Where(m => !ReferenceEquals(m, music))
                .MaxBy(m => wanted.Count(h => m.Index.ContainsKey(h)))
                ?? throw new ScoreError("no interactive music in the config of this file");
        }

        /// <summary>Python <c>_Config.obj(ref, kind)</c>: the music object a reference points at, if it is of that type.</summary>
        public ReadOnlySpan<byte> Obj(uint refIndex, byte kind)
        {
            if (refIndex == None) return ReadOnlySpan<byte>.Empty;
            var d = Music.Follow(refIndex);
            return !d.IsEmpty && d[0] == kind ? d : ReadOnlySpan<byte>.Empty;
        }

        /// <summary>Python <c>_Config._children(d)</c>: the sound objects below a sound object.</summary>
        public List<uint> Children(ReadOnlySpan<byte> d)
        {
            var refs = Sounds.Refs;
            if (d[0] == SWrapper) // <child> <ffffffff> <reference> at the end
            {
                foreach (int back in (int[])[12, 8, 16, 20])
                {
                    if (d.Length >= back + 2)
                    {
                        uint v = U32(d, d.Length - back);
                        if (v < refs.Count && Sounds.Index.ContainsKey(refs[(int)v]))
                        {
                            return [refs[(int)v]];
                        }
                    }
                }

                return [];
            }

            for (int count = 255; count >= 1; count--) // <count> <count x reference> at the end
            {
                int p = d.Length - 1 - 4 * count;
                if (p < 1 || d[p] != count) continue;
                var found = new List<uint>();
                bool allIn = true;
                for (int i = 0; i < count; i++)
                {
                    uint v = U32(d, p + 1 + 4 * i);
                    if (v >= refs.Count) { allIn = false; break; }
                    found.Add(refs[(int)v]);
                }

                if (!allIn) continue;
                int hits = found.Count(k => Sounds.Index.ContainsKey(k));
                if (hits >= Math.Max(1, count * 3 / 4))
                {
                    var seen = new HashSet<uint>();
                    var outp = new List<uint>();
                    foreach (var k in found)
                    {
                        if (seen.Add(k) && Sounds.Index.ContainsKey(k)) outp.Add(k);
                    }

                    return outp;
                }
            }

            return [];
        }

        /// <summary>Python <c>_Config.waves(name_hash)</c>: [(bank hash, stream hash)] the sound plays.</summary>
        public List<(uint Bank, uint Stream)> Waves(uint nameHash)
        {
            if (_waves.TryGetValue(nameHash, out var got)) return got;
            var outp = new List<(uint, uint)>();
            var todo = new Queue<uint>();
            todo.Enqueue(nameHash);
            var seen = new HashSet<uint>();
            while (todo.Count > 0)
            {
                uint h = todo.Dequeue();
                var d = Sounds.Get(h);
                if (seen.Contains(h) || d.IsEmpty) continue;
                seen.Add(h);
                if (d[0] == MetaFile.SoundSimple)
                {
                    for (int count = 8; count >= 0; count--) // ends with: bank, stream, 2 bytes, count, references
                    {
                        int p = d.Length - 1 - 4 * count;
                        if (p >= 10 && d[p] == count)
                        {
                            bool ok = true;
                            for (int i = 0; i < count; i++)
                            {
                                if (U32(d, p + 1 + 4 * i) >= (uint)Sounds.Refs.Count) { ok = false; break; }
                            }

                            if (ok)
                            {
                                outp.Add((U32(d, p - 10), U32(d, p - 6)));
                                break;
                            }
                        }
                    }
                }
                else
                {
                    foreach (var c in Children(d)) todo.Enqueue(c);
                }
            }

            _waves[nameHash] = outp;
            return outp;
        }
    }

    // ------------------------------------------------------------------ awc_score._clip_chain / parse_sections
    /// <summary>What a stem plays in a section: from beat, wave, loop, until beat or null (Python <c>_clip_chain</c> tuple).</summary>
    public sealed record SecClip(
        string Stem,
        (uint Bank, uint Stream) Wave,
        bool Loop,
        double From,
        double? Until,
        int FadeIn,
        int FadeOut,
        // The stem bus's own volume plus the volumes above it, in dB (SparkIV MusicStem.TotalDb).
        float GainDb,
        // The clip's play-state object (type 108 ref at +9), which story conditions ask about.
        uint Handle,
        // The stem object the layer refers to (for the stem tree and its levels).
        uint StemKey,
        // The clip's own object hash in music metadata (used to bind Type 114 filters without handle collisions).
        uint ClipHash = 0);

    /// <summary>A parsed section dict (Python <c>parse_sections</c> value).</summary>
    public sealed record Section(
        string Name,
        int Number,
        uint Project,
        double Bpm,
        // The metre from the section object (u32 at +16; 4 in every section SparkIV checked).
        int BeatsPerBar,
        (double Beats, uint Target)? Follow,
        List<SecClip> Clips,
        List<string> Listed);

    /// <summary>Python <c>awc_score._clip_chain(cfg, ref)</c>: [(from beat, wave, loop, until beat or None)].</summary>
    private static List<(double At, (uint Bank, uint Stream) Wave, bool Loop, double? Until, uint Handle, uint ClipHash)> ClipChain(Config cfg, uint refIndex)
    {
        var m = cfg.Music;
        var outp = new List<(double, (uint, uint), bool, double?, uint, uint)>();
        double at = 0.0;
        var seen = new HashSet<uint>();
        uint? name = m.HashAt(refIndex);
        var d = cfg.Obj(refIndex, TClip);
        while (!d.IsEmpty && d.Length >= 29 && name is not null && seen.Add(name.Value) && outp.Count < 8)
        {
            var waves = cfg.Waves(m.HashAt(U32(d, 5)) ?? 0xFFFFFFFF);
            double? until = null;
            uint? target = null;
            ReadOnlySpan<byte> following = ReadOnlySpan<byte>.Empty;
            var f = cfg.Obj(U32(d, 21), TFollow);
            if (!f.IsEmpty && f.Length >= 28 && U32(f, 12) >= 1 && F32(f, 8) > 0 && F32(f, 8) <= 100000 && U32(f, 16) != name)
            {
                until = at + F32(f, 8); // then the next clip, or silence
                target = U32(f, 16);
                following = m.Follow(target.Value);
            }

            if (waves.Count == 1)
            {
                outp.Add((at, waves[0], (d[1] & 4) != 0, until, m.HashAt(U32(d, 9)) ?? 0u, name.Value));
            }

            if (following.IsEmpty || following[0] != TClip) break;
            at = until ?? 0.0;
            name = target;
            d = following;
        }

        return outp;
    }

    /// <summary>
    /// Python <c>awc_score.parse_sections(cfg)</c>: {object hash: section} of every named section.
    /// </summary>
    public static Dictionary<uint, Section> ParseSections(Config cfg)
    {
        var m = cfg.Music;
        var names = new Dictionary<uint, Dictionary<uint, string>>(); // project hash -> {number: name}
        foreach (var h in m.Index.Keys)
        {
            var d = m.Get(h);
            if (d.Length < 20 || d[0] != TProject) continue;
            var lst = cfg.Obj(U32(d, 16), TNames);
            if (lst.IsEmpty) continue;
            int count = Math.Min(U16(lst, 6), (lst.Length - 8) / 68);
            var map = new Dictionary<uint, string>();
            for (int k = 0; k < count; k++)
            {
                var raw = lst.Slice(8 + 68 * k, 64);
                int nul = raw.IndexOf((byte)0);
                map[U32(lst, 72 + 68 * k)] = Encoding.Latin1.GetString(nul >= 0 ? raw[..nul] : raw);
            }

            names[h] = map;
        }

        var stemDb = ParseStemBus(m);

        var outp = new Dictionary<uint, Section>();
        foreach (var h in m.Index.Keys)
        {
            var d = m.Get(h);
            if (d.Length < 44 || d[0] != TSection) continue;
            double bpm = F32(d, 12);
            uint number = U32(d, 24);
            uint project = m.HashAt(U32(d, 32)) ?? 0xFFFFFFFF;
            uint count = U32(d, 36);
            // The section object's metre (u32 at +16). The parser ignored it while every section was 4/4;
            // the bar grid is needed for a section that ends without a follow action.
            int bpbRaw = (int)Math.Min(U32(d, 16), 32u);
            int beatsPerBar = (bpbRaw is >= 1 and <= 16) ? bpbRaw : 4;
            var name = names.TryGetValue(project, out var byNumber) && byNumber.TryGetValue(number, out var nm) ? nm : null;
            if (name is null || !double.IsFinite(bpm) || bpm < 20.0 || bpm > 400.0 || 40 + 12L * count > d.Length) continue;

            var clips = new List<SecClip>();
            var listed = new List<string>();
            for (int k = 0; k < count; k++)
            {
                uint stemRef = U32(d, 40 + 12 * k);
                var stem = cfg.Obj(stemRef, TStem);
                if (stem.IsEmpty) continue;
                var raw = stem.Slice(5, Math.Min(64, stem.Length) - 5);
                int nul = raw.IndexOf((byte)0);
                string layer = Encoding.Latin1.GetString(nul >= 0 ? raw[..nul] : raw);
                listed.Add(layer); // listed without a clip: the layer stops here
                float gainDb = stemDb.TryGetValue(stemRef, out var db) ? db : 0f;
                var fade = cfg.Obj(U32(d, 44 + 12 * k), TFade);
                int fadeOut = !fade.IsEmpty && fade.Length >= 52 && U32(fade, 40) < 60000 ? (int)U32(fade, 40) : 0;
                int fadeIn = !fade.IsEmpty && fade.Length >= 52 && U32(fade, 48) < 60000 ? (int)U32(fade, 48) : 0;
                foreach (var (begin, wave, loop, until, handle, clipHash) in ClipChain(cfg, U32(d, 48 + 12 * k)))
                {
                    clips.Add(new SecClip(layer, wave, loop, begin, until, fadeIn, fadeOut, gainDb, handle, stemRef, clipHash));
                }
            }

            (double, uint)? follow = null;
            var f = cfg.Obj(U32(d, 20), TFollow);
            if (!f.IsEmpty && f.Length >= 28 && U32(f, 12) >= 1 && F32(f, 8) > 0 && F32(f, 8) <= 100000)
            {
                follow = (F32(f, 8), U32(f, 16)); // beats, the section that comes next
            }

            outp[h] = new Section(name, (int)number, project, bpm, beatsPerBar, follow, clips, listed);
        }

        return outp;
    }

    /// <summary>
    /// The stems' mix levels from the music chunk's type 105 objects (SparkIV's <c>MusicStem</c>):
    /// the parent bus ref at +72 and the own volume in dB (f32) at +76. A stem's effective level is its own
    /// volume plus every bus above it (<c>TotalDb</c>). Values outside ±24 dB are ignored as a bad read.
    /// </summary>
    /// <returns>stem object hash -> effective dB.</returns>
    public static Dictionary<uint, float> ParseStemBus(MetaFile m)
    {
        var nodes = new Dictionary<uint, (float Db, uint Parent)>();
        foreach (var h in m.Index.Keys)
        {
            var d = m.Get(h);
            if (d.Length < 80 || d[0] != TStem) continue;
            float db = F32(d, 76);
            if (!float.IsFinite(db) || Math.Abs(db) > 24f) db = 0f;
            nodes[h] = (db, m.HashAt(U32(d, 72)) ?? 0u);
        }

        var totals = new Dictionary<uint, float>(nodes.Count);
        foreach (var h in nodes.Keys)
        {
            float total = 0f;
            uint cur = h;
            var seen = new HashSet<uint>();
            while (cur != 0 && seen.Add(cur) && nodes.TryGetValue(cur, out var node))
            {
                total += node.Db;
                cur = node.Parent;
            }

            totals[h] = Math.Clamp(total, -24f, 12f);
        }

        return totals;
    }

    /// <summary>
    /// The end of a section that has no follow action, moved up to the next bar boundary: the game switches
    /// sections on the bar (SparkIV plays them that way; the follow beats are always a bar multiple, so only
    /// the open end needs the grid). <paramref name="secondsPerBar"/> comes from <c>60 / BPM × beats per bar</c>.
    /// </summary>
    public static double RoundUpToBar(double seconds, double secondsPerBar)
    {
        if (seconds <= 0 || secondsPerBar <= 0) return seconds;
        return Math.Ceiling(seconds / secondsPerBar - 1e-9) * secondsPerBar;
    }

    // ------------------------------------------------------------------ awc_score.find_banks / locate
    /// <summary>One located bank stream (Python <c>find_banks</c> stream tuple).</summary>
    public readonly record struct BankSrc(long Pos, long Size, long Frames, int Channels, uint Sid, int StreamIdx, long BankAt, short Headroom, long LoopStart);

    private static List<(uint Sid, Dictionary<uint, (long Pos, long Size)> Chunks)>? ParseBankHead(
        ReadOnlySpan<byte> head, ushort flags, int n, int end)
    {
        int @base = 16 + ((flags & 0x40) != 0 ? 4 : 0);
        int table = @base + 2 * n + 4 * (n + 1) + 4 * n;
        if (table > end || end > head.Length || (end - table) % 8 != 0) return null;
        int total = (end - table) / 8;
        var outp = new List<(uint, Dictionary<uint, (long, long)>)>(n);
        for (int k = 0; k < n; k++)
        {
            int startK = U16(head, @base + 2 * k);
            int endK = k + 1 < n ? U16(head, @base + 2 * (k + 1)) : total;
            var chunks = new Dictionary<uint, (long, long)>();
            for (int i = startK; i < Math.Min(endK, total); i++)
            {
                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(head.Slice(table + 8 * i, 8));
                chunks[(uint)(v >> 56)] = ((long)(v & 0xFFFFFFF), (long)((v >> 28) & 0xFFFFFFF));
            }

            outp.Add((U32(head, @base + 2 * n + 4 * (n + 1) + 4 * k), chunks));
        }

        return outp;
    }

    /// <summary>
    /// Python <c>awc_score.find_banks(path, wanted)</c>: [(position, [(stream ID, data position, data size,
    /// frames, channels, stream index, bank position, headroom)])], only the wanted Opus streams.
    /// </summary>
    public static List<(long At, List<BankSrc> Streams)> FindBanks(string path, ISet<uint> wanted, Action<double>? progress = null, Func<bool>? cancel = null)
    {
        const int scanChunk = 64 * 1024 * 1024;
        long size = new FileInfo(path).Length;
        var outp = new List<(long, List<BankSrc>)>();
        long pos = 0, last = -1;
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var g = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buf = new byte[scanChunk];
        Span<byte> head = stackalloc byte[16];
        Span<byte> form = stackalloc byte[32];
        while (pos < size)
        {
            Cancelled(cancel);
            f.Seek(pos, SeekOrigin.Begin);
            int got = f.Read(buf, 0, buf.Length);
            if (got <= 0) break;

            int i = IndexOf(buf.AsSpan(0, got), "ADAT"u8);
            while (i >= 0)
            {
                long at = pos + i;
                if (at > last)
                {
                    last = at;
                    if (i + 16 <= got)
                    {
                        buf.AsSpan(i, 16).CopyTo(head);
                    }
                    else
                    {
                        g.Seek(at, SeekOrigin.Begin);
                        if (g.ReadAtLeast(head, 16, throwOnEndOfStream: false) < 16) head.Clear();
                    }

                    if (head[0] != 0)
                    {
                        ushort version = U16(head, 4);
                        ushort flags = U16(head, 6);
                        uint n = U32(head, 8);
                        uint end = U32(head, 12);
                        if (version == 1 && Array.IndexOf(BankFlags, (uint)flags) >= 0 && n is >= 1 and <= 20000 && end is >= 32 and <= 4 << 20)
                        {
                            byte[] full;
                            if (i + end <= got)
                            {
                                full = buf.AsSpan(i, (int)end).ToArray();
                            }
                            else
                            {
                                full = new byte[end];
                                head.CopyTo(full);
                                g.Seek(at + 16, SeekOrigin.Begin);
                                g.ReadAtLeast(full.AsSpan(16), (int)end - 16, throwOnEndOfStream: false);
                            }

                            var streams = new List<BankSrc>();
                            var entries = ParseBankHead(full, flags, (int)n, (int)end);
                            if (entries is not null)
                            {
                                for (int streamIdx = 0; streamIdx < entries.Count; streamIdx++)
                                {
                                    var (sid, chunks) = entries[streamIdx];
                                    var hasFmt = chunks.TryGetValue(0x76, out var fmt);
                                    var hasData = chunks.TryGetValue(0x55, out var data);
                                    if (!wanted.Contains(sid & Joaat.StreamIdMask) || !hasFmt || !hasData
                                        || fmt.Size < 20 || at + data.Pos + data.Size > size)
                                    {
                                        continue;
                                    }

                                    // 0x76 in all three documented forms; for the 32-byte form the
                                    // codec id comes from 0x1C (not 0x13) and the channels from 0x1D.
                                    g.Seek(at + fmt.Pos, SeekOrigin.Begin);
                                    int formLen = (int)Math.Min(32, fmt.Size);
                                    if (g.ReadAtLeast(form, formLen, throwOnEndOfStream: false) < 20) continue;
                                    var format = AwcFormatInfo.Parse(form[..formLen]);
                                    int channels = format.Channels is 1 or 2 ? format.Channels : 2;
                                    if (format.Codec == 0x0B && format.SampleRate == Rate)
                                    {
                                        long frames = format.SampleCount / (uint)channels;
                                        // The loop start is the signed i32 at +4 of the 0x76 chunk, in the sample count's
                                        // unit (all channels): -1 none, 0 whole track, n an intro then from n (SparkIV).
                                        int loopRaw = unchecked((int)format.LoopPoint);
                                        long loopStart = loopRaw >= 0 && loopRaw < frames && frames > 0
                                            ? Math.Clamp(loopRaw, 0, frames - 1)
                                            : -1;
                                        streams.Add(new BankSrc(at + data.Pos, data.Size, frames, channels, sid, streamIdx, at, format.Headroom, loopStart));
                                    }
                                }
                            }

                            if (streams.Count > 0)
                            {
                                outp.Add((at, streams));
                            }
                        }
                    }
                }

                i = IndexOf(buf.AsSpan(i + 1, got - (i + 1)), "ADAT"u8) is int next && next >= 0 ? next + i + 1 : -1;
            }

            pos += Math.Max(1, got - 3);
            progress?.Invoke(Math.Min(1.0, pos / (double)size));
        }

        return outp;
    }

    private static int IndexOf(ReadOnlySpan<byte> hay, ReadOnlySpan<byte> needle) => hay.IndexOf(needle);

    /// <summary>
    /// Python <c>awc_score.locate(waves, banks)</c>: {(bank hash, stream hash): source} — which container each
    /// bank hash means is told by the streams it holds.
    /// </summary>
    public static Dictionary<(uint Bank, uint Stream), BankSrc> Locate(ISet<(uint Bank, uint Stream)> waves, List<(long At, List<BankSrc> Streams)> banks)
    {
        var holders = new Dictionary<uint, List<(long At, BankSrc Src)>>();
        foreach (var (at, streams) in banks)
        {
            foreach (var s in streams)
            {
                if (!holders.TryGetValue(s.Sid & Joaat.StreamIdMask, out var lst)) { lst = []; holders[s.Sid & Joaat.StreamIdMask] = lst; }
                lst.Add((at, s));
            }
        }

        var votes = new Dictionary<(uint Bank, long At), int>();
        foreach (var (bank, stream) in waves)
        {
            if (!holders.TryGetValue(stream & Joaat.StreamIdMask, out var found)) continue;
            foreach (var (at, _src) in found)
            {
                votes[(bank, at)] = votes.TryGetValue((bank, at), out var v) ? v + 1 : 1;
            }
        }

        var outp = new Dictionary<(uint, uint), BankSrc>();
        foreach (var (bank, stream) in waves)
        {
            if (!holders.TryGetValue(stream & Joaat.StreamIdMask, out var found)) continue;
            var best = found
                .OrderByDescending(x => votes.TryGetValue((bank, x.At), out var v) ? v : 0)
                .ThenBy(x => x.At)
                .First();
            outp[(bank, stream)] = best.Src;
        }

        return outp;
    }

    // ------------------------------------------------------------------ awc_score._section_data / timeline
    /// <summary>
    /// A clip entry: [pos, size, frames, ch, loop, stem, from, until, fade_in, fade_out, sid, snum, bank_at,
    /// bank_hash, headroom, stem_gain, loop_start]. <c>stem_gain</c> is the linear gain of the stem's mix level from
    /// the music chunk (index 15), <c>loop_start</c> the AWC loop point in frames (index 16; -1 none). Python's cache
    /// ends at headroom, so a missing entry means 1.0 / -1.
    /// </summary>
    public sealed class ClipEntry
    {
        public long Pos, Size, Frames;
        public int Channels;
        public bool Loop;
        public string Stem = string.Empty;
        public double From, Until;
        public int FadeIn, FadeOut;
        public uint Sid;
        public int? Snum;
        public long BankAt;
        public uint BankHash;
        public short Headroom;
        public float StemGain = 1.0f;
        /// <summary>The AWC loop start in frames: -1 none, 0 the whole track, n an intro then from n.</summary>
        public long LoopStart = -1;
        public uint Handle;
        public uint ClipHash;

        public object[] ToList() =>
        [
            Pos, Size, Frames, Channels, Loop ? 1 : 0, Stem, From, UntilValue(Until), FadeIn, FadeOut,
            new PyInt(Sid), Snum is null ? string.Empty : new PyInt(Snum.Value), new PyInt(BankAt),
            new PyInt(BankHash), Headroom, StemGain, new PyInt(LoopStart), new PyInt(Handle), new PyInt(ClipHash),
        ];

        /// <summary>Python <c>round(...) if c["until"] else 0</c>: int 0 when open-ended, float otherwise.</summary>
        public static object UntilValue(double until) => until == 0 ? new PyInt(0) : until;
    }

    private sealed class PartData
    {
        public string Name = string.Empty;
        public double Sec;
        public double Bpm;
        public int BeatsPerBar = 4;
        public List<ClipEntry> Clips = [];
        public List<string> Listed = [];
    }

    /// <summary>
    /// Python <c>awc_score._section_data(sec, places)</c>: the section with its audio as a part of a piece, or null
    /// if none of it is there.
    /// </summary>
    private static PartData? SectionData(Section sec, Dictionary<(uint Bank, uint Stream), BankSrc> places)
    {
        double beat = 60.0 / sec.Bpm;
        var clips = new List<ClipEntry>();
        foreach (var c in sec.Clips)
        {
            if (!places.TryGetValue(c.Wave, out var src)) continue;
            clips.Add(new ClipEntry
            {
                Pos = src.Pos,
                Size = src.Size,
                Frames = src.Frames,
                Channels = src.Channels,
                Loop = c.Loop,
                Stem = c.Stem,
                From = Math.Round(c.From * beat, 4),
                Until = c.Until is { } u ? Math.Round(u * beat, 4) : 0,
                FadeIn = c.FadeIn,
                FadeOut = c.FadeOut,
                Sid = src.Sid,
                Snum = src.StreamIdx,
                BankAt = src.BankAt,
                BankHash = c.Wave.Bank,
                Headroom = src.Headroom,
                StemGain = (float)Math.Round(Math.Pow(10.0, c.GainDb / 20.0), 5),
                LoopStart = src.LoopStart,
                Handle = c.Handle,
                ClipHash = c.ClipHash,
            });
        }

        double seconds;
        if (sec.Follow is { } follow)
        {
            // The follow action counts beats; SparkIV's chains are always whole bars, so the switch is on the bar already.
            seconds = follow.Beats * beat;
            clips = clips.Where(c => c.From < seconds).ToList();
        }
        else if (clips.Count > 0)
        {
            double natural = clips.Max(c => Math.Min(c.From + c.Frames / (double)Rate, c.Until != 0 ? c.Until : 1e9));
            // A section that ends while one of its loops still plays is filled to its last bar, so the music ends
            // on the bar (as the game's sections do). A section that ends with a one-shot keeps the sound's own end.
            bool endsInLoop = clips.Any(c => c.Loop && c.From < natural);
            double bar = beat * Math.Max(1, sec.BeatsPerBar);
            seconds = endsInLoop && bar > 0 && bar <= 8.0 ? RoundUpToBar(natural, bar) : natural;
        }
        else
        {
            return null;
        }

        if (clips.Count == 0) return null;
        return new PartData
        {
            Sec = Math.Round(seconds, 4),
            Bpm = sec.Bpm,
            BeatsPerBar = Math.Max(1, sec.BeatsPerBar),
            Clips = clips,
            Listed = sec.Listed.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList(),
        };
    }

    /// <summary>
    /// Python <c>awc_score.timeline(parts)</c>: ([(start second, length, clip entry)], length of the piece).
    /// The piece ends with its last clip.
    /// </summary>
    public static (List<(double Begin, double Length, ClipEntry Clip)> Merged, double Total) Timeline(IReadOnlyList<PartDataForTest> parts)
    {
        var starts = new List<double> { 0.0 };
        foreach (var part in parts)
        {
            starts.Add(starts[^1] + part.Sec);
        }

        var outp = new List<(double, double, ClipEntry)>();
        for (int i = 0; i < parts.Count; i++)
        {
            foreach (var c in parts[i].Clips)
            {
                double begin = starts[i] + c.From;
                double length;
                if (c.Loop)
                {
                    length = starts[i] + Math.Min(c.Until != 0 ? c.Until : parts[i].Sec, parts[i].Sec) - begin; // a loop fills its time in the section
                }
                else
                {
                    length = c.Frames / (double)Rate; // played once: until its end, or a later section plays a new clip on this layer
                    if (c.Until != 0)
                    {
                        length = Math.Min(length, c.Until - c.From);
                    }

                    double? later = null;
                    for (int j = i + 1; j < parts.Count && later is null; j++)
                    {
                        foreach (var nc in parts[j].Clips)
                        {
                            if (nc.Stem == c.Stem)
                            {
                                later = starts[j] + nc.From;
                                break;
                            }
                        }
                    }

                    if (later is not null)
                    {
                        length = Math.Min(length, later.Value - begin);
                    }
                }

                if (length > 0.001 && c.Frames != 0)
                {
                    outp.Add((begin, length, c));
                }
            }
        }

        // Coalesce contiguous identical looping clips on the same stem across section boundaries.
        var merged = new List<(double, double, ClipEntry)>();
        var lastLoop = new Dictionary<(string Stem, long Pos), int>();
        foreach (var (begin, length, c) in outp)
        {
            if (c.Loop)
            {
                var key = (c.Stem, c.Pos);
                if (lastLoop.TryGetValue(key, out int idx))
                {
                    var (pb, pl, pc) = merged[idx];
                    if (Math.Abs(pb + pl - begin) < 0.01)
                    {
                        merged[idx] = (pb, begin + length - pb, pc);
                        continue;
                    }
                }

                lastLoop[key] = merged.Count;
            }

            merged.Add((begin, length, c));
        }

        double total = 0.0;
        foreach (var (b, n, _) in merged)
        {
            total = Math.Max(total, b + n);
        }

        return (merged, total);
    }

    /// <summary>Test-facing mirror of a Python part dict ({"sec", "clips", "listed"}).</summary>
    public sealed class PartDataForTest
    {
        public double Sec;
        public List<ClipEntry> Clips = [];
    }

    private static string ReplaceFirst(string s, string old, string neu)
    {
        int i = s.IndexOf(old, StringComparison.Ordinal);
        return i < 0 ? s : s[..i] + neu + s[(i + old.Length)..];
    }

    private static string OrderKey(Dictionary<string, object?> piece) =>
        string.Join("\u0001",
            Array.IndexOf(Groups, (string)piece["group"]!).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ((string)piece["sub"]!).ToLowerInvariant(),
            ((string)piece["title"]!).ToLowerInvariant(),
            (string)piece["name"]!);

    private static int ComparePieces(Dictionary<string, object?> a, Dictionary<string, object?> b)
    {
        int c = Array.IndexOf(Groups, (string)a["group"]!).CompareTo(Array.IndexOf(Groups, (string)b["group"]!));
        if (c != 0) return c;
        c = string.CompareOrdinal(((string)a["sub"]!).ToLowerInvariant(), ((string)b["sub"]!).ToLowerInvariant());
        if (c != 0) return c;
        c = string.CompareOrdinal(((string)a["title"]!).ToLowerInvariant(), ((string)b["title"]!).ToLowerInvariant());
        return c != 0 ? c : string.CompareOrdinal((string)a["name"]!, (string)b["name"]!);
    }

    /// <summary>
    /// Python <c>awc_score.build_pieces(sections, places)</c>: the pieces of the score, sorted by group,
    /// sub group and title.
    /// </summary>
    public static List<Dictionary<string, object?>> BuildPieces(
        Dictionary<uint, Section> sections, Dictionary<(uint Bank, uint Stream), BankSrc> places)
    {
        var mostly = new Dictionary<uint, Dictionary<bool, int>>();
        foreach (var s in sections.Values)
        {
            if (!mostly.TryGetValue(s.Project, out var counts)) { counts = []; mostly[s.Project] = counts; }
            bool key = ReplaceFirst(s.Name, "FA_", "").StartsWith("OWM_", StringComparison.Ordinal);
            counts[key] = counts.TryGetValue(key, out var v) ? v + 1 : 1;
        }

        var openWorld = new HashSet<uint>(mostly
            .Where(kv => kv.Value.GetValueOrDefault(true) > kv.Value.GetValueOrDefault(false) / 2)
            .Select(kv => kv.Key));
        var data = new Dictionary<uint, PartData?>();
        foreach (var (h, s) in sections)
        {
            data[h] = SectionData(s, places);
        }

        var found = new Dictionary<string, ((bool IsRestart, int Len, string Name) Rank, Dictionary<string, object?> Piece)>();
        foreach (var (h, s) in sections)
        {
            if (s.Name.StartsWith("FA_", StringComparison.Ordinal))
            {
                continue; // "follow action": only ever comes after another one
            }

            var chain = new List<uint>();
            uint? cur = h;
            var seen = new HashSet<uint>();
            while (cur is not null && sections.ContainsKey(cur.Value) && seen.Add(cur.Value) && data[cur.Value] is not null)
            {
                if (chain.Count > 0 && !sections[cur.Value].Name.StartsWith("FA_", StringComparison.Ordinal)) break;
                chain.Add(cur.Value);
                cur = sections[cur.Value].Follow is { } f ? f.Target : null;
            }

            if (chain.Count == 0) continue;
            var parts = chain.Select(c =>
            {
                var p = data[c]!;
                p.Name = sections.TryGetValue(c, out var sec) ? sec.Name : string.Empty;
                return p;
            }).ToList();
            var key = new List<object>();
            foreach (var p in parts)
            {
                var sorted = p.Clips
                    .Select(c => (c.Pos, c.Loop, c.From, c.Until))
                    .OrderBy(t => t.Pos).ThenBy(t => t.Loop).ThenBy(t => t.From).ThenBy(t => t.Until)
                    .Select(t => (object)new List<object> { new PyInt(t.Pos), t.Loop ? 1 : 0, t.From, ClipEntry.UntilValue(t.Until) })
                    .ToList();
                key.Add(new List<object> { p.Sec, sorted, p.Listed });
            }

            string sig = Sha1Hex(PythonJson.Dump(key))[..20];
            var rank = (IsRestart: RestartSuffixRegex().IsMatch(s.Name), Len: s.Name.Length, Name: s.Name);
            if (found.TryGetValue(sig, out var prev) && CompareRank(prev.Rank, rank) <= 0)
            {
                continue; // keep the piece with the smallest rank
            }

            var (totalClips, total) = Timeline(parts.Select(p => new PartDataForTest { Sec = p.Sec, Clips = p.Clips }).ToList());
            var (group, sub, title) = Classify(s.Name, openWorld.Contains(s.Project));
            found[sig] = (rank, new Dictionary<string, object?>
            {
                ["id"] = sig,
                ["name"] = s.Name,
                ["project"] = new PyInt(s.Project),
                ["group"] = group,
                ["sub"] = sub,
                ["title"] = title,
                ["bpm"] = Math.Round(s.Bpm, 2),
                ["sec"] = Math.Round(total, 2),
                ["parts"] = parts.Select(p => new Dictionary<string, object?>
                {
                    ["name"] = p.Name,
                    ["sec"] = p.Sec,
                    ["bpm"] = Math.Round(p.Bpm, 2),
                    ["bb"] = p.BeatsPerBar,
                    ["clips"] = p.Clips.Select(c => (object)c.ToList()).ToList(),
                    ["listed"] = p.Listed,
                }).ToList(),
            });
        }

        Adopt(sections, openWorld, found);
        var pieces = found.Values.Select(v => v.Piece).OrderBy(p => p, Comparer<Dictionary<string, object?>>.Create(ComparePieces)).ToList();
        var dupes = new Dictionary<(string, string, string), int>();
        foreach (var p in pieces) // the same title twice: number them
        {
            var k = ((string)p["group"]!, (string)p["sub"]!, (string)p["title"]!);
            dupes[k] = dupes.TryGetValue(k, out var v) ? v + 1 : 1;
            if (dupes[k] > 1)
            {
                p["title"] = $"{p["title"]} ({dupes[k]})";
            }
        }

        return pieces;
    }

    /// <summary>Python tuple comparison of two piece ranks <c>(bool, len, name)</c>.</summary>
    private static int CompareRank((bool IsRestart, int Len, string Name) a, (bool IsRestart, int Len, string Name) b)
    {
        int c = a.IsRestart.CompareTo(b.IsRestart);
        if (c != 0) return c;
        c = a.Len.CompareTo(b.Len);
        return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
    }

    /// <summary>Python <c>awc_score._adopt</c>: names that stand for themselves join the largest group of their project.</summary>
    private static void Adopt(
        Dictionary<uint, Section> sections,
        HashSet<uint> openWorld,
        Dictionary<string, ((bool IsRestart, int Len, string Name) Rank, Dictionary<string, object?> Piece)> found)
    {
        var keys = new Dictionary<uint, Dictionary<string, int>>();
        foreach (var s in sections.Values)
        {
            if (openWorld.Contains(s.Project)) continue;
            var (group, sub, _) = Classify(ReplaceFirst(s.Name, "FA_", ""), false);
            if (group != "mission") continue;
            if (!keys.TryGetValue(s.Project, out var counts)) { counts = []; keys[s.Project] = counts; }
            counts[sub] = counts.TryGetValue(sub, out var v) ? v + 1 : 1;
        }

        var project = new Dictionary<string, uint>();
        foreach (var s in sections.Values)
        {
            project[s.Name] = s.Project;
        }

        foreach (var (_rank, piece) in found.Values.Select(v => (v.Rank, v.Piece)).ToList())
        {
            if (!project.TryGetValue((string)piece["name"]!, out var proj) || !keys.TryGetValue(proj, out var counts)) continue;
            if ((string)piece["group"]! == "mission" && counts.TryGetValue((string)piece["sub"]!, out var n) && n < 4)
            {
                var home = counts.MaxBy(kv => kv.Value).Key;
                if (counts[home] >= 4)
                {
                    piece["sub"] = home;
                    piece["title"] = Pretty(((string)piece["name"]!).Split('_'));
                }
            }
        }
    }

    // ------------------------------------------------------------------ awc_score.place_pieces / menu_pieces
    private static Dictionary<string, object?> ItemDict(AwcItem it)
    {
        // Python item dict keys minus "path", in insertion order: n, name, base, length, blocks, streams, tid?, cues?, g
        var d = new Dictionary<string, object?>
        {
            ["n"] = it.Ordinal,
            ["name"] = it.Name,
            ["base"] = it.BaseOffset,
            ["length"] = it.Length is { } len ? len : null,
            ["blocks"] = it.Blocks,
            ["streams"] = it.Streams.Select(s => (object)new Dictionary<string, object?>
            {
                ["i"] = s.Index,
                ["id"] = s.Id,
                ["codec"] = s.Codec,
                ["ch"] = s.Channels,
                ["sps"] = s.SampleRate,
                ["sec"] = s.Seconds,
            }).ToList(),
        };
        if (it.TrackId is { } tid) d["tid"] = tid;
        if (it.Cues is { } cues) d["cues"] = cues.Select(c => (object)new List<object> { ToDouble(c[0]), ToLong(c[1]) }).ToList();
        d["g"] = it.Group;
        return d;
    }

    /// <summary>
    /// Python <c>awc_score.place_pieces(places, items)</c>: the recordings of the places among the scanned banks,
    /// as pieces. Songs (recordings with a track number) are left out.
    /// </summary>
    public static List<Dictionary<string, object?>> PlacePieces(
        IReadOnlyList<(uint ObjectHash, string Name, List<(uint Bank, uint Stream)> Waves)> places,
        IReadOnlyList<AwcItem> items)
    {
        var byId = new Dictionary<uint, (AwcItem It, AwcStreamInfo S)>();
        foreach (var it in items)
        {
            if (it.TrackId is not null || it.Cues is not null) continue;
            foreach (var s in it.Streams)
            {
                byId.TryAdd(s.Id & Joaat.StreamIdMask, (it, s));
            }
        }

        var found = new List<(string Name, List<(AwcItem It, AwcStreamInfo S)> Own)>();
        var taken = new HashSet<(long Base, int Index)>();
        foreach (var (_object, name, waves) in places) // a recording belongs to the first place that has it
        {
            var own = new List<(AwcItem, AwcStreamInfo)>();
            foreach (var wave in waves)
            {
                if (byId.TryGetValue(wave.Stream & Joaat.StreamIdMask, out var hit) && taken.Add((hit.It.BaseOffset, hit.S.Index)))
                {
                    own.Add(hit);
                }
            }

            if (own.Count > 0)
            {
                own.Sort((x, y) =>
                {
                    int c = x.Item1.BaseOffset.CompareTo(y.Item1.BaseOffset);
                    return c != 0 ? c : x.Item2.Index.CompareTo(y.Item2.Index);
                });
                found.Add((name, own));
            }
        }

        var unnamed = found.Where(v => v.Name.Length == 0).OrderBy(v => v.Own[0].It.BaseOffset).ToList();
        var labels = new Dictionary<List<(AwcItem It, AwcStreamInfo S)>, string>(ReferenceEqualityComparer.Instance);
        for (int n = 0; n < unnamed.Count; n++)
        {
            labels[unnamed[n].Own] = $"Place {n + 1:D2}";
        }

        var store = new NameStore();
        var pieces = new List<Dictionary<string, object?>>();
        foreach (var (name, own) in found)
        {
            string sub = name;
            if (sub.Length == 0)
            {
                foreach (var (_it, s) in own)
                {
                    var rec = store.Get(s.Id);
                    if (rec is not null && rec.Station.Length > 0)
                    {
                        sub = rec.Station;
                        break;
                    }
                }

                if (sub.Length == 0) sub = labels[own];
            }

            for (int n = 0; n < own.Count; n++)
            {
                var (it, s) = own[n];
                var rec = store.Get(s.Id);
                string title = rec is not null && rec.Title.Length > 0 ? rec.Title : $"Track {n + 1:D2}";
                string key = Sha1Hex($"place {it.BaseOffset} {s.Index} {s.Id}")[..20];
                pieces.Add(new Dictionary<string, object?>
                {
                    ["id"] = key,
                    ["name"] = $"{s.Id:X8}",
                    ["group"] = "places",
                    ["sub"] = sub,
                    ["title"] = title,
                    ["bpm"] = 0,
                    ["sec"] = s.Seconds,
                    ["parts"] = new List<object>(),
                    ["copy"] = new List<object> { ItemDict(it), s.Index },
                });
            }
        }

        pieces.Sort(ComparePieces);
        return pieces;
    }

    /// <summary>
    /// Python <c>awc_score.menu_pieces(items)</c>: the music of the menu and the loading screens
    /// (<c>gamedata.MENU_MUSIC</c>) among the scanned banks, as pieces.
    /// </summary>
    public static List<Dictionary<string, object?>> MenuPieces(IReadOnlyList<AwcItem> items)
    {
        var byId = new Dictionary<uint, (AwcItem It, AwcStreamInfo S)>();
        foreach (var it in items)
        {
            foreach (var s in it.Streams)
            {
                byId.TryAdd(s.Id & Joaat.StreamIdMask, (it, s));
            }
        }

        var pieces = new List<Dictionary<string, object?>>();
        foreach (var (where, title, artist, ids) in GameDataCatalog.MenuMusic)
        {
            var hitList = new List<(AwcItem It, AwcStreamInfo S)?>();
            foreach (var i in ids)
            {
                hitList.Add(byId.TryGetValue(i & Joaat.StreamIdMask, out var h) ? h : null);
            }

            if (hitList.Any(x => x is null) || hitList.Select(x => x!.Value.It.BaseOffset).Distinct().Count() != 1)
            {
                continue;
            }

            var (it, s) = hitList[0]!.Value;
            string key = Sha1Hex($"menu {it.BaseOffset} {title}")[..20];
            var layers = hitList.Select(x => (object)x!.Value.S.Index).ToList();
            pieces.Add(new Dictionary<string, object?>
            {
                ["id"] = key,
                ["name"] = $"{s.Id:X8}",
                ["group"] = "menu",
                ["sub"] = where,
                ["title"] = $"{artist} \u2013 {title}",
                ["bpm"] = 0,
                ["sec"] = s.Seconds,
                ["parts"] = new List<object>(),
                ["copy"] = new List<object> { ItemDict(it), layers.Count > 1 ? layers : layers[0] },
            });
        }

        pieces.Sort(ComparePieces);
        return pieces;
    }

    // ------------------------------------------------------------------ awc_score.piece_streams
    /// <summary>
    /// Python <c>awc_score.piece_streams(piece)</c>: unique stream metadata dicts for a piece
    /// ({'num', 'id', 'stem', 'ch', 'sec', 'bank'} or the raw-stream keys).
    /// </summary>
    public static List<Dictionary<string, object?>> PieceStreams(Dictionary<string, object?> piece)
    {
        var outp = new List<Dictionary<string, object?>>();
        if (piece.TryGetValue("copy", out var copyObj) && copyObj is List<object> copy && copy.Count > 0)
        {
            var item = (Dictionary<string, object?>)copy[0];
            var layers = copy[1] is List<object> lst ? lst : new List<object> { copy[1] };
            var byI = new Dictionary<long, Dictionary<string, object?>>();
            if (item.TryGetValue("streams", out var streamsObj) && streamsObj is List<object> streams)
            {
                foreach (var s in streams.OfType<Dictionary<string, object?>>())
                {
                    byI[ToLong(s["i"])] = s;
                }
            }

            string bankName = item.TryGetValue("name", out var nm) && nm is string nms && nms.Length > 0
                ? nms
                : item.ContainsKey("base") ? $"0x{ToLong(item["base"]):X}" : string.Empty;
            for (int idx = 0; idx < layers.Count; idx++)
            {
                var layerI = layers[idx];
                var s = byI.GetValueOrDefault(ToLong(layerI)) ?? [];
                object? sid = s.GetValueOrDefault("id");
                outp.Add(new Dictionary<string, object?>
                {
                    ["num"] = layerI,
                    ["id"] = sid is not null ? $"{ToLong(sid):X8}" : piece.GetValueOrDefault("name") ?? string.Empty,
                    ["stem"] = layers.Count > 1 ? $"Layer {idx + 1}" : "Track",
                    ["ch"] = s.GetValueOrDefault("ch") ?? 2,
                    ["sec"] = s.GetValueOrDefault("sec") ?? piece.GetValueOrDefault("sec") ?? 0.0,
                    ["bank"] = bankName,
                    ["copy_item"] = item,
                    ["copy_layer"] = layerI,
                });
            }

            return outp;
        }

        var seen = new Dictionary<long, Dictionary<string, object?>>();
        if (piece.TryGetValue("parts", out var partsObj) && partsObj is List<object> parts)
        {
            foreach (var part in parts.OfType<Dictionary<string, object?>>())
            {
                if (!part.TryGetValue("clips", out var clipsObj) || clipsObj is not List<object> clips) continue;
                foreach (var c in clips.OfType<List<object>>())
                {
                    long pos = ToLong(c[0]);
                    if (seen.ContainsKey(pos)) continue;
                    object? sid = c.Count >= 13 ? c[10] : null;
                    object? snum = c.Count >= 13 ? c[11] : null;
                    object? bankAt = c.Count >= 13 ? c[12] : null;
                    object? bankHash = c.Count >= 14 ? c[13] : null;
                    object? headroom = c.Count >= 15 ? c[14] : 0;
                    var d = new Dictionary<string, object?>
                    {
                        ["num"] = snum,
                        ["id"] = sid is not null ? $"{ToLong(sid):X8}" : string.Empty,
                        ["stem"] = c[5] is string stem && stem.Length > 0 ? stem : "STEM",
                        ["ch"] = c[3],
                        ["sec"] = ToDouble(c[2]) != 0 ? ToDouble(c[2]) / Rate : 0.0,
                        ["bank"] = bankAt is not null ? $"0x{ToLong(bankAt):X}" : $"0x{pos:X}",
                        ["bank_hash"] = bankHash is not null ? $"{ToLong(bankHash):X8}" : string.Empty,
                        ["headroom"] = headroom,
                        ["pos"] = pos,
                        ["size"] = c[1],
                    };
                    seen[pos] = d;
                    outp.Add(d);
                }
            }
        }

        return outp;
    }

    private static long ToLong(object? v) => v switch
    {
        null => 0,
        PyInt p => p.Value,
        long l => l,
        int i => i,
        uint u => u,
        short sh => sh,
        byte by => by,
        double d => (long)d,
        string s => Convert.ToInt64(s, System.Globalization.CultureInfo.InvariantCulture),
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } el =>
            el.TryGetInt64(out var l2) ? l2 : (long)el.GetDouble(),
        _ => Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture),
    };

    private static double ToDouble(object? v) => v switch
    {
        null => 0,
        double d => d,
        float f => f,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } el => el.GetDouble(),
        _ => Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture),
    };

    // ------------------------------------------------------------------ awc_score.apply_names / cached / load
    /// <summary>
    /// Python <c>awc_score.apply_names(pieces)</c>: apply user-imported NameStore titles/place names to
    /// 'places' pieces (even when loaded from cache).
    /// </summary>
    public static List<Dictionary<string, object?>> ApplyNames(List<Dictionary<string, object?>> pieces)
    {
        var store = new NameStore();
        if (store.Tracks.Count == 0) return pieces;
        var bySub = new Dictionary<string, List<Dictionary<string, object?>>>();
        foreach (var p in pieces)
        {
            if ((string?)p.GetValueOrDefault("group") != "places") continue;
            string sub = (string)p["sub"]!;
            if (!bySub.TryGetValue(sub, out var lst)) { lst = []; bySub[sub] = lst; }
            lst.Add(p);
        }

        bool changed = false;
        foreach (var (sub, groupPieces) in bySub)
        {
            string newSub = sub;
            if (PlaceSubRegex().IsMatch(sub))
            {
                foreach (var p in groupPieces)
                {
                    var sts = PieceStreams(p);
                    var rec = sts.Count > 0 && sts[0].GetValueOrDefault("id") is string idText && idText.Length > 0
                        ? store.Get((uint)Convert.ToUInt32(idText, 16))
                        : null;
                    if (rec is not null && rec.Station.Length > 0)
                    {
                        newSub = rec.Station;
                        break;
                    }
                }
            }

            foreach (var p in groupPieces)
            {
                if (newSub != (string?)p.GetValueOrDefault("sub"))
                {
                    p["sub"] = newSub;
                    changed = true;
                }

                if (TrackTitleRegex().IsMatch((string?)p.GetValueOrDefault("title") ?? string.Empty))
                {
                    var sts = PieceStreams(p);
                    var rec = sts.Count > 0 && sts[0].GetValueOrDefault("id") is string idText && idText.Length > 0
                        ? store.Get((uint)Convert.ToUInt32(idText, 16))
                        : null;
                    if (rec is not null && rec.Title.Length > 0)
                    {
                        p["title"] = rec.Title;
                        changed = true;
                    }
                }
            }
        }

        return changed ? pieces.OrderBy(p => p, Comparer<Dictionary<string, object?>>.Create(ComparePieces)).ToList() : pieces;
    }

    /// <summary>Python <c>awc_score.cached(path)</c>: the stored catalog of this archive, or null.</summary>
    public static List<Dictionary<string, object?>>? Cached(string path, AppPaths? paths = null)
    {
        paths ??= AppPaths.Default;
        try
        {
            var st = new FileInfo(path);
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(paths.ScoreCacheFile));
            var c = doc.RootElement;
            if (c.TryGetProperty("v", out var v) && v.GetInt32() == Version &&
                c.TryGetProperty("size", out var sz) && sz.GetInt64() == st.Length &&
                c.TryGetProperty("mtime", out var mt) && mt.GetInt64() == new DateTimeOffset(st.LastWriteTimeUtc).ToUnixTimeSeconds() &&
                c.TryGetProperty("pieces", out var ps) && ps.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var pieces = ps.EnumerateArray()
                    .Select(el => (Dictionary<string, object?>?)FromJson(el) as Dictionary<string, object?>)
                    .Where(p => p is not null)
                    .Cast<Dictionary<string, object?>>()
                    .ToList();
                return pieces.Count == 0 ? null : ApplyNames(pieces);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // OSError / ValueError / KeyError -> no cache
        }

        return null;
    }

    private static object? FromJson(System.Text.Json.JsonElement el)
    {
        switch (el.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                return el.EnumerateObject().ToDictionary(p => p.Name, p => FromJson(p.Value));
            case System.Text.Json.JsonValueKind.Array:
                return el.EnumerateArray().Select(FromJson).ToList();
            case System.Text.Json.JsonValueKind.String:
                return el.GetString();
            case System.Text.Json.JsonValueKind.Number:
                return el.TryGetInt64(out var l) ? l : el.GetDouble();
            case System.Text.Json.JsonValueKind.True:
                return true;
            case System.Text.Json.JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }

    /// <summary>Python <c>parse_sections</c>'s name lists: project hash -> {section number: name}.</summary>
    public static Dictionary<uint, Dictionary<uint, string>> ParseNameLists(Config cfg)
    {
        var m = cfg.Music;
        var outp = new Dictionary<uint, Dictionary<uint, string>>();
        foreach (var h in m.Index.Keys)
        {
            var d = m.Get(h);
            if (d.Length < 20 || d[0] != TProject) continue;
            var lst = cfg.Obj(U32(d, 16), TNames);
            if (lst.IsEmpty) continue;
            int count = Math.Min(U16(lst, 6), (lst.Length - 8) / 68);
            var map = new Dictionary<uint, string>();
            for (int k = 0; k < count; k++)
            {
                var raw = lst.Slice(8 + 68 * k, 64);
                int nul = raw.IndexOf((byte)0);
                map[U32(lst, 72 + 68 * k)] = Encoding.Latin1.GetString(nul >= 0 ? raw[..nul] : raw);
            }

            outp[h] = map;
        }

        return outp;
    }

    /// <summary>The stem objects with name, parent and effective bus level (SparkIV's MusicStem).</summary>
    public static Dictionary<uint, (string Name, float Db, uint Parent, float Total)> ParseStemNodes(MetaFile m)
    {
        var nodes = new Dictionary<uint, (string Name, float Db, uint Parent)>();
        foreach (var h in m.Index.Keys)
        {
            var d = m.Get(h);
            if (d.Length < 80 || d[0] != TStem) continue;
            var raw = d.Slice(5, 64);
            int nul = raw.IndexOf((byte)0);
            string name = Encoding.Latin1.GetString(nul >= 0 ? raw[..nul] : raw);
            float db = F32(d, 76);
            if (!float.IsFinite(db) || Math.Abs(db) > 24f) db = 0f;
            nodes[h] = (name, db, m.HashAt(U32(d, 72)) ?? 0u);
        }

        var totals = new Dictionary<uint, (string, float, uint, float)>(nodes.Count);
        foreach (var h in nodes.Keys)
        {
            float total = 0f;
            uint cur = h;
            var seen = new HashSet<uint>();
            while (cur != 0 && seen.Add(cur) && nodes.TryGetValue(cur, out var node))
            {
                total += node.Db;
                cur = node.Parent;
            }

            totals[h] = (nodes[h].Name, nodes[h].Db, nodes[h].Parent, Math.Clamp(total, -24f, 12f));
        }

        return totals;
    }

    /// <summary>
    /// The score as sections and events (not the baked pieces): what the live player's pads and the story
    /// conditions need. <c>k</c> is the section's object hash (the story chunk refers to it by that key).
    /// </summary>
    public static Dictionary<string, object?> BuildMusic(Config cfg, Dictionary<uint, Section> sections,
        Dictionary<(uint Bank, uint Stream), BankSrc> places)
    {
        var names = ParseNameLists(cfg);
        var stemNodes = ParseStemNodes(cfg.Music);
        var scores = new List<Dictionary<string, object?>>();
        foreach (var group in sections.GroupBy(kv => kv.Value.Project))
        {
            var stems = new Dictionary<uint, (string Name, float Db, string Parent)>();
            var sectionsOut = new List<object?>();
            foreach (var (key, sec) in group)
            {
                var part = SectionData(sec, places);
                if (part is null) continue;
                foreach (var clip in sec.Clips)
                {
                    if (!stemNodes.TryGetValue(clip.StemKey, out var node)) continue;
                    string parent = node.Parent != 0 && stemNodes.TryGetValue(node.Parent, out var pn) ? pn.Name : string.Empty;
                    stems[clip.StemKey] = (node.Name, node.Total, parent);
                }

                sectionsOut.Add(new Dictionary<string, object?>
                {
                    ["k"] = new PyInt(key),
                    ["num"] = sec.Number,
                    ["n"] = sec.Name,
                    ["bpm"] = Math.Round(sec.Bpm, 2),
                    ["bb"] = Math.Max(1, sec.BeatsPerBar),
                    ["f"] = sec.Follow is { } f ? new List<object> { f.Beats, new PyInt(f.Target) } : null,
                    ["clips"] = part.Clips.Select(c => (object)c.ToList()).ToList(),
                });
            }

            if (sectionsOut.Count == 0) continue;
            var numberByName = names.TryGetValue(group.Key, out var byNumber) ? byNumber : new Dictionary<uint, string>();
            scores.Add(new Dictionary<string, object?>
            {
                ["p"] = new PyInt(group.Key),
                ["n"] = $"{group.Key:X8}",
                ["stems"] = stems.Select(kv => (object)new Dictionary<string, object?>
                {
                    ["k"] = new PyInt(kv.Key), ["n"] = kv.Value.Name, ["db"] = Math.Round(kv.Value.Db, 2),
                    ["p"] = kv.Value.Parent,
                }).ToList(),
                ["sections"] = sectionsOut,
                ["events"] = numberByName.Select(kv => (object)new List<object> { kv.Value, new PyInt(kv.Key) }).ToList(),
            });
        }

        // the chunk's clip play-state sets (type 2) and sync grids (type 124), for the story conditions
        var sets = new List<object?>();
        var syncs = new List<object?>();
        foreach (var h in cfg.Music.Index.Keys)
        {
            var d = cfg.Music.Get(h);
            if (d.Length >= 12 && d[0] == 2)
            {
                int count = (int)Math.Min(U32(d, 8), 64);
                var entry = new List<object> { new PyInt(h) };
                for (int i = 0; i < count && 12 + 4 * i + 4 <= d.Length; i++)
                {
                    uint m = cfg.Music.HashAt(U32(d, 12 + 4 * i)) ?? 0u;
                    if (m != 0) entry.Add(new PyInt(m));
                }

                if (entry.Count > 1) sets.Add(entry);
            }
            else if (d.Length >= 16 && d[0] == 124)
            {
                syncs.Add(new List<object> { new PyInt(h), new PyInt(Math.Min(U32(d, 8), 64u)), new PyInt(Math.Min(U32(d, 12), 64u)) });
            }
        }

        return new Dictionary<string, object?>
        {
            ["scores"] = scores,
            ["sets"] = sets,
            ["syncs"] = syncs,
        };
    }

    /// <summary>
    /// Python <c>awc_score.load(path, progress, cancel, use_cache)</c>: the pieces of the score of an
    /// audio.rpf (read once, then from the cache). <c>progress(fraction)</c>.
    /// </summary>
    public static List<Dictionary<string, object?>> Load(
        string path,
        AppPaths? paths = null,
        bool useCache = true,
        Action<double>? progress = null,
        CancellationToken ct = default)
    {
        paths ??= AppPaths.Default;
        if (useCache)
        {
            var got = Cached(path, paths);
            if (got is not null) return got;
        }

        var st = new FileInfo(path);
        var cfg = new Config(path);
        var sections = ParseSections(cfg);
        var waves = new HashSet<(uint Bank, uint Stream)>(sections.Values.SelectMany(s => s.Clips).Select(c => c.Wave));
        var banks = FindBanks(path, waves.Select(w => w.Stream & Joaat.StreamIdMask).ToHashSet(), progress, () => ct.IsCancellationRequested);
        var located = Locate(waves, banks);
        var pieces = BuildPieces(sections, located);
        Dictionary<string, object?>? music = null;
        try
        {
            music = BuildMusic(cfg, sections, located);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The music model is extra data; never lose the pieces (and the cache) because of it.
            System.Diagnostics.Trace.WriteLine($"[ScoreCatalogBuilder] music model failed: {e}");
        }

        if (pieces.Count == 0)
        {
            throw new ScoreError("the sound banks of the score were not found in this file");
        }

        List<(uint ObjectHash, string Name, List<(uint Bank, uint Stream)> Waves)> places;
        try
        {
            places = GameDataCatalog.ParsePlaces(MetaFile.ReadConfigFiles(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            places = []; // Python: except (OSError, ValueError)
        }

        var items = AwcScanner.ScanContainerCached(path, cancellationToken: ct).Items;
        pieces = pieces
            .Concat(PlacePieces(places, items))
            .Concat(MenuPieces(items))
            .OrderBy(p => p, Comparer<Dictionary<string, object?>>.Create(ComparePieces))
            .ToList();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(paths.ScoreCacheFile)!);
            string json = PythonJson.DumpCompact(new Dictionary<string, object?>
            {
                ["v"] = Version,
                ["path"] = path,
                ["size"] = st.Length,
                ["mtime"] = new DateTimeOffset(st.LastWriteTimeUtc).ToUnixTimeSeconds(),
                ["pieces"] = pieces,
                ["music"] = music,
            });
            string temp = paths.ScoreCacheFile + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, paths.ScoreCacheFile, overwrite: true);
            System.Diagnostics.Trace.WriteLine($"[ScoreCatalogBuilder] score cache written: {paths.ScoreCacheFile} ({pieces.Count} pieces, {json.Length:N0} chars)");
        }
        catch (Exception e)
        {
            // cache not writable -> return uncached, but leave a trace
            System.Diagnostics.Trace.WriteLine($"[ScoreCatalogBuilder] score cache write failed: {e}");
        }

        return pieces;
    }

    /// <summary>
    /// Loads ALL <c>Type 112</c> / <c>Type 17</c> clip curves per clip play-state handle, using the
    /// variable-length array layout following <c>+0x1D</c>.
    /// </summary>
    public static Dictionary<uint, List<ScoreGainCurve>> LoadAllClipCurves(Config cfg, string archivePath)
    {
        var result = new Dictionary<uint, List<ScoreGainCurve>>();
        var m = cfg.Music;

        var wantedCurves = new HashSet<uint>();
        foreach (var h in m.Index.Keys)
        {
            var d = m.Get(h);
            if (d.IsEmpty || d[0] != TCurveBind || d.Length < 20) continue;
            uint cvRef = U32(d, 8);
            if (cvRef < (uint)m.Refs.Count)
                wantedCurves.Add(m.Refs[(int)cvRef]);
        }

        if (wantedCurves.Count == 0)
            return result;

        Dictionary<uint, byte[]>? curveIndex = null;
        int bestHits = 0;
        foreach (var data in MetaFile.ReadConfigFiles(archivePath))
        {
            var idx = MetaFile.TryReadIndexOnly(data);
            if (idx is null) continue;
            int hits = 0;
            foreach (uint wh in wantedCurves)
                if (idx.ContainsKey(wh)) hits++;
            if (hits > bestHits)
            {
                bestHits = hits;
                curveIndex = idx;
            }
        }

        if (curveIndex is null || bestHits == 0)
            return result;

        foreach (var h in m.Index.Keys)
        {
            var d = m.Get(h);
            if (d.IsEmpty || d[0] != TClip || d.Length < 30) continue;
            uint handleRef = U32(d, 9);
            if (handleRef >= (uint)m.Refs.Count) continue;

            int n112 = d[0x1D];
            if (n112 == 0 || 0x1E + n112 * 4 > d.Length) continue;

            var list = new List<ScoreGainCurve>(n112);
            for (int i = 0; i < n112; i++)
            {
                uint t112Ref = U32(d, 0x1E + i * 4);
                if (t112Ref == None || t112Ref >= (uint)m.Refs.Count) continue;

                var t112 = m.Get(m.Refs[(int)t112Ref]);
                if (t112.Length < 20 || t112[0] != TCurveBind) continue;

                uint cvRef = U32(t112, 8);
                if (cvRef >= (uint)m.Refs.Count) continue;
                if (!curveIndex.TryGetValue(m.Refs[(int)cvRef], out var rawCurve)) continue;

                var curve = ScoreCurve.Parse(rawCurve);
                if (curve is null) continue;

                list.Add(new ScoreGainCurve
                {
                    Flags = t112[1],
                    Mode = t112[5],
                    ParamKind = t112[6],
                    OffsetSeconds = F32(t112, 12),
                    LoopStartSeconds = F32(t112, 16),
                    Curve = curve,
                });
            }

            if (list.Count > 0)
                result[m.Refs[(int)handleRef]] = list;
        }

        return result;
    }

    /// <summary>
    /// Loads all <c>Type 114</c> (<c>0x72</c>) filters attached to each clip, keyed by the clip's own
    /// object hash (so all 1,636 clips / 1,969 filters are preserved without handle collisions),
    /// using the variable-length layout following the <c>Type 112</c> reference array.
    /// </summary>
    public static Dictionary<uint, List<ScoreFilterMod>> LoadAllClipFilters(Config cfg)
    {
        var result = new Dictionary<uint, List<ScoreFilterMod>>();
        var m = cfg.Music;
        foreach (var h in m.Index.Keys)
        {
            var d = m.Get(h);
            if (d.IsEmpty || d[0] != TClip || d.Length < 31) continue;

            int n112 = d[0x1D];
            int pos114 = 0x1E + n112 * 4;
            if (pos114 >= d.Length) continue;

            int n114 = d[pos114];
            if (n114 == 0 || pos114 + 1 + n114 * 4 > d.Length) continue;

            var list = new List<ScoreFilterMod>(n114);
            for (int i = 0; i < n114; i++)
            {
                // Unlike refs112 (LE indices into m.Refs), refs114 stores direct BIG-ENDIAN 32-bit
                // object hashes (1969/1969 exact match in music_common.dat86.rel!).
                uint t114Hash = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(pos114 + 1 + i * 4, 4));
                var raw = m.Get(t114Hash);
                var mod = ScoreFilterMod.Parse(raw);
                if (mod is not null)
                    list.Add(mod);
            }

            if (list.Count > 0)
                result[h] = list;
        }
        return result;
    }
}