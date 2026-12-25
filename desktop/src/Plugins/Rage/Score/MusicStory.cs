using Awc.Core.Games;
using Awc.Plugin.Rage.GameData;

namespace Awc.Plugin.Rage.Score;

/// <summary>A step of a story music event (SparkIV's MusicStoryNode).</summary>
public abstract class StoryNode
{
    public uint Key { get; init; }
    public int Type { get; init; }
}

/// <summary>Starts a section (the first of its list).</summary>
public sealed class StoryAction : StoryNode
{
    public List<uint> SectionKeys { get; } = [];
    /// <summary>The grid the change waits for (type 124): at bar <see cref="SyncAt"/> of every <see cref="SyncCycle"/> bars.</summary>
    public int SyncCycle { get; internal set; }
    public int SyncAt { get; internal set; }
}

/// <summary>If the condition holds, Then, else Else (either may be null: the music stays).</summary>
public sealed class StoryChoice : StoryNode
{
    public StoryCondition Condition { get; internal set; } = new();
    public StoryNode? Then { get; internal set; }
    public StoryNode? Else { get; internal set; }
}

/// <summary>Several steps (an event with more than one action, or a type 102 list).</summary>
public sealed class StorySequence : StoryNode
{
    public List<StoryNode> Steps { get; } = [];
}

public sealed class StoryUnknown : StoryNode;

public enum StoryConditionKind
{
    Unknown,
    LastSectionIn,
    ClipPlayed,
    Combined,
    Chance,
}

/// <summary>A story condition, evaluated from what played (SparkIV's MusicStoryCondition).</summary>
public sealed class StoryCondition
{
    public uint Key { get; init; }
    public int Type { get; init; }
    public StoryConditionKind Kind { get; internal set; }
    public HashSet<uint> SectionKeys { get; } = [];
    public HashSet<uint> Handles { get; } = [];
    public List<StoryCondition> Parts { get; } = [];
    public float Chance { get; internal set; }

    /// <summary>Whether it holds; null when the music files cannot tell (the game's state).</summary>
    public bool? Holds(Func<uint, bool> clipPlayed, uint lastSectionKey)
    {
        switch (Kind)
        {
            case StoryConditionKind.LastSectionIn:
                return lastSectionKey != 0 && SectionKeys.Contains(lastSectionKey);
            case StoryConditionKind.ClipPlayed:
                return Handles.Any(clipPlayed);
            case StoryConditionKind.Chance:
                return Chance >= 1 ? true : Chance <= 0 ? false : null;
            case StoryConditionKind.Combined:
            {
                var values = Parts.Select(p => p.Holds(clipPlayed, lastSectionKey)).ToList();
                bool? all = values.Any(v => v == false) ? false : values.All(v => v == true) ? true : null;
                bool? any = values.Any(v => v == true) ? true : values.All(v => v == false) ? false : null;
                return all == any ? all : null;
            }
            default:
                return null;
        }
    }

    public string Describe(Func<uint, string> sectionTitle)
    {
        switch (Kind)
        {
            case StoryConditionKind.Chance:
                return "if a chance of " + (Chance * 100).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " % comes up";
            case StoryConditionKind.Combined:
                return "if " + string.Join(Type == 129 ? " and/or " : " or/and ",
                    Parts.Select(p => p.Describe(sectionTitle).Replace("if ", "", StringComparison.Ordinal)));
            case StoryConditionKind.LastSectionIn:
                return "if the music came from " + string.Join(" / ", SectionKeys.Select(sectionTitle).Distinct().Take(4)) +
                       (SectionKeys.Count > 4 ? " ..." : "");
            case StoryConditionKind.ClipPlayed:
                return "if " + string.Join(" / ", Handles.Take(3).Select(h => $"clip {h:X8}")) +
                       (Handles.Count > 3 ? " ..." : "") + " has played";
            default:
                return "if (game state)";
        }
    }
}

/// <summary>An entry a mission script triggers (what AUDIO::_TRIGGER_MUSIC_EVENT gets).</summary>
public sealed class StoryEvent
{
    public uint Key { get; init; }
    public int Type { get; init; }
    public StoryNode Root { get; init; } = new StoryUnknown();
    /// <summary>Every section it can start, in the order of its branches.</summary>
    public List<uint> SectionKeys { get; } = [];
    /// <summary>The mission stage slots (hashes of the type 4 table) that start it.</summary>
    public List<uint> Stages { get; } = [];
    public bool Chooses { get; internal set; }
    public override string ToString() => $"{Key:X8}: " + string.Join(" / ", SectionKeys.Select(k => $"{k:X8}"));
}

