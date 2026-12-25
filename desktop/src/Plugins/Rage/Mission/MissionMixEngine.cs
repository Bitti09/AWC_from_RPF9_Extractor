using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Awc.Plugin.Rage.Hashing;
using Awc.Plugin.Rage.Score;
using Awc.Core.Storage;

namespace Awc.Plugin.Rage.Mission;

public enum ScriptMusicAction
{
    Trigger,
    Prepare,
    Cancel,
}

public sealed record ScriptMusicCall(ScriptMusicAction Action, uint Hash, int Offset);

public sealed record MatchedMusicEvent(uint Hash, string EventName, string Subgroup);

public sealed class BranchPreset
{
    public string Label { get; set; } = string.Empty;
    public List<string> Items { get; set; } = [];
}

public sealed class MissionScriptEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Format { get; set; } = "unknown";
    public string FilePath { get; set; } = string.Empty;
    public int CallSites { get; set; }
    public int PrepareCount { get; set; }
    public int CancelCount { get; set; }
    public List<ScriptMusicCall> OrderedCalls { get; set; } = [];
    public List<uint> Hashes { get; set; } = [];
    public List<MatchedMusicEvent> MatchedEvents { get; set; } = [];
    public string ScoreSubgroup { get; set; } = string.Empty;
    public List<BranchPreset> Branches { get; set; } = [];
}

public sealed class MissionScanResult
{
    public int SchemaVersion { get; set; } = NextJson.CurrentSchemaVersion;
    public string ScriptsDir { get; set; } = string.Empty;
    public string NamesPath { get; set; } = string.Empty;
    public int MatchedCount { get; set; }
    public int SubgroupCount { get; set; }
    public List<MissionScriptEntry> Missions { get; set; } = [];
}

/// <summary>
/// Full port of <c>extractor/awc_mission.py</c>: SixNG, SparkIV, and OpenRAGE (.c/.cs) script scanning,
/// extra name file/folder import, JOAAT event dictionary builder, branch suggestion engine,
/// Markdown report exporter, and persistent cache.
/// </summary>
public static partial class MissionMixEngine
{
    public const string SilenceToken = "_SILENCE_";

    private static readonly string[] GenericSuffixes =
    [
        "", "START", "STOP", "FAIL", "FAILED", "END", "FINISH", "COMPLETE", "OUTRO", "INTRO",
        "FIGHT", "COMBAT", "ACTION", "SHOOTOUT", "GUNFIGHT", "AMBUSH", "ATTACK", "DEFEND",
        "ESCAPE", "ESCAPED", "FLEE", "CHASE", "PURSUIT", "RUN", "DRIVE", "DRIVING",
        "DRIVE_BACK", "DRIVE_HOME", "STEALTH", "SNEAK", "INFILTRATE", "APPROACH",
        "ARRIVE", "ARRIVAL", "ENTER", "EXIT", "LEAVE", "CAUGHT", "SPOTTED", "ALERT",
        "ALARM", "AGGRO", "WANTED", "COPS", "POLICE", "LOSE_COPS", "COPS_LOST",
        "GET_IN_CAR", "IN_CAR", "CAR", "BOAT", "HELI", "PLANE", "BIKE", "TRUCK", "VAN",
        "CHECKPOINT", "ROADBLOCK", "PASSED_CHECKPOINT", "EXPLODE", "EXPLOSION", "FIRE",
        "CRASH", "CUTSCENE", "CS", "ENDING", "ENDING_CS", "INTRO_CS", "OUTRO_CS",
        "TENSION", "SUSPENSE", "SEARCH", "WAIT", "HOLD", "IDLE", "CALM", "QUIET",
        "LOW", "MED", "HIGH", "INTENSE", "CLIMAX", "FINALE", "BOSS", "KILL", "DEAD",
        "RESCUE", "SAVE", "GRAB", "STEAL", "DELIVER", "DROP", "PICKUP", "MEET",
        "FOLLOW", "TAIL", "TRACK", "HACK", "CRACK", "SAFE", "VAULT", "LOOT", "JUMP",
        "START_RESTART", "FIGHT_RESTART", "ESCAPE_RESTART", "CHASE_RESTART",
        "STEALTH_RESTART", "ACTION_RESTART", "COMBAT_RESTART", "DRIVE_RESTART",
        "ENTER_RESTART", "LOSE_COPS_RESTART", "RESTART", "REPLAY",
        "1", "2", "3", "4", "A", "B", "C", "ALT",
        "PHASE_1", "PHASE_2", "PHASE_3", "STAGE_1", "STAGE_2", "STAGE_3",
        "WAVE_1", "WAVE_2", "WAVE_3", "PART_1", "PART_2", "PART_3",
    ];

    private static readonly string[] GenericGlobalEvents =
    [
        "GLOBAL_KILL_MUSIC", "MP_MC_START", "SILENCE", "STOP_MUSIC", "KILL_MUSIC",
        "DEFAULT_STOP", "MISSION_FAIL", "MISSION_PASS", "MISSION_STOP",
        "WANTED_START", "WANTED_STOP", "WANTED_EVADE", "WANTED_SEARCH",
        "CMN_STOP", "CMN_FAIL", "CMN_START", "AUDIO_STOP",
    ];

    [GeneratedRegex(@"^function\s+0x([0-9a-fA-F]+)", RegexOptions.Compiled | RegexOptions.Multiline)]
    private static partial Regex SixngFuncRegex();

