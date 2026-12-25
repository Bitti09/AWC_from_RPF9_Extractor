using System.Text.Json;
using Awc.Core.Games;
using Awc.Core.Storage;

namespace Awc.Radio.Engine.Radio;

/// <summary>
/// Loads <c>radio-index.json</c> from either the new versioned .NET schema OR the legacy Python
/// <c>radio_index.json</c> schema, preserving every metadata field (rules table/history/sequence/mix/pools,
/// 0xBD cue-ins, DJ intro/outro windows &amp; speech clips, music beds, headroom, and mix chapters).
/// </summary>
public static class RadioIndexLoader
{
    public static RadioIndexDocument Load(AppPaths? paths = null)
    {
        paths ??= AppPaths.Default;
        if (!File.Exists(paths.RadioIndexCacheFile))
        {
            return new RadioIndexDocument();
        }

        try
        {
            string json = File.ReadAllText(paths.RadioIndexCacheFile);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("schemaVersion", out _))
            {
                return JsonSerializer.Deserialize<RadioIndexDocument>(json, NextJson.Options) ?? new RadioIndexDocument();
            }

            return ParseLegacyPythonIndex(root, paths);
        }
        catch
        {
            return new RadioIndexDocument();
        }
    }

    public static RadioIndexDocument ParseLegacyPythonIndex(JsonElement root, AppPaths paths)
    {
        var result = new RadioIndexDocument();

        var itemMeta = new Dictionary<long, (long Length, Dictionary<int, short> Headrooms)>();
        if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in itemsEl.EnumerateObject())
            {
                if (!long.TryParse(prop.Name, out long baseOff) || prop.Value.ValueKind != JsonValueKind.Object) continue;
                long itemLen = GetLong(prop.Value, "length");
                var hrs = new Dictionary<int, short>();
                if (prop.Value.TryGetProperty("streams", out var stsEl) && stsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in stsEl.EnumerateArray())
                    {
                        if (s.ValueKind != JsonValueKind.Object) continue;
                        int idx = (int)GetLong(s, "i");
                        short hr = (short)GetLong(s, "hr");
                        if (hr != 0) hrs[idx] = hr;
                    }
                }
                itemMeta[baseOff] = (itemLen, hrs);
            }
        }

        if (root.TryGetProperty("news", out var newsEl) && newsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var n in newsEl.EnumerateArray())
            {
                result.News.Add(ParseLegacyTrack(n, string.Empty, RadioCategory.TalkAndNews, itemMeta));
            }
        }

        if (root.TryGetProperty("stations", out var stationsEl) && stationsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in stationsEl.EnumerateObject())
            {
                string stName = prop.Name;
                var stEl = prop.Value;
                var st = new RadioStationDefinition
                {
                    Name = stName,
                    HasNews = stEl.TryGetProperty("news", out var hn) && hn.ValueKind == JsonValueKind.True,
                    LogoPath = ResolveIconPath(paths.IconsDir, stName),
                };

                ReadTrackArray(stEl, "songs", stName, RadioCategory.Songs, st.Songs, itemMeta);
                ReadTrackArray(stEl, "jingles", stName, RadioCategory.Jingles, st.Jingles, itemMeta);
                ReadTrackArray(stEl, "talk", stName, RadioCategory.DjTalk, st.Talk, itemMeta);
                ReadTrackArray(stEl, "ads", stName, RadioCategory.Adverts, st.Adverts, itemMeta);
                ReadTrackArray(stEl, "beds", stName, RadioCategory.MusicBeds, st.MusicBeds, itemMeta);
                ReadClipArray(stEl, "toads", st.DjToAds, itemMeta);
                ReadClipArray(stEl, "tonews", st.DjToNews, itemMeta);

                if (stEl.TryGetProperty("rules", out var rulesEl) && rulesEl.ValueKind == JsonValueKind.Object)
                {
                    st.Rules = ParseLegacyRules(rulesEl);
                }

                result.Stations.Add(st);
            }
        }

        if (root.TryGetProperty("podcasts", out var podsEl) && podsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in podsEl.EnumerateObject())
            {
                var pod = new PodcastDefinition
                {
                    Name = prop.Name,
                    CoverPath = ResolveIconPath(paths.IconsDir, prop.Name),
                };
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ep in prop.Value.EnumerateArray())
                    {
                        pod.Episodes.Add(ParseLegacyTrack(ep, prop.Name, RadioCategory.TalkAndNews, itemMeta));
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    // Python radio_index.json stores podcast episodes under "songs" (or "episodes")
                    if (prop.Value.TryGetProperty("songs", out var songsEl) && songsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ep in songsEl.EnumerateArray())
                        {
                            pod.Episodes.Add(ParseLegacyTrack(ep, prop.Name, RadioCategory.TalkAndNews, itemMeta));
                        }
                    }
                    else if (prop.Value.TryGetProperty("episodes", out var epsEl) && epsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ep in epsEl.EnumerateArray())
                        {
                            pod.Episodes.Add(ParseLegacyTrack(ep, prop.Name, RadioCategory.TalkAndNews, itemMeta));
                        }
                    }
                }
                result.Podcasts.Add(pod);
            }
        }

        if (root.TryGetProperty("album", out var albumEl) && albumEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var tr in albumEl.EnumerateArray())
            {
                result.Album.Add(ParseLegacyTrack(tr, "Soundtrack Album", RadioCategory.Songs, itemMeta));
            }
        }

        if (root.TryGetProperty("jukeboxes", out var jukesEl) && jukesEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in jukesEl.EnumerateObject())
            {
                var list = new List<RadioTrackEntry>();
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tr in prop.Value.EnumerateArray())
                    {
                        list.Add(ParseLegacyTrack(tr, prop.Name, RadioCategory.Songs, itemMeta));
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object && prop.Value.TryGetProperty("songs", out var jsEl) && jsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tr in jsEl.EnumerateArray())
                    {
                        list.Add(ParseLegacyTrack(tr, prop.Name, RadioCategory.Songs, itemMeta));
                    }
                }
                if (list.Count > 0) result.Jukeboxes[prop.Name] = list;
            }
        }

        return result;
    }

    private static void ReadTrackArray(
        JsonElement parent,
        string prop,
        string station,
        RadioCategory cat,
        List<RadioTrackEntry> dest,
        Dictionary<long, (long Length, Dictionary<int, short> Headrooms)> itemMeta)
    {
        if (!parent.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var el in arr.EnumerateArray())
        {
            dest.Add(ParseLegacyTrack(el, station, cat, itemMeta));
        }
    }

    private static void ReadClipArray(
        JsonElement parent,
        string prop,
        List<DjSpeechClip> dest,
        Dictionary<long, (long Length, Dictionary<int, short> Headrooms)> itemMeta)
    {
        if (!parent.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() >= 3)
            {
                long bank = el[0].GetInt64();
                int idx = el[1].GetInt32();
                double sec = el[2].GetDouble();
                short hr = el.GetArrayLength() >= 4 ? (short)el[3].GetInt32() : (short)0;
                if (hr == 0 && itemMeta.TryGetValue(bank, out var meta) && meta.Headrooms.TryGetValue(idx, out short mhr))
                {
                    hr = mhr;
                }
                long itemLen = itemMeta.TryGetValue(bank, out var pm) ? pm.Length : 0;
                dest.Add(new DjSpeechClip(bank, idx, sec, hr, itemLen));
            }
        }
    }

    private static RadioTrackEntry ParseLegacyTrack(
        JsonElement el,
        string station,
        RadioCategory cat,
        Dictionary<long, (long Length, Dictionary<int, short> Headrooms)> itemMeta)
    {
        long baseOff = GetLong(el, "base");
        int sIdx = (int)GetLong(el, "idx");
        long len = GetLong(el, "len");
        short hr = (short)GetLong(el, "hr");
        if (itemMeta.TryGetValue(baseOff, out var meta))
        {
            if (len <= 0) len = meta.Length;
            if (hr == 0 && meta.Headrooms.TryGetValue(sIdx, out short mhr)) hr = mhr;
        }

        string title = GetStr(el, "title");
        if (string.IsNullOrWhiteSpace(title)) title = GetStr(el, "name");

        var tr = new RadioTrackEntry
        {
            BaseOffset = baseOff,
            Length = len,
            StreamIndex = sIdx,
            StreamId = (uint)GetLong(el, "sid"),
            DurationSeconds = GetDouble(el, "sec"),
            Headroom = hr,
            Title = title,
            Artist = GetStr(el, "artist"),
            // Python podcast episodes carry "name" (the episode name) next to "title"; both go into the pack.
            EpisodeName = GetStr(el, "name"),
            Station = station,
            Category = cat,
            CueInSeconds = GetDouble(el, "cue"),
            NeedsMusicBed = el.TryGetProperty("bed", out var b) && b.ValueKind == JsonValueKind.True,
            IsDjSet = el.TryGetProperty("set", out var s) && s.ValueKind == JsonValueKind.True,
            IsShow = el.TryGetProperty("parts", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0,
        };

        if (el.TryGetProperty("m", out var mEl) && mEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var ch in mEl.EnumerateArray())
            {
                if (ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() >= 3)
                {
                    tr.Chapters.Add(new MixChapter(ch[0].GetDouble(), ch[1].GetString() ?? "", ch[2].GetString() ?? ""));
                }
            }
        }

        if (el.TryGetProperty("dj", out var djEl) && djEl.ValueKind == JsonValueKind.Object)
        {
            if (djEl.TryGetProperty("i", out var iEl)) tr.DjIntroWindow = ParseDjWindow(iEl, itemMeta);
            if (djEl.TryGetProperty("o", out var oEl)) tr.DjOutroWindow = ParseDjWindow(oEl, itemMeta);
        }

        // Python "parts": [[base, idx], …] — a talk show / DJ set joined end to end.
        if (el.TryGetProperty("parts", out var partsEl) && partsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var partEl in partsEl.EnumerateArray())
            {
                if (partEl.ValueKind != JsonValueKind.Array || partEl.GetArrayLength() < 2) continue;
                long pb = partEl[0].GetInt64();
                int pi = partEl[1].GetInt32();
                long plen = itemMeta.TryGetValue(pb, out var pm) ? pm.Length : 0;
                tr.Parts.Add(new RadioPartRef(pb, pi, plen));
            }
        }

        // Python "cut": (start, end) seconds cut out of a long mix.
        if (el.TryGetProperty("cut", out var cutEl) && cutEl.ValueKind == JsonValueKind.Array && cutEl.GetArrayLength() >= 2)
        {
            tr.Cut.Add(cutEl[0].GetDouble());
            tr.Cut.Add(cutEl[1].GetDouble());
        }

        // Python "stems": stream indexes mixed together (multi-layer recording).
        if (el.TryGetProperty("stems", out var stemsEl) && stemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var stemEl in stemsEl.EnumerateArray())
            {
                if (stemEl.ValueKind == JsonValueKind.Number) tr.Stems.Add(stemEl.GetInt32());
            }
        }

        return tr;
    }

    private static DjWindowLines? ParseDjWindow(JsonElement el, Dictionary<long, (long Length, Dictionary<int, short> Headrooms)> itemMeta)
    {
        if (el.ValueKind != JsonValueKind.Array || el.GetArrayLength() < 3) return null;
        var win = new DjWindowLines
        {
            StartSeconds = el[0].GetDouble(),
            EndSeconds = el[1].GetDouble(),
        };
        if (el[2].ValueKind == JsonValueKind.Array)
        {
            foreach (var c in el[2].EnumerateArray())
            {
                if (c.ValueKind == JsonValueKind.Array && c.GetArrayLength() >= 3)
                {
                    long bank = c[0].GetInt64();
                    int idx = c[1].GetInt32();
                    short hr = 0;
                    if (itemMeta.TryGetValue(bank, out var meta) && meta.Headrooms.TryGetValue(idx, out short mhr))
                    {
                        hr = mhr;
                    }
                    long itemLen = itemMeta.TryGetValue(bank, out var pm) ? pm.Length : 0;
                    win.Lines.Add(new DjSpeechClip(bank, idx, c[2].GetDouble(), hr, itemLen));
                }
            }
        }
        return win;
    }

    private static StationProgrammeRules ParseLegacyRules(JsonElement el)
    {
        var rules = new StationProgrammeRules
        {
            IsTalkRadio = el.TryGetProperty("talkradio", out var tr) && tr.ValueKind == JsonValueKind.True,
        };

        if (el.TryGetProperty("history", out var hEl) && hEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in hEl.EnumerateObject())
            {
                if (prop.Value.TryGetInt32(out int v)) rules.History[prop.Name] = v;
            }
        }

        if (el.TryGetProperty("sequence", out var sEl) && sEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String) rules.Sequence.Add(item.GetString()!);
            }
        }

        if (el.TryGetProperty("ads", out var aEl) && aEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in aEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String) rules.AdvertKeys.Add(item.GetString()!);
            }
        }
        if (el.TryGetProperty("pools", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in pEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    rules.Pools[prop.Name] = prop.Value.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString()!)
                        .ToList();
                }
            }
        }

        if (el.TryGetProperty("table", out var tEl) && tEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in tEl.EnumerateObject())
            {
                var rows = new List<RuleRow>();
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rowEl in prop.Value.EnumerateArray())
                    {
                        if (rowEl.ValueKind != JsonValueKind.Array || rowEl.GetArrayLength() < 2) continue;
                        var row = new RuleRow { FollowerCategory = rowEl[0].GetString() ?? string.Empty };
                        if (rowEl[1].ValueKind == JsonValueKind.Array)
                        {
                            foreach (var fEl in rowEl[1].EnumerateArray())
                            {
                                row.Factors.Add(ParseFactor(fEl));
                            }
                        }
                        rows.Add(row);
                    }
                }
                rules.Table[prop.Name] = rows;
            }
        }

        if (el.TryGetProperty("mix", out var mixEl) && mixEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var beforeProp in mixEl.EnumerateObject())
            {
                var byAfter = new Dictionary<string, List<TransitionRule>>(StringComparer.OrdinalIgnoreCase);
                if (beforeProp.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var afterProp in beforeProp.Value.EnumerateObject())
                    {
                        var list = new List<TransitionRule>();
                        if (afterProp.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var arr in afterProp.Value.EnumerateArray())
                            {
                                if (arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() >= 7)
                                {
                                    list.Add(new TransitionRule(
                                        arr[0].GetInt32(), arr[1].GetInt32(), arr[2].GetInt32(), arr[3].GetInt32(),
                                        arr[4].GetInt32(), arr[5].GetInt32(), arr[6].GetInt32()));
                                }
                            }
                        }
                        byAfter[afterProp.Name] = list;
                    }
                }
                rules.Transitions[beforeProp.Name] = byAfter;
            }
        }

        return rules;
    }

    private static RuleFactor ParseFactor(JsonElement fEl)
    {
        if (fEl.ValueKind == JsonValueKind.Number)
        {
            return new RuleFactor { Kind = "const", ConstantValue = fEl.GetDouble() };
        }

        if (fEl.ValueKind == JsonValueKind.Array && fEl.GetArrayLength() >= 3)
        {
            var curve = new RuleCurve();
            var cEl = fEl[2];
            if (cEl.ValueKind == JsonValueKind.Array && cEl.GetArrayLength() > 0)
            {
                if (cEl[0].ValueKind == JsonValueKind.Array)
                {
                    curve.Points = cEl.EnumerateArray()
                        .Where(pt => pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2)
                        .Select(pt => new[] { pt[0].GetDouble(), pt[1].GetDouble() })
                        .ToList();
                }
                else
                {
                    curve.Table = cEl.EnumerateArray().Select(v => v.GetDouble()).ToList();
                }
            }
            return new RuleFactor
            {
                Kind = fEl[0].GetString() ?? "const",
                Category = fEl[1].GetString() ?? string.Empty,
                Curve = curve,
            };
        }

        return new RuleFactor();
    }

    private static string ResolveIconPath(string iconsDir, string name)
    {
        if (string.IsNullOrWhiteSpace(iconsDir) || string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        string slug = new string(name.ToLowerInvariant()
            .Where(char.IsLetterOrDigit)
            .ToArray());
        if (string.IsNullOrEmpty(slug))
        {
            return string.Empty;
        }

        string candidate = Path.Combine(iconsDir, slug + ".png");
        return File.Exists(candidate) ? candidate : string.Empty;
    }

    private static string GetStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty) : string.Empty;

    private static long GetLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l) ? l : 0;

    private static double GetDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) ? d : 0.0;
}
