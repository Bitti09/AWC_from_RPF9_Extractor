"""AWC Radio station packs for the Android app.

The Android app (AWC-Radio.apk, the same file for everybody, no game data in it) plays the stations live by the UTC
clock, exactly like AWC Radio on the PC. Its audio comes from packs in a folder on the phone, made here from the
user's own audio.rpf: one file per station (<station>.radiopak: its songs in the game's own quality, about 128 kbit/s,
not re-encoded, its logo and its programme data), one per podcast (<podcast>.podpak: the episodes and the cover), one
with the news bulletins the stations share (news.newspak) and one per group of the game's score (score_<group>.scorepak:
the pieces awc_score mixes, about 128 kbit/s; needs FFmpeg).
The app reads every pack of the folder, so a station or podcast is added or updated by copying just its file. Packs
that would come out the same are not written again.

Pack layout (little endian), read by android/java/org/awctool/radio/Pack.java:
    0   8 bytes  magic "AWCPACK1"
    8   u32      version (1)
    12  u32      reserved
    16  u64      offset of the index
    24  u64      length of the index
    32  ...      files back to back: Ogg Opus songs and the PNG logo
    idx          UTF-8 JSON {"v":1,"created":..,"sig":..,"stations":[one station],
                             "files":{"t/<key>":[offset,length],"logos/<name>.png":[..]}}
                 a talk station carries "kind":"talk"; a song may carry "m": [[start second, title, artist], ...], the
                 parts of a long DJ mix; "ads": [{"k","t","s"}] are the station's adverts (played only when switched on)
                 the DJ (only said when switched on): a song may carry "dj": {"i"|"o": [window start, window end,
                 [line keys]]} (over its intro, its outro), the station "voices": [{"k","s"}] (the lines) and
                 "toads": [line keys] (said over a song before an advert break)
                 "talk": [{"k","t","s","a"?}] what is said on it, "news": true (it plays the news of the news pack),
                 "tonews": [line keys] (said over a song before the news), "beds": [{k, s}] (music under the DJ's talk,
                 for talk items with "b": 1; a song may have "c": its cue-in second), "rules": the game's programme rules -
                 {"table": {category: [[next, [factor]]]}, "pools": {category: [keys]}, "history", "sequence", "ads",
                 "talkradio", "mix"}, a factor being a number or ["s" | "c" | "h", category, curve]
                 the news pack (.newspak, same layout) has "stations": [] and "news": [{"name","items":[{"k","s"}]}]
                 a podcast pack (.podpak, same layout) has "stations": [] and
                 "podcasts": [{"name","logo","episodes":[{"k","s","t"?}]}] (in their order; "t": the title)
                 a playlist pack (.playlistpak, same layout) has "stations": [] and
                 "playlists": [{"name","logo","songs":[{"k","t","a","s"}]}] (the soundtrack, see awc_album, and
                 one per jukebox, see awc_gamedata.JUKEBOXES)
                 a score pack (.scorepak, same layout) has "stations": [] and
                 "scores": [{"name","group","pieces":[{"k","g": sub group,"t": title,"s"}]}] (in their order)
"sig" is a fingerprint of the content: it tells whether an existing file is still up to date.

A pack contains game audio: for personal use only, do not share it.
"""
import datetime
import hashlib
import json
import os
import shutil
import struct
import subprocess
import sys
import threading
import time
from concurrent.futures import ProcessPoolExecutor, ThreadPoolExecutor, as_completed

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path[:0] = [HERE, os.path.join(os.path.dirname(HERE), "extractor")]   # the shared modules live with the extractor
import awc_album  # noqa: E402
import awc_dj as dj  # noqa: E402
import awc_gamedata as gamedata  # noqa: E402
import awc_i18n  # noqa: E402
import awc_icons as icons  # noqa: E402

NO_WINDOW = 0x08000000 if os.name == "nt" else 0
MAGIC = b"AWCPACK1"
VERSION = 1
HEADER = 32
EXTENSION = ".radiopak"
PODCAST_EXTENSION = ".podpak"
SCORE_EXTENSION = ".scorepak"
NEWS_EXTENSION = ".newspak"
PLAYLIST_EXTENSION = ".playlistpak"
NEWS_NAME = "News"
SCORE_NAMES = {"openworld": "Open World", "mission": "Missions", "compound": "Compounds", "activity": "Activities",
               "places": "Places", "menu": "Menu and Loading Screens"}
SCORE_MIN = 0.0                             # include all score pieces regardless of length
SCORE_MIX = 8                               # raise when awc_score.render() or pack layout changes: the packs are made anew
RADIO_AUDIO = 2                             # raise when radio/podcast/news audio extraction changes (2: AWC headroom via OpusHead)
BYTES_PER_SEC = 16200                       # the game's Opus streams are about 129 kbit/s
SCORE_BYTES_PER_SEC = 24500                 # mixed score pieces are encoded at 192 kbit/s


class Cancelled(Exception):
    pass


class ExportError(Exception):
    pass