    [GeneratedRegex(@"\bnative\s+0x4bfa2b0\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex SixngNativeRegex();

    [GeneratedRegex(@"\bcall(?:\.s)?\s+0x([0-9a-fA-F]+)", RegexOptions.Compiled)]
    private static partial Regex SixngCallRegex();

    [GeneratedRegex(@"\bconst\.u32\s+0x([0-9a-fA-F]+)", RegexOptions.Compiled)]
    private static partial Regex SixngConst32Regex();

    [GeneratedRegex(@"\b0x([0-9A-Fa-f]{6,8})\b", RegexOptions.Compiled)]
    private static partial Regex Hex32Regex();

    [GeneratedRegex(@"\b(_0x4B2BD70BFA29E6A0|_?TRIGGER_MUSIC_EVENT|_?PREPARE_MUSIC_EVENT|_?CANCEL_MUSIC_EVENT|native_(?:0x)?4bfa2b0)\s*\(((?:[^()]|\([^()]*\))*)\)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex CTriggerRegex();

    [GeneratedRegex(@"\b(func_[0-9a-fA-F]+)\s*\(\s*(0x[0-9a-fA-F]+|\d+)?\s*\)", RegexOptions.Compiled)]
    private static partial Regex CHelperCallRegex();

    [GeneratedRegex(@"case\s+(0x[0-9a-fA-F]+|\d+)\s*:", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex SwitchCaseRegex();

    [GeneratedRegex(@"(?:^|\n)[^\n]*\b(func_[0-9a-fA-F]+)\s*\([^)]*\)\s*\{", RegexOptions.Compiled)]
    private static partial Regex CFuncDefRegex();

    /// <summary>
    /// Feature #4 of the 4 name-import features: reads extra JOAAT event names from a single
    /// <c>.txt</c>/<c>.tsv</c>/<c>.csv</c> file OR recursively from a folder of name lists.
    /// </summary>
    public static Dictionary<uint, string> LoadNameFile(string path, IReadOnlySet<uint>? neededHashes = null)
    {
        var result = new Dictionary<uint, string>();
        if (string.IsNullOrWhiteSpace(path))
        {
            return result;
        }

        IEnumerable<string> files;
        if (Directory.Exists(path))
        {
            files = Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories)
                .Where(f =>
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    string fn = Path.GetFileName(f).ToLowerInvariant();
                    return ext is ".txt" or ".tsv" or ".csv"
                           && !fn.StartsWith("readme", StringComparison.Ordinal)
                           && !fn.StartsWith("license", StringComparison.Ordinal);
                });
        }
        else if (File.Exists(path))
        {
            files = [path];
        }
        else
        {
            return result;
        }

        static string CleanName(string raw)
        {
            string s = raw.Trim().Trim('"');
            while (s.EndsWith(" ?", StringComparison.Ordinal) || s.EndsWith(" ??", StringComparison.Ordinal))
            {
                s = s[..s.LastIndexOf(' ')].TrimEnd();
            }
            if (s.StartsWith('$')) s = s[1..].Trim();
            return s;
        }

        void TryAddCandidate(string rawName, uint? explicitHash)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return;
            foreach (string alias in rawName.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string clean = CleanName(alias);
                if (string.IsNullOrWhiteSpace(clean)) continue;
                uint h = explicitHash ?? Joaat.Hash(clean);
                if (neededHashes is null || neededHashes.Contains(h))
                {
                    result.TryAdd(h, clean);
                }
                string noExt = Path.GetFileNameWithoutExtension(clean);
                if (!string.IsNullOrEmpty(noExt) && !noExt.Equals(clean, StringComparison.Ordinal))
                {
                    uint h2 = Joaat.Hash(noExt);
                    if (neededHashes is null || neededHashes.Contains(h2))
                    {
                        result.TryAdd(h2, noExt);
                    }
                }
            }
        }

        foreach (string file in files)
        {
            try
            {
                int nameCol = -1;
                int hashCol = -1;
                char? headerDelim = null;
                bool checkedHeader = false;

                foreach (string rawLine in File.ReadLines(file))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // "@HASH Name" syntax
                    if (line.StartsWith('@'))
                    {
                        var sp = line[1..].Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
                        if (sp.Length == 2 && TryParseHexHash(sp[0], out uint ah))
                        {
                            TryAddCandidate(sp[1], ah);
                        }
                        continue;
                    }

                    if (!checkedHeader)
                    {
                        checkedHeader = true;
                        char candDelim = new[] { '\t', ';', ',' }.MaxBy(c => line.Count(ch => ch == c));
                        if (line.Contains(candDelim))
                        {
                            var cols = line.Split(candDelim).Select(c => c.Trim().Trim('"').ToLowerInvariant()).ToArray();
                            for (int ci = 0; ci < cols.Length; ci++)
                            {
                                if (cols[ci] is "name" or "text" or "title" or "event" or "string") nameCol = ci;
                                else if (cols[ci] is "hash" or "hash32" or "id" or "joaat") hashCol = ci;
                            }
                            if (nameCol >= 0 || hashCol >= 0)
                            {
                                headerDelim = candDelim;
                                continue;
                            }
                        }
                    }

                    if (headerDelim.HasValue)
                    {
                        var cols = line.Split(headerDelim.Value);
                        uint? explicitHash = hashCol >= 0 && hashCol < cols.Length && TryParseHexHash(cols[hashCol], out uint hh) ? hh : null;
                        string colName = nameCol >= 0 && nameCol < cols.Length ? cols[nameCol] : string.Empty;
                        if (!string.IsNullOrWhiteSpace(colName))
                        {
                            TryAddCandidate(colName, explicitHash);
                        }
                        continue;
                    }

                    var parts = line.Split(['\t', ',', ';', '='], StringSplitOptions.TrimEntries);
                    if (parts.Length >= 2)
                    {
                        if (TryParseHexHash(parts[0], out uint h0))
                        {
                            // For 3+ column headerless TSVs like "hash32 \t hash29 \t text", prefer last non-hash column
                            string picked = parts.Length >= 3 && TryParseHexHash(parts[1], out _) ? parts[2] : parts[1];
                            TryAddCandidate(picked, h0);
                            continue;
                        }
                        if (TryParseHexHash(parts[1], out uint h1))
                        {
                            TryAddCandidate(parts[0], h1);
                            continue;
                        }
                    }

                    TryAddCandidate(parts[0], null);
                }
            }
            catch
            {
                // Skip unreadable name files
            }
        }

        return result;
    }

    public static (Dictionary<uint, (string EventName, string Subgroup)> EventDict, Dictionary<string, List<ScorePiece>> BySubgroup)
        BuildEventDict(IEnumerable<ScorePiece> pieces, IReadOnlyDictionary<uint, string>? extraNames = null)
    {
        var pieceList = pieces.ToList();
        var subToPieces = new Dictionary<string, List<ScorePiece>>(StringComparer.OrdinalIgnoreCase);
        var prefixToSubs = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var allPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in pieceList)
        {
            string name = p.Name.Trim();
            string sub = string.IsNullOrWhiteSpace(p.Subgroup) ? p.Group : p.Subgroup.Trim();
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            if (!subToPieces.TryGetValue(sub, out var list))
            {
                list = [];
                subToPieces[sub] = list;
            }
            list.Add(p);

            var tokens = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
            for (int k = 1; k <= Math.Min(4, tokens.Length); k++)
            {
                string pref = string.Join('_', tokens.Take(k));
                if (pref.Length >= 3)
                {
                    allPrefixes.Add(pref);
                    if (!prefixToSubs.TryGetValue(pref, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        prefixToSubs[pref] = set;
                    }
                    set.Add(sub);
                }
            }
        }

        var hashToEvent = new Dictionary<uint, (string, string)>();
        foreach (var p in pieceList)
        {
            if (!string.IsNullOrWhiteSpace(p.Name))
            {
                string sub = string.IsNullOrWhiteSpace(p.Subgroup) ? p.Group : p.Subgroup.Trim();
                hashToEvent[Joaat.Hash(p.Name.Trim())] = (p.Name.Trim(), sub);
            }
        }

        foreach (string pref in allPrefixes)
        {
            var subs = prefixToSubs[pref].Where(s => !string.IsNullOrEmpty(s)).OrderBy(s => s).ToList();
            string subLabel = subs.Count == 1 ? subs[0] : (subs.Count > 1 ? string.Join(" / ", subs.Take(2)) : string.Empty);
            foreach (string suf in GenericSuffixes)
            {
                string cand = string.IsNullOrEmpty(suf) ? pref : $"{pref}_{suf}";
                hashToEvent.TryAdd(Joaat.Hash(cand), (cand, subLabel));
            }
        }

        if (extraNames is not null)
        {
            foreach (var (h, name) in extraNames)
            {
                if (!hashToEvent.ContainsKey(h))
                {
                    string sub = string.Empty;
                    var tokens = name.ToUpperInvariant().Split('_', StringSplitOptions.RemoveEmptyEntries);
                    for (int k = Math.Min(4, tokens.Length); k >= 1; k--)
                    {
                        string pref = string.Join('_', tokens.Take(k));
                        if (prefixToSubs.TryGetValue(pref, out var subs) && subs.Count > 0)
                        {
                            sub = subs.OrderBy(s => s).First();
                            break;
                        }
                    }
                    hashToEvent[h] = (name, sub);
                }
            }
        }

        foreach (string g in GenericGlobalEvents)
        {
            hashToEvent.TryAdd(Joaat.Hash(g), (g, "Global"));
        }

        return (hashToEvent, subToPieces);
    }

    public static string DetectFormat(string text, string suffix = "")
    {
        string head = text.Length > 8192 ? text[..8192] : text;
        if (SixngFuncRegex().IsMatch(head) || head.Contains("native 0x") || head.Contains("enter.w args=") || head.Contains("enter args="))
            return "sixng";
        if (suffix.Equals(".c", StringComparison.OrdinalIgnoreCase) || suffix.Equals(".cs", StringComparison.OrdinalIgnoreCase)
            || (head.Contains("goto L_") && head.Contains("func_")))
            return "openrage";
        if (text.Contains("_0x4B2BD70BFA29E6A0") || text.Contains("TRIGGER_MUSIC_EVENT") || head.Contains("func_"))
            return "spark";
        return "unknown";
    }

    public static (int CallSites, List<uint> OrderedHashes, List<ScriptMusicCall> Calls, int PrepareCount, int CancelCount) ParseScriptCalls(string text, string format)
    {
        var (callSites, hashes) = ParseScriptText(text, format);
        if (format == "sixng")
            return (callSites, hashes, [], 0, 0);

        var rawMatches = CTriggerRegex().Matches(text);
        if (rawMatches.Count == 0)
            return (callSites, hashes, [], 0, 0);

        var helperNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in rawMatches)
        {
            var mh = CHelperCallRegex().Match(m.Groups[2].Value);
            if (mh.Success) helperNames.Add(mh.Groups[1].Value);
        }

        // Parse func_NNN switch(arg) { case K: ... 0xHASH ... } maps.
        var switchMaps = new Dictionary<string, Dictionary<int, uint>>(StringComparer.Ordinal);
        if (helperNames.Count > 0)
        {
            foreach (Match fm in CFuncDefRegex().Matches(text))
            {
                string fn = fm.Groups[1].Value;
                if (!helperNames.Contains(fn)) continue;
                int start = fm.Index + fm.Length - 1;
                int depth = 0;
                int end = start;
                int limit = Math.Min(text.Length, start + 65536);
                for (int i = start; i < limit; i++)
                {
                    if (text[i] == '{') depth++;
                    else if (text[i] == '}')
                    {
                        depth--;
                        if (depth == 0) { end = i + 1; break; }
                    }
                }
                string body = text[start..end];
                var caseMatches = SwitchCaseRegex().Matches(body);
                if (caseMatches.Count == 0) continue;

                var map = new Dictionary<int, uint>();
                for (int ci = 0; ci < caseMatches.Count; ci++)
                {
                    var cm = caseMatches[ci];
                    int caseVal = ParseIntLiteral(cm.Groups[1].Value);
                    int segStart = cm.Index + cm.Length;
                    int segEnd = ci + 1 < caseMatches.Count ? caseMatches[ci + 1].Index : body.Length;
                    foreach (Match hx in Hex32Regex().Matches(body[segStart..segEnd]))
                    {
                        if (uint.TryParse(hx.Groups[1].Value, NumberStyles.HexNumber, null, out uint h) && h > 0xFFFF)
                        {
                            map[caseVal] = h;
                            break;
                        }
                    }
                }
                if (map.Count > 0) switchMaps[fn] = map;
            }
        }

        var calls = new List<ScriptMusicCall>();
        var triggerOrdered = new List<uint>();
        var seenTrigger = new HashSet<uint>();
        int prepareCount = 0;
        int cancelCount = 0;
        int triggerSites = 0;

        foreach (Match m in rawMatches)
        {
            string verb = m.Groups[1].Value;
            string arg = m.Groups[2].Value;
            var action = verb.Contains("CANCEL", StringComparison.OrdinalIgnoreCase)
                ? ScriptMusicAction.Cancel
                : verb.Contains("PREPARE", StringComparison.OrdinalIgnoreCase)
                    ? ScriptMusicAction.Prepare
                    : ScriptMusicAction.Trigger;

            if (action == ScriptMusicAction.Prepare) prepareCount++;
            else if (action == ScriptMusicAction.Cancel) cancelCount++;
            else triggerSites++;

            uint? resolved = null;
            var mh = CHelperCallRegex().Match(arg);
            if (mh.Success && mh.Groups[2].Success && !string.IsNullOrWhiteSpace(mh.Groups[2].Value))
            {
                string fn = mh.Groups[1].Value;
                int caseArg = ParseIntLiteral(mh.Groups[2].Value);
                if (switchMaps.TryGetValue(fn, out var map) && map.TryGetValue(caseArg, out uint ch))
                    resolved = ch;
            }
            else
            {
                foreach (Match hx in Hex32Regex().Matches(arg))
                {
                    if (uint.TryParse(hx.Groups[1].Value, NumberStyles.HexNumber, null, out uint h) && h > 0xFFFF)
                    {
                        resolved = h;
                        break;
                    }
                }
            }

            if (resolved is { } hash)
            {
                calls.Add(new ScriptMusicCall(action, hash, m.Index));
                if (action == ScriptMusicAction.Trigger && seenTrigger.Add(hash))
                    triggerOrdered.Add(hash);
            }
        }

        // Put resolved TRIGGER hashes first (in actual call order), then any remaining hashes from helpers/prepares.
        var merged = new List<uint>(triggerOrdered);
        var seen = new HashSet<uint>(triggerOrdered);
        foreach (uint h in hashes)
        {
            if (seen.Add(h)) merged.Add(h);
        }

        return (Math.Max(callSites, triggerSites), merged, calls, prepareCount, cancelCount);
    }

    private static int ParseIntLiteral(string s)
    {
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(s[2..], NumberStyles.HexNumber, null, out int hv) ? hv : -1;
        return int.TryParse(s, NumberStyles.Integer, null, out int dv) ? dv : -1;
    }

    public static (int CallSites, List<uint> Hashes) ParseScriptText(string text, string format)
    {
        var seen = new HashSet<uint>();
        var ordered = new List<uint>();
        var directHashes = new List<uint>();
        var helperHashes = new List<uint>();
        int callSites = 0;

        if (format == "sixng")
        {
            var funcs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            List<string>? curLines = null;
            foreach (string rawLine in text.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                var fm = SixngFuncRegex().Match(line);
                if (fm.Success)
                {
                    string curFn = fm.Groups[1].Value.ToLowerInvariant();
                    curLines = [];
                    funcs[curFn] = curLines;
                }
                else if (curLines is not null)
                {
                    curLines.Add(line);
                }
            }

            var helperFns = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var flines in funcs.Values)
            {
                for (int idx = 0; idx < flines.Count; idx++)
                {
                    if (!SixngNativeRegex().IsMatch(flines[idx])) continue;
                    callSites++;
                    for (int back = 1; back <= Math.Min(9, idx); back++)
                    {
                        string prev = flines[idx - back];
                        var mc = SixngCallRegex().Match(prev);
                        if (mc.Success)
                        {
                            helperFns.Add(mc.Groups[1].Value.ToLowerInvariant());
                            break;
                        }
                        var m32 = SixngConst32Regex().Match(prev);
                        if (m32.Success && uint.TryParse(m32.Groups[1].Value, NumberStyles.HexNumber, null, out uint val) && val > 0xFFFF)
                        {
                            directHashes.Add(val);
                            break;
                        }
                    }
                }
            }

            foreach (string hfn in helperFns)
            {
                if (!funcs.TryGetValue(hfn, out var hlines)) continue;
                foreach (string line in hlines)
                {
                    var m32 = SixngConst32Regex().Match(line);
                    if (m32.Success && uint.TryParse(m32.Groups[1].Value, NumberStyles.HexNumber, null, out uint val) && val > 0xFFFF)
                    {
                        helperHashes.Add(val);
                    }
                }
            }
        }
        else
        {
            var helperFns = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in CTriggerRegex().Matches(text))
            {
                string verb = m.Groups[1].Value;
                if (verb.Contains("CANCEL", StringComparison.OrdinalIgnoreCase)) continue;
                callSites++;
                string arg = m.Groups[2].Value;
                var mh = CHelperCallRegex().Match(arg);
                if (mh.Success)
                {
                    helperFns.Add(mh.Groups[1].Value);
                }
                else
                {
                    foreach (Match hx in Hex32Regex().Matches(arg))
                    {
                        if (uint.TryParse(hx.Groups[1].Value, NumberStyles.HexNumber, null, out uint h) && h > 0xFFFF)
                        {
                            directHashes.Add(h);
                        }
                    }
                }
            }

            if (helperFns.Count > 0)
            {
                foreach (Match fm in CFuncDefRegex().Matches(text))
                {
                    if (!helperFns.Contains(fm.Groups[1].Value)) continue;
                    int start = fm.Index + fm.Length - 1;
                    int depth = 0;
                    int end = start;
                    int limit = Math.Min(text.Length, start + 65536);
                    for (int i = start; i < limit; i++)
                    {
                        if (text[i] == '{') depth++;
                        else if (text[i] == '}')
                        {
                            depth--;
                            if (depth == 0) { end = i + 1; break; }
                        }
                    }
                    string body = text[start..end];
                    foreach (Match hx in Hex32Regex().Matches(body))
                    {
                        if (uint.TryParse(hx.Groups[1].Value, NumberStyles.HexNumber, null, out uint h) && h > 0xFFFF)
                        {
                            helperHashes.Add(h);
                        }
                    }
                }
            }
        }