/// <summary>
/// The story pack's music chunk (SparkIV's MusicStory, adapted to the catalog's <see cref="MusicModel"/>):
/// events/triggers/actions/choices/conditions/sequences, the mission stage tables and the sync grids. A choice
/// asks what played before ("has this clip played", "was the last part one of these"); the conditions the music
/// files cannot tell (the game's state) give both ways.
/// </summary>
public sealed class MusicStory
{
    public List<StoryEvent> Events { get; } = [];
    public Dictionary<uint, StoryEvent> ByKey { get; } = [];

    private const uint ListValue = 0x7E2BDCF6, ListNext = 0xF0632B4A;

    private sealed class Obj(uint key, int type, int size, int offset)
    {
        public uint Key = key;
        public int Type = type;
        public int Size = size;
        public int Offset = offset;
    }

    private MetaFile _file = null!;
    private MusicModel _music = null!;
    private readonly Dictionary<uint, Obj> _objects = [];
    private readonly Dictionary<uint, StoryNode?> _nodes = [];
    private readonly Dictionary<uint, StoryCondition> _conditions = [];
    private readonly HashSet<uint> _referenced = [];

    private uint U32At(Obj o, int at) => o.Size >= at + 4 ? ReadU32(o.Offset + at) : uint.MaxValue;
    private float F32At(Obj o, int at) => o.Size >= at + 4 ? BitConverter.ToSingle(_raw, o.Offset + at) : float.NaN;
    private byte[] _raw = [];

    private uint ReadU32(int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_raw.AsSpan(at));
    private uint Ref(uint index) => _file.HashAt(index) ?? 0;

    /// <summary>Whether a config file is a pack's story music chunk (has event/action objects, no scores).</summary>
    public static bool Handles(MetaFile file)
    {
        int hits = 0;
        foreach (var h in file.Index.Keys)
        {
            var d = file.Get(h);
            if (!d.IsEmpty && d[0] is 88 or 99 or 67 or 69) hits++;
        }

        return hits >= 4;
    }

    public static MusicStory Parse(byte[] fileData, MusicModel music)
    {
        var story = new MusicStory();
        story.Read(fileData, music);
        return story;
    }

    private void Read(byte[] data, MusicModel music)
    {
        _raw = data;
        _music = music;
        _file = new MetaFile(data);
        foreach (var h in _file.Index.Keys)
        {
            var d = _file.Get(h);
            if (d.IsEmpty) continue;
            int start = _file.Index[h].Start;
            _objects[h] = new Obj(h, d[0], d.Length, start);
        }

        // the missions' stage tables (type 4)
        var stagesOf = new Dictionary<uint, List<uint>>();
        foreach (var o in _objects.Values.Where(o => o.Type == 4))
        {
            int count = (int)Math.Min(U32At(o, 8), 256);
            for (int i = 0; i < count && 16 + 8 * i + 4 <= o.Size; i++)
            {
                uint slot = U32At(o, 12 + 8 * i);
                uint target = Ref(U32At(o, 16 + 8 * i));
                if (slot == 0 || slot == ListValue || slot == ListNext || target == 0 || !_objects.ContainsKey(target)) continue;
                if (!stagesOf.TryGetValue(target, out var list)) stagesOf[target] = list = [];
                if (!list.Contains(slot)) list.Add(slot);
            }
        }

        var candidates = _objects.Values.Where(o => o.Type is 88 or 67 or 69 or 60 or 100 or 102 or 99)
            .Select(o => o.Key).Distinct().ToList();
        foreach (var key in candidates)
        {
            foreach (var child in Children(Node(key, 0))) _referenced.Add(child.Key);
        }

        foreach (var key in candidates)
        {
            if (_referenced.Contains(key) && !stagesOf.ContainsKey(key)) continue;
            var root = Node(key, 0);
            if (root is null) continue;
            var ev = new StoryEvent { Key = key, Type = _objects[key].Type, Root = root };
            if (stagesOf.TryGetValue(key, out var stages)) ev.Stages.AddRange(stages);
            Collect(root, ev, []);
            if (ev.SectionKeys.Count == 0) continue;
            Events.Add(ev);
            ByKey.TryAdd(ev.Key, ev);
        }
    }

    private static IEnumerable<StoryNode> Children(StoryNode? node)
    {
        switch (node)
        {
            case StoryChoice c:
                if (c.Then is not null) yield return c.Then;
                if (c.Else is not null) yield return c.Else;
                break;
            case StorySequence s:
                foreach (var x in s.Steps) yield return x;
                break;
        }
    }

