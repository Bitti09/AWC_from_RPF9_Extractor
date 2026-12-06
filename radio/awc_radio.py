"""AWC Radio - a small web-radio style player for the game's stations.

Pick the game's audio.rpf and its texture pool once; the app finds the stations (names come from the public credits
list, see awc_credits.py), shows them with their logos and plays their songs one after the other, with a short
jingle after every 2-4 songs. The programme is calculated from the UTC clock, so every station keeps "running" in the
background: switching away and back, or a second person with the same clock, lands on the same song at the same second.

It uses the same scan cache as awc_tool.py and needs ffplay (next to the program or in PATH).
"""
import bisect
import hashlib
import json
import math
import os
import queue
import re
import struct
import subprocess
import sys
import threading
import time
import tkinter as tk
import zlib
from tkinter import filedialog, messagebox, ttk

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path[:0] = [HERE, os.path.join(os.path.dirname(HERE), "extractor")]   # the shared modules live with the extractor
import awc_album  # noqa: E402
import awc_config as gamecfg  # noqa: E402
import awc_core as core  # noqa: E402
import awc_credits as credits  # noqa: E402
import awc_dj  # noqa: E402
import awc_radio_ui as ui  # noqa: E402
import awc_gamedata as gamedata  # noqa: E402
import awc_i18n  # noqa: E402
import awc_icons as icons  # noqa: E402
import awc_texts as texts  # noqa: E402

NO_WINDOW = 0x08000000 if os.name == "nt" else 0
SONG_MIN, SONG_MAX = 60.0, 1500.0          # seconds: shorter is not a song, longer is a mix
JINGLE_MIN, JINGLE_MAX = 2.0, 25.0         # unnamed short streams of a station are used as jingles
MIN_SONGS = 5                              # a station needs at least this many songs to be listed
INDEX_VERSION = 16

BG, PANEL, CARD, CARD_SEL, FG, DIM, ACCENT = ui.NIGHT, ui.SURFACE, ui.SURFACE, ui.RAISED, ui.TEXT, ui.MUTED, ui.SUN

STR = {
    "en": {
        "title": "AWC Radio", "setup_title": "Choose your game files",
        "setup_intro": "Select the game's audio.rpf and its texture file (data\\ttdb\\ui\\ttdb_ui.ttpf). The first start reads the "
                       "archive once; later starts are instant.",
        "lbl_rpf": "audio.rpf", "lbl_pool": "Texture file (ttdb_ui.ttpf)", "btn_browse": "Browse…", "btn_start": "Start radio",
        "btn_settings": "Files…", "btn_rescan": "Re-read", "btn_android": "Android packs…", "st_scan": "Reading the archive … (the first time takes several minutes)",
        "st_credits": "Loading the song list …", "st_names": "Reading names from the game config …",
        "st_build": "Building the stations …", "st_beds": "Listening into the DJ recordings …", "st_titles": "Reading the titles from data.rpf …", "st_icons": "Reading the station logos …", "st_ready": "{n} stations",
        "err_rpf": "Please choose an existing audio.rpf.", "err_scan": "No music streams found in that file.",
        "err_ffplay": "ffplay was not found. Put ffplay.exe next to the program or into your PATH.",
        "err_credits": "The credits page could not be downloaded:\n{e}\n\nPick the page saved from your browser instead?",
        "err_html": "HTML page", "err_generic": "Something went wrong:\n{e}", "err_nostations": "No station with songs was found.",
        "kind_song": "SONG", "kind_jingle": "JINGLE", "kind_ad": "ADVERT", "advert": "Advert", "btn_content": "Content", "c_ads": "Adverts", "c_news": "News", "c_dj": "DJ talk between the songs",
        "c_talk": "Talk and show segments", "c_jingles": "Jingles and station idents", "chk_dj": "DJ over songs",
        "kind_news": "NEWS", "news": "News", "kind_talk": "TALK", "talk": "Talk",
        "dj_needs_ffmpeg": "The DJ needs FFmpeg (ffmpeg.exe) next to the program or in your PATH.",
        "lbl_fade": "Crossfade (clubs, mixes)", "fade_off": "Off", "fade_s": "{n} s",
        "st_fade_note": "The programme now differs from devices with another crossfade setting (standard: 3 s).", "btn_play": "▶ Play (live)", "btn_play_plain": "▶ Play", "btn_pause": "⏸ Pause",
        "sync_hint": "Live: the stations run by the clock, everyone with the same time and time zone hears the same.", "lbl_volume": "Volume", "n_songs": "{n} songs", "n_shows": "{n} shows", "n_segments": "{n} segments", "kind_show": "SHOW", "st_loading": "Loading …",
        "lbl_next": "Up next:", "tune": "Tune in to a station on the left", "no_logo_hint": "",
        "pod_header": "Podcasts", "pod_episode": "Episode {n}", "pod_summary": "{n} episodes · {m} min", "pod_heard": "heard",
        "pod_resume": "continue at {t}", "pod_back": "−{n} s", "pod_forward": "+{n} s", "pod_error": "cannot be played",
        "pod_count": "{n} episodes",
        "btn_view_live": "Live list", "btn_view_compact": "Compact", "btn_ondemand": "On-Demand",
        "btn_back_radio": "← Radio",
        "od_title": "On-Demand Music", "od_all": "All songs", "od_search": "Search songs and artists…",
        "od_shuffle_on": "Shuffle: on", "od_shuffle_off": "Shuffle: off",
        "od_repeat_off": "Repeat: off", "od_repeat_all": "Repeat: all", "od_repeat_one": "Repeat: one",
        "od_summary": "{n} songs · {m} min", "od_empty": "No matching songs.", "od_error": "cannot be played",
        "epg_header": "Live Programme", "epg_time": "Time", "epg_type": "Type", "epg_title": "Title",
        "epg_artist": "Artist", "epg_len": "Length", "epg_live": "▶ LIVE",
    },
    "de": {
        "title": "AWC Radio", "setup_title": "Spieldateien wählen",
        "setup_intro": "Wähle die audio.rpf des Spiels und seine Textur-Datei (data\\ttdb\\ui\\ttdb_ui.ttpf). Beim ersten Start wird "
                       "das Archiv einmal eingelesen; spätere Starts gehen sofort.",
        "lbl_rpf": "audio.rpf", "lbl_pool": "Textur-Datei (ttdb_ui.ttpf)", "btn_browse": "Durchsuchen…", "btn_start": "Radio starten",
        "btn_settings": "Dateien…", "btn_rescan": "Neu einlesen", "btn_android": "Android-Packs…", "st_scan": "Lese das Archiv … (beim ersten Mal dauert das mehrere Minuten)",
        "st_credits": "Lade die Songliste …", "st_names": "Lese Namen aus der Spiel-Konfiguration …",
        "st_build": "Baue die Sender …", "st_beds": "Höre in die DJ-Aufnahmen hinein …", "st_titles": "Lese die Titel aus data.rpf …", "st_icons": "Lese die Sender-Logos …", "st_ready": "{n} Sender",
        "err_rpf": "Bitte eine vorhandene audio.rpf wählen.", "err_scan": "In dieser Datei wurden keine Musik-Streams gefunden.",
        "err_ffplay": "ffplay wurde nicht gefunden. ffplay.exe neben das Programm legen oder in den PATH aufnehmen.",
        "err_credits": "Die Credits-Seite konnte nicht geladen werden:\n{e}\n\nStattdessen die im Browser gespeicherte Seite wählen?",
        "err_html": "HTML-Seite", "err_generic": "Es ist ein Fehler aufgetreten:\n{e}", "err_nostations": "Es wurde kein Sender mit Songs gefunden.",
        "kind_song": "SONG", "kind_jingle": "JINGLE", "kind_ad": "WERBUNG", "advert": "Werbung", "btn_content": "Inhalte", "c_ads": "Werbung", "c_news": "Nachrichten", "c_dj": "DJ-Beiträge zwischen den Songs",
        "c_talk": "Talk und Sendungsteile", "c_jingles": "Jingles und Senderkennungen", "chk_dj": "DJ über Songs",
        "kind_news": "NACHRICHTEN", "news": "Nachrichten", "kind_talk": "TALK", "talk": "Talk",
        "dj_needs_ffmpeg": "Für den DJ wird FFmpeg (ffmpeg.exe) neben dem Programm oder im PATH gebraucht.",
        "lbl_fade": "Überblenden (Clubs, Mixe)", "fade_off": "Aus", "fade_s": "{n} s",
        "st_fade_note": "Das Programm weicht jetzt von Geräten mit anderer Überblendung ab (Standard: 3 s).", "btn_play": "▶ Abspielen (live)", "btn_play_plain": "▶ Abspielen", "btn_pause": "⏸ Pause",
        "sync_hint": "Live: Die Sender laufen nach der Uhr, alle mit derselben Zeit und Zeitzone hören dasselbe.", "lbl_volume": "Lautstärke", "n_songs": "{n} Songs", "n_shows": "{n} Sendungen", "n_segments": "{n} Beiträge", "kind_show": "SENDUNG", "st_loading": "Lade …",
        "lbl_next": "Als Nächstes:", "tune": "Links einen Sender wählen", "no_logo_hint": "",
        "pod_header": "Podcasts", "pod_episode": "Folge {n}", "pod_summary": "{n} Folgen · {m} Min.", "pod_heard": "gehört",
        "pod_resume": "weiter bei {t}", "pod_back": "−{n} s", "pod_forward": "+{n} s", "pod_error": "lässt sich nicht abspielen",
        "pod_count": "{n} Folgen",
        "btn_view_live": "Live-Liste", "btn_view_compact": "Kompakt", "btn_ondemand": "On-Demand",
        "btn_back_radio": "← Radio",
        "od_title": "On-Demand-Musik", "od_all": "Alle Songs", "od_search": "Songs und Interpreten suchen…",
        "od_shuffle_on": "Zufall: an", "od_shuffle_off": "Zufall: aus",
        "od_repeat_off": "Wiederholen: aus", "od_repeat_all": "Wiederholen: alle", "od_repeat_one": "Wiederholen: eins",
        "od_summary": "{n} Songs · {m} Min.", "od_empty": "Keine passenden Songs.", "od_error": "lässt sich nicht abspielen",
        "epg_header": "Live-Programm", "epg_time": "Zeit", "epg_type": "Typ", "epg_title": "Titel",
        "epg_artist": "Interpret", "epg_len": "Dauer", "epg_live": "▶ LIVE",
    },
}


def t(key, **kw):
    lang = awc_i18n.get_lang()
    s = STR.get(lang, STR["en"]).get(key) or STR["en"].get(key, key)
    return s.format(**kw) if kw else s


# ------------------------------------------------------------------------------------------------ files
def appdata():
    d = os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~"), "AWC-Tool")
    os.makedirs(d, exist_ok=True)
    return d


def settings_path():
    return os.path.join(appdata(), "radio.json")


def load_settings():
    try:
        with open(settings_path(), "r", encoding="utf-8") as f:
            d = json.load(f)
        return d if isinstance(d, dict) else {}
    except (OSError, ValueError):
        return {}


def save_settings(d):
    try:
        with open(settings_path(), "w", encoding="utf-8") as f:
            json.dump(d, f, indent=1)
    except OSError:
        pass


def index_path():
    return os.path.join(appdata(), "radio_index.json")


def credits_cache_path():
    return os.path.join(appdata(), "radio_credits.json")


def cache_dir():
    d = os.path.join(appdata(), "radio_cache")
    os.makedirs(d, exist_ok=True)
    marker = os.path.join(d, ".audio_v2")
    if not os.path.isfile(marker):
        for name in os.listdir(d):
            if name.endswith(".opus") and name.startswith(("r_", "b_", "d_")):
                try:
                    os.remove(os.path.join(d, name))
                except OSError:
                    pass
        try:
            with open(marker, "w", encoding="utf-8") as f:
                f.write("headroom\n")
        except OSError:
            pass
    return d


def find_tool(name):
    dirs = []
    if getattr(sys, "frozen", False):
        dirs.append(os.path.dirname(sys.executable))
        if getattr(sys, "_MEIPASS", None):
            dirs.append(sys._MEIPASS)
    dirs.append(os.path.dirname(os.path.abspath(__file__)))
    for d in dirs:
        for cand in (os.path.join(d, name + ".exe"), os.path.join(d, name)):
            if os.path.isfile(cand):
                return cand
    from shutil import which
    return which(name)


def fingerprint(rpf, pool):
    st = os.stat(rpf)
    return {"v": INDEX_VERSION, "rpf": os.path.abspath(rpf).lower(), "size": st.st_size, "mtime": int(st.st_mtime),
            "pool": os.path.abspath(pool).lower() if pool else ""}


def load_index(rpf, pool):
    try:
        with open(index_path(), "r", encoding="utf-8") as f:
            idx = json.load(f)
        if idx.get("fp") == fingerprint(rpf, pool) and idx.get("stations"):
            return idx
    except (OSError, ValueError, KeyError):
        pass
    return None


def extract_track(index, rpf, tr_, dst):
    """Cut one item of a station out of the archive (a talk show: all its parts into one file; a recording of several
    layers mixed together, a part of a mix cut out - both with FFmpeg)."""
    def ref(base):
        return core.AwcRef(dict(index["items"][str(base)], path=rpf))
    parts = tr_.get("parts")
    if tr_.get("stems") or tr_.get("cut"):
        _render(ref(tr_["base"]), tr_, dst)
    elif parts:
        core.join_streams([(ref(b).open(), i) for b, i in parts], dst)
    else:
        ref(tr_["base"]).extract({tr_["idx"]: dst})


def _render(ref, tr_, dst):
    """extract_track() for a recording that FFmpeg makes: the layers tr_["stems"] added up, or the seconds tr_["cut"]
    of a mix. Raises OSError."""
    ffmpeg = find_tool("ffmpeg")
    if not ffmpeg:
        raise OSError(t("dj_needs_ffmpeg"))
    wanted = tr_.get("stems") or [tr_["idx"]]
    parts = {i: "%s.%d.opus" % (dst, i) for i in wanted}
    try:
        ref.extract(parts)
        cmd = [ffmpeg, "-v", "error", "-y"]
        if tr_.get("cut"):
            cmd += ["-ss", "%.2f" % tr_["cut"][0], "-t", "%.2f" % (tr_["cut"][1] - tr_["cut"][0])]
        for path in parts.values():
            cmd += ["-i", path]
        if len(parts) > 1:
            cmd += ["-filter_complex", "amix=inputs=%d:duration=longest:normalize=0,alimiter=limit=0.89:level=disabled" % len(parts)]
        r = subprocess.run(cmd + ["-c:a", "libopus", "-b:a", "192k", "-f", "ogg", dst], capture_output=True,
                           stdin=subprocess.DEVNULL, creationflags=NO_WINDOW, timeout=600)
        if r.returncode != 0 or not os.path.isfile(dst):
            raise OSError("ffmpeg: " + r.stderr.decode("utf-8", "replace")[-300:])
    finally:
        for path in parts.values():
            try:
                os.remove(path)
            except OSError:
                pass


