"""The score of the game: its interactive music, put together from the audio config and the sound banks.

The game does not store its score as finished songs. The music file of the config describes it:

    project (type 95)   one per mission or area -> the list of its section names
    name list (103)     count x (name, number)
    section (104)       tempo, its number (= its name), its instrument layers (stems) and what follows it
    follow action (109) after so many beats: go on with that section (or, for a clip, with that clip)
    clip (107)          one stem of a section: a sound, looping or played once
    stem (105)          the name of the instrument layer ("DRUMS", "BASS", ...)

Each sound ends in a stereo Opus stream of a "sound bank" (ADAT with flags 0xFF21/0xFF61), found by a pass over the
archive. A *piece* here is a section the game starts by an event, together with the sections that follow it by
themselves (until the music would loop or the next event is needed). The group "places" holds the music of shops, lobbies, lifts
and other places that are no radio station: finished recordings, taken over as they are. The group "menu" holds the music
of the main menu and the loading screens, finished recordings too. render() mixes the stems of a piece into one Ogg
Opus file: loops fill their section, a stem that plays once rings out until a later section gives its layer something
new (or stops it); silence at the end is cut off. That is a reconstruction: in the game, layers also come and go with what the player does. The names
are the developers' working names. Nothing is decrypted.

Needs FFmpeg for render().
"""
import array
import collections
import functools
import hashlib
import json
import math
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import threading
import wave
from concurrent.futures import ThreadPoolExecutor

import awc_core as core
import awc_gamedata as gamedata
from awc_names import STREAM_ID_MASK

VERSION = 13                                 # of the cached catalog (shared with the .NET tool)
RATE = 48000
FRAME = 4                                    # bytes of a decoded stereo frame (16 bit)
BANK_FLAGS = (0xFF21, 0xFF61)
UNIT = 0x800
BITRATE = "192k"
COMPRESSION_LEVEL = "10"                     # libopus maximum complexity (10 = best psychoacoustic quality)
EXPORT_FORMATS = {
    "opus": ("opus", ["-c:a", "libopus", "-b:a", BITRATE, "-compression_level", COMPRESSION_LEVEL, "-ar", str(RATE)], "ogg"),
    "flac": ("flac", ["-c:a", "flac", "-ar", str(RATE)], "flac"),
    "wav":  ("wav",  ["-c:a", "pcm_s16le", "-ar", str(RATE)], "wav"),
    "mp3":  ("mp3",  ["-c:a", "libmp3lame", "-b:a", "320k", "-ar", str(RATE)], "mp3"),
}


def _fmt_spec(fmt, bitrate=BITRATE):
    """Return (ext, codec_args, container_fmt) for an export format id ('opus', 'flac', 'wav', 'mp3')."""
    ext, args, container = EXPORT_FORMATS.get(fmt or "opus", EXPORT_FORMATS["opus"])
    if ext == "opus" and bitrate != BITRATE:
        args = ["-c:a", "libopus", "-b:a", bitrate, "-compression_level", COMPRESSION_LEVEL, "-ar", str(RATE)]
    return ext, list(args), container
QUIET = 64                                   # samples up to this (-54 dB) count as silence at the end of a piece
TAIL = 1.5                                   # seconds kept after the last sound
NO_WINDOW = 0x08000000 if os.name == "nt" else 0
NONE = 0xFFFFFFFF
T_PROJECT, T_NAMES, T_SECTION, T_STEM, T_CLIP, T_FOLLOW, T_FADE = 95, 103, 104, 105, 107, 109, 68
S_WRAPPER = 6
GROUPS = ("openworld", "mission", "compound", "activity", "places", "menu")
ACTIVITY = ((re.compile(r"^(?:MEDITATION|MED)_"), "Meditation", 1), (re.compile(r"^DANCINGMINIGAME_"), "Dancing Minigame", 1),
            (re.compile(r"^DRN_RACE_"), "Drone Race", 2), (re.compile(r"^DRUG_"), "Drugs", 1), (re.compile(r"^PUZZLE_"), "Puzzle", 1),
            (re.compile(r"^SECRELM_"), "Secrelm", 1))
COMPOUND = re.compile(r"^((?:[A-Z0-9]+_)?(?:[A-Z0-9]*COMPOU0?ND[A-Z0-9]*|CMPND[A-Z0-9]*|[A-Z0-9]+COM))(?:_|$)")
SMALL_WORDS = {"a", "an", "the", "at", "to", "in", "on", "of", "up", "go", "no", "is", "it", "my", "and", "for", "off", "out",
               "end", "car", "bus", "van", "run", "get", "all", "low", "hit", "new", "see", "you", "can", "day", "dog", "bar",
               "cop", "gun", "air", "sea", "ride", "raid", "boat", "talk", "map", "one", "two"}


class ScoreError(Exception):
    pass


def _u32(d, o):
    return struct.unpack_from("<I", d, o)[0]


def _f32(d, o):
    return struct.unpack_from("<f", d, o)[0]


def _cancelled(cancel):
    if cancel and cancel():
        raise InterruptedError()