    private static void Collect(StoryNode? node, StoryEvent ev, HashSet<StoryNode> seen)
    {
        if (node is null || !seen.Add(node)) return;
        if (node is StoryAction a)
        {
            foreach (var k in a.SectionKeys) if (!ev.SectionKeys.Contains(k)) ev.SectionKeys.Add(k);
            return;
        }

        if (node is StoryChoice) ev.Chooses = true;
        foreach (var c in Children(node)) Collect(c, ev, seen);
    }

    private StoryNode? Node(uint key, int depth)
    {
        if (key == 0 || !_objects.TryGetValue(key, out var o)) return null;
        if (_nodes.TryGetValue(key, out var known)) return known;
        if (depth > 24) return new StoryUnknown { Key = key, Type = o.Type };
        StoryNode? Child(int at) => Node(Ref(U32At(o, at)), depth + 1);
        switch (o.Type)
        {
            case 99:
            {
                var action = new StoryAction { Key = key, Type = 99 };
                _nodes[key] = action;
                int count = (int)Math.Min(U32At(o, 152), 16);
                for (int i = 0; i < count; i++)
                {
                    uint section = Ref(U32At(o, 156 + 4 * i));
                    if (_music.SectionOf(section) is not null) action.SectionKeys.Add(section);
                }

                if (o.Size > 30 && _raw[o.Offset + 25] == 1 && SyncOf(Ref(U32At(o, 26))) is (int cycle, int at) && cycle > 0)
                {
                    action.SyncCycle = cycle;
                    action.SyncAt = Math.Clamp(at, 1, cycle);
                }

                return action;
            }
            case 88:
            {
                var seq = new StorySequence { Key = key, Type = 88 };
                _nodes[key] = seq;
                for (int at = 8; at + 4 <= o.Size; at += 4)
                    if (Child(at) is { } c) seq.Steps.Add(c);
                return seq;
            }
            case 67 or 69:
            {
                var seq = new StorySequence { Key = key, Type = o.Type };
                _nodes[key] = seq;
                if (Child(o.Type == 67 ? 44 : 40) is { } c) seq.Steps.Add(c);
                return seq;
            }
            case 60 or 100:
            {
                var choice = new StoryChoice { Key = key, Type = o.Type };
                _nodes[key] = choice;
                bool small = o.Type == 60;
                choice.Condition = Condition(Ref(U32At(o, small ? 20 : 136)));
                choice.Then = Child(small ? 24 : 140);
                choice.Else = Child(small ? 28 : 164);
                return choice;
            }
            case 102:
            {
                var seq = new StorySequence { Key = key, Type = 102 };
                _nodes[key] = seq;
                int count = (int)Math.Min(U32At(o, 136), 32);
                for (int i = 0; i < count; i++)
                    if (Child(140 + 12 * i) is { } c) seq.Steps.Add(c);
                return seq;
            }
            default:
                return _nodes[key] = new StoryUnknown { Key = key, Type = o.Type };
        }
    }

    private StoryCondition Condition(uint key)
    {
        if (key == 0) return new StoryCondition { Kind = StoryConditionKind.Unknown };
        if (_conditions.TryGetValue(key, out var known)) return known;
        _objects.TryGetValue(key, out var o);
        var c = new StoryCondition { Key = key, Type = o?.Type ?? -1 };
        _conditions[key] = c;
        if (o is null) return c;

        if (o.Type == 143)
        {
            int count = (int)Math.Min(U32At(o, 8), 32);
            for (int i = 0; i < count; i++)
            {
                var ev = new StoryEvent { Root = Node(Ref(U32At(o, 12 + 4 * i)), 1) ?? new StoryUnknown() };
                Collect(ev.Root, ev, []);
                foreach (var s in ev.SectionKeys) c.SectionKeys.Add(s);
            }

            if (c.SectionKeys.Count > 0) c.Kind = StoryConditionKind.LastSectionIn;
        }
        else if (o.Type is 129 or 130)
        {
            int count = (int)Math.Min(U32At(o, 8), 16);
            for (int i = 0; i < count; i++) c.Parts.Add(Condition(Ref(U32At(o, 12 + 4 * i))));
            if (c.Parts.Count > 0) c.Kind = StoryConditionKind.Combined;
        }
        else if (o.Type == 170)
        {
            float chance = F32At(o, 8);
            if (float.IsFinite(chance) && chance is >= 0 and <= 1)
            {
                c.Chance = chance;
                c.Kind = StoryConditionKind.Chance;
            }
        }
        else if (o.Type == 185)
        {
            uint target = Ref(U32At(o, 8));
            var handles = _music.HandlesOfSet(target) ?? [target];
            foreach (var h in handles)
                if (_music.ClipOfHandle(h) is not null) c.Handles.Add(h);
            if (c.Handles.Count > 0) c.Kind = StoryConditionKind.ClipPlayed;
        }

        return c;
    }