STR = {
    "en": {
        "title": "AWC Radio packs for Android",
        "news": "News",
        "intro": "Makes one file per station (.radiopak), per podcast (.podpak), one with the news (news.newspak, shared by the "
                 "stations) and per group of the score (.scorepak, once the score has been read in AWC Tool; mixing it needs "
                 "FFmpeg and a few minutes): a station's songs in the game's own quality (about 128 kbit/s), the logo and the "
                 "programme. Install AWC-Radio.apk on the phone, copy the packs into one folder there (for example "
                 "\"AWC-Radio\") and choose that folder in the app. Later you only copy the new or changed files. For your own use "
                 "only: the packs contain game audio.",
        "folder": "Folder for the packs on this PC", "browse": "Browse…", "stations": "Stations, podcasts and score (Ctrl/Shift for several)",
        "all": "All", "none": "None", "changed_only": "New and changed",
        "new": "new", "changed": "changed", "current": "up to date",
        "size": "{n} pack(s) to write, about {s}. Up to date and skipped: {c}",
        "create": "Write packs", "cancel": "Cancel", "close": "Close",
        "st_extract": "{station}: reading … {i}/{n}", "st_mix": "{station}: mixing … {i}/{n}",
        "done": "{w} pack(s) written, {c} already up to date.\n\nFolder:\n{p}\n\nCopy the new files into the pack folder on the "
                "phone (same names replace the old ones). Please do not share them: they contain game audio.",
        "err_space": "Not enough free disk space in the target folder (about {s} needed).", "err_pick": "Pick at least one station or podcast.",
        "err_folder": "Choose an existing folder for the packs.",
        "err": "Something went wrong:\n{e}", "cancelled": "Cancelled.",
    },
    "de": {
        "title": "AWC Radio Packs für Android",
        "news": "Nachrichten",
        "intro": "Erzeugt eine Datei pro Sender (.radiopak), pro Podcast (.podpak), eine mit den Nachrichten (news.newspak, für "
                 "alle Sender) und pro Score-Gruppe (.scorepak, sobald der Score im AWC-Tool gelesen wurde; das Mischen braucht "
                 "FFmpeg und einige Minuten): die Songs eines Senders in der Originalqualität des Spiels (ca. 128 kbit/s), das "
                 "Logo und das Programm. Auf dem Handy AWC-Radio.apk installieren, die Packs dort in einen Ordner kopieren (zum "
                 "Beispiel „AWC-Radio“) und diesen Ordner in der App wählen. Später kopierst du nur die neuen oder geänderten "
                 "Dateien. Nur für den eigenen Gebrauch: die Packs enthalten Spiel-Audio.",
        "folder": "Ordner für die Packs auf diesem PC", "browse": "Durchsuchen…", "stations": "Sender, Podcasts und Score (Strg/Umschalt für mehrere)",
        "all": "Alle", "none": "Keine", "changed_only": "Neue und geänderte",
        "new": "neu", "changed": "geändert", "current": "aktuell",
        "size": "{n} Pack(s) zu schreiben, etwa {s}. Aktuell und übersprungen: {c}",
        "create": "Packs schreiben", "cancel": "Abbrechen", "close": "Schließen",
        "st_extract": "{station}: lese … {i}/{n}", "st_mix": "{station}: mische … {i}/{n}",
        "done": "{w} Pack(s) geschrieben, {c} waren schon aktuell.\n\nOrdner:\n{p}\n\nDie neuen Dateien in den Pack-Ordner auf dem "
                "Handy kopieren (gleiche Namen ersetzen die alten). Bitte nicht weitergeben: sie enthalten Spiel-Audio.",
        "err_space": "Im Zielordner ist nicht genug Platz frei (es werden etwa {s} gebraucht).", "err_pick": "Bitte mindestens einen Sender oder Podcast wählen.",
        "err_folder": "Bitte einen vorhandenen Ordner für die Packs wählen.",
        "err": "Es ist ein Fehler aufgetreten:\n{e}", "cancelled": "Abgebrochen.",
    },
}


def t(key, **kw):
    s = STR.get(awc_i18n.get_lang(), STR["en"]).get(key) or STR["en"].get(key, key)
    return s.format(**kw) if kw else s


def human(n):
    for unit in ("B", "KB", "MB", "GB"):
        if n < 1024 or unit == "GB":
            return ("%.0f %s" if unit in ("B", "KB") else "%.1f %s") % (n, unit)
        n /= 1024.0


def find_ffmpeg():
    dirs = []
    if getattr(sys, "frozen", False):
        dirs.append(os.path.dirname(sys.executable))
        if getattr(sys, "_MEIPASS", None):
            dirs.append(sys._MEIPASS)
    dirs.append(os.path.dirname(os.path.abspath(__file__)))
    for d in dirs:
        for cand in (os.path.join(d, "ffmpeg.exe"), os.path.join(d, "ffmpeg")):
            if os.path.isfile(cand):
                return cand
    return shutil.which("ffmpeg")


def track_key(tr):
    """The same as awc_radio._tkey: the programme of the app hashes it."""
    if tr.get("cut"):
        return "%s_%sc%d" % (tr["base"], tr["idx"], int(tr["cut"][0]))
    if tr.get("stems"):
        return "%s_%ss%d" % (tr["base"], tr["idx"], len(tr["stems"]))
    parts = tr.get("parts")
    return "%s_%s" % (tr["base"], tr["idx"]) + ("x%d" % len(parts) if parts else "")


def estimate_bytes(stations):
    """Rough size of the packs for the given stations ({name: station dict})."""
    total = 0
    for st in stations.values():
        total += 150_000
        for tr in gamedata.tracks_of(st) + st.get("news_items", []):
            total += tr["sec"] * BYTES_PER_SEC + 200
        for tr in st.get("pieces", []):
            bps = BYTES_PER_SEC if tr.get("copy") else SCORE_BYTES_PER_SEC
            total += tr["sec"] * bps + 200
        for tr in dj.station_lines(st):
            total += tr["sec"] * BYTES_PER_SEC // 2 + 200          # speech is mono
    return int(total)