# ------------------------------------------------------------------------------------------------ model
def sort_key(name):
    if name == CLUB_STATION:
        return "￿"                      # the collection of club mixes goes last
    n = name.lower()
    return n[4:] if n.startswith("the ") else n


def build_stations(items, found, cfg_names, unnamed_out=None):
    """-> {station: {"songs": [track], "jingles": [track]}}.

    items      scan items (dicts with "base", "streams", optional "cues")
    found      {stream id: (title, artist, station)} from the credits list
    cfg_names  {stream id: title} from the game config (no artist, no station)
    unnamed_out  optional dict that collects {station: [track]} of song-length streams that have no name at all

    A track is {"base", "idx", "sid", "title", "artist", "sec"}. The stations lie in the archive one after the
    other: an AWC without a station inherits it when the nearest AWCs before and after it agree."""
    items = sorted(items, key=lambda x: x["base"])
    runs, group_votes = [], {}
    for it in items:
        votes = {}
        for s in it["streams"]:
            hit = found.get(s["id"])
            if hit and credits.is_radio(hit[2]):
                votes[hit[2]] = votes.get(hit[2], 0) + 1
        if votes:
            st = max(votes, key=votes.get)
            runs.append((it["base"], st))
            gv = group_votes.setdefault(it.get("g", 0), {})
            gv[st] = gv.get(st, 0) + 1
    bases = [b for b, _s in runs]
    # a group (cluster of AWCs in the archive) that is almost entirely one station belongs to that station
    group_station = {}
    for g, gv in group_votes.items():
        total = sum(gv.values())
        top = max(gv, key=gv.get)
        if g and total >= 3 and gv[top] >= 0.85 * total:
            group_station[g] = top

    def inferred(it):
        import bisect
        i = bisect.bisect_left(bases, it["base"])
        before = runs[i - 1][1] if i > 0 else None
        after = runs[i][1] if i < len(runs) else None
        if before and before == after:
            return before
        return group_station.get(it.get("g", 0))

    out = {}

    def add(station, kind, it, s, title="", artist=""):
        out.setdefault(station, {"songs": [], "jingles": []})[kind].append(
            {"base": it["base"], "idx": s["i"], "sid": s["id"], "title": title, "artist": artist, "sec": s["sec"]})

    for it in items:
        if it.get("cues"):
            continue                                   # a whole station mix, not a single track
        st_inf = None
        for s in it["streams"]:
            sec, sid = s["sec"], s["id"]
            hit = found.get(sid)
            if hit and credits.is_radio(hit[2]):
                if SONG_MIN <= sec <= SONG_MAX:
                    add(hit[2], "songs", it, s, hit[0], hit[1])
                continue
            is_song, is_jingle = SONG_MIN <= sec <= SONG_MAX, JINGLE_MIN <= sec <= JINGLE_MAX
            if sid in found or not (is_song or is_jingle):
                continue
            if st_inf is None:
                st_inf = inferred(it) or ""
            if not st_inf:
                continue
            if sid in cfg_names and is_song:
                add(st_inf, "songs", it, s, cfg_names[sid], "")
            elif is_jingle:
                if sid in cfg_names:                         # a short stream that has a config name is a sound effect
                    continue                                 # ("zombieb_vehicle_effect_chain..."), station jingles have none
                add(st_inf, "jingles", it, s)
            elif unnamed_out is not None:                    # song-length stream without any name
                unnamed_out.setdefault(st_inf, []).append(
                    {"base": it["base"], "idx": s["i"], "sid": sid, "title": "", "artist": "", "sec": sec})
    return {k: v for k, v in sorted(out.items(), key=lambda kv: sort_key(kv[0])) if len(v["songs"]) >= MIN_SONGS}


def _name_key(name):
    return re.sub(r"[^a-z0-9]+", " ", name.lower()).strip()


CLUB_STATION = "Clubmixes"


def build_mixes(items, found, songs=()):
    """-> {station: {"songs": [track], "jingles": []}} for the long continuous mixes of the archive.

    A mix is a stream far longer than a song whose bank carries `trackid` markers. Its station is found in two ways:
    1. The markers hold the track numbers of single songs of the same station: the station that owns most of the songs it
       links to (at least 5 links, at least 70 % one station). It is listed as "<station> (Mix)" next to its songs.
    2. Without such links: the archive stores the folders of the stations in the alphabetical order of their internal names,
       so a mix that lies between the songs of station A and the songs of station B belongs to the station without any
       single song whose name sorts between A and B (there must be exactly one). That station IS the mix and keeps its name.
       A mix whose neighbours leave no such station (club music, DJ sets of venues) is not a radio station: all of these
       are played together as the station "Clubmixes" (to be removed again when they can be assigned).
    The mix is played like a one-song station: the programme just plays it over and over."""
    by_tid = {}
    for it in items:
        if it.get("tid") is not None and not it.get("cues"):
            by_tid.setdefault(it["tid"], []).append(it)
    ordered = sorted(items, key=lambda x: x["base"])
    owner = {}                                           # base -> station of the single songs found in that bank
    for it in ordered:
        for s in it["streams"]:
            if s["id"] in found and credits.is_radio(found[s["id"]][2]):
                owner[it["base"]] = found[s["id"]][2]
                break
    singles = {}
    for st in owner.values():
        singles[st] = singles.get(st, 0) + 1
    music = {}                                           # stations whose credits list real songs (talk radio lists shows)
    for s in songs:
        if credits.is_radio(s["station"]) and s["section"].upper() == "SONGS":
            music[s["station"]] = music.get(s["station"], 0) + 1
    no_songs = sorted(st for st, n in music.items() if n >= 5 and singles.get(st, 0) < 3)
    out = {}

    def add(name, it, s, title="Mix"):
        tr_ = {"base": it["base"], "idx": s["i"], "sid": s["id"], "title": title, "artist": "", "sec": s["sec"]}
        segs = []                                        # [[start second, title, artist]] from the markers of the mix
        for t_, v in it.get("cues") or ():
            hit = None
            for o in by_tid.get(v, ()):
                hit = next((found[x["id"]] for x in o["streams"] if x["id"] in found), None)
                if hit:
                    break
            segs.append([round(t_, 1), hit[0] if hit else "", hit[1] if hit else ""])
        if any(x[1] for x in segs):
            tr_["m"] = segs
        out.setdefault(name, {"songs": [], "jingles": []})["songs"].append(tr_)

    for pos, it in enumerate(ordered):
        if not it.get("cues"):
            continue
        votes = {}
        for _t, v in it["cues"]:
            for o in by_tid.get(v, ()):
                hit = next((found[s["id"]] for s in o["streams"] if s["id"] in found), None)
                if hit and credits.is_radio(hit[2]):
                    votes[hit[2]] = votes.get(hit[2], 0) + 1
                    break
        total = sum(votes.values())
        name = None
        if total >= 5 and max(votes.values()) >= 0.7 * total:
            name = max(votes, key=votes.get) + " (Mix)"
        else:
            before = next((owner[o["base"]] for o in reversed(ordered[:pos]) if o["base"] in owner), None)
            after = next((owner[o["base"]] for o in ordered[pos + 1:] if o["base"] in owner), None)
            if before and after:
                lo, hi = sorted((_name_key(before), _name_key(after)))
                between = [st for st in no_songs if lo < _name_key(st) < hi]
                if len(between) == 1:
                    name = between[0]
        if not name:
            continue
        for s in it["streams"]:
            if s["sec"] > SONG_MAX:
                add(name, it, s)
    out = {k: v for k, v in out.items() if len(v["songs"]) == 1}     # several candidates for one station: unclear, leave out
    kept = {tr_["base"] for v in out.values() for tr_ in v["songs"]}
    n = 0
    for it in ordered:                                   # every other long mix: club and DJ-venue music, played as one station
        longs = [s for s in it["streams"] if s["sec"] > SONG_MAX]
        if longs and it["base"] not in kept:
            n += 1                                       # (a bank with several long streams: the others are quiet crowd layers)
            add(CLUB_STATION, it, longs[0], "Club mix %d" % n)
    if CLUB_STATION in out:
        out[CLUB_STATION]["songs"].sort(key=lambda x: x["base"])
    return out


UNKNOWN_TRACK = "Unknown track"


def fill_unnamed(stations, unnamed, songs, found):
    """A station whose credits list more songs than were found may hold song-length streams without any name. When there are no
    more of them than songs still missing, they are very probably those songs: add them as "Unknown track". (With more
    candidates than missing songs some of them are something else, so none is added.)"""
    taken = {(v[0], v[1], v[2]) for v in found.values()}
    added = {}
    for name, st in stations.items():
        cand = unnamed.get(name, [])
        missing = sum(1 for s in songs if s["station"] == name and s["section"].upper() == "SONGS"
                      and (credits.display_title(s["title"]), s["artist"], s["station"]) not in taken)
        if cand and len(cand) <= missing:
            for tr_ in cand:
                st["songs"].append(dict(tr_, title=UNKNOWN_TRACK))
            added[name] = len(cand)
    return added


def make_index(rpf, pool, get_songs, status=None, progress=None):
    """Scan the archive, match the songs of the credits list, build the stations and save the index (radio_index.json).

    get_songs() is called after the scan and returns the credits songs. Returns the index, or None when nothing was found."""
    res = core.scan_files([rpf], progress=(lambda f, n, nt: progress(f * 0.7)) if progress else None)
    items = [it for c in res for it in c["items"]]
    if not items:
        return None
    if status:
        status(t("st_credits"), 0.72)
    songs = get_songs()
    ids = {s["id"] for it in items for s in it["streams"]}
    found = credits.match(songs, ids)
    if status:
        status(t("st_names"), 0.8)
    try:
        cfg_files = gamedata.config_files(rpf)
        cfg_names = gamecfg.resolve(gamecfg.strings_from_blobs(cfg_files)[0], ids)
    except (OSError, ValueError):
        cfg_names = {}
    # streams whose game name only resembles a title of the credits list ("IM_IN_LUV" ~ "I'm N Luv (Wit a Stripper)")
    similar = credits.match_names(songs, found, {i: n for i, n in cfg_names.items() if i not in found})
    found.update(similar)
    matched = dict(found)
    # the stations as the game config itself defines them: complete track lists, also for talk radio
    try:
        game = gamedata.read(rpf)
    except (OSError, ValueError):
        game = {}
    for sid, (title, artists, station) in gamedata.hits(game).items():
        if sid not in found:                                      # for the parts of the long mixes
            hit = credits.lookup(songs, station, title, artists)
            found[sid] = (hit or (gamecfg.pretty(title), ", ".join(gamecfg.pretty(a) for a in artists))) + (station,)
    try:
        rules = gamedata.read_rules(rpf)                      # what the game lets follow what, and how often
    except (OSError, ValueError):
        rules = {}
    try:
        news = gamedata.build_news(items, gamedata.read_news(rpf))
    except (OSError, ValueError):
        news = []
    if status:
        status(t("st_build"), 0.88)
    unnamed = {}
    stations = build_stations(items, found, cfg_names, unnamed)
    fill_unnamed(stations, unnamed, songs, found)
    stations.update(build_mixes(items, found, songs))
    built = gamedata.build(items, game, songs, matched, cfg_names, rules)
    theirs = {_tkey(j) for st in built.values() for j in st["jingles"]}     # jingles the config gives to a station
    for name, st in built.items():
        if not news:
            st.pop("news", None)
        if not st["jingles"] and "rules" not in st and name in stations:  # a bare playlist: keep the jingles found for it
            songs_ = {_tkey(x) for x in st["songs"]}
            st["jingles"] = [j for j in stations[name]["jingles"] if _tkey(j) not in songs_ | theirs]
        stations[name] = st                                       # replaces the guessed station of the same name
    for name, st in stations.items():
        for tr_ in st["songs"]:                                   # "Six Four Five" -> "6:45" with its artist
            if not tr_["artist"] and not tr_.get("parts") and not st.get("rules", {}).get("talkradio"):
                hit = credits.lookup(songs, name, tr_["title"], own_only=True)
                if hit:
                    tr_["title"], tr_["artist"] = hit
    add_venues(stations, items, rpf, songs, matched, cfg_names)
    adverts = gamedata.advert_keys(items, game)
    for st in stations.values():                        # an advert is never a jingle: it only runs when adverts are wanted
        if "rules" not in st:
            st["jingles"] = [j for j in st["jingles"] if (j["base"], j["idx"]) not in adverts]
    stations = dict(sorted(stations.items(), key=lambda kv: sort_key(kv[0])))
    try:
        spoken = awc_dj.collect(rpf, items, stations)            # the DJ's windows and lines of every song
    except (OSError, ValueError, struct.error):
        spoken = {}
    try:
        awc_dj.cues(rpf, stations)                               # where every song is cued in
    except (OSError, ValueError, struct.error):
        pass
    if status:
        status(t("st_beds"), 0.9)
    awc_dj.beds(rpf, stations, {it["base"]: it for it in items}, find_tool("ffmpeg"))
    try:
        podcasts = gamedata.build_podcasts(items, gamedata.read_podcasts(rpf))     # for the app: played on demand
    except (OSError, ValueError):
        podcasts = {}
    if status:
        status(t("st_titles"), 0.93)
    numbered = {it["base"]: it.get("tid") for it in items}
    runs = [[numbered.get(e["base"]) for e in st["songs"]] for st in podcasts.values()]
    wanted = texts.numbers(items) | {n for run in runs for n in texts.fill_gaps(run) if n is not None}
    shows = {}
    titles = texts.read_titles(rpf, wanted, shows)
    apply_titles(stations, podcasts, items, titles, songs, shows)
    awc_album.name_known(stations)                               # recognised by their sound
    album = awc_album.find(items, stations)                      # the soundtrack, for a playlist
    try:
        jukeboxes = gamedata.build_jukeboxes(items, gamedata.read_jukeboxes(rpf), found)    # playlists too
    except (OSError, ValueError):
        jukeboxes = {}
    if not any(st.get("news") for st in stations.values()):
        news = []
    used = {}
    for tr_ in ([x for st in list(stations.values()) + list(podcasts.values()) + list(jukeboxes.values())
                 for x in gamedata.tracks_of(st)] + news + album):
        for base, _idx in tr_.get("parts") or [(tr_["base"], tr_["idx"])]:
            used[base] = None
    by_base = {it["base"]: it for it in items}
    by_base.update(spoken)                                      # the speech containers of the DJ lines
    for st in stations.values():
        for line in awc_dj.station_lines(st):
            used[line["base"]] = None
    idx = {"fp": fingerprint(rpf, pool), "stations": stations, "podcasts": podcasts, "news": news, "album": album,
           "jukeboxes": jukeboxes, "items": {str(b): by_base[b] for b in used}}
    with open(index_path(), "w", encoding="utf-8") as f:
        json.dump(idx, f)
    return idx