# ------------------------------------------------------------------------------------------------ config
class _Config:
    """The music file and the sound file of the audio config."""

    def __init__(self, path):
        metas = []
        for data in gamedata.config_files(path):
            try:
                metas.append(gamedata.MetaFile(data))
            except (ValueError, struct.error):
                pass
        best, music = 0, None
        for m in metas:
            n = 0
            for h in m.index:
                d = m.get(h)
                if len(d) >= 20 and d[0] == T_PROJECT:
                    target = m.follow(_u32(d, 16))
                    n += bool(target) and target[0] == T_NAMES
            if n > best:
                best, music = n, m
        if music is None:
            raise ScoreError("no interactive music in the config of this file")
        self.music = music
        clips = [music.get(h) for h in music.index]
        wanted = {music.hash_at(_u32(d, 5)) for d in clips if d and d[0] == T_CLIP and len(d) >= 29}
        self.sounds = max((m for m in metas if m is not music), key=lambda m: sum(h in m.index for h in wanted))
        self._waves = {}

    def obj(self, ref, kind):
        """The music object a reference points at, if it is of that type."""
        d = self.music.follow(ref) if ref != NONE else None
        return d if d and d[0] == kind else None

    def _children(self, d):
        refs = self.sounds.refs
        if d[0] == S_WRAPPER:                                    # <child> <ffffffff> <reference> at the end
            for back in (12, 8, 16, 20):
                if len(d) >= back + 2:
                    v = _u32(d, len(d) - back)
                    if v < len(refs) and refs[v] in self.sounds.index:
                        return [refs[v]]
            return []
        for count in range(255, 0, -1):                          # <count> <count x reference> at the end
            p = len(d) - 1 - 4 * count
            if p < 1 or d[p] != count:
                continue
            found = [_u32(d, p + 1 + 4 * i) for i in range(count)]
            if all(v < len(refs) for v in found):
                kids = [refs[v] for v in found]
                if sum(k in self.sounds.index for k in kids) >= max(1, count * 3 // 4):
                    return [k for k in dict.fromkeys(kids) if k in self.sounds.index]
        return []

    def waves(self, name_hash):
        """[(bank hash, stream hash)] the sound plays."""
        got = self._waves.get(name_hash)
        if got is not None:
            return got
        out, todo, seen = [], collections.deque([name_hash]), set()
        while todo:
            h = todo.popleft()
            d = self.sounds.get(h)
            if h in seen or not d:
                continue
            seen.add(h)
            if d[0] == gamedata.SOUND_SIMPLE:
                for count in range(8, -1, -1):                   # ends with: bank, stream, 2 bytes, count, references
                    p = len(d) - 1 - 4 * count
                    if p >= 10 and d[p] == count and all(_u32(d, p + 1 + 4 * i) < len(self.sounds.refs) for i in range(count)):
                        out.append((_u32(d, p - 10), _u32(d, p - 6)))
                        break
            else:
                todo.extend(self._children(d))
        self._waves[name_hash] = out
        return out


def _clip_chain(cfg, ref):
    """What a stem plays in a section: [(from beat, wave, loop, until beat or None)]. A clip can hand over to the next one."""
    m, out, at, seen = cfg.music, [], 0.0, set()
    name, d = m.hash_at(ref), cfg.obj(ref, T_CLIP)
    while d and len(d) >= 29 and name not in seen and len(out) < 8:
        seen.add(name)
        waves = cfg.waves(m.hash_at(_u32(d, 5)))
        until, following, target = None, None, None
        f = cfg.obj(_u32(d, 21), T_FOLLOW)
        if f and len(f) >= 28 and _u32(f, 12) >= 1 and 0 < _f32(f, 8) <= 100000 and _u32(f, 16) != name:
            until, target = at + _f32(f, 8), _u32(f, 16)          # then the next clip, or silence
            following = m.get(target)
        if len(waves) == 1:
            out.append((at, waves[0], bool(d[1] & 4), until))
        if not following or following[0] != T_CLIP:
            break
        at, name, d = until, target, following
    return out


def parse_sections(cfg):
    """{object hash: section} of every named section; a section is a dict with name, project, bpm, follow, clips."""
    m = cfg.music
    names = {}                                                   # project hash -> {number: name}
    for h in m.index:
        d = m.get(h)
        if len(d) >= 20 and d[0] == T_PROJECT:
            lst = cfg.obj(_u32(d, 16), T_NAMES)
            if lst:
                count = min(struct.unpack_from("<H", lst, 6)[0], (len(lst) - 8) // 68)
                names[h] = {_u32(lst, 72 + 68 * k): lst[8 + 68 * k:72 + 68 * k].split(b"\0")[0].decode("latin-1")
                            for k in range(count)}
    # The stems' bus levels (SparkIV's MusicStem): parent ref at +72, own volume in dB (f32) at +76.
    stem_nodes = {}
    for h in m.index:
        d = m.get(h)
        if len(d) >= 80 and d[0] == T_STEM:
            db = _f32(d, 76)
            if not math.isfinite(db) or abs(db) > 24.0:
                db = 0.0
            stem_nodes[h] = (db, m.hash_at(_u32(d, 72)))

    def stem_db(h):
        total, cur, seen = 0.0, h, set()
        while cur is not None and cur in stem_nodes and cur not in seen:
            seen.add(cur)
            db, cur = stem_nodes[cur]
            total += db
        return max(-24.0, min(12.0, total))

    out = {}
    for h in m.index:
        d = m.get(h)
        if len(d) < 44 or d[0] != T_SECTION:
            continue
        bpm, number, project, count = _f32(d, 12), _u32(d, 24), m.hash_at(_u32(d, 32)), _u32(d, 36)
        name = names.get(project, {}).get(number)
        if not name or not 20.0 <= bpm <= 400.0 or 40 + 12 * count > len(d):
            continue
        beats_per_bar = _u32(d, 16)
        beats_per_bar = beats_per_bar if 1 <= beats_per_bar <= 16 else 4
        clips, listed = [], []
        for k in range(count):
            stem_ref = _u32(d, 40 + 12 * k)
            stem = cfg.obj(stem_ref, T_STEM)
            if not stem:
                continue
            layer = stem[5:69].split(b"\0")[0].decode("latin-1")
            listed.append(layer)                                 # listed without a clip: the layer stops here
            gain = stem_db(stem_ref)
            fade = cfg.obj(_u32(d, 44 + 12 * k), T_FADE)
            fade_out = _u32(fade, 40) if fade and len(fade) >= 52 and _u32(fade, 40) < 60000 else 0
            fade_in = _u32(fade, 48) if fade and len(fade) >= 52 and _u32(fade, 48) < 60000 else 0
            for begin, wave, loop, until in _clip_chain(cfg, _u32(d, 48 + 12 * k)):
                clips.append({"stem": layer, "wave": wave, "loop": loop, "from": begin, "until": until,
                              "fade_in": fade_in, "fade_out": fade_out, "gain": gain})
        follow = None
        f = cfg.obj(_u32(d, 20), T_FOLLOW)
        if f and len(f) >= 28 and _u32(f, 12) >= 1 and 0 < _f32(f, 8) <= 100000:
            follow = (_f32(f, 8), _u32(f, 16))                   # beats, the section that comes next
        out[h] = {"name": name, "project": project, "bpm": bpm, "bb": beats_per_bar, "follow": follow,
                  "clips": clips, "listed": listed}
    return out


# ------------------------------------------------------------------------------------------------ banks
def _bank(head, flags, n, end):
    """[(stream ID, {chunk tag: (offset, size)})] of a sound bank header, or None."""
    base = 16 + (4 if flags & 0x40 else 0)
    table = base + 2 * n + 4 * (n + 1) + 4 * n
    if table > end or end > len(head) or (end - table) % 8:
        return None
    starts = struct.unpack_from("<%dH" % n, head, base)
    ids = struct.unpack_from("<%dI" % n, head, base + 2 * n + 4 * (n + 1))
    total = (end - table) // 8
    out = []
    for k in range(n):
        chunks = {}
        for i in range(starts[k], min(starts[k + 1] if k + 1 < n else total, total)):
            v = struct.unpack_from("<Q", head, table + 8 * i)[0]
            chunks[v >> 56] = (v & 0xFFFFFFF, (v >> 28) & 0xFFFFFFF)
        out.append((ids[k], chunks))
    return out


def find_banks(path, wanted, progress=None, cancel=None):
    """Search the archive for sound banks holding streams of `wanted` (masked stream IDs).

    -> [(position, [(stream ID, data position, data size, frames, channels)])], only the wanted Opus streams."""
    size = os.path.getsize(path)
    out, pos, last = [], 0, -1
    with open(path, "rb") as f, open(path, "rb") as g:
        while pos < size:
            _cancelled(cancel)
            f.seek(pos)
            buf = f.read(core.SCAN_CHUNK)
            if not buf:
                break
            i = buf.find(b"ADAT")
            while i >= 0:
                at = pos + i
                if at > last:
                    last = at
                    if i + 16 <= len(buf):
                        head = buf[i:i + 16]
                    else:
                        g.seek(at)
                        head = g.read(16)
                    if len(head) == 16:
                        version, flags, n, end = struct.unpack_from("<HHII", head, 4)
                        if version == 1 and flags in BANK_FLAGS and 1 <= n <= 20000 and 32 <= end <= 4 << 20:
                            if i + end <= len(buf):
                                head = buf[i:i + end]
                            else:
                                g.seek(at + 16)
                                head = head + g.read(end - 16)
                            streams = []
                            for stream_idx, (sid, chunks) in enumerate(_bank(head, flags, n, end) or ()):
                                fmt, data = chunks.get(0x76), chunks.get(0x55)
                                if sid & STREAM_ID_MASK not in wanted or not fmt or not data or fmt[1] < 30 \
                                        or at + data[0] + data[1] > size:
                                    continue
                                g.seek(at + fmt[0])
                                form = g.read(30)
                                samples, rate, headroom, codec, channels = (
                                    _u32(form, 0), struct.unpack_from("<H", form, 8)[0],
                                    struct.unpack_from("<h", form, 10)[0], form[28], form[29])
                                if codec == 0x0B and rate == RATE and channels in (1, 2):
                                    frames = samples // channels
                                    loop_raw = struct.unpack_from("<i", form, 4)[0]
                                    loop = loop_raw // channels if 0 <= loop_raw < samples and frames > 0 else -1
                                    streams.append((sid, at + data[0], data[1], frames, channels, stream_idx, at, headroom, loop))
                            if streams:
                                out.append((at, streams))
                i = buf.find(b"ADAT", i + 1)
            pos += max(1, len(buf) - 3)
            if progress:
                progress(min(1.0, pos / float(size)))
    return out


def locate(waves, banks):
    """{(bank hash, stream hash): (data position, size, frames, channels, sid, stream_idx, bank_at, headroom)}: which container
    each bank hash means is told by the streams it holds (several banks can hold a stream of the same ID)."""
    holders = collections.defaultdict(list)
    for at, streams in banks:
        for sid, data, size, frames, channels, stream_idx, bank_at, headroom in streams:
            holders[sid & STREAM_ID_MASK].append((at, (data, size, frames, channels, sid, stream_idx, bank_at, headroom)))
    votes = collections.defaultdict(collections.Counter)
    for bank, stream in waves:
        for at, _src in holders.get(stream & STREAM_ID_MASK, ()):
            votes[bank][at] += 1
    out = {}
    for bank, stream in waves:
        found = holders.get(stream & STREAM_ID_MASK)
        if found:
            out[(bank, stream)] = max(found, key=lambda x: (votes[bank][x[0]], -x[0]))[1]
    return out


# ------------------------------------------------------------------------------------------------ pieces
def _word(token):
    low = token.lower()
    if low in SMALL_WORDS:
        return token.capitalize()
    if len(token) <= 3 or any(c.isdigit() for c in token):
        return token.upper()
    return token.capitalize()


def pretty(tokens):
    return " ".join(_word(t) for t in tokens if t)


def classify(name, open_world):
    """(group, sub group, title) of a section name; open_world: its project is one of the open world."""
    tokens = [t for t in name.split("_") if t]
    found = None
    if open_world:
        if tokens[0] != "OWM":                                   # KILLINGSPREE..., HITSTOP: shared by the open world
            return "openworld", "Events", pretty(tokens)
        tokens = ["OM" if t == "0M" else t for t in tokens]      # one name has a zero for the O
        group, n = "openworld", 2 if len(tokens) <= 3 or tokens[1] == "AA" else 3
    else:
        activity = next((a for a in ACTIVITY if a[0].match(name)), None)
        m = COMPOUND.match(name)
        if activity:
            group, found, n = "activity", activity[1], activity[2]
        elif m:
            group, n = "compound", len([t for t in m.group(1).split("_") if t])
        else:
            group = "mission"                # short codes need two words ("ROB_BANK"), a long first word is a mission itself
            n = 1 if len(tokens[0]) >= 6 else min(2, max(1, len(tokens) - 1))
    rest = tokens[n:]
    if len(rest) > 1 and rest[-1] == "A":                        # the first of the variants A, B, C ...
        rest = rest[:-1]
    if rest == ["A"]:
        rest = []
    first = 1 if group == "openworld" and n > 1 else 0           # "OWM" says nothing inside the open world
    return group, found or pretty(tokens[first:n]), pretty(rest) or "Theme"


def _adopt(sections, open_world, found):
    """Names that stand for themselves ("ALERT", "ESCAPE2") join the largest group of their project."""
    keys = collections.defaultdict(collections.Counter)          # project -> {mission sub group: names}
    for s in sections.values():
        if s["project"] not in open_world:
            group, sub, _t = classify(s["name"].replace("FA_", "", 1), False)
            if group == "mission":
                keys[s["project"]][sub] += 1
    project = {s["name"]: s["project"] for s in sections.values()}
    for _rank, piece in found.values():
        counts = keys.get(project[piece["name"]])
        if piece["group"] == "mission" and counts and counts[piece["sub"]] < 4:
            home, n = counts.most_common(1)[0]
            if n >= 4:
                piece["sub"], piece["title"] = home, pretty(piece["name"].split("_"))


def _section_data(sec, places):
    """The section with its audio as a part of a piece, or None if none of it is there.

    A clip entry is [data position, data size, frames, channels, loop, layer, from second, until second (0: open),
    fade in, fade out, stream id, stream number, bank position, bank hash, headroom, stem gain, loop start]."""
    beat = 60.0 / sec["bpm"]
    bar = beat * max(1, sec.get("bb", 4))
    clips = []
    for c in sec["clips"]:
        src = places.get(c["wave"])
        if src:
            clips.append([src[0], src[1], src[2], src[3], int(c["loop"]), c["stem"], round(c["from"] * beat, 4),
                          round(c["until"] * beat, 4) if c["until"] else 0,
                          c.get("fade_in", 0), c.get("fade_out", 0),
                          src[4], src[5], src[6], c["wave"][0], src[7],
                          round(10 ** (c.get("gain", 0.0) / 20.0), 5), src[8]])
    if sec["follow"]:
        seconds = sec["follow"][0] * beat
        clips = [c for c in clips if c[6] < seconds]
    elif clips:
        natural = max(min(c[6] + c[2] / float(RATE), c[7] or 1e9) for c in clips)
        ends_in_loop = any(c[4] and c[6] < natural for c in clips)
        seconds = math.ceil(natural / bar - 1e-9) * bar if ends_in_loop and 0 < bar <= 8.0 else natural
    if not clips:
        return None
    return {"sec": round(seconds, 4), "clips": clips, "listed": sorted(set(sec["listed"]))}


def timeline(parts):
    """([(start second, length in seconds, clip entry)], length of the piece) of the parts one after the other.

    The piece ends with its last clip: a section that only waits for the next event adds nothing."""
    starts = [0.0]
    for part in parts:
        starts.append(starts[-1] + part["sec"])
    out = []
    for i, part in enumerate(parts):
        for c in part["clips"]:
            begin = starts[i] + c[6]
            if c[4]:                                             # a loop fills its time in the section
                length = starts[i] + min(c[7] or part["sec"], part["sec"]) - begin
            else:                                                # played once: until its end, or a later section plays a new clip on this layer
                length = c[2] / float(RATE)
                if c[7]:
                    length = min(length, c[7] - c[6])
                later = next((starts[j] + nc[6] for j in range(i + 1, len(parts))
                              for nc in parts[j]["clips"] if nc[5] == c[5]), None)
                if later is not None:
                    length = min(length, later - begin)
            if length > 0.001 and c[2]:
                out.append((begin, length, c))
    # Coalesce contiguous identical looping clips on the same stem across section boundaries
    # so polymetric loops run seamlessly without resetting to sample 0.
    merged, last_loop = [], {}
    for begin, length, c in out:
        if c[4]:
            key = (c[5], c[0])
            idx = last_loop.get(key)
            if idx is not None:
                pb, pl, pc = merged[idx]
                if abs((pb + pl) - begin) < 0.01:
                    merged[idx] = (pb, (begin + length) - pb, pc)
                    continue
            last_loop[key] = len(merged)
        merged.append((begin, length, c))
    return merged, max([0.0] + [b + n for b, n, _c in merged])


def _order(piece):
    return GROUPS.index(piece["group"]), piece["sub"].lower(), piece["title"].lower(), piece["name"]


def build_pieces(sections, places):
    """The pieces of the score, sorted by group, sub group and title."""
    mostly = collections.defaultdict(collections.Counter)
    for s in sections.values():
        mostly[s["project"]][s["name"].replace("FA_", "", 1).startswith("OWM_")] += 1
    open_world = {p for p, c in mostly.items() if c[True] > c[False] // 2}
    data = {h: _section_data(s, places) for h, s in sections.items()}
    found = {}
    for h, s in sections.items():
        if s["name"].startswith("FA_"):                          # "follow action": only ever comes after another one
            continue
        chain, cur, seen = [], h, set()
        while cur in sections and cur not in seen and data[cur]:
            if chain and not sections[cur]["name"].startswith("FA_"):
                break
            seen.add(cur)
            chain.append(cur)
            cur = sections[cur]["follow"][1] if sections[cur]["follow"] else None
        if not chain:
            continue
        parts = [data[c] for c in chain]
        key = [[p["sec"], sorted((c[0], c[4], c[6], c[7]) for c in p["clips"]), p["listed"]] for p in parts]
        sig = hashlib.sha1(json.dumps(key).encode()).hexdigest()[:20]
        rank = (bool(re.search(r"_(RST|RT|SKIP|RESTART)", s["name"])), len(s["name"]), s["name"])
        if sig in found and found[sig][0] <= rank:
            continue
        total = timeline(parts)[1]
        group, sub, title = classify(s["name"], s["project"] in open_world)
        found[sig] = (rank, {"id": sig, "name": s["name"], "group": group, "sub": sub, "title": title,
                             "bpm": round(s["bpm"], 2), "sec": round(total, 2), "parts": parts})
    _adopt(sections, open_world, found)
    pieces = sorted((v[1] for v in found.values()), key=_order)
    seen = collections.Counter()
    for p in pieces:                                             # the same title twice: number them
        k = (p["group"], p["sub"], p["title"])
        seen[k] += 1
        if seen[k] > 1:
            p["title"] = "%s (%d)" % (p["title"], seen[k])
    return pieces


# ------------------------------------------------------------------------------------------------ places
def place_pieces(places, items):
    """The recordings of the places (gamedata.parse_places) among the scanned banks, as pieces. Songs (recordings with
    a track number) are left out: they are music of the radio, not of a place."""
    by_id = {}
    for it in items:
        if it.get("tid") is None and not it.get("cues"):
            for s in it["streams"]:
                by_id.setdefault(s["id"] & STREAM_ID_MASK, (it, s))
    found, taken = [], set()
    for _object, name, waves in places:                          # a recording belongs to the first place that has it
        own = []
        for wave in waves:
            hit = by_id.get(wave[1] & STREAM_ID_MASK)
            if hit and (hit[0]["base"], hit[1]["i"]) not in taken:
                taken.add((hit[0]["base"], hit[1]["i"]))
                own.append(hit)
        if own:
            found.append((name, sorted(own, key=lambda x: (x[0]["base"], x[1]["i"]))))
    unnamed = sorted((v for v in found if not v[0]), key=lambda v: v[1][0][0]["base"])
    labels = {id(v[1]): "Place %02d" % n for n, v in enumerate(unnamed, 1)}
    from awc_names import NameStore  # noqa: PLC0415
    store = NameStore()
    pieces = []
    for name, own in found:
        sub = name or next((store.get(s["id"]).get("station") for _it, s in own if store.get(s["id"]) and store.get(s["id"]).get("station")), "") or labels[id(own)]
        for n, (it, s) in enumerate(own, 1):
            rec = store.get(s["id"]) or {}
            title = rec.get("title") or ("Track %02d" % n)
            key = hashlib.sha1(("place %d %d %d" % (it["base"], s["i"], s["id"])).encode()).hexdigest()[:20]
            pieces.append({"id": key, "name": "%08X" % s["id"], "group": "places", "sub": sub, "title": title,
                           "bpm": 0, "sec": s["sec"], "parts": [],
                           "copy": [{k: v for k, v in it.items() if k != "path"}, s["i"]]})
    return sorted(pieces, key=_order)


def menu_pieces(items):
    """The music of the menu and the loading screens (gamedata.MENU_MUSIC) among the scanned banks, as pieces."""
    by_id = {}
    for it in items:
        for s in it["streams"]:
            by_id.setdefault(s["id"] & STREAM_ID_MASK, (it, s))
    pieces = []
    for where, title, artist, ids in gamedata.MENU_MUSIC:
        found = [by_id.get(i & STREAM_ID_MASK) for i in ids]
        if not all(found) or len({it["base"] for it, _s in found}) != 1:
            continue
        it, s = found[0]
        key = hashlib.sha1(("menu %d %s" % (it["base"], title)).encode()).hexdigest()[:20]
        layers = [s["i"] for _it, s in found]
        pieces.append({"id": key, "name": "%08X" % s["id"], "group": "menu", "sub": where,
                       "title": "%s \u2013 %s" % (artist, title), "bpm": 0, "sec": s["sec"], "parts": [],
                       "copy": [{k: v for k, v in it.items() if k != "path"},
                                layers if len(layers) > 1 else layers[0]]})
    return sorted(pieces, key=_order)


def piece_streams(piece):
    """Return unique stream metadata dicts for a piece: [{'num', 'id', 'stem', 'ch', 'sec', 'bank'}]."""
    out = []
    if piece.get("copy"):
        item, index = piece["copy"]
        layers = index if isinstance(index, list) else [index]
        by_i = {s["i"]: s for s in item.get("streams", [])}
        bank_name = item.get("name") or ("0x%X" % item["base"] if "base" in item else "")
        for idx, layer_i in enumerate(layers, 1):
            s = by_i.get(layer_i, {})
            sid = s.get("id")
            out.append({
                "num": layer_i,
                "id": "%08X" % sid if sid is not None else piece.get("name", ""),
                "stem": ("Layer %d" % idx) if len(layers) > 1 else "Track",
                "ch": s.get("ch", 2),
                "sec": s.get("sec", piece.get("sec", 0.0)),
                "bank": bank_name,
                "copy_item": item,
                "copy_layer": layer_i,
            })
        return out
    seen = {}
    for part in piece.get("parts", []):
        for c in part.get("clips", []):
            pos = c[0]
            if pos in seen:
                continue
            sid = c[10] if len(c) >= 13 else None
            snum = c[11] if len(c) >= 13 else None
            bank_at = c[12] if len(c) >= 13 else None
            bank_hash = c[13] if len(c) >= 14 else None
            headroom = c[14] if len(c) >= 15 else 0
            seen[pos] = {
                "num": snum,
                "id": "%08X" % sid if sid is not None else "",
                "stem": c[5] or "STEM",
                "ch": c[3],
                "sec": c[2] / float(RATE) if c[2] else 0.0,
                "bank": ("0x%X" % bank_at) if bank_at is not None else ("0x%X" % pos),
                "bank_hash": "%08X" % bank_hash if bank_hash is not None else "",
                "headroom": headroom,
                "pos": pos,
                "size": c[1],
            }
            out.append(seen[pos])
    return out


def extract_stream(path, stream_info, out, cancel=None, fmt="opus", ffmpeg=None, tags=None, bitrate=BITRATE):
    """Extract a single individual stem/stream to `out` in `fmt` ('opus', 'flac', 'wav', 'mp3').
    Opus extraction is lossless 1:1 (no FFmpeg needed unless tags are requested on bank streams)."""
    ext, codec_args, container = _fmt_spec(fmt, bitrate)
    if ext != "opus":
        ffmpeg = ffmpeg or find_ffmpeg()
        if not ffmpeg:
            raise ScoreError("FFmpeg is needed to convert score layers (see the FFmpeg note of the program)")
    folder = os.path.dirname(os.path.abspath(out))
    os.makedirs(folder, exist_ok=True)
    tmp = out + ".part"
    raw = out + ".raw.opus"
    try:
        if "copy_item" in stream_info:
            layer_i = stream_info["copy_layer"]
            core.AwcRef(dict(stream_info["copy_item"], path=path)).extract(
                {layer_i: tmp if ext == "opus" else raw}, cancel=cancel,
                tags={layer_i: tags} if (ext == "opus" and tags) else None)
        else:
            with open(path, "rb") as rpf:
                _write_stream(rpf, stream_info["pos"], stream_info["size"], tmp if ext == "opus" else raw,
                              headroom=stream_info.get("headroom", 0))
        if ext != "opus":
            extra = [x for k, v in (tags or {}).items() if v for x in ("-metadata", "%s=%s" % (k, v))]
            _run([ffmpeg, "-v", "error", "-y", "-threads", "1", "-i", raw]
                 + codec_args + extra + ["-f", container, tmp], cancel)
        os.replace(tmp, out)
        return stream_info.get("sec", 0.0)
    finally:
        for p in (tmp, raw):
            if os.path.isfile(p):
                try:
                    os.remove(p)
                except OSError:
                    pass


def _copy(path, piece, out, ffmpeg, cancel, tags, fmt="opus", bitrate=BITRATE, check_space=True):
    """A finished recording as it is in the archive; tags are added when FFmpeg is there. One that lies there in several
    layers (a list of stream indexes) is added up, which needs FFmpeg."""
    item, index = piece["copy"]
    layers = index if isinstance(index, list) else [index]
    need_ff = len(layers) > 1 or (fmt and fmt != "opus")
    if need_ff and not ffmpeg:
        raise ScoreError("FFmpeg is needed to mix or convert the score (see the FFmpeg note of the program)")
    folder = os.path.dirname(os.path.abspath(out))
    os.makedirs(folder, exist_ok=True)
    core.log_info("score._copy: piece=%s title=%r layers=%d fmt=%s out=%s"
                  % (piece.get("name"), piece.get("title"), len(layers), fmt or "opus", out))
    if check_space:
        _need_space(folder, 2 * item["length"])
    work = tempfile.mkdtemp(prefix=".score_", dir=folder)
    try:
        parts = {i: os.path.join(work, "plain%d.opus" % i) for i in layers}
        if len(layers) == 1 and (not fmt or fmt == "opus"):
            core.AwcRef(dict(item, path=path)).extract(parts, cancel=cancel,
                                                       tags={layers[0]: tags} if tags else None)
            done = parts[layers[0]]
        else:
            core.AwcRef(dict(item, path=path)).extract(parts, cancel=cancel)
            by_i = {s["i"]: s for s in item.get("streams", [])}
            for n, li in enumerate(layers, 1):
                si = by_i.get(li, {})
                sz = os.path.getsize(parts[li]) if os.path.isfile(parts[li]) else 0
                core.log_info("  layer=%d/%d idx=%d sid=%08X ch=%d dur=%.2fs opus_bytes=%d"
                              % (n, len(layers), li, si.get("id", 0), si.get("ch", 2), si.get("sec", 0.0), sz))
            ext, codec_args, container = _fmt_spec(fmt, bitrate)
            extra = [x for k, v in (tags or {}).items() if v for x in ("-metadata", "%s=%s" % (k, v))]
            cmd = [ffmpeg, "-v", "info", "-hide_banner", "-nostats", "-y", "-threads", "1"] + [x for i in layers for x in ("-i", parts[i])]
            if len(layers) > 1:
                cmd += ["-filter_threads", "1", "-filter_complex_threads", "1", "-filter_complex",
                        "amix=inputs=%d:duration=longest:normalize=0,volume=-3dB,volumedetect,alimiter=limit=0.95:level=disabled" % len(layers)]
            done = os.path.join(work, "out." + ext)
            err_txt = _run(cmd + codec_args + extra + ["-f", container, done], cancel)
            if len(layers) > 1:
                m_mean = re.search(r"mean_volume:\s*([-\d.]+)\s*dB", err_txt)
                m_max = re.search(r"max_volume:\s*([-\d.]+)\s*dB", err_txt)
                lim_info = ""
                if m_max:
                    mv = float(m_max.group(1))
                    mean_v = float(m_mean.group(1)) if m_mean else 0.0
                    hit = ("  [LIMITER HIT by +%.2f dB!]" % (mv - (-0.45))) if mv > -0.45 else "  [no limiter hit]"
                    lim_info = " pre_limiter_mean=%.1fdB pre_limiter_max=%.1fdB%s" % (mean_v, mv, hit)
                core.log_info("score._copy: done piece=%s sec=%.2fs%s out=%s" % (piece.get("name"), piece["sec"], lim_info, out))
        os.replace(done, out)
        return piece["sec"]
    finally:
        shutil.rmtree(work, ignore_errors=True)


# ------------------------------------------------------------------------------------------------ catalog
def cache_file():
    d = os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~"), "AWC-Tool")
    os.makedirs(d, exist_ok=True)
    return os.path.join(d, "score.json")


def apply_names(pieces):
    """Apply user-imported NameStore titles/place names to 'places' pieces (even when loaded from cache)."""
    from awc_names import NameStore  # noqa: PLC0415
    store = NameStore()
    if not store.tracks:
        return pieces
    by_sub = {}
    for p in pieces:
        if p.get("group") == "places":
            by_sub.setdefault(p["sub"], []).append(p)
    changed = False
    for sub, group_pieces in by_sub.items():
        new_sub = sub
        if re.match(r"^Place \d+$", sub):
            for p in group_pieces:
                sts = piece_streams(p)
                rec = store.get(int(sts[0]["id"], 16)) if sts and sts[0].get("id") else None
                if rec and rec.get("station"):
                    new_sub = rec["station"]
                    break
        for p in group_pieces:
            if new_sub != p["sub"]:
                p["sub"] = new_sub
                changed = True
            if re.match(r"^Track \d+$", p.get("title", "")):
                sts = piece_streams(p)
                rec = store.get(int(sts[0]["id"], 16)) if sts and sts[0].get("id") else None
                if rec and rec.get("title"):
                    p["title"] = rec["title"]
                    changed = True
    return sorted(pieces, key=_order) if changed else pieces


def cached(path):
    """The stored catalog of this archive, or None."""
    try:
        st = os.stat(path)
        with open(cache_file(), "r", encoding="utf-8") as fh:
            c = json.load(fh)
        if c.get("v") == VERSION and c.get("size") == st.st_size and c.get("mtime") == int(st.st_mtime):
            return apply_names(c["pieces"])
    except (OSError, ValueError, KeyError):
        pass
    return None


def load(path, progress=None, cancel=None, use_cache=True):
    """The pieces of the score of an audio.rpf (read once, then from the cache). progress(fraction)."""
    if use_cache:
        got = cached(path)
        if got is not None:
            return got
    st = os.stat(path)
    cfg = _Config(path)
    sections = parse_sections(cfg)
    waves = {c["wave"] for s in sections.values() for c in s["clips"]}
    banks = find_banks(path, {w[1] & STREAM_ID_MASK for w in waves}, progress, cancel)
    pieces = build_pieces(sections, locate(waves, banks))
    if not pieces:
        raise ScoreError("the sound banks of the score were not found in this file")
    try:
        places = gamedata.read_places(path)
    except (OSError, ValueError):
        places = []
    items = core.scan_container_cached(path, cancel=cancel)[0]
    pieces = sorted(pieces + place_pieces(places, items) + menu_pieces(items), key=_order)
    try:
        with open(cache_file(), "w", encoding="utf-8") as fh:
            json.dump({"v": VERSION, "path": path, "size": st.st_size, "mtime": int(st.st_mtime), "pieces": pieces}, fh,
                      separators=(",", ":"))
    except OSError:
        pass
    return pieces


# ------------------------------------------------------------------------------------------------ rendering
def find_ffmpeg():
    """ffmpeg next to the program (or the script), else in the PATH."""
    dirs = []
    if getattr(sys, "frozen", False):
        dirs += [os.path.dirname(sys.executable), getattr(sys, "_MEIPASS", "")]
    dirs.append(os.path.dirname(os.path.abspath(__file__)))
    for d in filter(None, dirs):
        for name in ("ffmpeg.exe", "ffmpeg"):
            if os.path.isfile(os.path.join(d, name)):
                return os.path.join(d, name)
    return shutil.which("ffmpeg")


def _write_stream(rpf, position, size, out, headroom=0):
    """One bank stream as an Ogg Opus file (the packets 1:1), applying 0x76 headroom attenuation via OpusHead output_gain."""
    rpf.seek(position)
    data = rpf.read(size)
    if headroom >= 32768:
        headroom -= 65536                                        # signed i16 in centibels (cached v9/v10 may store u16)
    gain_q78 = max(-32768, min(32767, int(round(-headroom / 100.0 * 256.0)))) if headroom else 0
    writer = core.OggOpusWriter(out, 0x5343, RATE, output_gain=gain_q78)
    try:
        for unit in range(0, len(data), UNIT):
            block = data[unit:unit + UNIT]
            p = 0
            while p + 2 <= len(block):
                n = struct.unpack_from("<H", block, p)[0]
                if n == 0 or p + 2 + n > len(block):
                    break
                writer.add(block[p + 2:p + 2 + n])
                p += 2 + n
    finally:
        writer.close()


_FFMPEG_SEM = None


def worker_count():
    """Number of parallel worker threads/processes to use across CPU cores."""
    return max(1, os.cpu_count() or 2)


def _ffmpeg_sem():
    global _FFMPEG_SEM
    if _FFMPEG_SEM is None:
        _FFMPEG_SEM = threading.Semaphore(worker_count())
    return _FFMPEG_SEM


def _run(cmd, cancel=None):
    with _ffmpeg_sem():
        p = subprocess.Popen(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                             creationflags=NO_WINDOW)
        while True:
            try:
                _out, err = p.communicate(timeout=0.3)
                break
            except subprocess.TimeoutExpired:
                if cancel and cancel():
                    p.kill()
                    p.communicate()
                    raise InterruptedError() from None
        if p.returncode != 0:
            raise ScoreError("FFmpeg: " + err.decode("utf-8", "replace").strip()[-600:])
        return err.decode("utf-8", "replace")


def _pcm_peak_dbfs(data):
    """Return (peak_int, peak_dbfs) of 16-bit signed PCM bytes."""
    if not data:
        return 0, -96.0
    samples = array.array("h")
    samples.frombytes(data)
    peak = max(abs(min(samples)), abs(max(samples))) if samples else 0
    return peak, (20.0 * math.log10(peak / 32768.0)) if peak > 0 else -96.0


def _fade_in(data, frames=240):
    """Soften the start of a clip with a linear fade-in (16 bit stereo)."""
    n = min(frames, len(data) // FRAME)
    if not n:
        return data
    head = array.array("h")
    head.frombytes(data[:FRAME * n])
    for i in range(n):
        g = (i + 1) / float(n)
        head[2 * i] = int(head[2 * i] * g)
        head[2 * i + 1] = int(head[2 * i + 1] * g)
    return head.tobytes() + data[FRAME * n:]


def _fade_out(data, frames=240):
    """Soften the end of a loop that is cut off (16 bit stereo)."""
    n = min(frames, len(data) // FRAME)
    if not n:
        return data
    tail = array.array("h")
    tail.frombytes(data[-FRAME * n:])
    for i in range(n):
        g = 1.0 - (i + 1) / float(n)
        tail[2 * i] = int(tail[2 * i] * g)
        tail[2 * i + 1] = int(tail[2 * i + 1] * g)
    return data[:-FRAME * n] + tail.tobytes()


_ZERO_SEC = bytes(FRAME * RATE)


def _last_sound_pcm(data):
    """The frame behind the last non-silent frame in a 16-bit stereo PCM buffer."""
    end = len(data) // FRAME
    mv = memoryview(data)
    while end > 0:
        begin = max(0, end - RATE // 10)
        block = array.array("h")
        block.frombytes(mv[FRAME * begin:FRAME * end])
        if block and (max(block) > QUIET or min(block) < -QUIET):
            return end
        end = begin
    return 0


def _last_sound(path):
    """The frame behind the last one that is not silent, in a file of 16 bit stereo."""
    with open(path, "rb") as fh:
        end = fh.seek(0, os.SEEK_END) // FRAME
        while end > 0:
            begin = max(0, end - RATE // 10)
            fh.seek(FRAME * begin)
            block = array.array("h")
            block.frombytes(fh.read(FRAME * (end - begin)))
            if block and (max(block) > QUIET or min(block) < -QUIET):
                return end
            end = begin
    return 0


def _need_space(folder, bytes_):
    if shutil.disk_usage(folder).free < bytes_ + 50_000_000:
        raise ScoreError("not enough free disk space in %s (about %d MB needed for mixing)" % (folder, bytes_ // 1000000 + 50))


def _safe_stem(name):
    out = "".join(c if c not in '<>:"/\\|?*' and ord(c) >= 32 else "_" for c in (name or "STEM")).strip(" .")
    return out[:60] or "STEM"


def _write_wav(path, pcm_bytes):
    with wave.open(path, "wb") as wf:
        wf.setnchannels(2)
        wf.setsampwidth(2)
        wf.setframerate(RATE)
        wf.writeframes(pcm_bytes)


def _decode_sources(path, piece, work, ffmpeg, cancel=None):
    """Extract and decode all unique clips of `piece` to 48 kHz 16-bit stereo PCM in `work`.

    Returns (sources, audio) where sources is {data_pos: (idx, size, frames)} and audio(pos) -> bytes."""
    sources = {}                                             # data position -> (number, size, frames, headroom)
    for part in piece["parts"]:
        for c in part["clips"]:
            sources.setdefault(c[0], (len(sources), c[1], c[2], c[14] if len(c) >= 15 else 0))
    _need_space(work, FRAME * sum(v[2] for v in sources.values()))
    with open(path, "rb") as rpf:
        for position, (i, size, _frames, headroom) in sources.items():
            _cancelled(cancel)
            _write_stream(rpf, position, size, os.path.join(work, "w%d.opus" % i), headroom=headroom)
    workers = worker_count()
    n_src = len(sources)
    batch_size = max(1, min(16, (n_src + workers - 1) // workers)) if n_src else 1
    batches = [range(first, min(first + batch_size, n_src)) for first in range(0, n_src, batch_size)]

    def decode_batch(batch):
        _cancelled(cancel)
        decode = [ffmpeg, "-v", "error", "-y", "-threads", "1"]
        for i in batch:
            decode += ["-i", os.path.join(work, "w%d.opus" % i)]
        for n, i in enumerate(batch):
            decode += ["-map", "%d:a" % n, "-f", "s16le", "-ac", "2", "-ar", str(RATE), os.path.join(work, "w%d.pcm" % i)]
        _run(decode, cancel)

    if len(batches) == 1:
        decode_batch(batches[0])
    elif batches:
        with ThreadPoolExecutor(max_workers=min(workers, len(batches))) as pool:
            futures = [pool.submit(decode_batch, b) for b in batches]
            try:
                for f in futures:
                    f.result()
            except BaseException:
                for f in futures:
                    f.cancel()
                raise

    run_ins = {}

    @functools.lru_cache(maxsize=48)                         # some pieces use hundreds of recordings
    def audio(position):
        i, _size, frames, _hr = sources[position]
        with open(os.path.join(work, "w%d.pcm" % i), "rb") as fh:
            data = fh.read()                                 # the decode carries the run-in in front
        if len(data) < FRAME * frames:
            data = data + bytes(FRAME * frames - len(data))
        extra = len(data) // FRAME - frames
        if extra >= 1920:
            # SparkIV: the track is the last `frames`; the run-in's last 20 ms stay for the loop joint
            run_ins[position] = data[(extra - 960) * FRAME:extra * FRAME]
            data = data[extra * FRAME:]
        else:
            data = data[:FRAME * frames]
        return data

    def run_in(position):
        audio(position)
        return run_ins.get(position)

    return sources, audio, run_in


def predecode_clips(path, pieces, pcm_dir, ffmpeg, cancel=None):
    """Extract (in offset-sorted sequential order) and batch-decode all unique clips of `pieces` into `pcm_dir`
    as `c_<pos>.pcm`. Already-decoded clips in `pcm_dir` are skipped. Returns {pos: frames}."""
    unique = {}                                                  # data_pos -> (size, frames, headroom)
    for p in pieces:
        if p.get("copy"):
            continue
        for part in p.get("parts", []):
            for c in part["clips"]:
                unique.setdefault(c[0], (c[1], c[2], c[14] if len(c) >= 15 else 0))
    if not unique:
        return {}
    os.makedirs(pcm_dir, exist_ok=True)
    missing = sorted(pos for pos in unique if not os.path.isfile(os.path.join(pcm_dir, "c_%d.pcm" % pos)))
    if not missing:
        return {pos: v[1] for pos, v in unique.items()}
    with open(path, "rb") as rpf:
        for pos in missing:
            _cancelled(cancel)
            size, _frames, headroom = unique[pos]
            _write_stream(rpf, pos, size, os.path.join(pcm_dir, "c_%d.opus" % pos), headroom=headroom)
    workers = worker_count()
    batch_size = max(1, min(32, (len(missing) + workers - 1) // workers))
    batches = [missing[i:i + batch_size] for i in range(0, len(missing), batch_size)]

    def decode_batch(batch):
        _cancelled(cancel)
        cmd = [ffmpeg, "-v", "error", "-y", "-threads", "1"]
        for pos in batch:
            cmd += ["-i", os.path.join(pcm_dir, "c_%d.opus" % pos)]
        for n, pos in enumerate(batch):
            cmd += ["-map", "%d:a" % n, "-f", "s16le", "-ac", "2", "-ar", str(RATE),
                    os.path.join(pcm_dir, "c_%d.pcm" % pos)]
        _run(cmd, cancel)
        for pos in batch:
            try:
                os.remove(os.path.join(pcm_dir, "c_%d.opus" % pos))
            except OSError:
                pass

    if len(batches) == 1:
        decode_batch(batches[0])
    else:
        with ThreadPoolExecutor(max_workers=min(workers, len(batches))) as pool:
            futures = [pool.submit(decode_batch, b) for b in batches]
            try:
                for f in futures:
                    f.result()
            except BaseException:
                for f in futures:
                    f.cancel()
                raise
    return {pos: v[1] for pos, v in unique.items()}


def _pcm_loader(pcm_dir, frames_by_pos):
    run_ins = {}

    @functools.lru_cache(maxsize=64)
    def audio(position):
        frames = frames_by_pos[position]
        with open(os.path.join(pcm_dir, "c_%d.pcm" % position), "rb") as fh:
            data = fh.read()
        if len(data) < FRAME * frames:
            data = data + bytes(FRAME * frames - len(data))
        extra = len(data) // FRAME - frames
        if extra >= 1920:
            run_ins[position] = data[(extra - 960) * FRAME:extra * FRAME]
            data = data[extra * FRAME:]
        else:
            data = data[:FRAME * frames]
        return data

    def run_in(position):
        audio(position)
        return run_ins.get(position)

    return audio, run_in


def _apply_gain(data, gain):
    """Scale 16-bit stereo PCM by a linear gain, clamped to the sample range."""
    if not gain or abs(gain - 1.0) < 1e-4:
        return data
    a = array.array("h")
    a.frombytes(data)
    for i in range(len(a)):
        v = int(a[i] * gain)
        a[i] = -32768 if v < -32768 else (32767 if v > 32767 else v)
    return a.tobytes()


def _loop_fades(data, raw, src_frames, loop_start, run_in):
    """Fade every loop's last 10 ms into the run-in (whole track) or the 10 ms before the loop start."""
    if src_frames <= 960:
        return data
    if 0 < loop_start < src_frames and loop_start >= 480:
        target = array.array("h")
        target.frombytes(raw[(loop_start - 480) * FRAME:loop_start * FRAME])
        linear = False
    elif loop_start <= 0 and run_in and len(run_in) >= 960 * FRAME:
        target = array.array("h")
        target.frombytes(run_in[-960 * FRAME:])
        linear = True
    else:
        return data
    a = array.array("h")
    a.frombytes(data)
    n = len(a) // 2
    cycle = (src_frames - loop_start) if 0 < loop_start < src_frames else src_frames
    boundary = src_frames
    while boundary <= n and cycle > 0:
        begin = boundary - 480
        if begin >= 0:
            for i in range(480):
                t = (i + 0.5) / 480.0
                keep = (1.0 - t) if linear else math.cos(t * math.pi / 2)
                take = t if linear else math.sin(t * math.pi / 2)
                j = 2 * (begin + i)
                a[j] = int(a[j] * keep + target[2 * i] * take)
                a[j + 1] = int(a[j + 1] * keep + target[2 * i + 1] * take)
        boundary += cycle
    return a.tobytes()


def _clip_pcm(data, length, is_loop, fade_in_ms=0, loop_start=0, run_in=None):
    """Trim or loop-tile `data` to `length` frames (an intro once, then from the AWC loop start), fading each
    loop's last 10 ms into the run-in (whole track) or into the 10 ms before the loop start, as SparkIV."""
    raw = data
    want, one = FRAME * length, len(raw)
    src_frames = one // FRAME
    if one < FRAME:
        return raw
    if is_loop and 0 < loop_start < src_frames:
        cycle = (src_frames - loop_start) * FRAME
        out = bytearray(raw[:min(want, one)])
        need = want - len(out)
        if need > 0 and cycle > 0:
            tail = raw[loop_start * FRAME:]
            out += (tail * (need // cycle + 1))[:need]
        cut = min(want % cycle, cycle - want % cycle) > FRAME * 480 if cycle else False
        data = bytes(out)
    elif is_loop:
        cut = min(want % one, one - want % one) > FRAME * 480
        data = (raw * (want // one + 1))[:want]
    else:
        cut = one - want > FRAME * 480
        data = raw[:want]

    total_frames = len(data) // FRAME
    if fade_in_ms > 0 and total_frames > 0:
        data = _fade_in(data, min(int(fade_in_ms * RATE / 1000), total_frames // 2))
    if is_loop:
        data = _loop_fades(data, raw, src_frames, loop_start if 0 <= loop_start < src_frames else 0, run_in)
    if cut:
        data = _fade_out(data)
    return data


def _clip_entry(raw_pcm, length, c, run_in, flat_headroom=False):
    """The clip's audio for a part: loop start and run-in, then the stem's mix gain (or SparkIV's flat -6 dB)."""
    loop_start = c[16] if len(c) >= 17 else 0
    data = _clip_pcm(raw_pcm, length, c[4], c[8] if len(c) >= 10 else 0, loop_start, run_in(c[0]))
    gain = 0.501187 if flat_headroom else (c[15] if len(c) >= 16 else 1.0)
    return _apply_gain(data, gain)


def _fade_lane_tail(fh, frames):
    """Fade the last `frames` frames of an open lane file to silence (a section change)."""
    n = min(frames, 480)
    end = fh.tell()
    if n <= 0 or end < FRAME * n:
        return
    fh.seek(end - FRAME * n)
    tail = array.array("h")
    tail.frombytes(fh.read(FRAME * n))
    for i in range(n):
        g = (n - i) / float(n)
        tail[2 * i] = int(tail[2 * i] * g)
        tail[2 * i + 1] = int(tail[2 * i + 1] * g)
    fh.seek(end - FRAME * n)
    fh.write(tail.tobytes())
    fh.seek(end)


def render(path, piece, out, ffmpeg=None, cancel=None, tags=None, bitrate=BITRATE, fmt="opus", pcm_dir=None, check_space=True, flat_headroom=False):
    """Mix the piece into `out` in the requested format ('opus', 'flac', 'wav', 'mp3'). Returns its length in seconds
    (silence at its end is left out, so it can be shorter than piece["sec"])."""
    ffmpeg = ffmpeg or find_ffmpeg()
    if piece.get("copy"):
        return _copy(path, piece, out, ffmpeg, cancel, tags, fmt=fmt, bitrate=bitrate, check_space=check_space)
    if not ffmpeg:
        raise ScoreError("FFmpeg is needed to mix the score (see the FFmpeg note of the program)")
    folder = os.path.dirname(os.path.abspath(out))
    os.makedirs(folder, exist_ok=True)
    work = tempfile.mkdtemp(prefix=".score_", dir=folder)
    try:
        if pcm_dir:
            frames_by_pos = {}
            for part in piece["parts"]:
                for c in part["clips"]:
                    frames_by_pos.setdefault(c[0], c[2])
            audio, run_in = _pcm_loader(pcm_dir, frames_by_pos)
        else:
            _sources, audio, run_in = _decode_sources(path, piece, work, ffmpeg, cancel)
        placed = sorted(((int(round(begin * RATE)), int(round(length * RATE)), c) for begin, length, c in
                         timeline(piece["parts"])[0]), key=lambda x: x[0])
        ends, lane_of = [], []                                   # clips that do not overlap share one lane
        for first, length, _c in placed:
            k = next((k for k, e in enumerate(ends) if e <= first), len(ends))
            if k == len(ends):
                ends.append(0)
            ends[k] = first + length
            lane_of.append(k)
        if check_space:
            _need_space(work, FRAME * sum(ends))
        lanes = [[0, open(os.path.join(work, "l%d.pcm" % k), "w+b"), 0] for k in range(len(ends))]
        stem_last_end, stem_last_pos = {}, {}
        try:
            for (first, length, c), k in zip(placed, lane_of):
                _cancelled(cancel)
                raw_pcm = audio(c[0])
                data = _clip_entry(raw_pcm, length, c, run_in, flat_headroom)
                raw_hr = c[14] if len(c) >= 15 else 0
                hr = raw_hr - 65536 if raw_hr >= 32768 else raw_hr
                peak, peak_db = _pcm_peak_dbfs(data)
                want, one = FRAME * length, len(raw_pcm)
                flags = []
                if raw_hr >= 32768:
                    flags.append("SIGNED_HR_FIXED")
                if abs(int(round(-hr / 100.0 * 256.0))) >= 32767:
                    flags.append("GAIN_CLAMPED")
                if peak >= 32767:
                    flags.append("STEM_CLIPPED")
                if one > 0:
                    if c[4] and min(want % one, one - want % one) > FRAME * 480:
                        flags.append("MID_LOOP_CUT(%.2fs/%.2fs)" % (length / float(RATE), (one // FRAME) / float(RATE)))
                    elif not c[4] and one - want > FRAME * 480:
                        flags.append("ONESHOT_CUT_EARLY(%.2fs/%.2fs)" % (length / float(RATE), (one // FRAME) / float(RATE)))
                prev_end, prev_pos = stem_last_end.get(c[5]), stem_last_pos.get(c[5])
                if c[5] in stem_last_end and first < stem_last_end[c[5]] - 480:
                    flags.append("STEM_OVERLAP(%.2fs)" % ((stem_last_end[c[5]] - first) / float(RATE)))
                stem_last_end[c[5]] = max(stem_last_end.get(c[5], 0), first + len(data) // FRAME)
                core.log_info(
                    "  stem=%-16s lane=%d t=%6.2f..%6.2fs loop=%d sid=%08X hr=%+5d(%+6.2fdB) peak=%+6.2fdBFS%s"
                    % (c[5], k, first / float(RATE), (first + len(data) // FRAME) / float(RATE),
                       c[4], c[10] if len(c) >= 11 else 0, hr, -hr / 100.0, peak_db,
                       ("  [" + ",".join(flags) + "]") if flags else ""))
                lane = lanes[k]
                if prev_end == first and prev_pos is not None and prev_pos != c[0]:
                    _fade_lane_tail(lane[1], 480)
                gap = first - lane[0]
                while gap > 0:
                    step = min(gap, RATE)
                    lane[1].write(_ZERO_SEC[:FRAME * step])
                    gap -= step
                lane[1].write(data)
                lane[0] = first + len(data) // FRAME
                stem_last_pos[c[5]] = c[0]
                tail_sound = _last_sound_pcm(data)
                if tail_sound:
                    lane[2] = max(lane[2], first + tail_sound)
        finally:
            for lane in lanes:
                lane[1].close()
        total = max(ends) / float(RATE)
        sound = max(lane[2] for lane in lanes) / float(RATE)
        seconds = min(total, max(1.0, sound + TAIL))             # no long silence at the end
        ext, codec_args, container = _fmt_spec(fmt, bitrate)
        hrs = sorted({(c[5], (c[14] - 65536 if c[14] >= 32768 else c[14]) if len(c) >= 15 else 0)
                      for part in piece["parts"] for c in part["clips"]})
        core.log_info("score.render: piece=%s title=%r parts=%d clips=%d lanes=%d dur=%.2fs/%.2fs fmt=%s bitrate=%s cl=%s stems=%s"
                      % (piece.get("name"), piece.get("title"), len(piece["parts"]), len(placed), len(lanes),
                         seconds, total, ext, bitrate, COMPRESSION_LEVEL,
                         ", ".join("%s(%+.2fdB)" % (s, -h / 100.0) for s, h in hrs)))
        mix = [ffmpeg, "-v", "info", "-hide_banner", "-nostats", "-y", "-threads", "1"]
        for i in range(len(lanes)):
            mix += ["-f", "s16le", "-ar", str(RATE), "-ac", "2", "-i", os.path.join(work, "l%d.pcm" % i)]
        chain = "volumedetect,alimiter=limit=0.95:level=disabled"  # stems carry their mix gain; -0.45 dBFS safety ceiling
        if len(lanes) > 1:
            chain = "".join("[%d:a]" % i for i in range(len(lanes))) + "amix=inputs=%d:normalize=0:duration=longest," % len(lanes) + chain
        mix += ["-filter_threads", "1", "-filter_complex_threads", "1", "-filter_complex", chain,
                "-t", "%.4f" % seconds] + codec_args
        for k, v in (tags or {}).items():
            if v:
                mix += ["-metadata", "%s=%s" % (k, v)]
        done = os.path.join(work, "out." + ext)
        err_txt = _run(mix + ["-f", container, done], cancel)
        os.replace(done, out)
        m_mean = re.search(r"mean_volume:\s*([-\d.]+)\s*dB", err_txt)
        m_max = re.search(r"max_volume:\s*([-\d.]+)\s*dB", err_txt)
        lim_info = ""
        if m_max:
            mv = float(m_max.group(1))
            mean_v = float(m_mean.group(1)) if m_mean else 0.0
            hit = ("  [LIMITER HIT by +%.2f dB!]" % (mv - (-0.45))) if mv > -0.45 else "  [no limiter hit]"
            lim_info = " pre_limiter_mean=%.1fdB pre_limiter_max=%.1fdB%s" % (mean_v, mv, hit)
        trim_info = ("  [TAIL TRIMMED %.2fs->%.2fs]" % (total, seconds)) if seconds < total - 0.05 else ""
        core.log_info("score.render: done piece=%s sec=%.2fs%s%s out=%s" % (piece.get("name"), seconds, lim_info, trim_info, out))
        return seconds
    finally:
        shutil.rmtree(work, ignore_errors=True)


def _render_worker(args):
    """Top-level picklable worker for ProcessPoolExecutor batch rendering (zero GIL contention)."""
    path, piece, out, ffmpeg, tags, bitrate, fmt, pcm_dir = args
    sec = render(path, piece, out, ffmpeg=ffmpeg, tags=tags, bitrate=bitrate, fmt=fmt,
                 pcm_dir=pcm_dir, check_space=False)
    return piece["id"], out, sec


def export_stems(path, piece, out_dir, fmt="opus", ffmpeg=None, cancel=None, tags=None, bitrate=BITRATE, flat_headroom=False):
    """Export individual instrument layers (stems) of `piece` into `out_dir` in `fmt` ('opus', 'flac', 'wav', 'mp3').
    Interactive pieces align every stem from t=0 so all layers stay in sync. Returns list of written file paths."""
    ffmpeg = ffmpeg or find_ffmpeg()
    ext, codec_args, container = _fmt_spec(fmt, bitrate)
    if not ffmpeg and not (piece.get("copy") and ext == "opus"):
        raise ScoreError("FFmpeg is needed to export score layers (see the FFmpeg note of the program)")
    out_dir = os.path.abspath(out_dir)
    parent = os.path.dirname(out_dir)
    os.makedirs(parent, exist_ok=True)
    work = tempfile.mkdtemp(prefix=".stems_", dir=parent)
    stage = os.path.join(work, "out")
    os.makedirs(stage, exist_ok=True)
    written = []
    try:
        if piece.get("copy"):
            item, index = piece["copy"]
            layers = index if isinstance(index, list) else [index]
            _need_space(work, 4 * item["length"])
            parts = {i: os.path.join(work, "plain%d.opus" % i) for i in layers}
            core.AwcRef(dict(item, path=path)).extract(parts, cancel=cancel)
            for idx, layer_i in enumerate(layers, 1):
                _cancelled(cancel)
                label = "Layer_%d" % idx if len(layers) > 1 else _safe_stem(piece.get("title") or "Track")
                fname = "%02d_%s.%s" % (idx, label, ext)
                dst = os.path.join(stage, fname)
                layer_tags = dict(tags or {})
                if len(layers) > 1:
                    layer_tags["TITLE"] = "%s – Layer %d" % (piece.get("title", ""), idx)
                if ext == "opus":
                    if layer_tags:
                        core.AwcRef(dict(item, path=path)).extract({layer_i: dst}, cancel=cancel, tags={layer_i: layer_tags})
                    else:
                        os.replace(parts[layer_i], dst)
                else:
                    extra = [x for k, v in layer_tags.items() if v for x in ("-metadata", "%s=%s" % (k, v))]
                    _run([ffmpeg, "-v", "error", "-y", "-threads", "1", "-i", parts[layer_i]]
                         + codec_args + extra + ["-f", container, dst], cancel)
                written.append(fname)
        else:
            _sources, audio, run_in = _decode_sources(path, piece, work, ffmpeg, cancel)
            placed = sorted(((int(round(begin * RATE)), int(round(length * RATE)), c) for begin, length, c in
                             timeline(piece["parts"])[0]), key=lambda x: x[0])
            stem_lanes, stem_end = [], []
            for first, length, c in placed:
                stem = c[5] or "STEM"
                k = next((i for i, (s, _) in enumerate(stem_lanes) if s == stem and stem_end[i] <= first), None)
                if k is None:
                    stem_lanes.append((stem, []))
                    stem_end.append(0)
                    k = len(stem_lanes) - 1
                stem_lanes[k][1].append((first, length, c))
                stem_end[k] = first + length
            if not stem_lanes:
                return []
            total_frames = max(stem_end)
            _need_space(work, FRAME * total_frames * len(stem_lanes))
            stem_counts = collections.Counter()
            jobs = []
            max_sound = 0
            for track_idx, (stem, clips) in enumerate(stem_lanes, 1):
                _cancelled(cancel)
                stem_counts[stem] += 1
                suffix = "_%d" % stem_counts[stem] if stem_counts[stem] > 1 else ""
                fname = "%02d_%s%s.%s" % (track_idx, _safe_stem(stem), suffix, ext)
                pcm_path = os.path.join(work, "s%d.pcm" % track_idx)
                cursor = 0
                prev_pos = None
                with open(pcm_path, "w+b") as pf:
                    for first, length, c in clips:
                        _cancelled(cancel)
                        gap = first - cursor
                        while gap > 0:
                            step = min(gap, RATE)
                            pf.write(_ZERO_SEC[:FRAME * step])
                            gap -= step
                        if cursor == first and prev_pos is not None and prev_pos != c[0]:
                            _fade_lane_tail(pf, 480)
                        data = _clip_entry(audio(c[0]), length, c, run_in, flat_headroom)
                        pf.write(data)
                        cursor = first + len(data) // FRAME
                        prev_pos = c[0]
                        ts = _last_sound_pcm(data)
                        if ts:
                            max_sound = max(max_sound, first + ts)
                jobs.append((stem + suffix, fname, pcm_path))
            seconds = min(total_frames / float(RATE), max(1.0, max_sound / float(RATE) + TAIL))

            def encode_stem(job):
                stem_label, fname, pcm_path = job
                _cancelled(cancel)
                dst = os.path.join(stage, fname)
                stags = dict(tags or {})
                stags["TITLE"] = "%s – %s" % (piece.get("title", ""), stem_label)
                extra = [x for k, v in stags.items() if v for x in ("-metadata", "%s=%s" % (k, v))]
                cmd = ([ffmpeg, "-v", "error", "-y", "-threads", "1",
                        "-f", "s16le", "-ar", str(RATE), "-ac", "2", "-i", pcm_path,
                        "-t", "%.4f" % seconds] + codec_args + extra + ["-f", container, dst])
                _run(cmd, cancel)
                try:
                    os.remove(pcm_path)
                except OSError:
                    pass
                return fname

            with ThreadPoolExecutor(max_workers=min(worker_count(), len(jobs))) as pool:
                futures = [pool.submit(encode_stem, j) for j in jobs]
                try:
                    for f in futures:
                        written.append(f.result())
                except BaseException:
                    for f in futures:
                        f.cancel()
                    raise

        if os.path.isdir(out_dir):
            shutil.rmtree(out_dir)
        os.replace(stage, out_dir)
        return [os.path.join(out_dir, f) for f in written]
    finally:
        shutil.rmtree(work, ignore_errors=True)


def export_audacity(path, piece, out_dir, ffmpeg=None, cancel=None, flat_headroom=False):
    """Export `piece` as an Audacity .lof project folder:
    - assembled stem WAVs with exact timings + `<title>.lof` (offset per stem)
    - `raw/` subfolder containing the untouched decoded original stem/clip WAVs
    - `sections_labels.txt` for Audacity's Label Track import (interactive pieces)

    Returns the path to the generated `.lof` file."""
    ffmpeg = ffmpeg or find_ffmpeg()
    if not ffmpeg:
        raise ScoreError("FFmpeg is needed to export Audacity projects (see the FFmpeg note of the program)")
    out_dir = os.path.abspath(out_dir)
    parent = os.path.dirname(out_dir)
    os.makedirs(parent, exist_ok=True)
    work = tempfile.mkdtemp(prefix=".audacity_", dir=parent)
    stage = os.path.join(work, "out")
    raw_dir = os.path.join(stage, "raw")
    os.makedirs(raw_dir, exist_ok=True)
    lof_name = _safe_stem(piece.get("title") or piece.get("name") or "project") + ".lof"
    try:
        lof_lines = ["window"]
        if piece.get("copy"):
            item, index = piece["copy"]
            layers = index if isinstance(index, list) else [index]
            _need_space(work, 4 * item["length"])
            parts = {i: os.path.join(work, "plain%d.opus" % i) for i in layers}
            core.AwcRef(dict(item, path=path)).extract(parts, cancel=cancel)
            cmd = [ffmpeg, "-v", "error", "-y"]
            wavs = []
            for idx, layer_i in enumerate(layers, 1):
                label = "Layer_%d" % idx if len(layers) > 1 else "Track"
                fname = "%02d_%s.wav" % (idx, label)
                wav_path = os.path.join(stage, fname)
                cmd += ["-i", parts[layer_i]]
                wavs.append((idx - 1, fname, wav_path))
            for inp_idx, _fname, wav_path in wavs:
                cmd += ["-map", "%d:a" % inp_idx, "-ac", "2", "-ar", str(RATE), wav_path]
            _run(cmd, cancel)
            for _inp_idx, fname, wav_path in wavs:
                raw_dst = os.path.join(raw_dir, fname)
                try:
                    os.link(wav_path, raw_dst)
                except OSError:
                    shutil.copy2(wav_path, raw_dst)
                lof_lines.append('file "%s" offset 0.000000' % fname)
        else:
            sources, audio, run_in = _decode_sources(path, piece, work, ffmpeg, cancel)
            placed = sorted(((int(round(begin * RATE)), int(round(length * RATE)), c) for begin, length, c in
                             timeline(piece["parts"])[0]), key=lambda x: x[0])

            # 1) Save untouched raw original clips in raw/
            raw_seen = {}
            for _first, _length, c in placed:
                pos = c[0]
                if pos in raw_seen:
                    continue
                _cancelled(cancel)
                raw_idx = len(raw_seen) + 1
                raw_name = "%02d_%s.wav" % (raw_idx, _safe_stem(c[5]))
                raw_seen[pos] = raw_name
                _write_wav(os.path.join(raw_dir, raw_name), audio(pos))

            # 1b) Write a raw-loops .lof referencing the original raw/*.wav files, repeated x times per loop
            raw_lof_lines = ["window"]
            for first, length, c in placed:
                raw_name = raw_seen[c[0]]
                clip_frames = c[2]
                if c[4] and clip_frames > 0:
                    pos_frame = first
                    end_frame = first + length
                    while pos_frame < end_frame:
                        raw_lof_lines.append('file "raw/%s" offset %.6f' % (raw_name, pos_frame / float(RATE)))
                        pos_frame += clip_frames
                else:
                    raw_lof_lines.append('file "raw/%s" offset %.6f' % (raw_name, first / float(RATE)))
            raw_lof_name = _safe_stem(piece.get("title") or piece.get("name") or "project") + "_raw_loops.lof"
            with open(os.path.join(stage, raw_lof_name), "w", encoding="utf-8") as fh:
                fh.write("\n".join(raw_lof_lines) + "\n")

            # 2) Group placed clips by stem name (spilling overlapping clips on the same stem to extra lanes)
            stem_lanes = []                                  # [(stem_name, [(first, length, c)])]
            stem_end = []                                    # end frame of each lane
            for first, length, c in placed:
                stem = c[5] or "STEM"
                k = next((i for i, (s, _) in enumerate(stem_lanes) if s == stem and stem_end[i] <= first), None)
                if k is None:
                    stem_lanes.append((stem, []))
                    stem_end.append(0)
                    k = len(stem_lanes) - 1
                stem_lanes[k][1].append((first, length, c))
                stem_end[k] = first + length

            # 3) Write one assembled WAV per stem lane starting at its first clip's offset
            _need_space(work, FRAME * sum(max(0, end - clips[0][0]) for (_, clips), end in zip(stem_lanes, stem_end) if clips))
            stem_counts = collections.Counter()
            for track_idx, (stem, clips) in enumerate(stem_lanes, 1):
                _cancelled(cancel)
                stem_counts[stem] += 1
                suffix = "_%d" % stem_counts[stem] if stem_counts[stem] > 1 else ""
                fname = "%02d_%s%s.wav" % (track_idx, _safe_stem(stem), suffix)
                start_frame = clips[0][0]
                cursor = start_frame
                with wave.open(os.path.join(stage, fname), "wb") as wf:
                    wf.setnchannels(2)
                    wf.setsampwidth(2)
                    wf.setframerate(RATE)
                    for first, length, c in clips:
                        _cancelled(cancel)
                        gap = first - cursor
                        while gap > 0:
                            step = min(gap, RATE)
                            wf.writeframes(_ZERO_SEC[:FRAME * step])
                            gap -= step
                        data = _clip_entry(audio(c[0]), length, c, run_in, flat_headroom)
                        wf.writeframes(data)
                        cursor = first + len(data) // FRAME
                lof_lines.append('file "%s" offset %.6f' % (fname, start_frame / float(RATE)))

            # 4) Write Audacity section labels
            if piece["parts"]:
                t = 0.0
                bpm = piece.get("bpm")
                bpm_txt = " (%g BPM)" % bpm if bpm else ""
                labels = []
                for idx, part in enumerate(piece["parts"], 1):
                    labels.append("%.6f\t%.6f\tPart %d%s" % (t, t + part["sec"], idx, bpm_txt))
                    t += part["sec"]
                with open(os.path.join(stage, "sections_labels.txt"), "w", encoding="utf-8") as fh:
                    fh.write("\n".join(labels) + "\n")

        with open(os.path.join(stage, lof_name), "w", encoding="utf-8") as fh:
            fh.write("\n".join(lof_lines) + "\n")

        if os.path.isdir(out_dir):
            shutil.rmtree(out_dir)
        os.replace(stage, out_dir)
        return os.path.join(out_dir, lof_name)
    finally:
        shutil.rmtree(work, ignore_errors=True)