# ------------------------------------------------------------------------------------------------ what a pack holds
def score_sources(rpf, min_sec=SCORE_MIN):
    """{"Score: <group>": {"score": group, "pieces": [...]}} - empty until the score of this archive has been read."""
    import awc_score  # noqa: PLC0415
    out = {}
    for piece in (awc_score.cached(rpf) if rpf else None) or ():
        if piece["sec"] >= min_sec:
            group = piece["group"]
            out.setdefault("Score: " + SCORE_NAMES[group], {"score": group, "min": min_sec, "pieces": []})["pieces"].append(piece)
    return out


def pack_sources(index, rpf="", min_sec=SCORE_MIN):
    """Everything that gets a pack of its own: the stations and podcasts of the radio index, its news and, with the path
    of the archive, the groups of its score: {name: entry}."""
    news = {NEWS_NAME: {"news_items": index["news"]}} if index.get("news") else {}
    songs = index.get("album") or []
    if not find_ffmpeg():                                    # some of the album's songs are made with it
        songs = [x for x in songs if not x.get("stems") and not x.get("cut")]
    album = {awc_album.NAME: {"playlist": True, "songs": songs}} if songs else {}
    jukeboxes = {name: {"playlist": True, "songs": j["songs"]} for name, j in index.get("jukeboxes", {}).items()}
    return dict(dict(index["stations"], **index.get("podcasts", {})), **album, **jukeboxes, **news,
                **score_sources(rpf, min_sec))


def pack_file(name, podcast=False, score="", news=False, playlist=False):
    """File name of a pack: 'The Chamber 106.6' -> 'the_chamber_106_6.radiopak', 'Final Act' -> 'final_act.podpak',
    the score's open world -> 'score_open_world.scorepak'."""
    if score:
        return "score_" + icons.slug(SCORE_NAMES[score]) + SCORE_EXTENSION
    return icons.slug(name) + (NEWS_EXTENSION if news else PODCAST_EXTENSION if podcast else PLAYLIST_EXTENSION if playlist
                               else EXTENSION)


def file_for(name, entry):
    return pack_file(name, entry.get("podcast", False), entry.get("score", ""), "news_items" in entry, entry.get("playlist", False))


def _logo(name):
    p = awc_album.cover() if name == awc_album.NAME else icons.icon_path(name)
    if p and os.path.isfile(p):
        with open(p, "rb") as fh:
            return fh.read()
    return b""


def _songs(tracks):
    return [dict({"k": track_key(s), "t": s["title"], "a": s["artist"], "s": s["sec"]},
                 **{short: s[key] for short, key in (("m", "m"), ("c", "cue")) if s.get(key)}) for s in tracks]


def _plain(tracks, titles=False):
    return [dict({"k": track_key(x), "s": x["sec"]},
                 **{k: x[f] for k, f in (("t", "title"), ("a", "artist")) if titles and x.get(f)},
                 **({"b": 1} if x.get("bed") else {})) for x in tracks]


def station_entry(name, st, has_logo):
    """The station (or podcast, score group or the news) as it stands in the pack index."""
    if "news_items" in st:
        return {"name": name, "items": _plain(st["news_items"])}
    if st.get("score"):
        pieces_out = []
        for x in st["pieces"]:
            rec = {"k": "s_" + x["id"], "g": x["sub"], "t": x["title"], "s": x["sec"]}
            if x.get("name"):
                rec["n"] = x["name"]
            if x.get("bpm"):
                rec["bpm"] = x["bpm"]
            parts = x.get("parts") or []
            if len(parts) > 1:
                marks, t_acc = [], 0.0
                for idx_p, pt in enumerate(parts, 1):
                    marks.append([round(t_acc, 2), pt.get("name") or ("Part %d" % idx_p)])
                    t_acc += float(pt.get("sec") or 0.0)
                rec["p"] = marks
            pieces_out.append(rec)
        return {"name": SCORE_NAMES[st["score"]], "group": st["score"], "logo": "", "pieces": pieces_out}
    logo = "logos/%s.png" % icons.slug(name) if has_logo else ""
    if st.get("playlist"):
        return {"name": name, "logo": logo, "songs": _songs(st["songs"])}
    if st.get("podcast"):
        return {"name": name, "logo": logo, "episodes": [
            dict({"k": track_key(e), "s": e["sec"]}, **({"t": e["name"]} if e.get("name") else {})) for e in st["songs"]]}
    entry = {"name": name, "logo": logo, "songs": _songs(st["songs"]), "jingles": _plain(st["jingles"])}
    if st.get("ads"):
        entry["ads"] = [{"k": track_key(a), "t": a["title"], "s": a["sec"]} for a in st["ads"]]
    if st.get("talk"):
        entry["talk"] = _plain(st["talk"], titles=True)
    if st.get("news"):
        entry["news"] = True
    if st.get("beds"):
        entry["beds"] = _plain(st["beds"])
    if st.get("rules"):
        entry["rules"] = st["rules"]
    lines = dj.station_lines(st)
    if lines:
        key = lambda x: "%s_%s" % (x[0], x[1])  # noqa: E731
        entry["voices"] = [{"k": track_key(x), "s": x["sec"]} for x in lines]
        for song, own in zip(entry["songs"], st["songs"]):
            if own.get("dj"):
                song["dj"] = {w: [v[0], v[1], [key(x) for x in v[2]]] for w, v in own["dj"].items()}
        for kind in ("toads", "tonews"):
            if st.get(kind):
                entry[kind] = [key(x) for x in st[kind]]
    if st.get("rules", {}).get("talkradio") or any(s.get("parts") and not s.get("set") for s in st["songs"]):
        entry["kind"] = "talk"
    return entry