def apply_titles(stations, podcasts, items, titles, songs, shows=None):
    """Names from the game's own table (awc_texts), by the track number every recording carries: songs that had no or
    another name, the parts of the long mixes, the titles of the podcast episodes and (from `shows`) the name of a show
    its spoken parts belong to. `titles` is empty when there is no data.rpf next to the archive: then everything stays
    as it is."""
    if not titles:
        return
    by_base = {it["base"]: it for it in items}
    for name, st in stations.items():
        station = name[:-6] if name.endswith(" (Mix)") else name
        for tr_ in st.get("talk", []) + st["jingles"]:
            number = (by_base.get(tr_["base"]) or {}).get("tid")
            if shows and number in shows:
                tr_["title"] = texts.pretty(shows[number])
        if st.get("rules", {}).get("talkradio"):                  # its items are shows, named after their streams
            continue
        for tr_ in st["songs"]:
            it = by_base.get(tr_["base"])
            if tr_.get("parts") or not it:
                continue
            if it.get("cues"):                                    # a long mix: every marker starts a part
                old, parts = tr_.get("m") or [], []
                for k, (at, number) in enumerate(it["cues"]):
                    if number in titles:
                        title, artist = texts.spell(*titles[number], songs, station)
                    else:
                        title, artist = old[k][1:3] if k < len(old) else ("", "")
                    parts.append([round(at, 1), title, artist])
                if any(p[1] for p in parts):
                    tr_["m"] = parts
            elif it.get("tid") in titles and not texts.agrees(tr_["title"], tr_["artist"], titles[it["tid"]]):
                tr_["title"], tr_["artist"] = texts.spell(*titles[it["tid"]], songs, station)
    for st in podcasts.values():
        run = texts.fill_gaps([(by_base.get(e["base"]) or {}).get("tid") for e in st["songs"]])
        for episode, number in zip(st["songs"], run):
            if number in titles:
                episode["name"] = titles[number][0]


def add_venues(stations, items, rpf, songs, found, cfg_names):
    """Places of the game that play their own music become stations: venues with a playlist, and clubs whose DJ set
    leaves the "Clubmixes" collection (that keeps the mixes which belong to no known venue)."""
    try:
        sets, playlists = gamedata.read_venues(rpf)
        clubs = gamedata.build_clubs(items, sets)
        stations.update(gamedata.build_venues(items, playlists, songs, found, cfg_names))
    except (OSError, ValueError):
        return
    used = {base for st in clubs.values() for tr_ in st["songs"] for base, _i in tr_.get("parts") or [(tr_["base"], tr_["idx"])]}
    mixes = stations.get(CLUB_STATION)
    if mixes:
        left = [tr_ for tr_ in mixes["songs"] if tr_["base"] not in used]
        for n, tr_ in enumerate(left, 1):
            tr_["title"] = "Club mix %d" % n if len(left) > 1 else "Club mix"
        if left:
            mixes["songs"] = left
        else:
            del stations[CLUB_STATION]
    stations.update(clubs)


DAY = 86400.0
FADE = 3.0                                 # standard seconds of crossfade between two songs
FADE_MAX = 12
LEAD = 0.4                                 # ffplay needs about this long to start; its start position is moved on by it
SHAPES = ("tri", "qsin")                   # the shapes of a fade as FFmpeg names them: straight, equal power
TAIL = 0.3                                 # an item that is not faded out may play this much longer than scheduled
AD_AFTER = (540, 361)                      # with adverts: a break after 9 to 15 minutes of programme (540 + 0..360 s)
DJ_INTRO, DJ_OUTRO, DJ_BEFORE_ADS = 50, 35, 70      # per cent: how often the DJ talks over an intro, an outro, into a break
SPOKEN_FROM = 25.0                         # seconds: a station's longer spoken item is talk, a shorter one a jingle
# what the listener can switch on and off, besides the songs and a talk station's shows: adverts, the news, the DJ's
# talk between the songs, other talk and show segments, jingles and station idents
CONTENT = ("ads", "news", "dj", "talk", "jingles")
CONTENT_DEFAULT = ("dj", "jingles")


def content_set(value):
    """The switched-on kinds: True everything, False or None the standard ones, else the names given."""
    if value is True:
        return frozenset(CONTENT)
    if value is False or value is None:
        return frozenset(CONTENT_DEFAULT)
    return frozenset(x for x in value if x in CONTENT)


def hour_of(now):
    """The hour of the listener's clock as the game's curves are asked for it: 0.0, 0.5, ... 23.5. The game's clock runs
    much faster than a real one, so an item there carries it across a change from day to night; counting in
    half hours keeps that: a night show does not open shortly before its time only to close again."""
    lt = time.localtime(math.floor(now))
    return lt.tm_hour + (0.5 if lt.tm_min >= 30 else 0.0)


def curve_value(curve, x):
    """A curve of the rules at x: straight lines between [x, y] points, or a table by the number of items in a row."""
    if not isinstance(curve[0], list):
        return curve[min(max(int(x) - 1, 0), len(curve) - 1)]
    if x < curve[0][0]:
        return curve[0][1]
    i = 0
    while i + 1 < len(curve) and curve[i + 1][0] <= x:
        i += 1
    if i + 1 == len(curve):
        return curve[i][1]
    (x0, y0), (x1, y1) = curve[i], curve[i + 1]
    return y0 + (y1 - y0) * (x - x0) / (x1 - x0)


def segment_at(tr_, pos):
    """[start, title, artist] of the part of a mix that is playing at `pos` seconds (tr_["m"] holds the parts), or None."""
    m = tr_.get("m")
    if not m:
        return None
    k = bisect.bisect_right([x[0] for x in m], pos) - 1
    return m[k] if k >= 0 else None


def _tkey(tr_):
    """Identifies an item; the same as awc_android.track_key (the programme hashes it)."""
    parts = tr_.get("parts")
    if tr_.get("cut"):
        return "%s_%sc%d" % (tr_["base"], tr_["idx"], int(tr_["cut"][0]))
    if tr_.get("stems"):
        return "%s_%ss%d" % (tr_["base"], tr_["idx"], len(tr_["stems"]))
    return "%s_%s" % (tr_["base"], tr_["idx"]) + ("x%d" % len(parts) if parts else "")


def _is_show(tr_):
    """A talk show (made of parts); a club's DJ set is made of parts too but counts as music."""
    return bool(tr_.get("parts")) and not tr_.get("set")


def _h(*parts):
    """Stable hash (identical on every machine and Python version, unlike random.shuffle)."""
    return zlib.crc32("|".join(str(p) for p in parts).encode("utf-8"))


def is_speech(category, kind):
    """Somebody talks: such an item is never faded. (The other items besides songs are jingles.)"""
    return kind in ("talk", "ad", "news") or category.startswith(("dj_banter", "show"))


def switches_of(category, kind, talk_radio):
    """The switches an item of this category and kind needs, all of them, to go on air; "song" and "show" are always on.
    The DJ coming back from the adverts or the news needs the break itself as well."""
    if kind == "song":
        return frozenset(("song",))
    if kind in ("ad", "news"):
        return frozenset(("ads" if kind == "ad" else "news",))
    if talk_radio:
        return frozenset(("jingles" if kind == "jingle" else "show",))
    if category.startswith("dj_banter"):
        after = {"dj_banter_from_ads": ("ads",), "dj_banter_from_news": ("news",)}.get(category, ())
        return frozenset(("dj",) + after)
    if category.startswith("show") or category in gamedata.TALK_CATEGORIES:
        return frozenset(("talk",))
    return frozenset(("talk" if kind == "talk" else "jingles",))