    private (int, int)? SyncOf(uint key)
    {
        if (key == 0) return null;
        if (_objects.TryGetValue(key, out var o))
            return o.Type == 124 && o.Size >= 16 ? ((int)Math.Min(U32At(o, 8), 64), (int)Math.Min(U32At(o, 12), 64)) : null;
        return _music.SyncOf(key);
    }

    /// <summary>One way an event can go: the action it ends at (null: the music stays) and why.</summary>
    public sealed class Outcome
    {
        public StoryAction? Action { get; init; }
        public uint SectionKey => Action?.SectionKeys.FirstOrDefault() ?? 0;
        public List<string> Why { get; } = [];
        public bool Guessed { get; internal set; }
    }

    /// <summary>The ways an event can go now, from what played and the last section started (SparkIV's Outcomes).</summary>
    public static List<Outcome> Outcomes(StoryEvent ev, Func<uint, bool> clipPlayed, uint lastSectionKey, int max = 8)
    {
        var result = new List<Outcome>();
        void Walk(StoryNode? node, List<string> why, bool guessed, HashSet<StoryNode> seen)
        {
            if (result.Count >= max) return;
            if (node is null)
            {
                var stay = new Outcome { Guessed = guessed };
                stay.Why.AddRange(why);
                result.Add(stay);
                return;
            }

            if (!seen.Add(node)) return;
            switch (node)
            {
                case StoryAction a:
                {
                    var o = new Outcome { Action = a, Guessed = guessed };
                    o.Why.AddRange(why);
                    result.Add(o);
                    break;
                }
                case StoryChoice ch:
                {
                    bool? holds = ch.Condition.Holds(clipPlayed, lastSectionKey);
                    string text = ch.Condition.Describe(k => k.ToString("X8"));
                    if (holds != false) Walk(ch.Then, [.. why, text + (holds == true ? ": yes" : ": taken as yes")], guessed || holds == null, [.. seen]);
                    if (holds != true) Walk(ch.Else, [.. why, text + (holds == false ? ": no" : ": taken as no")], guessed || holds == null, [.. seen]);
                    break;
                }
                case StorySequence s:
                    Walk(s.Steps.FirstOrDefault(x => x is not StoryUnknown) ?? s.Steps.FirstOrDefault(), why, guessed, seen);
                    break;
            }
        }

        Walk(ev.Root, [], false, []);
        return result;
    }

    /// <summary>The first way <see cref="Outcomes"/> gives (a condition it cannot tell taken as yes).</summary>
    public static (uint SectionKey, List<string> Why) Run(StoryEvent ev, Func<uint, bool> clipPlayed, uint lastSectionKey)
    {
        var first = Outcomes(ev, clipPlayed, lastSectionKey, 1).FirstOrDefault();
        return (first?.SectionKey ?? 0, first?.Why ?? []);
    }

    /// <summary>The event's branches as text lines.</summary>
    public static List<string> Describe(StoryEvent ev)
    {
        var lines = new List<string>();
        void Walk(StoryNode? node, string indent, HashSet<StoryNode> seen)
        {
            if (node is null || !seen.Add(node)) return;
            switch (node)
            {
                case StoryAction a:
                    lines.Add(indent + "→ " + (a.SectionKeys.Count > 0 ? string.Join(" / ", a.SectionKeys.Select(k => k.ToString("X8"))) : "(nothing)"));
                    break;
                case StoryChoice c:
                    lines.Add(indent + c.Condition.Describe(k => k.ToString("X8")) + ":");
                    if (c.Then is null) lines.Add(indent + "   → (the music stays)");
                    Walk(c.Then, indent + "   ", seen);
                    lines.Add(indent + "else:");
                    if (c.Else is null) lines.Add(indent + "   → (the music stays)");
                    Walk(c.Else, indent + "   ", seen);
                    break;
                case StorySequence s:
                    foreach (var x in s.Steps) Walk(x, indent, seen);
                    break;
            }
        }

        Walk(ev.Root, "", []);
        return lines;
    }
}