def signature(name, st, index):
    """Fingerprint of everything that goes into the pack of a station: programme, titles, source streams and logo."""
    if st.get("score"):                                       # a piece's ID already says which stems it mixes
        what = [VERSION, SCORE_MIX, station_entry(name, st, False)]
        return hashlib.sha1(json.dumps(what, sort_keys=True, ensure_ascii=False).encode("utf-8")).hexdigest()
    logo = b"" if "news_items" in st else _logo(name)
    sources = [[(index["items"].get(str(base)) or {}).get("length"), base, i] for tr in all_tracks(st)
               for base, i in tr.get("parts") or [(tr["base"], tr["idx"])]]
    h = hashlib.sha1(json.dumps([VERSION, RADIO_AUDIO, station_entry(name, st, bool(logo)), sources], sort_keys=True,
                                ensure_ascii=False).encode("utf-8"))
    h.update(logo)
    return h.hexdigest()


def all_tracks(st):
    """Every recording that goes into the pack of a station, podcast or the news."""
    return st["news_items"] if "news_items" in st else gamedata.tracks_of(st) + dj.station_lines(st)


def entry_items(entry):
    """The {"k": ..} of every file an entry of a pack index names."""
    return [x for key in ("songs", "jingles", "ads", "talk", "beds", "episodes", "pieces", "voices", "items")
            for x in entry.get(key, [])]


def read_signature(path):
    """The fingerprint stored in a complete pack file, or "" (no file, damaged, or only partly written)."""
    try:
        with open(path, "rb") as f:
            head = f.read(HEADER)
            if head[:8] != MAGIC:
                return ""
            off, length = struct.unpack_from("<QQ", head, 16)
            if off < HEADER or not 0 < length <= 64 << 20 or off + length != os.fstat(f.fileno()).st_size:
                return ""
            f.seek(off)
            meta = json.loads(f.read(length).decode("utf-8"))
            for st in (meta.get("stations", []) + meta.get("podcasts", []) + meta.get("scores", [])
                       + meta.get("news", []) + meta.get("playlists", [])):                  # all must be in it
                for item in entry_items(st):
                    mix = item.get("mix")
                    if mix:
                        if any(c[0] not in meta["files"] for c in mix):
                            return ""
                    elif "t/" + item["k"] not in meta["files"]:
                        return ""
            return str(meta.get("sig", ""))
    except (OSError, ValueError, struct.error, AttributeError, KeyError, TypeError):
        return ""


def plan(stations, index, folder):
    """-> {station: (path, signature, "new" | "changed" | "current")} for the packs in `folder`."""
    out = {}
    for name, st in stations.items():
        path = os.path.join(folder, file_for(name, st))
        sig = signature(name, st, index)
        state = "new" if not os.path.isfile(path) else "current" if read_signature(path) == sig else "changed"
        out[name] = (path, sig, state)
    return out