class Schedule:
    """The programme of one station, a pure function of the station and the UTC clock.

    Every UTC day gets its own order and is filled from 00:00:00 UTC onwards. Nothing random and nothing stored (every
    choice is a hash of station, day and place), so everybody with the same game files and the same clock hears the same
    item at the same second. The item that would cross midnight UTC is cut there.

    How one item hands over to the next is part of the timetable. A station with the game's rules is mixed as they say
    (rules["mix"]): by the category of the item that ends and of the one that follows, the first may end a little early
    and fade out, the second starts before that end and may fade in; a song is placed so that its cue-in point
    (track["cue"]) lands there. Where the rules say nothing, items follow back to back.

    Only music is faded, though: what is spoken (see is_speech) never is, and a jingle only where it meets something
    spoken or another jingle, not where it meets a song. Instead a song steps back while something is said over it, see
    talk_over().

    Without them two songs that follow each other overlap by `fade` seconds (a crossfade like on a real radio) and
    nothing else does; listeners then hear the same only with the same crossfade (standard: FADE).

    Under the DJ's talk a station with music beds (station["beds"]) plays one of them, see bed_of().

    A station that brings the game's programme rules (station["rules"]) follows them: after an item of one category the
    rules weigh which categories may follow, by the seconds since each was last heard, the number of its items in a row
    and the hour of the listener's clock (so a night show comes at night; listeners in one time zone hear the same). Which
    kinds of content go on air is the listener's choice (content, see CONTENT): the rules run as in the game, and what is
    switched off is stepped over. Songs, and a talk station's shows, always play. Listeners hear the same only with the
    same switches.

    A station without rules plays its songs in a shuffled order with a jingle after every 2-4 songs.

    With the DJ switched on, voices() says what the DJ says over an item; that changes nothing in the timetable."""

    def __init__(self, name, station, content=False, fade=FADE, news=()):
        self.name = name
        self.fade = min(float(FADE_MAX), max(0.0, float(fade)))
        self.talk = any(_is_show(s) for s in station["songs"])        # items that are whole talk shows: never faded
        self.songs = sorted(station["songs"], key=_tkey)
        self.jingles = sorted(station["jingles"], key=_tkey)
        self.rules = station.get("rules")
        self.mix = self.rules.get("mix") if self.rules else None      # the game's mixing; None: the plain crossfade
        self.beds = sorted(station.get("beds", []), key=_tkey)
        self.on = content_set(content)
        self.toads = station.get("toads", [])                          # the DJ's lines into an advert break
        self.tonews = station.get("tonews", [])                        # ... and into the news
        self.pools, self.hosted = {}, set()
        self.enabled = self.on | {"song", "show"}                      # what may go on air
        if self.rules:
            self._gather(station, news)
        self.days = {}

    def _gather(self, station, news):
        """The recordings of every category of the rules, each with its kind and with the switch it belongs to."""
        tracks = {_tkey(x): x for x in station["songs"] + station["jingles"] + station.get("talk", []) + station.get("ads", [])}
        flagged = set(self.rules.get("ads", ()))
        talk_radio = bool(self.rules.get("talkradio"))

        def entry(category, key):
            if category in gamedata.SONG_CATEGORIES:
                kind = "song"
            elif category == "advert" or key in flagged:
                kind = "ad"
            else:
                kind = "talk" if category in gamedata.TALK_CATEGORIES or tracks[key]["sec"] > SPOKEN_FROM else "jingle"
            return kind, tracks[key], switches_of(category, kind, talk_radio)
        pools = {c: [entry(c, k) for k in keys if k in tracks] for c, keys in self.rules["pools"].items()}
        if station.get("news") and news:
            pools["news"] = [("news", x, frozenset(("news",))) for x in sorted(news, key=_tkey)]
        self.pools = {c: v for c, v in pools.items() if v}
        if "showintro_night" in self.rules["pools"]:           # a night show has a host of its own
            self.hosted = {k for c in ("music_night", "music_night2") for k in self.rules["pools"].get(c, ())}

    def _day(self, d):
        """-> ([start offsets], [[kind, track, fade_in, fade_out, seconds on air]]) of UTC day number d.

        A fade is None or (second in the item at which it starts, its length, its shape)."""
        if d not in self.days:
            made = self._ruled_day(d) if self.rules else self._plain_day(d)
            if len(self.days) > 4:
                self.days.clear()
            self.days[d] = made
        return self.days[d]

    def _mixing(self, d, step, before, after):
        """[weight, move, fade, shape, start, fade, shape] as the rules mix the end of a `before` item with an `after`
        item (milliseconds, see gamedata.parse_rules), or None."""
        by = self.mix.get(before, {})
        found = by.get(after) or by.get("")
        if not found:
            return None
        at = _h(self.name, d, "mix", step) % sum(v[0] for v in found)
        for values in found:
            at -= values[0]
            if at < 0:
                break
        return values

    def _add(self, starts, entries, kind, tr_, d=0, before_category="", category=""):
        """Put an item behind the last one; False when it would start after the day."""
        sec = max(1.0, tr_["sec"])
        start, fade_in = 0.0, None
        if entries:
            last = entries[-1]
            before = last[4]
            began = starts[-1]
            start, play, fade_out = began + before, before, None
            if self.mix is not None:
                values = self._mixing(d, len(entries), before_category, category)
                if values:
                    _w, move, out_ms, out_shape, start_ms, in_ms, in_shape = values
                    end = began + max(0.5 * before, before + move / 1000.0)
                    cue = tr_.get("cue", 0.0)
                    # never more than half of either item over the other, and never before the one that ends has begun
                    lead = max(start_ms / 1000.0, -0.5 * sec)
                    start = max(end + lead - cue, began + max(1.0, 0.5 * before))
                    play = end - began
                    if out_ms > 0:
                        length = min(out_ms / 1000.0, play)
                        fade_out = (play - length, length, out_shape)
                    if in_ms > 0:
                        fade_in = (cue, min(in_ms / 1000.0, 0.5 * sec), in_shape)
                    # what is said is heard whole: no fade-out or fade-in for it, nor for a jingle against a song
                    said = is_speech(before_category, last[0]), is_speech(category, kind)
                    if last[0] != "song" and (kind == "song" or said[0]):
                        fade_out = None
                    if kind != "song" and (last[0] == "song" or said[1]):
                        fade_in = None
            elif kind == "song" and last[0] == "song" and not self.talk:        # crossfade only from song to song
                overlap = min(self.fade, 0.25 * before, 0.25 * sec)
                if overlap > 0:
                    start = began + before - overlap
                    fade_out, fade_in = (before - overlap, overlap, 1), (0.0, overlap, 1)
            if start >= DAY:
                return False
            last[3], last[4] = fade_out, play
        starts.append(start)
        entries.append([kind, tr_, fade_in, None, sec])
        return True

    def _plain_day(self, d):
        name = self.name
        starts, entries = [], []
        deck, npass, last_song, last_jingle, jn = [], 0, None, None, 0
        count, target = 0, 2 + _h(name, d, "target", 0) % 3
        while True:
            if self.jingles and "jingles" in self.on and count >= target:
                jn += 1
                count, target = 0, 2 + _h(name, d, "target", jn) % 3
                pool = [j for j in self.jingles if j is not last_jingle] or self.jingles
                last_jingle = tr_ = pool[_h(name, d, "jingle", jn) % len(pool)]
                kind = "jingle"
            else:
                if not deck:
                    npass += 1
                    deck = sorted(self.songs, key=lambda s: _h(name, d, npass, _tkey(s)), reverse=True)
                    if len(deck) > 1 and deck[-1] is last_song:         # no repeat across two passes
                        deck[-1], deck[0] = deck[0], deck[-1]
                last_song = tr_ = deck.pop()
                count += 1
                kind = "song"
            if not self._add(starts, entries, kind, tr_):
                return starts, entries

    def _next_category(self, d, step, current, run, heard, now, hour, allowed=None):
        """The category that follows, as the rules weigh them at second `now` of the day."""
        table = self.rules["table"]

        def value(factor):
            if not isinstance(factor, list):
                return factor
            what, category, curve = factor
            if what == "h":
                return curve_value(curve, hour)
            if what == "s":                                   # seconds since it was last heard
                return curve_value(curve, now - heard.get(category, -1e9))
            return curve_value(curve, run if category == current else 0)

        def weigh(rows):
            found = []
            for follower, factors in rows:
                if follower in self.pools and (allowed is None or follower in allowed):
                    weight = 1.0
                    for factor in factors:
                        weight *= value(factor)
                        if weight <= 0:
                            break
                    if weight > 0:
                        found.append((follower, weight))
            return found
        found = weigh(table[current]) if current in table else []
        found = found or weigh(table.get("", []))
        if not found:                                          # nothing is allowed: music (else whatever there is)
            for category in ("music", "music_night", "music_dj2"):
                if category in self.pools and (allowed is None or category in allowed):
                    return category
            ordered = sorted(self.pools if allowed is None else allowed)
            return ordered[_h(self.name, d, "any", step) % len(ordered)]
        at = _h(self.name, d, "next", step) / 4294967296.0 * sum(w for _c, w in found)
        for category, weight in found:
            at -= weight
            if at < 0:
                return category
        return found[-1][0]

    def _ruled_day(self, d):
        name = self.name
        history, sequence = self.rules.get("history", {}), set(self.rules.get("sequence", ()))
        heard = {}                                             # category -> second of the day at which it last ended
        for rows in self.rules["table"].values():
            for _follower, factors in rows:
                for f in factors:                              # the day begins in the middle of a programme
                    if isinstance(f, list) and f[0] == "s":
                        heard[f[1]] = -float(_h(name, d, "heard", f[1]) % 3600)
        starts, entries = [], []
        recent, place = {}, {}                                 # category -> keys just heard / the next in its order
        current, run, previous = "", 0, ""
        aired = ""                                             # the category of the last item that went on air
        now, step, passed = 0.0, 0, 0
        while self.pools:
            # after a long row of things that are switched off, only what may go on air is asked for
            allowed = {c for c, v in self.pools.items() if any(x[2] <= self.enabled for x in v)} if passed >= 20 else None
            if allowed is not None and not allowed:
                break
            category = self._next_category(d, step, current, run, heard, now, hour_of(d * DAY + now), allowed)
            pool = self.pools[category]
            if allowed is not None:
                pool = [x for x in pool if x[2] <= self.enabled]
            if category in sequence:
                at = place.get(category)
                if at is None:
                    at = _h(name, d, "order", category) % len(pool)
                kind, tr_, what = pool[at % len(pool)]
                place[category] = at + 1
            else:
                keep = min(history.get(category, len(pool) * 2 // 3), len(pool) - 1)
                last = recent.setdefault(category, [])
                free = [x for x in pool if _tkey(x[1]) not in last]
                free = [x for x in free if _tkey(x[1]) != previous] or free
                kind, tr_, what = free[_h(name, d, "item", category, step) % len(free)]
                last.append(_tkey(tr_))
                del last[:max(0, len(last) - keep)]
            step += 1
            if not what <= self.enabled:                       # switched off: the rules go on past it
                passed += 1
            else:
                passed = 0
                if not self._add(starts, entries, kind, tr_, d, aired, category):
                    break
                now = starts[-1] + max(1.0, tr_["sec"])
                previous, aired = _tkey(tr_), category
                if now >= DAY:
                    break
            run = run + 1 if category == current else 1
            current = category
            heard[category] = now
        return starts, entries

    def voices(self, item):
        """What the DJ says over an item of items_from(): [(second in the item, [bank position, stream, length])].

        Over a song the DJ talks in its marked intro (every second time) and outro (every third time); before an advert
        break or the news the line that leads into it replaces the outro. The same for everybody at the same second."""
        start, end, kind, tr_, fin, _fout = item
        dj = tr_.get("dj")
        if kind != "song" or not dj:
            return []
        h = _h(self.name, "dj", int(start), _tkey(tr_))
        out, length = [], end - start
        window = dj.get("i")
        if window and h % 100 < DJ_INTRO:
            line = window[2][(h >> 8) % len(window[2])]
            if window[0] >= (fin[0] + fin[1] if fin else 0.0) and window[0] + line[2] <= length:
                out.append((window[0], line))
        window = dj.get("o")
        if window:
            lines, chance = window[2], DJ_OUTRO
            if _tkey(tr_) not in self.hosted:                            # (not into a night show's breaks)
                following = self.items_from(start + 0.001, 2)[1][2]
                lead = self.toads if following == "ad" else self.tonews if following == "news" else []
                fit = [x for x in lead if x[2] <= window[1] - window[0] + 0.6]
                if fit:
                    lines, chance = fit, DJ_BEFORE_ADS
            if (h >> 16) % 100 < chance:
                line = lines[(h >> 20) % len(lines)]
                free = not out or window[0] >= out[0][0] + out[0][1][2] + 1.0
                if free and window[0] + line[2] <= length:
                    out.append((window[0], line))
        return out

    def talk_over(self, item, dj):
        """When something is said over a song by the items around it: [(from, to)] in seconds of the song - a jingle,
        advert, news or talk that overlaps it, and with dj what the DJ says over another song and still says over this
        one. The song steps back for it as it does for the DJ's lines over itself (voices())."""
        start, end, kind = item[:3]
        if kind != "song" or self.talk or (self.rules and self.rules.get("talkradio")):
            return []
        around, at = [], start
        for _ in range(2):                                    # the two items before it may still sound
            before = self.items_from(at - 0.001, 1)[0]
            if before[0] >= at:
                break
            around.append(before)
            at = before[0]
        around += self.items_from(start + 0.001, 4)[1:]
        out = []
        for other in around:
            if other[2] != "song":
                spans = [(other[0], other[1])]
            elif dj:
                spans = [(other[0] + at, other[0] + at + line[2]) for at, line in self.voices(other)]
            else:
                spans = []
            for a, b in spans:
                a, b = max(a, start), min(b, end)
                if b - a > 0.05:
                    out.append((a - start, b - start))
        return sorted(out)

    def bed_of(self, item):
        """The music bed under an item of items_from(), or None. The same for everybody at the same second."""
        start, _end, kind, tr_, _fin, _fout = item
        if not self.beds or not tr_.get("bed") or kind not in ("talk", "jingle"):
            return None
        return self.beds[_h(self.name, "bed", int(start), _tkey(tr_)) % len(self.beds)]

    def items_from(self, now, n):
        """The item that started last at UNIX time `now` and the n-1 after it:
        [(start, end, kind, track, fade_in, fade_out)]. end is when its audio ends (the item that crosses midnight
        UTC ends there). The next item may start before that end (they overlap) or a little after it."""
        import bisect
        d = int(now // DAY)
        starts, entries = self._day(d)
        i = max(0, bisect.bisect_right(starts, now - d * DAY) - 1)
        out = []
        while len(out) < n:
            if i >= len(entries):
                d, i = d + 1, 0
                starts, entries = self._day(d)
            kind, tr_, fin, fout, play = entries[i]
            end = min(starts[i] + play, DAY)
            out.append((d * DAY + starts[i], d * DAY + end, kind, tr_, fin, fout))
            i += 1
        return out


# ------------------------------------------------------------------------------------------------ app
class NeedCredits(Exception):
    pass


def fmt_time(sec):
    sec = max(0, int(sec))
    return "%d:%02d" % (sec // 60, sec % 60)


class RadioApp(tk.Tk):
    def __init__(self):
        super().__init__()
        awc_i18n.load_saved_lang()
        self.title(t("title"))
        self.geometry("1020x640")
        self.minsize(820, 520)
        self.configure(bg=BG)
        self.q = queue.Queue()
        self.cfg = load_settings()
        self.ffplay = find_tool("ffplay")
        self.ffmpeg = find_tool("ffmpeg")                     # only needed to mix the DJ into the songs
        self.index = None
        self.stations = {}
        self.cards = {}
        self.podcast = None             # the podcast that is shown instead of a station, or None
        self.pod_panel = None
        self.music_open = False         # True while the On-Demand Music panel is open
        self.music_panel = None
        self.sched_cache = {}           # (station, tuple(content), fade) -> Schedule
        self.live_list = bool(self.cfg.get("live_list", True))
        self.last_live_refresh = 0.0
        self.logo_refs = []
        self.station = None
        self.sched = None
        self.upcoming = []              # [(kind, track)] that follow the current item
        self.cur = None                 # (kind, track)
        self.cur_item = None            # the same as a schedule item (start, end, kind, track, fade_in, fade_out)
        self.old = []                   # [(proc, end)]: earlier items that are still fading out
        self.cur_start = 0.0           # UNIX times of the scheduled start / end of the current item
        self.cur_end = 0.0
        self.started = 0.0              # when ffplay was last launched
        self.proc = None
        self.state = "idle"             # idle | loading | playing | paused
        self.pos = 0.0
        self.fail_count = 0
        self.want = queue.Queue()       # tracks to extract
        self.ready = {}                 # key -> path
        self.baked = set()                 # ... of them those that carry the DJ and the music's shape
        self.pending_html = None
        self.display_font = ui.load_display_font()
        self._style()
        self._build()
        self.after(10, lambda: ui.apply_dwm_dark_titlebar(self, BG))
        threading.Thread(target=self._prepare_loop, daemon=True).start()
        self.protocol("WM_DELETE_WINDOW", self._close)
        self.bind("<space>", self._on_space_key)
        self.bind("<i>", self._on_info_key)
        self.bind("<Escape>", lambda _e: self.meta_drawer.close() if hasattr(self, "meta_drawer") and self.meta_drawer.is_open else None)
        self.bind("<Alt-Left>", lambda _e: self._on_step_key(-1))
        self.bind("<Alt-Right>", lambda _e: self._on_step_key(1))
        self.after(100, self._poll)
        self.after(250, self._tick)
        self.after(50, self._startup)

    # -------------------------------------------------------------------------------- ui
    def _style(self):
        ui.configure_style(self)

    def _build(self):
        self.setup = tk.Frame(self, bg=BG)
        self.radio = tk.Frame(self, bg=BG)
        self._build_setup()
        self._build_radio()

    def _build_setup(self):
        f = tk.Frame(self.setup, bg=BG)
        f.place(relx=0.5, rely=0.45, anchor="center")
        tk.Label(f, text=t("title"), bg=BG, fg=ACCENT, font=("Segoe UI", 28, "bold")).pack(anchor="w")
        tk.Label(f, text=t("setup_title"), bg=BG, fg=FG, font=("Segoe UI", 14)).pack(anchor="w", pady=(0, 6))
        tk.Label(f, text=t("setup_intro"), bg=BG, fg=DIM, wraplength=620, justify="left").pack(anchor="w", pady=(0, 14))
        self.var_rpf = tk.StringVar(value=self.cfg.get("rpf", ""))
        self.var_pool = tk.StringVar(value=self.cfg.get("pool", ""))
        for label, var, kind in ((t("lbl_rpf"), self.var_rpf, "rpf"), (t("lbl_pool"), self.var_pool, "pool")):
            ttk.Label(f, text=label, style="Dim.TLabel").pack(anchor="w")
            row = tk.Frame(f, bg=BG)
            row.pack(fill="x", pady=(0, 10))
            ttk.Entry(row, textvariable=var, width=70).pack(side="left", fill="x", expand=True)
            ttk.Button(row, text=t("btn_browse"), command=lambda v=var, k=kind: self._browse(v, k)).pack(side="left", padx=(8, 0))
        self.btn_start = ttk.Button(f, text=t("btn_start"), style="Accent.TButton", command=self._start_clicked)
        self.btn_start.pack(anchor="w", pady=(6, 10))
        self.setup_bar = ttk.Progressbar(f, maximum=1.0, length=620)
        self.setup_bar.pack(anchor="w")
        self.setup_status = tk.Label(f, text="", bg=BG, fg=DIM, wraplength=620, justify="left")
        self.setup_status.pack(anchor="w", pady=(6, 0))

    def _build_radio(self):
        top = tk.Frame(self.radio, bg=PANEL)
        top.pack(fill="x")
        tk.Label(top, text=t("title"), bg=PANEL, fg=FG, font=(self.display_font, 18), pady=6).pack(side="left", padx=(16, 10), pady=4)
        ttk.Button(top, text=t("btn_settings"), command=self._show_setup).pack(side="right", padx=8, pady=6)
        ttk.Button(top, text=t("btn_rescan"), command=lambda: self._start_clicked(force=True)).pack(side="right")
        ttk.Button(top, text=t("btn_android"), command=self._android).pack(side="right", padx=8)
        self.btn_ondemand = ttk.Button(top, text=t("btn_ondemand"), command=self._open_music)
        self.btn_ondemand.pack(side="right", padx=(0, 4))
        self.btn_view = ttk.Button(top, text=t("btn_view_compact" if self.live_list else "btn_view_live"),
                                   command=self._toggle_live_list)
        self.btn_view.pack(side="right", padx=(0, 4))
        chosen = content_set(self.cfg.get("content", bool(self.cfg.get("ads", False))))   # (older settings: one switch)
        self.var_content = {k: tk.BooleanVar(value=k in chosen) for k in CONTENT}
        self.btn_content = ttk.Menubutton(top, text=t("btn_content"))
        menu = tk.Menu(self.btn_content, tearoff=False, bg=PANEL, fg=FG, activebackground=CARD_SEL, activeforeground=FG,
                       selectcolor=FG, borderwidth=0)
        for key in CONTENT:
            menu.add_checkbutton(label=t("c_" + key), variable=self.var_content[key], command=self._content_changed)
        self.btn_content["menu"] = menu
        self.btn_content.pack(side="right", padx=8)
        self._update_content_label()
        self.var_dj = tk.BooleanVar(value=bool(self.cfg.get("dj", False)))           # the DJ's intros and outros: off too
        ttk.Checkbutton(top, text=t("chk_dj"), variable=self.var_dj, command=self._toggle_dj).pack(side="right", padx=(8, 0))
        self.box_fade = ttk.Combobox(top, state="readonly", width=5,                  # between two songs: off or 1-12 s
                                     values=[t("fade_off")] + [t("fade_s", n=n) for n in range(1, FADE_MAX + 1)])
        self.box_fade.current(self._fade())
        self.box_fade.pack(side="right")
        self.box_fade.bind("<<ComboboxSelected>>", self._fade_chosen)
        tk.Label(top, text=t("lbl_fade"), bg=PANEL, fg=FG).pack(side="right", padx=(8, 4))
        body = tk.Frame(self.radio, bg=BG)
        body.pack(fill="both", expand=True)
        left = tk.Frame(body, bg=BG, width=390)
        left.pack(side="left", fill="y")
        left.pack_propagate(False)
        self.canvas = tk.Canvas(left, bg=BG, highlightthickness=0)
        sb = ttk.Scrollbar(left, orient="vertical", command=self.canvas.yview)
        self.canvas.configure(yscrollcommand=sb.set)
        sb.pack(side="right", fill="y")
        self.canvas.pack(side="left", fill="both", expand=True)
        self.list_frame = tk.Frame(self.canvas, bg=BG)
        self.canvas.create_window((0, 0), window=self.list_frame, anchor="nw", tags="lf")
        self.list_frame.bind("<Configure>", lambda e: self.canvas.configure(scrollregion=self.canvas.bbox("all")))
        self.canvas.bind("<Configure>", lambda e: self.canvas.itemconfigure("lf", width=e.width))
        self.left = left
        self.canvas.bind_all("<MouseWheel>", self._on_mousewheel)

        right = tk.Frame(body, bg=BG)
        right.pack(side="left", fill="both", expand=True)
        self.body, self.right = body, right

        # Station-tinted gradient header banner (native Canvas items = 100% true alpha transparency over gradient)
        self.banner = ui.GradientBanner(right, top_color="#262048", bottom_color=BG, height=248)
        self.banner.pack(fill="x")
        self._big_img_ref = None
        self._big_img_id = self.banner.create_image(32, 36, anchor="nw")
        self._txt_station = self.banner.create_text(216, 42, anchor="nw", text=t("tune"), fill=FG,
                                                    font=(self.display_font, 32))
        self._txt_kind = self.banner.create_text(216, 102, anchor="nw", text="", fill=ACCENT,
                                                 font=("Segoe UI", 9, "bold"))
        self._txt_title = self.banner.create_text(216, 124, anchor="nw", text="", fill=FG,
                                                  font=("Segoe UI", 17, "bold"), width=480)
        self._txt_artist = self.banner.create_text(216, 174, anchor="nw", text="", fill=DIM,
                                                   font=("Segoe UI", 12))
        self.banner.bind("<Configure>", self._on_banner_resize, add="+")

        inner = tk.Frame(right, bg=BG)
        inner.pack(fill="both", expand=True, padx=28, pady=(10, 16))
        bar = tk.Frame(inner, bg=BG)
        bar.pack(fill="x", pady=(6, 8))
        self.lbl_pos = tk.Label(bar, text="0:00", bg=BG, fg=DIM, width=5, font=("Segoe UI", 9))
        self.lbl_pos.pack(side="left")
        self.bar = ui.SeekBar(bar, bg=BG, track=ui.RAISED, fill=ACCENT, interactive=False, height=18)
        self.bar.pack(side="left", fill="x", expand=True, padx=8)
        self.lbl_len = tk.Label(bar, text="0:00", bg=BG, fg=DIM, width=5, font=("Segoe UI", 9))
        self.lbl_len.pack(side="left")
        ctl = tk.Frame(inner, bg=BG)
        ctl.pack(fill="x", pady=10)
        ttk.Button(ctl, text="⏮", width=3, command=lambda: self._step_station(-1)).pack(side="left", padx=(0, 6))
        self.btn_play = ttk.Button(ctl, text=t("btn_pause"), style="Accent.TButton", command=self._toggle)
        self.btn_play.pack(side="left")
        ttk.Button(ctl, text="⏭", width=3, command=lambda: self._step_station(1)).pack(side="left", padx=(6, 0))
        ttk.Label(ctl, text=t("lbl_volume"), style="Dim.TLabel").pack(side="left", padx=(24, 8))
        self._vol_val = float(self.cfg.get("vol", 80))
        self.vol_bar = ui.SeekBar(ctl, bg=BG, track=ui.RAISED, fill=ACCENT, interactive=True,
                                  on_change=self._vol_slider_changed, width=140, height=20)
        self.vol_bar.set(self._vol_val / 100.0)
        self.vol_bar.pack(side="left")
        ttk.Button(ctl, text="ⓘ", width=3, command=self.toggle_meta).pack(side="right")

        class _VolProxy:
            def __init__(self_p, app):
                self_p._app = app
            def get(self_p):
                return self_p._app._vol_val
            def set(self_p, v):
                self_p._app._vol_val = max(0.0, min(100.0, float(v)))
                self_p._app.vol_bar.set(self_p._app._vol_val / 100.0)

        self.vol = _VolProxy(self)
        self.lbl_next = tk.Label(inner, text="", bg=BG, fg=FG, font=("Segoe UI", 10), anchor="w")
        self.lbl_next.pack(fill="x", pady=(10, 0))
        tk.Label(inner, text=t("sync_hint"), bg=BG, fg=DIM, font=("Segoe UI", 9), anchor="w",
                 wraplength=620, justify="left").pack(fill="x", pady=(4, 12))

        # Live EPG / Programme schedule table for the selected station
        epg_head = tk.Frame(inner, bg=BG)
        epg_head.pack(fill="x", pady=(2, 6))
        tk.Label(epg_head, text=t("epg_header"), bg=BG, fg=FG, font=("Segoe UI", 11, "bold"), anchor="w").pack(side="left")
        epg_box = tk.Frame(inner, bg=BG)
        epg_box.pack(fill="both", expand=True)
        epg_cols = ("time", "kind", "title", "artist", "len")
        self.epg_tree = ttk.Treeview(epg_box, columns=epg_cols, show="headings", style="Modern.Treeview", selectmode="browse")
        self.epg_tree.heading("time", text=t("epg_time"), anchor="w")
        self.epg_tree.heading("kind", text=t("epg_type"), anchor="w")
        self.epg_tree.heading("title", text=t("epg_title"), anchor="w")
        self.epg_tree.heading("artist", text=t("epg_artist"), anchor="w")
        self.epg_tree.heading("len", text=t("epg_len"), anchor="e")
        self.epg_tree.column("time", width=84, anchor="w", stretch=False)
        self.epg_tree.column("kind", width=84, anchor="w", stretch=False)
        self.epg_tree.column("title", width=260, anchor="w", stretch=True)
        self.epg_tree.column("artist", width=200, anchor="w", stretch=True)
        self.epg_tree.column("len", width=80, anchor="e", stretch=False)
        epg_sb = ttk.Scrollbar(epg_box, orient="vertical", command=self.epg_tree.yview)
        self.epg_tree.configure(yscrollcommand=epg_sb.set)
        epg_sb.pack(side="right", fill="y")
        self.epg_tree.pack(side="left", fill="both", expand=True)
        self.epg_tree.tag_configure("live", foreground=ACCENT)
        self.epg_tree.tag_configure("dim", foreground=DIM)
        self._epg_cache_rows = None
        self._awc_meta_cache = {}
        self.meta_drawer = ui.MetadataDrawer(body, target_width=410, display_font=self.display_font)
        self.status = tk.Label(self.radio, text="", bg=PANEL, fg=DIM, font=("Segoe UI", 9), anchor="w", padx=12, pady=4)
        self.status.pack(fill="x", side="bottom")

    def _android(self):
        """Dialog that writes the station packs (.radiopak) for the Android app."""
        if not self.stations or not self.index:
            return
        try:
            import awc_android  # noqa: PLC0415
        except ImportError as e:
            messagebox.showerror(t("title"), t("err_generic", e=e))
            return
        awc_android.open_dialog(self)

    def _show_setup(self):
        self._stop()
        self._close_podcasts()
        self.radio.pack_forget()
        self.setup.pack(fill="both", expand=True)

    def _show_radio(self):
        self.setup.pack_forget()
        self.radio.pack(fill="both", expand=True)

    # -------------------------------------------------------------------------------- setup flow
    def _browse(self, var, kind):
        init = os.path.dirname(var.get()) if var.get() else ""
        if kind == "rpf":
            p = filedialog.askopenfilename(title=t("lbl_rpf"), initialdir=init or None, filetypes=[("RPF", "*.rpf"), ("*", "*.*")])
        else:
            p = filedialog.askopenfilename(title=t("lbl_pool"), initialdir=init or None, filetypes=[("TTPF", "*.ttpf"), ("*", "*.*")])
        if p:
            var.set(os.path.normpath(p))
            if kind == "rpf" and not self.var_pool.get().strip():
                guess = icons.find_pool(p)
                if guess:
                    self.var_pool.set(guess)

    def _startup(self):
        if not self.ffplay:
            messagebox.showwarning(t("title"), t("err_ffplay"))
        rpf, pool = self.cfg.get("rpf", ""), self.cfg.get("pool", "")
        if rpf and os.path.isfile(rpf):
            idx = load_index(rpf, pool)
            if idx:
                self._open_index(idx, pool, background_icons=True)
                return
        self.setup.pack(fill="both", expand=True)

    def _start_clicked(self, force=False):
        rpf, pool = self.var_rpf.get().strip(), self.var_pool.get().strip()
        if force and self.radio.winfo_ismapped():
            rpf, pool = self.cfg.get("rpf", rpf), self.cfg.get("pool", pool)
            self._show_setup()
        if not os.path.isfile(rpf):
            messagebox.showerror(t("title"), t("err_rpf"))
            return
        if pool and not os.path.isfile(pool):
            pool = ""
        self.cfg.update({"rpf": rpf, "pool": pool})
        save_settings(self.cfg)
        if not force:
            idx = load_index(rpf, pool)
            if idx:
                self._open_index(idx, pool, background_icons=True)
                return
        self.btn_start.config(state="disabled")
        self._setup_status(t("st_scan"), 0)
        threading.Thread(target=self._setup_worker, args=(rpf, pool, self.pending_html), daemon=True).start()

    def _setup_status(self, text, frac=None):
        self.setup_status.config(text=text)
        if frac is not None:
            self.setup_bar["value"] = frac

    def _load_credits(self, html_path):
        if html_path:
            with open(html_path, "r", encoding="utf-8", errors="replace") as f:
                songs = credits.parse(f.read())
        elif os.path.isfile(credits_cache_path()):
            with open(credits_cache_path(), "r", encoding="utf-8") as f:
                return json.load(f)
        else:
            try:
                songs = credits.parse(credits.download())
            except (OSError, ValueError) as e:
                raise NeedCredits(str(e)) from e
        if not songs:
            raise NeedCredits("no songs found in the page")
        with open(credits_cache_path(), "w", encoding="utf-8") as f:
            json.dump(songs, f, ensure_ascii=False)
        return songs

    def _setup_worker(self, rpf, pool, html_path):
        q = self.q
        try:
            songs = []

            def status(text, frac):
                q.put(("setup_status", text, frac))
                if frac == 0.72:                              # the credits are loaded between scan and name matching
                    songs[:] = self._load_credits(html_path)
            idx = make_index(rpf, pool, lambda: songs, status, lambda f: q.put(("setup_prog", f)))
            if idx is None:
                q.put(("setup_fail", t("err_scan")))
                return
            if not idx["stations"]:
                q.put(("setup_fail", t("err_nostations")))
                return
            q.put(("setup_status", t("st_icons"), 0.94))
            self._make_icons(pool)
            q.put(("setup_done", idx, pool))
        except NeedCredits as e:
            q.put(("need_credits", str(e)))
        except InterruptedError:
            return
        except Exception as e:  # noqa: BLE001
            q.put(("setup_fail", t("err_generic", e=e)))

    @staticmethod
    def _make_icons(pool):
        """Cut the logos out of the texture pool; failures are not fatal."""
        try:
            if pool and os.path.isfile(pool) and icons.missing_stations():
                icons.extract(pool)
        except Exception:  # noqa: BLE001
            pass

    def _open_index(self, idx, pool, background_icons=False):
        self._close_podcasts()
        self._close_music()
        self.sched_cache.clear()
        self.index = idx
        self.stations = idx["stations"]
        self._fill_stations()
        self._show_radio()
        self.status.config(text=self._ready_text())
        last_st = self.cfg.get("last_station")
        if last_st and last_st in self.stations:
            self.station = last_st
            self._apply_station_theme(last_st)
            self._mark_selected()
            self._see_card(last_st)
            self._draw_banner_logo(last_st)
            self.banner.itemconfigure(self._txt_station, text=last_st)
            self.btn_play.config(text=t("btn_play"))
            self._refresh_epg(force=True)
        if background_icons and pool and os.path.isfile(pool) and icons.missing_stations():
            def work():
                self._make_icons(pool)
                self.q.put(("icons_ready",))
            threading.Thread(target=work, daemon=True).start()

    # -------------------------------------------------------------------------------- station list
    def _logo(self, station, size):
        """The logo scaled (smoothly, Pillow) with rounded corners."""
        p = icons.icon_path(station)
        if not p:
            return None
        try:
            img = ui.rounded_logo_photo(p, size)
            if img is None:
                img = tk.PhotoImage(file=p)
                w = max(1, img.width() // size)
                img = img.subsample(w, w) if w > 1 else img
            self.logo_refs.append(img)
            return img
        except (tk.TclError, OSError):
            return None

    def _on_banner_resize(self, e):
        self.banner.itemconfigure(self._txt_title, width=max(200, e.width - 220))

    def _draw_banner_logo(self, station):
        img = self._logo(station, 160)
        self._big_img_ref = img
        if img is not None:
            self.banner.itemconfigure(self._big_img_id, image=img)
            self.banner.delete("big_fallback")
        else:
            self.banner.itemconfigure(self._big_img_id, image="")
            self.banner.delete("big_fallback")
            self.banner.create_rectangle(32, 36, 192, 196, fill=self._color(station), outline="", tags="big_fallback")
            initials = "".join(w[0] for w in station.split()[:2]).upper()
            self.banner.create_text(112, 116, text=initials, fill="white", font=("Segoe UI", 36, "bold"), tags="big_fallback")

    def _apply_station_theme(self, name):
        tint, light = ui.station_colors(icons.icon_path(name) if name else None)
        self.banner.set_color(tint, BG)
        self.banner.itemconfigure(self._txt_kind, fill=light)
        self.bar.set_fill_color(light)
        self.vol_bar.set_fill_color(light)
        if hasattr(self, "epg_tree"):
            self.epg_tree.tag_configure("live", foreground=light)

    def _vol_slider_changed(self, frac):
        self._vol_val = frac * 100.0
        self._vol_changed()

    @staticmethod
    def _color(name):
        h = zlib.crc32(name.encode("utf-8"))
        return "#%02x%02x%02x" % (60 + (h & 0x7F), 60 + ((h >> 8) & 0x7F), 80 + ((h >> 16) & 0x7F))

    def _draw_logo(self, cv, station, size):
        cv.delete("all")
        img = self._logo(station, size)
        if img:
            cv.create_image(size // 2, size // 2, image=img)
        else:
            cv.create_rectangle(0, 0, size, size, fill=self._color(station), outline="")
            initials = "".join(w[0] for w in station.replace("-", " ").split()[:3]).upper()
            cv.create_text(size // 2, size // 2, text=initials, fill="white", font=("Segoe UI", max(9, size // 4), "bold"))

    def _update_content_label(self):
        n = sum(1 for k in CONTENT if self.var_content[k].get())
        self.btn_content.config(text="%s (%d/%d)" % (t("btn_content"), n, len(CONTENT)))

    def _toggle_live_list(self):
        self.live_list = not self.live_list
        self.cfg["live_list"] = self.live_list
        save_settings(self.cfg)
        self.btn_view.config(text=t("btn_view_compact" if self.live_list else "btn_view_live"))
        if self.stations:
            self._fill_stations()
            if self.station:
                self._see_card(self.station)

    def _format_live_pair(self, name, now):
        sched = self._programme(name)
        items = sched.items_from(now, 3)
        cur = next((it for it in items if now < it[1]), items[0] if items else None)
        nxt = next((it for it in items if cur is not None and it[0] > cur[0] + 1e-6), None)
        now_text = ""
        if cur is not None:
            start, _end, kind, tr_, _fi, _fo = cur
            if kind == "jingle":
                now_text = "♪ " + t("kind_jingle")
            elif kind == "ad":
                now_text = tr_["title"] or t("advert")
            elif kind in ("news", "talk"):
                now_text = tr_["title"] or t(kind)
                if kind == "talk" and tr_.get("artist"):
                    now_text = "%s – %s" % (now_text, tr_["artist"])
            else:
                title, artist = tr_["title"], tr_.get("artist", "")
                if tr_.get("m"):
                    seg = segment_at(tr_, max(0.0, now - start))
                    if seg and seg[1]:
                        title, artist = seg[1], seg[2]
                now_text = "%s – %s" % (title, artist) if artist else title
        next_text = ""
        if nxt is not None:
            _s, _e, nkind, ntr, _fi, _fo = nxt
            if nkind == "ad":
                lbl = ntr["title"] or t("advert")
            elif nkind == "jingle":
                lbl = t("kind_jingle")
            elif nkind in ("news", "talk"):
                lbl = ntr["title"] or t(nkind)
            else:
                lbl = "%s – %s" % (ntr["title"], ntr["artist"]) if ntr.get("artist") else ntr["title"]
            if lbl:
                next_text = "%s %s" % (t("lbl_next"), lbl)
        return now_text, next_text

    def _refresh_epg(self, force=False, now=None):
        if not hasattr(self, "epg_tree") or not self.station or self.station not in self.stations:
            return
        if now is None:
            now = time.time()
        sched = self._programme(self.station)
        items = sched.items_from(now, 25)
        rows = []
        for idx_i, (start, end, kind, tr_, _fi, _fo) in enumerate(items):
            is_live = idx_i == 0 and now < end
            time_str = t("epg_live") if is_live else time.strftime("%H:%M:%S", time.localtime(start))
            spoken = {"jingle": "kind_jingle", "ad": "kind_ad", "news": "kind_news", "talk": "kind_talk"}.get(kind)
            kind_str = t(spoken or ("kind_show" if _is_show(tr_) else "kind_song"))
            if kind == "jingle":
                title_str = "♪ " + t("kind_jingle")
                artist_str = self.station
            elif kind == "ad":
                title_str = tr_["title"] or t("advert")
                artist_str = ""
            elif kind in ("news", "talk"):
                title_str = tr_["title"] or t(kind)
                artist_str = tr_.get("artist", "")
            else:
                title_str, artist_str = tr_["title"], tr_.get("artist", "")
                if is_live and tr_.get("m"):
                    seg = segment_at(tr_, max(0.0, now - start))
                    if seg and seg[1]:
                        title_str, artist_str = seg[1], seg[2]
            rows.append((time_str, kind_str, title_str, artist_str, fmt_time(tr_["sec"]), is_live, kind != "song"))
        if not force and rows == self._epg_cache_rows:
            return
        self._epg_cache_rows = rows
        top = self.epg_tree.yview()[0]
        self.epg_tree.delete(*self.epg_tree.get_children())
        for i, (ts, ks, title_s, art_s, dur_s, is_live, is_non_song) in enumerate(rows):
            tags = ("live",) if is_live else (("dim",) if is_non_song else ())
            self.epg_tree.insert("", "end", iid=str(i), values=(ts, ks, title_s, art_s, dur_s), tags=tags)
        self.epg_tree.yview_moveto(0.0 if force else top)
        if self.state == "idle" and rows:
            _ts, ks, title_s, art_s, _dur_s, _lv, _ns = rows[0]
            self.banner.itemconfigure(self._txt_kind, text=ks)
            self.banner.itemconfigure(self._txt_title, text=title_s)
            self.banner.itemconfigure(self._txt_artist, text=art_s)

    def _refresh_live_cards(self, force=False):
        if not self.stations:
            return
        now = time.time()
        if not force and now - self.last_live_refresh < 2.0:
            return
        self.last_live_refresh = now
        if self.live_list:
            for name in self.stations:
                widgets = self.cards.get(name)
                if not widgets or len(widgets) < 6:
                    continue
                now_text, next_text = self._format_live_pair(name, now)
                sub, sub2 = widgets[4], widgets[5]
                if sub.cget("text") != now_text:
                    sub.config(text=now_text)
                if sub2.cget("text") != next_text:
                    sub2.config(text=next_text)
        self._refresh_epg(force=force, now=now)

    def _fill_stations(self):
        for w in self.list_frame.winfo_children():
            w.destroy()
        self.cards.clear()
        self.logo_refs.clear()
        podcasts = (self.index or {}).get("podcasts", {})
        for name, st in list(self.stations.items()) + list(podcasts.items()):
            if podcasts and name == next(iter(podcasts)):
                tk.Label(self.list_frame, text=t("pod_header"), bg=BG, fg=ACCENT, font=("Segoe UI", 12, "bold"),
                         anchor="w").pack(fill="x", padx=12, pady=(14, 2))
            pod = name in podcasts
            card = tk.Frame(self.list_frame, bg=CARD, cursor="hand2")
            card.pack(fill="x", padx=(10, 6), pady=3)
            accent = tk.Frame(card, bg=CARD, width=3)
            accent.pack(side="left", fill="y")
            cv = tk.Canvas(card, width=48 if (self.live_list and not pod) else 44,
                           height=48 if (self.live_list and not pod) else 44, bg=CARD, highlightthickness=0)
            cv.pack(side="left", padx=8, pady=6)
            self._draw_logo(cv, name, 48 if (self.live_list and not pod) else 44)
            box = tk.Frame(card, bg=CARD)
            box.pack(side="left", fill="x", expand=True, padx=(0, 8))
            lab = tk.Label(box, text=name, bg=CARD, fg=FG, font=("Segoe UI", 10, "bold"), anchor="w")
            lab.pack(fill="x")
            if self.live_list and not pod:
                sub = tk.Label(box, text="", bg=CARD, fg=FG, font=("Segoe UI", 9), anchor="w")
                sub.pack(fill="x")
                sub2 = tk.Label(box, text="", bg=CARD, fg=DIM, font=("Segoe UI", 8), anchor="w")
                sub2.pack(fill="x")
                bound = (card, accent, cv, box, lab, sub, sub2)
                self.cards[name] = (card, cv, box, lab, sub, sub2, accent)
            else:
                count = "pod_count" if pod else "n_segments" if st.get("rules", {}).get("talkradio") \
                    else "n_shows" if any(_is_show(s) for s in st["songs"]) else "n_songs"
                sub = tk.Label(box, text=t(count, n=len(st["songs"])), bg=CARD, fg=DIM, anchor="w")
                sub.pack(fill="x")
                bound = (card, accent, cv, box, lab, sub)
                self.cards[name] = (card, cv, box, lab, sub, None, accent)
            for w in bound:
                w.bind("<Button-1>", lambda e, n=name, p=pod: self._open_podcast(n) if p else self._station_clicked(n))
        self._refresh_live_cards(force=True)
        self._mark_selected()

    def _station_clicked(self, name):
        if self.music_open and self.music_panel is not None:
            self.music_panel.select_station(name)
            self._see_card(name)
        else:
            self._tune(name)

    def _mark_selected(self):
        if self.music_open and self.music_panel is not None:
            ak = self.music_panel.active_key
            active_name = None if ak == "__all__" else ak
        else:
            active_name = self.podcast or self.station
        for name, widgets in self.cards.items():
            sel = name == active_name
            col = CARD_SEL if sel else CARD
            for w in widgets[:6]:
                if w is not None:
                    w.config(bg=col)
            if len(widgets) >= 7 and widgets[6] is not None:
                if sel:
                    _tint, light = ui.station_colors(icons.icon_path(name))
                    widgets[6].config(bg=light)
                else:
                    widgets[6].config(bg=col)

    def _see_card(self, name):
        """Scroll the station list so that the chosen card is visible."""
        card = self.cards.get(name, (None,))[0]
        if card is None:
            return
        self.update_idletasks()
        total = max(1, self.list_frame.winfo_height())
        top, bottom = card.winfo_y(), card.winfo_y() + card.winfo_height()
        view_top = self.canvas.yview()[0] * total
        view_bottom = self.canvas.yview()[1] * total
        if top < view_top or bottom > view_bottom:
            self.canvas.yview_moveto(max(0.0, (top - 12) / total))

    def _refresh_logos(self):
        self.logo_refs.clear()
        for name, widgets in self.cards.items():
            self._draw_logo(widgets[1], name, 44)
        if self.station:
            self._apply_station_theme(self.station)
            self._draw_banner_logo(self.station)

    # -------------------------------------------------------------------------------- podcasts
    def _open_podcast(self, name):
        """A podcast takes the place of the station: the radio stops, the episodes are listed."""
        if not self.ffplay:
            messagebox.showerror(t("title"), t("err_ffplay"))
            return
        import awc_radio_podcasts  # noqa: PLC0415
        self._leave_music()
        self._stop()
        self.station = None
        self.podcast = name
        if self.pod_panel is None:
            self.pod_panel = awc_radio_podcasts.PodcastPanel(self, sys.modules[__name__], self.body)
        self.right.pack_forget()
        self.pod_panel.pack(side="left", fill="both", expand=True, padx=(10, 20), pady=16)
        self._mark_selected()
        self._see_card(name)
        self.pod_panel.open_show(name)

    def _leave_podcast(self):
        """Back to the radio's side of the window; a running episode pauses and keeps its place."""
        if self.pod_panel is not None and self.podcast is not None:
            self.pod_panel.stop()
            self.pod_panel.pack_forget()
            self.right.pack(side="left", fill="both", expand=True)
        self.podcast = None

    def _close_podcasts(self):
        """Another set of files: the podcast side starts anew."""
        self._leave_podcast()
        if self.pod_panel is not None:
            self.pod_panel.stop()
            self.pod_panel.destroy()
            self.pod_panel = None

    # -------------------------------------------------------------------------------- on-demand music
    def _open_music(self):
        if not self.stations or not self.index:
            return
        if not self.ffplay:
            messagebox.showerror(t("title"), t("err_ffplay"))
            return
        if self.music_open:
            self._leave_music()
            self._mark_selected()
            return
        import awc_radio_music  # noqa: PLC0415
        self._leave_podcast()
        self._stop()
        self.music_open = True
        if self.music_panel is None:
            self.music_panel = awc_radio_music.MusicPanel(self, sys.modules[__name__], self.body)
        self.right.pack_forget()
        self.music_panel.pack(side="left", fill="both", expand=True)
        self.btn_ondemand.config(text=t("btn_back_radio"))
        self.music_panel.open_catalog(self.index, self.station)
        self._mark_selected()
        if self.music_panel.active_key and self.music_panel.active_key != "__all__":
            self._see_card(self.music_panel.active_key)

    def _leave_music(self):
        if self.music_panel is not None and self.music_open:
            self.music_panel.stop()
            self.music_panel.pack_forget()
            self.right.pack(side="left", fill="both", expand=True)
        self.music_open = False
        if hasattr(self, "btn_ondemand"):
            self.btn_ondemand.config(text=t("btn_ondemand"))

    def _close_music(self):
        self._leave_music()
        if self.music_panel is not None:
            self.music_panel.stop()
            self.music_panel.destroy()
            self.music_panel = None

    def _step_station(self, delta):
        names = list(self.stations)
        if not names:
            return
        cur = names.index(self.station) if self.station in self.stations else 0
        self._tune(names[(cur + delta) % len(names)])

    def _on_mousewheel(self, e):
        """Scroll the left station list or metadata drawer when the pointer is over them."""
        w = e.widget
        if w is None:
            return
        sw = str(w)
        if hasattr(self, "meta_drawer") and self.meta_drawer.is_open and sw.startswith(str(self.meta_drawer)):
            self.meta_drawer.scroll_wheel(e.delta)
        elif sw.startswith(str(self.left)):
            self.canvas.yview_scroll(int(-e.delta / 120) * 2, "units")

    def _on_info_key(self, e):
        if isinstance(e.widget, (tk.Entry, ttk.Entry, tk.Text)):
            return
        self.toggle_meta()
        return "break"

    def toggle_meta(self):
        if not hasattr(self, "meta_drawer"):
            return
        if self.meta_drawer.is_open:
            self.meta_drawer.close()
        else:
            self._refresh_meta(force=True)
            self.meta_drawer.open()

    def _inspect_awc(self, base, idx):
        key = (base, idx)
        if key in self._awc_meta_cache:
            return self._awc_meta_cache[key]
        info = {}
        try:
            rpf = self.cfg.get("rpf", "")
            item = (self.index or {}).get("items", {}).get(str(base))
            if rpf and item and os.path.isfile(rpf):
                awc = core.AwcRef(dict(item, path=rpf)).open()
                st = awc.streams[idx] if 0 <= idx < len(awc.streams) else None
                info = {
                    "archive": rpf,
                    "base": awc.base,
                    "size": awc.size,
                    "stream_count": len(awc.streams),
                    "tid": awc.tid,
                    "block_count": awc.block_count,
                    "n_blocks": awc.n_blocks,
                    "block_size": awc.block_size,
                    "data_off": awc.data_off,
                    "data_size": awc.data_size,
                    "truncated": awc.truncated,
                    "cues": list(awc.cues),
                }
                if st is not None:
                    og = core.headroom_to_opus_gain(st.headroom)
                    info["stream"] = {
                        "index": st.index,
                        "id": st.id,
                        "codec": st.codec,
                        "codec_name": st.codec_name,
                        "sample_rate": st.sample_rate,
                        "channels": st.opus_channels,
                        "header_samples": st.header_samples,
                        "headroom_cb": st.headroom,
                        "headroom_db": round(-st.headroom / 100.0, 2) if st.headroom else 0.0,
                        "opus_output_gain": og,
                        "opus_output_gain_db": round(og / 256.0, 2) if og else 0.0,
                        "est_seconds": round(st.est_seconds, 3),
                    }
        except Exception as e:  # noqa: BLE001
            info["error"] = str(e)
        self._awc_meta_cache[key] = info
        return info

    def _collect_metadata(self):
        """Gather all track, schedule, AWC container, and raw index metadata for the active item."""
        now = time.time()
        mode = "Live Radio"
        station_name = self.station or ""
        kind = ""
        tr_ = None
        live_item = None
        cache_key = ""

        if self.music_open and self.music_panel is not None:
            mode = "On-Demand Music"
            cur = self.music_panel.queue.current
            if cur is not None:
                station_name, tr_ = cur
                kind = "song"
                cache_key = _tkey(tr_)
        elif self.podcast is not None and self.pod_panel is not None:
            mode = "Podcast"
            station_name = self.podcast
            li = self.pod_panel.listener
            if 0 <= li.index < len(li.episodes):
                tr_ = li.episodes[li.index]
                kind = "podcast"
                cache_key = _tkey(tr_)
        else:
            if self.cur_item is not None:
                live_item = self.cur_item
            elif self.sched is not None:
                its = self.sched.items_from(now, 2)
                live_item = next((it for it in its if now < it[1]), its[0] if its else None)
            if live_item is not None:
                kind, tr_ = live_item[2], live_item[3]
                cache_key = self._key(live_item)

        if tr_ is None:
            return [], "", ("none", mode, station_name)

        base = tr_.get("base")
        idx = tr_.get("idx", 0)
        seg_active = None
        if live_item is not None and tr_.get("m"):
            seg_active = segment_at(tr_, max(0.0, now - live_item[0]))
        sig = (mode, station_name, kind, base, idx, cache_key, seg_active[1] if seg_active else None, self.state)

        sections = []
        raw_dump = {"mode": mode, "station": station_name, "kind": kind, "track": tr_}

        # 1. Track & Playback
        track_rows = [
            ("Mode", mode),
            ("Station / Show", station_name or "—"),
            ("Type", kind or "—"),
            ("Title", tr_.get("title") or tr_.get("name") or "—"),
        ]
        if tr_.get("artist"):
            track_rows.append(("Artist", tr_["artist"]))
        if "sec" in tr_:
            track_rows.append(("Duration", "%s (%.3f s)" % (fmt_time(tr_["sec"]), float(tr_["sec"]))))
        if live_item is not None:
            s_t = time.strftime("%H:%M:%S", time.localtime(live_item[0]))
            e_t = time.strftime("%H:%M:%S", time.localtime(live_item[1]))
            track_rows.append(("Live Window", "%s → %s" % (s_t, e_t)))
            track_rows.append(("Playback State", self.state))
        if seg_active:
            seg_lbl = seg_active[1] + (" — " + seg_active[2] if seg_active[2] else "")
            track_rows.append(("Active Segment", "%s (at %s)" % (seg_lbl, fmt_time(seg_active[0]))))
        sections.append(("Track & Playback", track_rows))

        # 2. Schedule & Mix
        mix_rows = []
        if live_item is not None:
            fi, fo = live_item[4], live_item[5]
            if fi:
                mix_rows.append(("Fade-in", "%.2fs (start %.2fs, curve %s)" % (fi[1], fi[0], fi[2])))
            if fo:
                mix_rows.append(("Fade-out", "%.2fs (start %.2fs, curve %s)" % (fo[1], fo[0], fo[2])))
            voices = self._voices(live_item)
            if voices:
                v_txt = ", ".join("@%.1fs (base %s idx %s)" % (at, x[0], x[1]) for at, x in voices)
                mix_rows.append(("DJ Voice-over", "%d clip(s): %s" % (len(voices), v_txt)))
                raw_dump["voices"] = voices
            bed = self._bed(live_item)
            if bed:
                mix_rows.append(("Music Bed", "%s (base %s idx %s)" % (bed.get("title") or "bed", bed.get("base"), bed.get("idx"))))
                raw_dump["bed"] = bed
            ducks = self._ducks(live_item)
            if ducks:
                mix_rows.append(("Ducking", ", ".join("%.1fs–%.1fs" % (a, b) for a, b in ducks)))
                raw_dump["ducks"] = ducks
        if tr_.get("cut"):
            mix_rows.append(("Cut Range", "%.2fs → %.2fs" % (tr_["cut"][0], tr_["cut"][1])))
        if tr_.get("stems"):
            mix_rows.append(("Mixed Stems", ", ".join(str(s) for s in tr_["stems"])))
        if tr_.get("parts"):
            mix_rows.append(("Joined Parts", "%d part(s): %s" % (
                len(tr_["parts"]), ", ".join("%s[%s]" % (b, i) for b, i in tr_["parts"][:8]) + (
                    " …" if len(tr_["parts"]) > 8 else ""))))
        if mix_rows:
            sections.append(("Schedule & Mix", mix_rows))

        # 3. AWC Container & Audio
        awc_rows = []
        if base is not None:
            awc_info = self._inspect_awc(base, idx)
            raw_dump["awc"] = awc_info
            if awc_info.get("archive"):
                awc_rows.append(("Archive", os.path.basename(awc_info["archive"])))
                awc_rows.append(("Archive Path", awc_info["archive"]))
            awc_rows.append(("AWC Base Offset", "0x%X (%d)" % (base, base)))
            if "size" in awc_info:
                awc_rows.append(("AWC Size", "%s bytes (%.2f MB)" % ("{:,}".format(awc_info["size"]), awc_info["size"] / 1048576.0)))
            if "stream_count" in awc_info:
                awc_rows.append(("Stream Index", "%d of %d" % (idx, awc_info["stream_count"])))
            else:
                awc_rows.append(("Stream Index", str(idx)))
            sid = tr_.get("sid")
            if sid is not None:
                awc_rows.append(("Stream ID / Hash", "0x%08X (%d)" % (sid, sid)))
            if awc_info.get("tid") is not None:
                awc_rows.append(("Track ID (0xBD)", str(awc_info["tid"])))
            st = awc_info.get("stream")
            if st:
                awc_rows.append(("Codec", "%s (0x%02X)" % (st["codec_name"], st["codec"])))
                awc_rows.append(("Sample Rate", "%d Hz" % st["sample_rate"]))
                awc_rows.append(("Channels", str(st["channels"])))
                awc_rows.append(("Header Samples", "{:,}".format(st["header_samples"])))
                awc_rows.append(("AWC Headroom", "%d cB (%.2f dB)" % (st["headroom_cb"], st["headroom_db"])))
                awc_rows.append(("OpusHead Gain", "%d Q7.8 (%.2f dB)" % (st["opus_output_gain"], st["opus_output_gain_db"])))
            if "n_blocks" in awc_info:
                awc_rows.append(("Blocks", "%d / %d (block_size %s)" % (
                    awc_info["n_blocks"], awc_info["block_count"], "{:,}".format(awc_info["block_size"]))))
                awc_rows.append(("Data Chunk", "offset 0x%X, size %s bytes%s" % (
                    awc_info["data_off"], "{:,}".format(awc_info["data_size"]),
                    " [TRUNCATED]" if awc_info.get("truncated") else "")))
            if awc_info.get("error"):
                awc_rows.append(("Inspect Error", awc_info["error"]))
            sections.append(("AWC Container & Audio", awc_rows))

            # 4. Markers / Cues
            marker_rows = []
            for m in (tr_.get("m") or []):
                t_s = fmt_time(m[0]) if m else "?"
                lbl = " — ".join(str(x) for x in m[1:] if x)
                marker_rows.append((t_s, lbl or str(m)))
            if not marker_rows and awc_info.get("cues"):
                for ts, tid in awc_info["cues"]:
                    marker_rows.append((fmt_time(ts), "TrackID %d" % tid))
            if marker_rows:
                sections.append(("Markers & Cues (%d)" % len(marker_rows), marker_rows))

        # 5. Cache & Raw Index
        cache_rows = []
        if cache_key:
            cache_rows.append(("Cache Key", cache_key))
            cp = os.path.join(cache_dir(), cache_key + ".opus")
            if os.path.isfile(cp):
                sz = os.path.getsize(cp)
                cache_rows.append(("Cache File", "%s (%.1f KB)" % (cp, sz / 1024.0)))
            else:
                cache_rows.append(("Cache File", "Not cached yet"))
        item_entry = (self.index or {}).get("items", {}).get(str(base)) if base is not None else None
        if item_entry:
            raw_dump["index_item"] = item_entry
            if "g" in item_entry:
                cache_rows.append(("Archive Group", str(item_entry["g"])))
            if "len" in item_entry:
                cache_rows.append(("Index Length", "%s bytes" % "{:,}".format(item_entry["len"])))
        shown = {"base", "idx", "sid", "title", "name", "artist", "sec", "cut", "stems", "parts", "m"}
        for k, v in sorted(tr_.items()):
            if k not in shown:
                cache_rows.append(("raw.%s" % k, json.dumps(v, ensure_ascii=False) if isinstance(v, (dict, list)) else str(v)))
        if cache_rows:
            sections.append(("Cache & Raw Index", cache_rows))

        json_text = json.dumps(raw_dump, indent=2, ensure_ascii=False, default=str)
        return sections, json_text, sig

    def _refresh_meta(self, force=False):
        if not hasattr(self, "meta_drawer"):
            return
        if not force and not self.meta_drawer.is_open:
            return
        sections, json_text, sig = self._collect_metadata()
        self.meta_drawer.set_data(sections, json_text, sig=None if force else sig)

    def _on_space_key(self, e):
        if isinstance(e.widget, (tk.Entry, ttk.Entry, tk.Text)):
            return
        if self.music_open and self.music_panel is not None:
            self.music_panel.toggle()
        elif self.podcast is not None and self.pod_panel is not None:
            self.pod_panel._toggle()
        else:
            self._toggle()
        return "break"

    def _on_step_key(self, delta):
        if self.music_open and self.music_panel is not None:
            self.music_panel.step(delta)
        elif self.podcast is None and self.stations:
            self._step_station(delta)

    # -------------------------------------------------------------------------------- playback
    def _save_prefs(self):
        self.cfg["vol"] = int(self.vol.get())
        save_settings(self.cfg)

    def _tune(self, name):
        if not self.ffplay:
            messagebox.showerror(t("title"), t("err_ffplay"))
            return
        self._leave_podcast()
        self._leave_music()
        self._stop()
        self.station = name
        self.cfg["last_station"] = name
        save_settings(self.cfg)
        with self.want.mutex:               # drop work for the previous station
            self.want.queue.clear()
        self.upcoming = []
        self.fail_count = 0
        self.sched = self._programme(name)
        self.box_fade.config(state="disabled" if self.sched.mix is not None else "readonly")      # mixed as in the game
        self.cur = None
        self._apply_station_theme(name)
        self._mark_selected()
        self._see_card(name)
        self._draw_banner_logo(name)
        self.banner.itemconfigure(self._txt_station, text=name)
        self._refresh_epg(force=True)
        self._refresh_meta()
        self._sync()

    def _fade(self):
        """The chosen seconds of crossfade between two songs; 0 = off."""
        try:
            return min(FADE_MAX, max(0, int(self.cfg.get("crossfade", int(FADE)))))
        except (TypeError, ValueError):
            return int(FADE)

    def _ready_text(self):
        """The status line; with another crossfade than the standard one it says what that means."""
        ruled = self.sched is not None and self.sched.mix is not None
        return t("st_fade_note") if self._fade() != int(FADE) and not ruled else t("st_ready", n=len(self.stations))

    def _programme(self, name):
        content = tuple(k for k in CONTENT if self.var_content[k].get())
        fade = self._fade()
        key = (name, content, fade)
        sched = self.sched_cache.get(key)
        if sched is None:
            sched = Schedule(name, self.stations[name], list(content), fade, self.index.get("news", []))
            self.sched_cache[key] = sched
        return sched

    def _content_changed(self):
        """The other programme of the station: something between the songs was switched on or off."""
        self.cfg["content"] = [k for k in CONTENT if self.var_content[k].get()]
        save_settings(self.cfg)
        self._update_content_label()
        self._refresh_live_cards(force=True)
        self._retune()

    def _toggle_dj(self):
        """The DJ talks over the songs, or not; the timetable stays the same."""
        if self.var_dj.get() and not self.ffmpeg:
            self.var_dj.set(False)
            messagebox.showinfo(t("title"), t("dj_needs_ffmpeg"))
            return
        self.cfg["dj"] = bool(self.var_dj.get())
        save_settings(self.cfg)
        if self.station and self.state in ("playing", "loading"):
            with self.want.mutex:
                self.want.queue.clear()
            self._sync()

    def _voices(self, item):
        return self.sched.voices(item) if self.sched is not None and self.var_dj.get() else []

    def _bed(self, item):
        return self.sched.bed_of(item) if self.sched is not None and self.ffmpeg else None

    def _ducks(self, item):
        return self.sched.talk_over(item, bool(self.var_dj.get())) if self.sched is not None else []

    def _key(self, item):
        """The name of the file that plays an item: the track, or the track with what is mixed to it (what the DJ says
        over a song, the music bed under the DJ's talk). With the DJ in it, its fades and the places where it steps back
        are part of the file and of the name."""
        voices, bed = self._voices(item), self._bed(item)
        key = _tkey(item[3])
        if bed:
            return key + "bed" + _tkey(bed)
        if not voices:
            return key
        music = repr((item[4], item[5], [(round(a, 1), round(b, 1)) for a, b in self._ducks(item)]))
        return key + "dj" + "-".join("%d_%d@%d" % (v[1][0], v[1][1], int(v[0] * 10)) for v in voices) + "m%08x" % _h(music)

    def _fade_chosen(self, _e=None):
        self.cfg["crossfade"] = self.box_fade.current()
        save_settings(self.cfg)
        self.box_fade.selection_clear()
        self._refresh_live_cards(force=True)
        self._retune()
        self.status.config(text=self._ready_text())

    def _retune(self):
        """A setting that shapes the programme changed."""
        if self.station and self.state in ("playing", "loading"):
            self._tune(self.station)
        elif self.station:
            self.sched = self._programme(self.station)

    def _show_next(self):
        if self.upcoming:
            _s, _e, kind, tr_, _fi, _fo = self.upcoming[0]
            pair = (tr_["title"], tr_["artist"]) if _is_show(tr_) else (tr_["artist"], tr_["title"])
            if kind == "ad":
                label = " - ".join(x for x in (t("advert"), tr_["title"]) if x)
            elif kind in ("news", "talk"):
                label = tr_["title"] or t(kind)
            else:
                label = t("kind_jingle") if kind == "jingle" else "%s - %s" % pair if tr_["artist"] else tr_["title"]
            self.lbl_next.config(text="%s %s" % (t("lbl_next"), label))

    def _set_cur(self, item):
        """Make `item` (start, end, kind, track, fade_in, fade_out) the current one and show it."""
        self.cur_item = item
        self.cur_start, self.cur_end, kind, tr_, _fi, _fo = item
        self.cur = (kind, tr_)
        spoken = {"jingle": "kind_jingle", "ad": "kind_ad", "news": "kind_news", "talk": "kind_talk"}.get(kind)
        self.banner.itemconfigure(self._txt_kind, text=t(spoken or ("kind_show" if _is_show(tr_) else "kind_song")))
        self.banner.itemconfigure(
            self._txt_title,
            text=("♪ " + t("kind_jingle")) if kind == "jingle" else (tr_["title"] or t("advert")) if kind == "ad"
            else (tr_["title"] or t(kind)) if kind in ("news", "talk") else tr_["title"],
        )
        self.banner.itemconfigure(
            self._txt_artist,
            text=tr_["artist"] if kind == "song" else (kind == "talk" and tr_["artist"]) or self.station or "",
        )
        self.lbl_len.config(text=fmt_time(tr_["sec"]))
        self.seg_shown = None

    def _show_segment(self, pos):
        """A mix shows the title of the part that is playing (from its markers)."""
        if not self.cur or self.cur[0] != "song" or not self.cur[1].get("m"):
            return
        seg = segment_at(self.cur[1], pos)
        key = seg[0] if seg else None
        if key == self.seg_shown:
            return
        self.seg_shown = key
        self.banner.itemconfigure(self._txt_title, text=(seg[1] if seg and seg[1] else self.cur[1]["title"]))
        self.banner.itemconfigure(self._txt_artist, text=seg[2] if seg and seg[1] else self.cur[1]["artist"])

    def _queue_tracks(self):
        for item in [self.cur_item] + self.upcoming:             # extract in playing order
            key = self._key(item)
            if key not in self.ready:
                self.want.put((key, item[3], self._voices(item), self._bed(item), self._music(item)))

    def _music(self, item):
        """The FFmpeg filters that shape the sound of an item as the programme has it: its fades, and the places where it
        steps back for what is said over it (the DJ's own lines are seen to where they are mixed in)."""
        fin, fout = item[4], item[5]
        out = []
        ducks = self._ducks(item)
        if ducks:
            out.append("volume=eval=frame:volume='%s'" % awc_dj.duck_filter(ducks))
        if fin:
            out.append("afade=t=in:st=%.3f:d=%.3f:curve=%s" % (fin[0], fin[1], SHAPES[fin[2]]))
        if fout:
            out.append("afade=t=out:st=%.3f:d=%.3f:curve=%s" % (fout[0], fout[1], SHAPES[fout[2]]))
        return out

    def _sync(self, skip_current=False):
        """Jump to whatever the station has on air right now (the same for everybody with the same clock).

        skip_current: the current item is broken, take the one after it."""
        self._kill()
        if not self.sched:
            return
        items = self.sched.items_from(time.time() + LEAD, 5)
        if skip_current and self.cur and _tkey(items[0][3]) == _tkey(self.cur[1]):
            items = items[1:]
        self._set_cur(items[0])
        self.upcoming = items[1:3]
        self._queue_tracks()
        self._show_next()
        self.state = "loading"
        self.status.config(text=t("st_loading"))

    def _spawn(self, item):
        """Start ffplay for `item` at the position the station has reached by now, with its crossfade in/out."""
        start, _end, _kind, _tr, fin, _fout = item
        key = self._key(item)
        path = self.ready.get(key)
        if not path or not os.path.isfile(path):
            return None
        pos = max(0.0, time.time() + LEAD - start)               # where the station is by the time ffplay is up
        pos = pos if pos > 0.5 else 0.0
        cmd = [self.ffplay, "-nodisp", "-autoexit", "-loglevel", "quiet", "-volume", str(int(self.vol.get()))]
        if pos:
            cmd += ["-ss", "%.2f" % pos]
        shape = [] if key in self.baked else self._music(item)   # (in a file with the DJ it is done already)
        if fin and pos >= fin[0] + fin[1]:
            shape = [x for x in shape if not x.startswith("afade=t=in")]
        if shape:                                                # asetpts: the filters see the position within the track
            cmd += ["-af", ",".join(["asetpts=N/SR/TB+%.3f/TB" % pos] + shape)]
        cmd.append(path)
        try:
            return subprocess.Popen(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                    stderr=subprocess.DEVNULL, creationflags=NO_WINDOW)
        except OSError as e:
            messagebox.showerror(t("title"), t("err_generic", e=e))
            self.state = "idle"
            return None

    def _start_proc(self):
        proc = self._spawn(self.cur_item)
        if proc is None:
            return False
        self.proc = proc
        self.started = time.time()
        self.state = "playing"
        self.btn_play.config(text=t("btn_pause"))
        self.status.config(text=self._ready_text())
        return True

    def _kill(self):
        for p in [self.proc] + [p for p, _end in self.old]:
            if p and p.poll() is None:
                try:
                    p.kill()
                    p.wait(timeout=2)
                except (OSError, subprocess.TimeoutExpired):
                    pass
        self.proc = None
        self.old = []

    def _reap(self, now):
        """Stop the faded-out processes of earlier items once their audio is over."""
        keep = []
        for p, end in self.old:
            if p.poll() is not None:
                continue
            if now >= end:
                try:
                    p.kill()
                except OSError:
                    pass
            else:
                keep.append((p, end))
        self.old = keep

    def _stop(self):
        self._kill()
        self.state = "idle"
        self.cur = None
        self.sched = None
        self.upcoming = []
        self.bar.set(0.0)

    def _toggle(self):
        if self.state in ("playing", "loading"):
            self._kill()
            self.state = "paused"
            self.btn_play.config(text=t("btn_play"))
        elif self.state == "paused":
            self._sync()                      # a radio keeps running while paused: resume live
        elif self.state == "idle" and self.station:
            self._tune(self.station)

    def _vol_changed(self, _e=None):
        self._save_prefs()
        if self.state == "playing":           # ffplay cannot change its volume from outside: restart at the live position
            self._sync()

    def _cut(self, tr_):
        """The file of one track in the cache (made if it is not there)."""
        dst = os.path.join(cache_dir(), "r_%s.opus" % _tkey(tr_))
        if not (os.path.isfile(dst) and os.path.getsize(dst) > 0):
            extract_track(self.index, self.cfg["rpf"], tr_, dst + ".part")
            os.replace(dst + ".part", dst)
        return dst

    def _prepare_loop(self):
        """Background thread: cut the tracks out of the archive into small Opus files that ffplay can play, and mix the
        DJ into those he talks over."""
        while True:
            key, tr_, voices, bed, music = self.want.get()
            if key in self.ready:
                continue
            try:
                path = self._cut(tr_)
                if bed:
                    mixed = os.path.join(cache_dir(), "b_%s.opus" % hashlib.sha1(key.encode()).hexdigest()[:20])
                    if not (os.path.isfile(mixed) and os.path.getsize(mixed) > 0):
                        try:
                            awc_dj.lay_bed(path, self._cut(bed), tr_["sec"], mixed + ".part", self.ffmpeg)
                            os.replace(mixed + ".part", mixed)
                        except Exception:  # noqa: BLE001   (the talk alone rather than silence)
                            mixed = path
                    path = mixed
                if voices:
                    mixed = os.path.join(cache_dir(), "d_%s.opus" % hashlib.sha1(key.encode()).hexdigest()[:20])
                    if not (os.path.isfile(mixed) and os.path.getsize(mixed) > 0):
                        try:
                            lines = [(at, self._cut(awc_dj.line_track(x)), x[2]) for at, x in voices]
                            awc_dj.mix(path, lines, mixed + ".part", self.ffmpeg, music)
                            os.replace(mixed + ".part", mixed)
                        except Exception:  # noqa: BLE001   (without the DJ rather than silence)
                            mixed = path
                    if mixed != path:
                        self.baked.add(key)
                    path = mixed
                self.ready[key] = path
            except Exception:  # noqa: BLE001
                self.ready[key] = ""

    def _tick(self):
        try:
            now = time.time()
            self._refresh_live_cards()
            if hasattr(self, "meta_drawer") and self.meta_drawer.is_open:
                self._refresh_meta()
            if self.state == "loading" and self.cur:
                key = self._key(self.cur_item)
                if self._over(now, 0.0):          # extraction took so long that the item is over: catch up
                    self._sync()
                elif key in self.ready:
                    if self.ready[key]:
                        self._start_proc()
                    else:                         # extraction failed: skip this one
                        self._count_failure()
            elif self.state == "playing" and self.cur:
                pos = max(0.0, now - self.cur_start)
                sec = max(1.0, self.cur_end - self.cur_start)
                self.bar.set(min(1.0, pos / sec))
                self.lbl_pos.config(text=fmt_time(pos))
                self._show_segment(pos)
                self._reap(now)
                nxt = self.upcoming[0] if self.upcoming else None
                if nxt and now + LEAD >= nxt[0]:  # time for the next item: it fades in while this one fades out
                    key = self._key(nxt)
                    if self.ready.get(key):
                        proc = self._spawn(nxt)
                        if proc is not None:
                            if self.proc is not None:
                                faded = bool(self.cur_item[5])          # (still the item that is ending)
                                self.old.append((self.proc, self.cur_end + (0.0 if faded else TAIL)))
                            self.proc, self.started, self.fail_count = proc, now, 0
                            self._set_cur(nxt)
                            self.upcoming = self.sched.items_from(nxt[0] + 0.001, 4)[1:3]
                            self._queue_tracks()
                            self._show_next()
                    elif key in self.ready:       # extraction failed
                        self._sync()
                if self.state == "playing" and self._over(now, 1.0):
                    self._sync()                  # nothing followed (next file not ready): wait for it
                elif self.state == "playing" and self.proc is not None and self.proc.poll() is not None \
                        and now - self.started < 2.0 and self.cur_end - now > 3.0:
                    self._count_failure()         # ended right away: probably broken
        finally:
            self.after(100, self._tick)

    def _over(self, now, patience):
        """The current item has ended and the next one is not just about to start."""
        if now < self.cur_end:
            return False
        return not self.upcoming or now >= self.upcoming[0][0] + patience

    def _count_failure(self):
        self.fail_count += 1
        if self.fail_count >= 4:
            self._stop()
            self.status.config(text=t("err_generic", e="playback failed"))
            return
        self._sync(skip_current=True)

    # -------------------------------------------------------------------------------- messages
    def _poll(self):
        try:
            while True:
                msg = self.q.get_nowait()
                kind = msg[0]
                if kind == "setup_prog":
                    self._setup_status(t("st_scan"), msg[1])
                elif kind == "setup_status":
                    self._setup_status(msg[1], msg[2])
                elif kind == "setup_fail":
                    self.btn_start.config(state="normal")
                    self._setup_status("", 0)
                    messagebox.showerror(t("title"), msg[1])
                elif kind == "need_credits":
                    self.btn_start.config(state="normal")
                    self._setup_status("", 0)
                    if messagebox.askyesno(t("title"), t("err_credits", e=msg[1])):
                        p = filedialog.askopenfilename(title=t("err_html"), filetypes=[("HTML", "*.html *.htm"), ("*", "*.*")])
                        if p:
                            self.pending_html = p
                            self._start_clicked()
                elif kind == "setup_done":
                    self.btn_start.config(state="normal")
                    self.pending_html = None
                    self._setup_status("", 0)
                    self._open_index(msg[1], msg[2])
                elif kind == "icons_ready":
                    self._refresh_logos()
        except queue.Empty:
            pass
        self.after(100, self._poll)

    def _close(self):
        self._kill()
        if self.pod_panel is not None:
            self.pod_panel.stop()
        if self.music_panel is not None:
            self.music_panel.stop()
        self._save_prefs()
        self.destroy()


def main():
    if len(sys.argv) > 1 and sys.argv[1] == "--build-index":           # no window: rebuild the station index from the saved settings
        cfg = load_settings()
        with open(credits_cache_path(), "r", encoding="utf-8") as f:
            songs = json.load(f)
        idx = make_index(cfg["rpf"], cfg.get("pool", ""), lambda: songs, lambda text, frac: print("%3d%% %s" % (frac * 100, text), flush=True),
                         lambda f: print("scan %3d%%" % (f * 100 / 0.7), flush=True) if int(f * 1000) % 50 == 0 else None)
        print("stations:", len(idx["stations"]) if idx else 0)
        return
    if len(sys.argv) > 1 and sys.argv[1] == "--export-pack":           # no window: python awc_radio.py --export-pack <folder> [...]
        import awc_android  # noqa: PLC0415
        awc_android.main(sys.argv[2:])
        return
    RadioApp().mainloop()


if __name__ == "__main__":
    core.setup_logging("AWC-Radio")
    core.attach_kill_on_close()
    main()