        foreach (uint h in helperHashes.Concat(directHashes))
        {
            if (seen.Add(h)) ordered.Add(h);
        }

        return (callSites, ordered);
    }

    /// <summary>
    /// Builds suggested branch playlists from a mission subgroup's score pieces (with optional script trigger order hints).
    /// Classifies roles: opening, main, post_main, caught, transition, alt, ending.
    /// </summary>
    /// <summary>
    /// Exact 1:1 port of <c>extractor/awc_mission.py::suggest_branches</c>:
    /// groups pieces by first-seen BPM (leaving transitions to the player's <c>BranchTransitionMode</c>),
    /// orders within each BPM group by role, matched event trigger rank, and tie-breakers,
    /// and generates Main/Stealth, Full Sequence, Caught/Alert, and Alt branches.
    /// </summary>
    public static List<BranchPreset> SuggestBranches(
        IReadOnlyList<ScorePiece> subPieces,
        IReadOnlyList<MatchedMusicEvent>? matchedEvents = null)
    {
        if (subPieces.Count == 0)
        {
            return [];
        }

        static string ClassifyRole(string name)
        {
            string u = name.ToUpperInvariant();
            if (u.Contains("ENDING") || u.Contains("OUTRO") || u.Contains("COMPLETE") || u.Contains("WIN")) return "ending";
            if (u.Contains("CAUGHT") || u.Contains("SPOTTED") || u.Contains("ALERT") || u.Contains("ALARM")
                || u.Contains("WANTED") || u.Contains("CHASE") || u.Contains("COPS_LOST") || u.Contains("LOSE_COPS")) return "caught";
            if (u.Contains("EXPLODE") || u.Contains("EXPLOSION") || u.Contains("STINGER")) return "transition";
            if (u.Contains("ALT") || u.Contains("RESTART") || u.Contains("REPLAY")) return "alt";
            if (u.Contains("INTRO") || u.Contains("START") || u.Contains("SURPRISED") || u.Contains("APPROACH")) return "opening";
            if (u.Contains("PASSED_") || u.Contains("PASS_")) return "post_main";
            return "main";
        }

        var evOrder = new List<(int Idx, string UpperName)>();
        if (matchedEvents is not null)
        {
            for (int i = 0; i < matchedEvents.Count; i++)
            {
                evOrder.Add((i, matchedEvents[i].EventName.ToUpperInvariant()));
            }
        }

        int EventRank(string pieceName)
        {
            if (evOrder.Count == 0) return 999;
            string u = pieceName.ToUpperInvariant();
            foreach (var (idx, ev) in evOrder)
            {
                if (ev == u) return idx;
            }

            var pToks = u.Split('_', StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t.Length >= 3 && t is not ("TS" or "OS" or "MA" or "LOOP" or "SONG"))
                .ToHashSet(StringComparer.Ordinal);
            int best = 999;
            foreach (var (idx, ev) in evOrder)
            {
                var eToks = ev.Split('_', StringSplitOptions.RemoveEmptyEntries)
                    .Where(t => t.Length >= 3 && t is not ("START" or "STOP" or "FAIL" or "RESTART"));
                if (eToks.Any(t => pToks.Contains(t)))
                {
                    best = Math.Min(best, idx);
                    continue;
                }
                if (u.Contains("SONG") && ev.Contains("ESCAPE")) best = Math.Min(best, idx);
                else if (u.Contains("HIDING") && ev.Contains("CAR")) best = Math.Min(best, idx);
                else if (u.Contains("CHECKPOINT") && ev.Contains("CHECKPOINT")) best = Math.Min(best, idx);
            }
            return best;
        }

        static int RoleOrder(string role) => role switch
        {
            "opening" => 0,
            "main" => 1,
            "post_main" => 2,
            "transition" => 3,
            "alt" => 4,
            "caught" => 5,
            "ending" => 6,
            _ => 7,
        };

        var bpmGroups = new List<double>();
        var bpmMap = new Dictionary<double, List<ScorePiece>>();
        foreach (var p in subPieces)
        {
            double bpm = Math.Round(p.Bpm, 1);
            if (!bpmMap.TryGetValue(bpm, out var grp))
            {
                grp = [];
                bpmMap[bpm] = grp;
                bpmGroups.Add(bpm);
            }
            grp.Add(p);
        }

        List<ScorePiece> SortGroup(List<ScorePiece> grp) => grp
            .OrderBy(p => RoleOrder(ClassifyRole(p.Name)))
            .ThenBy(p => EventRank(p.Name))
            .ThenBy(p =>
            {
                string u = p.Name.ToUpperInvariant();
                return u.Contains("SONG") ? 0 : (u.Contains("HIDING") || u.Contains("CAR") ? 1 : 2);
            })
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .ToList();

        static bool SeqEqual(List<string> a, List<string> b) => a.SequenceEqual(b, StringComparer.Ordinal);

        // Full chronological sequence across all pieces (transitions handled by BranchTransitionMode).
        var fullSeq = new List<string>();
        for (int gi = 0; gi < bpmGroups.Count; gi++)
        {
            fullSeq.AddRange(SortGroup(bpmMap[bpmGroups[gi]]).Select(p => p.Name));
        }

        var branches = new List<BranchPreset>
        {
            new() { Label = "All Pieces (Full Sequence)", Items = fullSeq },
        };

        bool hasCaught = subPieces.Any(p => ClassifyRole(p.Name) == "caught");
        bool hasMain = subPieces.Any(p => ClassifyRole(p.Name) is "main" or "opening");
        bool hasAlt = subPieces.Any(p => ClassifyRole(p.Name) == "alt");

        if (hasCaught && hasMain)
        {
            var mainSeq = new List<string>();
            var caughtSeq = new List<string>();
            foreach (double bpm in bpmGroups)
            {
                var grp = SortGroup(bpmMap[bpm]);
                var mItems = grp.Where(p => ClassifyRole(p.Name) is not ("caught" or "alt")).Select(p => p.Name).ToList();
                var cItems = grp.Where(p => ClassifyRole(p.Name) is "opening" or "transition" or "caught" or "ending").Select(p => p.Name).ToList();
                if (mItems.Count > 0)
                {
                    mainSeq.AddRange(mItems);
                }
                if (cItems.Count > 0)
                {
                    caughtSeq.AddRange(cItems);
                }
            }

            if (mainSeq.Count > 0 && !SeqEqual(mainSeq, fullSeq))
            {
                branches.Insert(0, new BranchPreset { Label = "Branch 1 — Main / Stealth Path", Items = mainSeq });
            }

            if (caughtSeq.Count >= 4 && !SeqEqual(caughtSeq, mainSeq) && !SeqEqual(caughtSeq, fullSeq))
            {
                branches.Add(new BranchPreset { Label = "Branch 2 — Caught / Alert Path", Items = caughtSeq });
            }
            else
            {
                var mergedCaught = new List<string>();
                foreach (double bpm in bpmGroups)
                {
                    var grp = SortGroup(bpmMap[bpm]);
                    var mcItems = grp.Where(p => ClassifyRole(p.Name) != "alt").Select(p => p.Name).ToList();
                    if (mcItems.Count > 0)
                    {
                        mergedCaught.AddRange(mcItems);
                    }
                }
                if (mergedCaught.Count > 0 && !SeqEqual(mergedCaught, mainSeq) && !SeqEqual(mergedCaught, fullSeq))
                {
                    branches.Add(new BranchPreset { Label = "Branch 2 — Main + Caught / Alert Cues", Items = mergedCaught });
                }
            }
        }

        if (hasAlt && branches.Count >= 1)
        {
            var altSeq = new List<string>();
            foreach (double bpm in bpmGroups)
            {
                var grp = SortGroup(bpmMap[bpm]);
                var aItems = grp.Where(p => ClassifyRole(p.Name) != "caught").Select(p => p.Name).ToList();
                if (aItems.Count > 0)
                {
                    altSeq.AddRange(aItems);
                }
            }
            if (altSeq.Count > 0 && branches.All(b => !SeqEqual(b.Items, altSeq)))
            {
                branches.Add(new BranchPreset { Label = "Branch Alt — With Alt / Restart Cues", Items = altSeq });
            }
        }

        return branches;
    }

    public static List<BranchPreset> BranchesForSubgroup(
        string subgroup,
        IReadOnlyList<ScorePiece> subPieces,
        MissionScanResult? cachedScan = null)
    {
        if (subPieces.Count == 0) return [];
        IReadOnlyList<MatchedMusicEvent>? matched = null;
        if (cachedScan is not null)
        {
            var linked = cachedScan.Missions
                .Where(m => m.ScoreSubgroup.Equals(subgroup, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m => m.MatchedEvents.Count)
                .FirstOrDefault();
            if (linked is not null)
            {
                if (linked.Branches.Count > 0) return linked.Branches;
                matched = linked.MatchedEvents;
            }
        }
        return SuggestBranches(subPieces, matched);
    }

    public static MissionScanResult ScanScriptFolder(
        string scriptsDir,
        IReadOnlyList<ScorePiece> scorePieces,
        string? namesPath = null,
        Action<double, string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        onProgress?.Invoke(0.02, string.IsNullOrWhiteSpace(namesPath) ? "Building score event dictionary…" : $"Loading extra names: {Path.GetFileName(namesPath)}…");
        var extraNames = string.IsNullOrWhiteSpace(namesPath) ? null : LoadNameFile(namesPath);
        var (eventDict, bySubgroup) = BuildEventDict(scorePieces, extraNames);

        onProgress?.Invoke(0.05, "Listing script files…");
        // Optional SixNG index.jsonl metadata
        var indexMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string idxPath = Path.Combine(scriptsDir, "index.jsonl");
        if (File.Exists(idxPath))
        {
            try
            {
                foreach (string line in File.ReadLines(idxPath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    using var jd = System.Text.Json.JsonDocument.Parse(line);
                    if (jd.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        string sid = idEl.GetString() ?? "";
                        string sname = jd.RootElement.TryGetProperty("name", out var nEl) && nEl.ValueKind == System.Text.Json.JsonValueKind.String ? (nEl.GetString() ?? "") : "";
                        if (!string.IsNullOrEmpty(sid)) indexMeta[sid] = sname;
                    }
                }
            }
            catch { /* ignore malformed index.jsonl */ }
        }

        var files = Directory.EnumerateFiles(scriptsDir, "*.*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".txt" or ".c" or ".cs" or ".sc" or ".asm" or ".ysc" or ".zscript"
                        && !Path.GetFileName(f).Equals("_summary.txt", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var result = new MissionScanResult
        {
            ScriptsDir = scriptsDir,
            NamesPath = namesPath ?? string.Empty,
        };

        onProgress?.Invoke(0.08, $"Found {files.Count:N0} script file(s); scanning…");
        for (int i = 0; i < files.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string file = files[i];
            if (i == 0 || (i + 1) % 10 == 0 || i == files.Count - 1)
            {
                onProgress?.Invoke(0.08 + 0.92 * ((i + 1) / (double)Math.Max(1, files.Count)),
                    $"Scanning {i + 1:N0}/{files.Count:N0}: {Path.GetFileName(file)}");
            }

            string text;
            try { text = File.ReadAllText(file); } catch { continue; }

            string fmt = DetectFormat(text, Path.GetExtension(file));
            if (fmt == "unknown") continue;
            var (callSites, hashes, calls, prepareCount, cancelCount) = ParseScriptCalls(text, fmt);
            if (callSites == 0 && hashes.Count == 0)
            {
                continue;
            }

            var matched = new List<MatchedMusicEvent>();
            var subVotes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (uint h in hashes)
            {
                if (eventDict.TryGetValue(h, out var ev))
                {
                    matched.Add(new MatchedMusicEvent(h, ev.EventName, ev.Subgroup));
                    if (!string.IsNullOrEmpty(ev.Subgroup) && ev.Subgroup != "Global")
                    {
                        foreach (string singleSub in ev.Subgroup.Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            subVotes[singleSub] = subVotes.GetValueOrDefault(singleSub) + 1;
                        }
                    }
                }
            }

            string topSub = subVotes.Count > 0 ? subVotes.OrderByDescending(kv => kv.Value).First().Key : string.Empty;
            var subPieces = !string.IsNullOrEmpty(topSub) && bySubgroup.TryGetValue(topSub, out var sp) ? sp : [];

            string fileId = Path.GetFileNameWithoutExtension(file);
            string resolvedName = indexMeta.TryGetValue(fileId, out string? idxName) && !string.IsNullOrWhiteSpace(idxName)
                ? idxName
                : (extraNames is not null && TryParseHexHash(fileId, out uint fileHash) && extraNames.TryGetValue(fileHash, out string? extName)
                    ? extName
                    : fileId);

            result.Missions.Add(new MissionScriptEntry
            {
                Id = fileId,
                Name = resolvedName,
                Format = fmt,
                FilePath = file,
                CallSites = callSites,
                PrepareCount = prepareCount,
                CancelCount = cancelCount,
                OrderedCalls = calls,
                Hashes = hashes,
                MatchedEvents = matched,
                ScoreSubgroup = topSub,
                Branches = SuggestBranches(subPieces, matched),
            });
        }

        result.Missions.Sort((a, b) =>
        {
            int c = b.MatchedEvents.Count.CompareTo(a.MatchedEvents.Count);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        result.MatchedCount = result.Missions.Count(m => m.MatchedEvents.Count > 0);
        result.SubgroupCount = result.Missions.Count(m => !string.IsNullOrEmpty(m.ScoreSubgroup));
        onProgress?.Invoke(1.0, "Done");
        return result;
    }

    public static void ExportMarkdown(MissionScanResult scanResult, string outputPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Mission Mixes Script Report");
        sb.AppendLine();
        sb.AppendLine($"- **Scripts folder:** `{scanResult.ScriptsDir}`");
        sb.AppendLine($"- **Total scripts with music calls:** `{scanResult.Missions.Count}`");
        sb.AppendLine($"- **Matched scripts:** `{scanResult.MatchedCount}`");
        sb.AppendLine($"- **Linked to Score subgroup:** `{scanResult.SubgroupCount}`");
        sb.AppendLine();

        var withMatches = scanResult.Missions.Where(m => m.MatchedEvents.Count > 0).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var withoutMatches = scanResult.Missions.Where(m => m.MatchedEvents.Count == 0).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();

        sb.AppendLine("## Matched Scripts");
        sb.AppendLine();
        sb.AppendLine("| Script | Format | Subgroup | Matched / Total | Events | Unmatched Hashes |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var m in withMatches)
        {
            var matchedHashes = m.MatchedEvents.Select(e => e.Hash).ToHashSet();
            string evStr = string.Join(", ", m.MatchedEvents.Select(e => $"`{e.EventName}`"));
            string unmStr = string.Join(", ", m.Hashes.Where(h => !matchedHashes.Contains(h)).Select(h => $"`0x{h:X8}`"));
            sb.AppendLine($"| `{m.Name}` | `{m.Format}` | {m.ScoreSubgroup} | {m.MatchedEvents.Count}/{m.Hashes.Count} | {evStr} | {unmStr} |");
        }
        sb.AppendLine();

        if (withoutMatches.Count > 0)
        {
            sb.AppendLine("## Unmatched Scripts Calling `TRIGGER_MUSIC_EVENT`");
            sb.AppendLine();
            sb.AppendLine("| Script | Format | Call Sites | Hashes |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var m in withoutMatches)
            {
                string hStr = string.Join(", ", m.Hashes.Select(h => $"`0x{h:X8}`"));
                sb.AppendLine($"| `{m.Name}` | `{m.Format}` | {m.CallSites} | {hStr} |");
            }
            sb.AppendLine();
        }

        File.WriteAllText(outputPath, sb.ToString(), Encoding.UTF8);
    }

    public static MissionScanResult? LoadCache(AppPaths? paths = null)
    {
        paths ??= AppPaths.Default;
        if (!File.Exists(paths.MissionsCacheFile))
        {
            return null;
        }

        try
        {
            string json = File.ReadAllText(paths.MissionsCacheFile);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("schemaVersion", out _))
            {
                return System.Text.Json.JsonSerializer.Deserialize<MissionScanResult>(json, NextJson.Options);
            }

            // Parse legacy Python missions.json (v=1, snake_case)
            var res = new MissionScanResult
            {
                ScriptsDir = root.TryGetProperty("scripts_dir", out var sdir) && sdir.ValueKind == System.Text.Json.JsonValueKind.String
                    ? (sdir.GetString() ?? string.Empty)
                    : (root.TryGetProperty("folder", out var fld) && fld.ValueKind == System.Text.Json.JsonValueKind.String ? (fld.GetString() ?? string.Empty) : string.Empty),
                NamesPath = root.TryGetProperty("names_path", out var np) && np.ValueKind == System.Text.Json.JsonValueKind.String ? (np.GetString() ?? string.Empty) : string.Empty,
                MatchedCount = root.TryGetProperty("matched_count", out var mc) && mc.ValueKind == System.Text.Json.JsonValueKind.Number ? mc.GetInt32() : 0,
                SubgroupCount = root.TryGetProperty("subgroup_count", out var sc) && sc.ValueKind == System.Text.Json.JsonValueKind.Number ? sc.GetInt32() : 0,
            };

            if (root.TryGetProperty("missions", out var msEl) && msEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var m in msEl.EnumerateArray())
                {
                    if (m.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                    var entry = new MissionScriptEntry
                    {
                        Id = m.TryGetProperty("id", out var idEl) && idEl.ValueKind == System.Text.Json.JsonValueKind.String ? (idEl.GetString() ?? "") : "",
                        Name = m.TryGetProperty("name", out var nEl) && nEl.ValueKind == System.Text.Json.JsonValueKind.String ? (nEl.GetString() ?? "") : "",
                        Format = m.TryGetProperty("format", out var fEl) && fEl.ValueKind == System.Text.Json.JsonValueKind.String ? (fEl.GetString() ?? "unknown") : "unknown",
                        FilePath = m.TryGetProperty("file", out var fpEl) && fpEl.ValueKind == System.Text.Json.JsonValueKind.String ? (fpEl.GetString() ?? "") : "",
                        CallSites = m.TryGetProperty("call_sites", out var csEl) && csEl.ValueKind == System.Text.Json.JsonValueKind.Number ? csEl.GetInt32() : 0,
                        ScoreSubgroup = m.TryGetProperty("score_sub", out var subEl) && subEl.ValueKind == System.Text.Json.JsonValueKind.String ? (subEl.GetString() ?? "") : "",
                    };

                    if (m.TryGetProperty("hashes", out var hArr) && hArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var h in hArr.EnumerateArray())
                        {
                            if (h.ValueKind == System.Text.Json.JsonValueKind.Number) entry.Hashes.Add((uint)h.GetInt64());
                        }
                    }

                    if (m.TryGetProperty("matched_events", out var evArr) && evArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var ev in evArr.EnumerateArray())
                        {
                            if (ev.ValueKind == System.Text.Json.JsonValueKind.Array && ev.GetArrayLength() >= 3)
                            {
                                uint eh = ev[0].ValueKind == System.Text.Json.JsonValueKind.Number ? (uint)ev[0].GetInt64() : 0;
                                string en = ev[1].ValueKind == System.Text.Json.JsonValueKind.String ? (ev[1].GetString() ?? "") : "";
                                string es = ev[2].ValueKind == System.Text.Json.JsonValueKind.String ? (ev[2].GetString() ?? "") : "";
                                entry.MatchedEvents.Add(new MatchedMusicEvent(eh, en, es));
                            }
                        }
                    }

                    if (m.TryGetProperty("branches", out var brArr) && brArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var b in brArr.EnumerateArray())
                        {
                            if (b.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                            var bp = new BranchPreset
                            {
                                Label = b.TryGetProperty("label", out var lbl) && lbl.ValueKind == System.Text.Json.JsonValueKind.String ? (lbl.GetString() ?? "") : "",
                            };
                            if (b.TryGetProperty("items", out var itms) && itms.ValueKind == System.Text.Json.JsonValueKind.Array)
                            {
                                foreach (var it in itms.EnumerateArray())
                                {
                                    if (it.ValueKind == System.Text.Json.JsonValueKind.String) bp.Items.Add(it.GetString() ?? "");
                                }
                            }
                            entry.Branches.Add(bp);
                        }
                    }

                    res.Missions.Add(entry);
                }
            }

            return res;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[MissionMixEngine.LoadCache] Failed: {ex}");
            return null;
        }
    }

    public static void SaveCache(MissionScanResult result, AppPaths? paths = null)
    {
        paths ??= AppPaths.Default;
        NextJson.Save(paths.MissionsCacheFile, result);
    }

    private static bool TryParseHexHash(string s, out uint value)
    {
        value = 0;
        string cleaned = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s;
        return cleaned.Length is >= 5 and <= 8 && uint.TryParse(cleaned, NumberStyles.HexNumber, null, out value);
    }
}