class PackWriter:
    """Writes the pack file: header, files back to back, JSON index at the end (the header is patched last)."""

    def __init__(self, path):
        self.f = open(path, "wb")
        self.f.write(b"\0" * HEADER)
        self.files = {}
        self.lock = threading.Lock()

    def add_file(self, name, src):
        with self.lock:
            off = self.f.tell()
            with open(src, "rb") as s:
                shutil.copyfileobj(s, self.f, 1 << 20)
            self.files[name] = [off, self.f.tell() - off]

    def add_bytes(self, name, data):
        with self.lock:
            off = self.f.tell()
            self.f.write(data)
            self.files[name] = [off, len(data)]

    def finish(self, meta):
        meta = dict(meta, files=self.files)
        idx = json.dumps(meta, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        off = self.f.tell()
        self.f.write(idx)
        self.f.seek(0)
        self.f.write(MAGIC + struct.pack("<IIQQ", VERSION, 0, off, len(idx)))
        self.f.close()

    def abort(self):
        try:
            self.f.close()
        except OSError:
            pass


def _remux(ffmpeg, src, dst):
    """Re-wrap the Opus packets into a clean Ogg file (the audio is untouched); falls back to a plain copy."""
    if ffmpeg:
        r = subprocess.run([ffmpeg, "-v", "error", "-y", "-threads", "1", "-i", src, "-vn", "-map_metadata", "-1",
                            "-c:a", "copy", "-f", "ogg", dst],
                           capture_output=True, text=True, creationflags=NO_WINDOW)
        if r.returncode == 0 and os.path.isfile(dst) and os.path.getsize(dst) > 0:
            return
    shutil.copyfile(src, dst)


def _remux_batch(ffmpeg, pairs):
    """Re-wrap a batch of (src, dst) Opus files in a single FFmpeg invocation; falls back per-file on error."""
    if not pairs:
        return
    if ffmpeg and len(pairs) > 1:
        cmd = [ffmpeg, "-v", "error", "-y", "-threads", "1"]
        for src, _dst in pairs:
            cmd += ["-i", src]
        for n, (_src, dst) in enumerate(pairs):
            cmd += ["-map", "%d:a" % n, "-vn", "-map_metadata", "-1", "-c:a", "copy", "-f", "ogg", dst]
        r = subprocess.run(cmd, capture_output=True, text=True, creationflags=NO_WINDOW)
        if r.returncode == 0 and all(os.path.isfile(dst) and os.path.getsize(dst) > 0 for _src, dst in pairs):
            return
    for src, dst in pairs:
        _remux(ffmpeg, src, dst)


# ------------------------------------------------------------------------------------------------ writing
def _write_tracks(writer, tracks, index, rpf, work, pool, workers, cache_dirs, cancel, step):
    """Cut the tracks out of the archive and add them to the pack. step() is called before each one."""
    import awc_radio as radio  # noqa: PLC0415  (awc_radio imports this module only on demand)
    ffmpeg = find_ffmpeg()
    batch_size = 16 if ffmpeg else 1
    ahead = threading.Semaphore(max(2, workers * 2))
    futures = []

    def finish_batch(items):
        try:
            pairs = [(src, os.path.join(work, key + ".out")) for key, src, _own in items]
            _remux_batch(ffmpeg, pairs)
            for (key, src, own), (_s, dst) in zip(items, pairs):
                writer.add_file("t/" + key, dst)
                for p in (dst, src if own else None):
                    if p:
                        try:
                            os.remove(p)
                        except OSError:
                            pass
        finally:
            ahead.release()

    errors = []
    pending = []
    try:
        for key in sorted(tracks):
            if cancel.is_set() or any(x.done() and x.exception() for x in futures):
                break
            src = next((os.path.join(d, "r_%s.opus" % key) for d in cache_dirs
                        if os.path.isfile(os.path.join(d, "r_%s.opus" % key))), None)
            own = src is None
            step()
            if own:
                src = os.path.join(work, key + ".orig")
                radio.extract_track(index, rpf, tracks[key], src + ".part")
                os.replace(src + ".part", src)
            pending.append((key, src, own))
            if len(pending) >= batch_size:
                while not ahead.acquire(timeout=0.5):
                    if cancel.is_set():
                        raise Cancelled()
                batch, pending = pending, []
                futures.append(pool.submit(finish_batch, batch))
        if pending and not cancel.is_set():
            while not ahead.acquire(timeout=0.5):
                if cancel.is_set():
                    raise Cancelled()
            batch, pending = pending, []
            futures.append(pool.submit(finish_batch, batch))
    finally:
        for _k, src, own in pending:
            if own:
                try:
                    os.remove(src)
                except OSError:
                    pass
        for fu in futures:                                  # nothing may still be writing when the pack is closed
            try:
                fu.result()
            except Exception as e:  # noqa: BLE001
                errors.append(e)
    if cancel.is_set():
        raise Cancelled()
    if errors:
        raise ExportError(str(errors[0]))


def _chunk_score_pieces(pieces, max_pcm_bytes=600_000_000):
    """Group interactive score pieces by sub-group into chunks whose unique decoded PCM fits under `max_pcm_bytes`."""
    by_sub = {}
    for p in pieces:
        by_sub.setdefault(p.get("sub", ""), []).append(p)
    chunks, cur_chunk, cur_clips, cur_bytes = [], [], {}, 0
    for sub_pieces in by_sub.values():
        sub_clips = {}
        for p in sub_pieces:
            for part in p.get("parts", []):
                for c in part["clips"]:
                    sub_clips.setdefault(c[0], c[2] * 4)
        added = sum(b for pos, b in sub_clips.items() if pos not in cur_clips)
        if cur_chunk and cur_bytes + added > max_pcm_bytes:
            chunks.append(cur_chunk)
            cur_chunk, cur_clips, cur_bytes = [], {}, 0
        cur_chunk.extend(sub_pieces)
        for pos, b in sub_clips.items():
            if pos not in cur_clips:
                cur_clips[pos] = b
                cur_bytes += b
    if cur_chunk:
        chunks.append(cur_chunk)
    return chunks


def _write_score(writer, pieces, min_sec, rpf, work, cancel, step, stage_dir=None):
    """Write a score group to the pack: copy/menu/places pieces as finished Ogg Opus tracks (t/s_<id>),
    and interactive pieces as deduplicated raw Ogg Opus stems (s/<pos_hex>) + compact timeline recipes
    for real-time on-device mixing in ScoreMixPlayer. Returns (lengths, mixes)."""
    import awc_score  # noqa: PLC0415

    stage = stage_dir or work
    os.makedirs(stage, exist_ok=True)
    lengths = {}
    mixes = {}

    copy_pieces = [p for p in pieces if p.get("copy")]
    mix_pieces = [p for p in pieces if not p.get("copy")]

    # 1) Copy/places/menu pieces (1:1 Opus copy or light FFmpeg for multi-layer menu tracks)
    if copy_pieces:
        ffmpeg = find_ffmpeg()
        workers = awc_score.worker_count()
        todo_copy = []
        for piece in copy_pieces:
            if cancel.is_set():
                raise Cancelled()
            key = "s_" + piece["id"]
            dst = os.path.join(stage, key + ".opus")
            len_f = os.path.join(stage, key + ".len")
            if os.path.isfile(dst) and os.path.isfile(len_f):
                try:
                    seconds = float(open(len_f, "r", encoding="utf-8").read().strip())
                    if seconds >= min_sec:
                        writer.add_file("t/" + key, dst)
                        lengths[key] = round(seconds, 2)
                    step()
                    continue
                except (OSError, ValueError):
                    pass
            todo_copy.append(piece)

        if todo_copy:
            def mix_copy(piece):
                if cancel.is_set():
                    return None
                dst = os.path.join(stage, "s_" + piece["id"] + ".opus")
                sec = awc_score.render(rpf, piece, dst, ffmpeg, cancel=cancel.is_set,
                                       tags={"TITLE": piece["title"], "ALBUM": piece["sub"]}, check_space=False)
                return piece["id"], dst, sec

            try:
                with ThreadPoolExecutor(max_workers=min(workers, len(todo_copy))) as pool:
                    futures = [pool.submit(mix_copy, x) for x in todo_copy]
                    try:
                        for fu in as_completed(futures):
                            res = fu.result()
                            if res:
                                pid, dst, seconds = res
                                key = "s_" + pid
                                try:
                                    with open(os.path.join(stage, key + ".len"), "w", encoding="utf-8") as lf:
                                        lf.write("%.4f" % seconds)
                                except OSError:
                                    pass
                                if seconds >= min_sec:
                                    writer.add_file("t/" + key, dst)
                                    lengths[key] = round(seconds, 2)
                                step()
                    except BaseException:
                        for fu in futures:
                            fu.cancel()
                        raise
            except InterruptedError:
                raise Cancelled() from None
            except awc_score.ScoreError as e:
                raise ExportError(str(e)) from None

    # 2) Interactive score pieces: deduplicate raw Opus stems + emit exact timeline recipes (zero FFmpeg!)
    if mix_pieces:
        rate = awc_score.RATE
        unique_stems = {}                                    # pos -> size
        piece_recipes = []
        for piece in mix_pieces:
            if cancel.is_set():
                raise Cancelled()
            placed, total = awc_score.timeline(piece["parts"])
            if not placed or total < min_sec:
                step()
                continue
            clips = []
            max_end = 0
            for begin, length, c in sorted(placed, key=lambda x: x[0]):
                pos, size, stem_frames = int(c[0]), int(c[1]), int(c[2])
                if size <= 0 or stem_frames <= 0:
                    continue
                unique_stems.setdefault(pos, size)
                start_f = int(round(begin * rate))
                dur_f = int(round(length * rate))
                if dur_f <= 0:
                    continue
                is_loop = 1 if c[4] else 0
                raw_hr = c[14] if len(c) >= 15 else 0
                hr = raw_hr - 65536 if raw_hr >= 32768 else raw_hr
                gain = round(10.0 ** (-hr / 2000.0), 5)
                fade_in_f = int(round((c[8] if len(c) >= 10 else 0) * rate / 1000.0))
                stem_name = c[5] if len(c) >= 6 and c[5] else ""
                clips.append(["s/%x" % pos, start_f, dur_f, is_loop, gain, fade_in_f, stem_frames, stem_name])
                end_f = start_f + (dur_f if is_loop else min(dur_f, stem_frames))
                if end_f > max_end:
                    max_end = end_f
            if clips and max_end > 0:
                sec = round(max_end / float(rate), 2)
                if sec >= min_sec:
                    key = "s_" + piece["id"]
                    piece_recipes.append((key, sec, clips))
            step()

        # Extract each unique raw Opus stem ONCE (headroom=0; gain is applied in ScoreMixPlayer)
        stem_tmp = os.path.join(work, "_stem.opus")
        with open(rpf, "rb") as rpf_fh:
            for pos, size in sorted(unique_stems.items()):
                if cancel.is_set():
                    raise Cancelled()
                awc_score._write_stream(rpf_fh, pos, size, stem_tmp, headroom=0)
                writer.add_file("s/%x" % pos, stem_tmp)
        try:
            os.remove(stem_tmp)
        except OSError:
            pass

        for key, sec, clips in piece_recipes:
            lengths[key] = sec
            mixes[key] = clips

    if cancel.is_set():
        raise Cancelled()
    return lengths, mixes


def export_packs(stations, index, rpf, folder, progress=None, cancel=None, cache_dirs=()):
    """Write one pack per station into `folder`; packs that are up to date stay as they are.

    stations: {name: {"songs": [...], "jingles": [...]}} (the chosen ones); index: the radio index (it knows where each
    song lies in audio.rpf); rpf: path of audio.rpf. progress(fraction, text); cancel: Event.
    Returns {"written": [names], "current": [names], "bytes": size of the written files}."""
    progress = progress or (lambda f, s: None)
    cancel = cancel or threading.Event()
    if not stations:
        raise ExportError(t("err_pick"))
    if not os.path.isdir(folder):
        raise ExportError(t("err_folder"))
    todo = plan(stations, index, folder)
    write = [n for n in stations if todo[n][2] != "current"]
    result = {"written": [], "current": [n for n in stations if todo[n][2] == "current"], "bytes": 0}
    if not write:
        progress(1.0, "")
        return result
    sizes = [estimate_bytes({n: stations[n]}) for n in write]
    need = sum(sizes) * 1.05 + max(sizes)                        # an old pack stays until the new one is complete
    if shutil.disk_usage(folder).free < need + 50_000_000:
        raise ExportError(t("err_space", s=human(need)))
    jobs = {n: {x["id"]: x for x in stations[n]["pieces"]} if stations[n].get("score") else
            {track_key(tr): tr for tr in all_tracks(stations[n])} for n in write}
    total, done = sum(len(j) for j in jobs.values()), [0]
    work = os.path.join(folder, ".awc_pack_work")
    shutil.rmtree(work, ignore_errors=True)
    os.makedirs(work)
    workers = max(1, os.cpu_count() or 2)
    try:
        with ThreadPoolExecutor(max_workers=workers) as pool:
            for name in write:
                path, sig, _state = todo[name]
                writer = PackWriter(path + ".part")
                count = [0]

                score = stations[name].get("score")
                stage_dir = os.path.join(folder, ".awc_score_stage_%s_%s" % (score, sig[:12])) if score else None

                def step():
                    count[0] += 1
                    done[0] += 1
                    progress(0.99 * (done[0] - 1) / total,
                             t("st_mix" if score else "st_extract", station=name, i=count[0], n=len(jobs[name])))

                try:
                    lengths, mixes = {}, {}
                    if score:
                        lengths, mixes = _write_score(writer, stations[name]["pieces"], stations[name].get("min", SCORE_MIN), rpf, work,
                                                      cancel, step, stage_dir=stage_dir)
                    else:
                        _write_tracks(writer, jobs[name], index, rpf, work, pool, workers, cache_dirs, cancel, step)
                    logo = b"" if score or "news_items" in stations[name] else _logo(name)
                    entry = station_entry(name, stations[name], bool(logo))
                    if score:                                 # the pieces that are in it, with their real length and optional live mix recipe
                        out_pieces = []
                        for x in entry["pieces"]:
                            if x["k"] not in lengths:
                                continue
                            rec = dict(x, s=lengths[x["k"]])
                            if x["k"] in mixes:
                                rec["mix"] = mixes[x["k"]]
                            out_pieces.append(rec)
                        entry["pieces"] = out_pieces
                    if logo:
                        writer.add_bytes(entry["logo"], logo)
                    meta = {"v": VERSION, "created": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
                            "sig": sig, "stations": [entry]}
                    if stations[name].get("podcast"):
                        meta.update(stations=[], podcasts=[entry])
                    if stations[name].get("playlist"):
                        meta.update(stations=[], playlists=[entry])
                    if "news_items" in stations[name]:
                        meta.update(stations=[], news=[entry])
                    if score:
                        meta.update(stations=[], scores=[entry])
                    writer.finish(meta)
                    os.replace(path + ".part", path)
                    if stage_dir:
                        shutil.rmtree(stage_dir, ignore_errors=True)
                except BaseException:
                    writer.abort()
                    try:
                        os.remove(path + ".part")
                    except OSError:
                        pass
                    raise
                result["written"].append(name)
                result["bytes"] += os.path.getsize(path)
    finally:
        shutil.rmtree(work, ignore_errors=True)
    progress(1.0, "")
    return result


# ------------------------------------------------------------------------------------------------ dialog (used by awc_radio.py)
def open_dialog(app):
    """Dialog for AWC Radio: pick the folder and the stations, then write the station packs."""
    import queue
    import tkinter as tk
    from tkinter import filedialog, messagebox, ttk

    import awc_radio as radio
    sources = pack_sources(app.index, app.cfg.get("rpf", ""))
    names = list(sources)
    win = tk.Toplevel(app)
    win.title(t("title"))
    win.configure(bg=radio.BG)
    win.geometry("680x660")
    win.transient(app)
    q = queue.Queue()
    cancel = threading.Event()
    busy = [False]
    state = {}                                      # station -> "new" | "changed" | "current" in the chosen folder
    var_folder = tk.StringVar(value=app.cfg.get("pack_dir") or "")

    tk.Label(win, text=t("title"), bg=radio.BG, fg=radio.ACCENT, font=("Segoe UI", 16, "bold")).pack(anchor="w", padx=16, pady=(14, 2))
    tk.Label(win, text=t("intro"), bg=radio.BG, fg=radio.DIM, wraplength=640, justify="left").pack(anchor="w", padx=16)
    tk.Label(win, text=t("folder"), bg=radio.BG, fg=radio.FG).pack(anchor="w", padx=16, pady=(10, 2))
    row = tk.Frame(win, bg=radio.BG)
    row.pack(fill="x", padx=16)
    entry = ttk.Entry(row, textvariable=var_folder)
    entry.pack(side="left", fill="x", expand=True)
    btn_browse = ttk.Button(row, text=t("browse"))
    btn_browse.pack(side="left", padx=(8, 0))
    top = tk.Frame(win, bg=radio.BG)
    top.pack(fill="x", padx=16, pady=(10, 2))
    tk.Label(top, text=t("stations"), bg=radio.BG, fg=radio.FG).pack(side="left")
    btns = tk.Frame(win, bg=radio.BG)                # the lower part is packed first: it stays visible in a small window
    btns.pack(side="bottom", fill="x", padx=16, pady=12)
    lbl_status = tk.Label(win, text="", bg=radio.BG, fg=radio.DIM, anchor="w", wraplength=640, justify="left")
    lbl_status.pack(side="bottom", fill="x", padx=16)
    bar = ttk.Progressbar(win, maximum=1.0)
    bar.pack(side="bottom", fill="x", padx=16, pady=(10, 2))
    lbl_size = tk.Label(win, text="", bg=radio.BG, fg=radio.FG, anchor="w", wraplength=640, justify="left")
    lbl_size.pack(side="bottom", fill="x", padx=16, pady=(8, 0))
    box = tk.Frame(win, bg=radio.BG)
    box.pack(fill="both", expand=True, padx=16)
    lb = tk.Listbox(box, selectmode="multiple", exportselection=False, bg=radio.PANEL, fg=radio.FG, selectbackground=radio.CARD_SEL,
                    selectforeground=radio.FG, highlightthickness=0, borderwidth=0, activestyle="none", font=("Segoe UI", 10))
    sb = ttk.Scrollbar(box, orient="vertical", command=lb.yview)
    lb.configure(yscrollcommand=sb.set)
    sb.pack(side="right", fill="y")
    lb.pack(side="left", fill="both", expand=True)
    btn_make = ttk.Button(btns, text=t("create"), style="Accent.TButton")
    btn_make.pack(side="left")
    btn_cancel = ttk.Button(btns, text=t("close"))
    btn_cancel.pack(side="right")

    def chosen():
        return {names[i]: sources[names[i]] for i in lb.curselection()}

    def refresh(*_):
        sel = chosen()
        write = {n: s for n, s in sel.items() if state.get(n) != "current"}
        lbl_size.config(text=t("size", n=len(write), s=human(estimate_bytes(write)), c=len(sel) - len(write)))
        if not busy[0]:
            btn_make.config(state="normal" if sel else "disabled")

    def pick(which):
        if busy[0]:
            return
        lb.select_clear(0, "end")
        for i, nm in enumerate(names):
            if which == "all" or (which == "changed" and state.get(nm) != "current"):
                lb.select_set(i)
        refresh()

    def fill(select_all=False):
        """Show what the chosen folder holds already."""
        selected = set(range(len(names))) if select_all else set(lb.curselection())
        folder = var_folder.get().strip()
        state.clear()
        if os.path.isdir(folder):
            state.update({n: v[2] for n, v in plan(sources, app.index, folder).items()})
        top_row = lb.yview()[0]
        lb.delete(0, "end")
        for nm in names:
            st = sources[nm]
            count = len(st.get("news_items") or st.get("songs", st.get("pieces", [])))
            line = "%s%s   –   %s   (%d)" % ("Podcast: " if st.get("podcast") else "", t("news") if "news_items" in st else nm,
                                             human(estimate_bytes({nm: st})), count)
            if nm in state:
                line += "   ·   %s" % t(state[nm])
            lb.insert("end", line)
        for i in selected:
            lb.select_set(i)
        lb.yview_moveto(top_row)
        refresh()

    ttk.Button(top, text=t("none"), command=lambda: pick("none")).pack(side="right")
    ttk.Button(top, text=t("all"), command=lambda: pick("all")).pack(side="right", padx=6)
    ttk.Button(top, text=t("changed_only"), command=lambda: pick("changed")).pack(side="right")

    def browse():
        p = filedialog.askdirectory(parent=win, title=t("folder"), initialdir=var_folder.get() or None)
        if p:
            var_folder.set(os.path.normpath(p))
            fill()

    def start():
        sel = chosen()
        folder = var_folder.get().strip()
        if not os.path.isdir(folder):
            browse()
            return
        if not sel:
            messagebox.showwarning(t("title"), t("err_pick"), parent=win)
            return
        app.cfg["pack_dir"] = folder
        radio.save_settings(app.cfg)
        busy[0] = True
        cancel.clear()
        for w in (btn_make, btn_browse, entry, lb):
            w.config(state="disabled")
        btn_cancel.config(text=t("cancel"))

        def work():
            try:
                res = export_packs(sel, app.index, app.cfg["rpf"], folder, lambda f, s: q.put(("prog", f, s)), cancel,
                                   cache_dirs=(radio.cache_dir(),))
                q.put(("done", folder, res))
            except Cancelled:
                q.put(("fail", t("cancelled")))
            except Exception as e:  # noqa: BLE001
                q.put(("fail", str(e) if isinstance(e, ExportError) else t("err", e=e)))
        threading.Thread(target=work, daemon=True).start()

    def finish_ui():
        busy[0] = False
        btn_cancel.config(text=t("close"))
        for w in (btn_browse, entry, lb):
            w.config(state="normal")
        bar["value"] = 0
        fill()

    def poll():
        try:
            while True:
                m = q.get_nowait()
                if m[0] == "prog":
                    bar["value"] = m[1]
                    lbl_status.config(text=m[2])
                elif m[0] == "done":
                    finish_ui()
                    lbl_status.config(text="")
                    messagebox.showinfo(t("title"), t("done", w=len(m[2]["written"]), c=len(m[2]["current"]), p=m[1]), parent=win)
                elif m[0] == "fail":
                    finish_ui()
                    lbl_status.config(text=m[1])
                    messagebox.showerror(t("title"), m[1], parent=win)
        except queue.Empty:
            pass
        if win.winfo_exists():
            win.after(150, poll)

    def close():
        if busy[0]:
            cancel.set()
            lbl_status.config(text=t("cancelled"))
        else:
            win.destroy()

    lb.bind("<<ListboxSelect>>", refresh)
    entry.bind("<Return>", lambda _e: fill())
    entry.bind("<FocusOut>", lambda _e: None if busy[0] else fill())
    btn_browse.config(command=browse)
    btn_make.config(command=start)
    btn_cancel.config(command=close)
    win.protocol("WM_DELETE_WINDOW", close)
    fill(select_all=True)
    poll()


# ------------------------------------------------------------------------------------------------ command line (for tests / scripts)
def main(argv=None):
    import argparse
    import awc_radio as radio
    ap = argparse.ArgumentParser(description="Write AWC Radio packs (.radiopak, .podpak, .scorepak) for the Android app")
    ap.add_argument("folder", help="folder for the packs (one file per station and podcast); up-to-date files are left alone")
    ap.add_argument("--stations", nargs="*", help='station, podcast and score names such as "Score: Open World" (default: all)')
    a = ap.parse_args(argv)
    cfg = radio.load_settings()
    idx = radio.load_index(cfg["rpf"], cfg.get("pool", ""))
    if not idx:
        raise SystemExit("no radio index yet: start AWC Radio once")
    stations = {k: v for k, v in pack_sources(idx, cfg["rpf"]).items() if not a.stations or k in a.stations}
    os.makedirs(a.folder, exist_ok=True)
    t0 = time.time()
    is_tty = sys.stdout.isatty()
    last = [-1, "", 0.0]

    def show_prog(f, s):
        pct = int(f * 100)
        if is_tty:
            print("\r%3d%% %s   " % (pct, s), end="", flush=True)
            return
        pack = s.split(":", 1)[0] if ":" in s else s
        now = time.time()
        if pack != last[1] or pct >= last[0] + 2 or (now - last[2]) >= 10.0 or pct >= 100:
            last[0], last[1], last[2] = pct, pack, now
            if s:
                print("[%5.0fs] %3d%% %s" % (now - t0, pct, s), flush=True)

    try:
        res = export_packs(stations, idx, cfg["rpf"], a.folder, show_prog,
                           cache_dirs=(radio.cache_dir(),))
    except (ExportError, Cancelled) as e:
        raise SystemExit("error: %s" % e) from e                # exit code 1, no error dialog in the windowed exe
    prefix = "\n" if is_tty else ""
    print("%sOK %d written (%s), %d up to date, in %.0fs" % (prefix, len(res["written"]), human(res["bytes"]), len(res["current"]),
                                                             time.time() - t0), flush=True)


if __name__ == "__main__":
    main()
