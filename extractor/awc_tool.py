"""AWC Tool - find, play and extract RAGE AWC music streams.

Finds music streams in standalone AWC files and (via header scan for 'ADAT') inside RPF archives.
The score of the game (its interactive music) has a window of its own, see awc_score_ui.
So have the contents of an RPF9 archive that can be read without decrypting anything, see awc_rpf_ui.
A whole folder can be searched recursively for *.rpf and *.awc files.
The user interface language can be switched at runtime (English / Deutsch).

Requires Python 3 (tkinter) and ffmpeg/ffplay in the PATH (or next to the program).
Run:  python awc_tool.py [--lang=en|de] [--score] [folder | file.awc | file.rpf ...]   (--score: open the score window)
"""
import bisect
import collections
import os
import queue
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import tkinter as tk
import hashlib
import json
from concurrent.futures import ThreadPoolExecutor
from tkinter import filedialog, messagebox, simpledialog, ttk

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import awc_core as core  # noqa: E402
import awc_i18n  # noqa: E402
import awc_config as gamecfg  # noqa: E402
import awc_credits as credits  # noqa: E402
import awc_gamedata as gamedata  # noqa: E402
import awc_icons as icons  # noqa: E402
import awc_names as names  # noqa: E402
import awc_score as score  # noqa: E402
import awc_speech as speech  # noqa: E402
import awc_texts as texts  # noqa: E402
import awc_theme as theme  # noqa: E402
from awc_core import AwcError, AwcFile, AwcRef  # noqa: E402
from awc_i18n import LANGUAGES, tr  # noqa: E402

NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
# format id -> (extension, ffmpeg args, approx. bytes per second of stereo audio)
FORMATS = {
    "opus": ("opus", None, 16000),
    "flac": ("flac", ["-c:a", "flac"], 170000),
    "wav": ("wav", ["-c:a", "pcm_s16le"], 192000),
    "mp3": ("mp3", ["-c:a", "libmp3lame", "-b:a", "320k"], 40000),
    "audacity": ("lof", ["-c:a", "pcm_s16le"], 384000),
}
FORMAT_IDS = list(FORMATS)


def find_tool(name):
    """Look for ffmpeg/ffplay next to the exe / script first, then in PATH."""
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
    return shutil.which(name)


def fmt_time(sec):
    sec = max(0, int(sec))
    h, r = divmod(sec, 3600)
    m, s = divmod(r, 60)
    return "%d:%02d:%02d" % (h, m, s) if h else "%02d:%02d" % (m, s)


def fmt_size(n):
    n = float(n)
    for unit in ("B", "KB", "MB", "GB", "TB"):
        if n < 1024 or unit == "TB":
            return "%.0f %s" % (n, unit) if unit == "B" else "%.1f %s" % (n, unit)
        n /= 1024.0


def _names_file():
    return os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~"), "AWC-Tool", "group_names.json")


def load_group_names():
    """{archive path (lower case): {group number as str: custom name}} - set via right click > Rename group."""
    try:
        with open(_names_file(), "r", encoding="utf-8") as f:
            d = json.load(f)
        return d if isinstance(d, dict) else {}
    except (OSError, ValueError):
        return {}


def save_group_names(d):
    try:
        os.makedirs(os.path.dirname(_names_file()), exist_ok=True)
        with open(_names_file(), "w", encoding="utf-8") as f:
            json.dump(d, f, ensure_ascii=False, indent=1)
    except OSError:
        pass


class ScoreRef:
    """A piece of the score in the view by station. It behaves like an AWC with one stream, so that playing and extracting
    work as for everything else; its audio is mixed from the recordings of its layers when it is needed (awc_score)."""
    score = True

    def __init__(self, path, piece, ffmpeg):
        self.path, self.piece, self.ffmpeg = path, piece, ffmpeg
        self.key = "score:%s:%s" % (path, piece["id"])
        self.name = piece["sub"]
        self.base, self.group, self.tid, self.cues, self.in_rpf = 0, 0, None, [], True
        self.size = max(1, int(piece["sec"] * 24500))                # about its size as 192k Opus, for the progress bar
        self.container = os.path.splitext(os.path.basename(path))[0]
        stream = core.AwcStream(0, 0, 48000, 0x0B)                 # Opus
        stream.opus_channels, stream.est_seconds = 2, piece["sec"]
        self.streams = [stream]

    def extract(self, jobs, progress=None, cancel=None, tags=None):
        made = {}
        for index, target in jobs.items():
            own = dict((tags or {}).get(index) or {"TITLE": self.piece["title"]}, COMMENT=self.piece["name"])
            made[index] = score.render(self.path, self.piece, target, self.ffmpeg, cancel=cancel, tags=own)
        if progress:
            progress(1.0)
        return made


def safe_name(s):
    return "".join(c if c not in '<>:"/\\|?*' else "_" for c in s)


class App(tk.Tk):
    def __init__(self, paths):
        super().__init__()
        self.geometry("1120x720")
        self.minsize(960, 620)

        self.ffmpeg = find_tool("ffmpeg")
        self.ffplay = find_tool("ffplay")
        self.cache_dir = tempfile.mkdtemp(prefix="awctool_")
        self.q = queue.Queue()
        self.nodes = {}            # iid -> ("container", dict) | ("awc", AwcRef) | ("stream", (AwcRef, AwcStream))
        self.refs = {}             # ref.key -> AwcRef
        self.containers = set()    # paths that are already loaded
        self.group_names = load_group_names()
        self.names = names.NameStore()   # known titles/artists per stream ID
        self.stations = names.load_stations()   # station names found in the game config
        self._runs = None          # cache of _station_runs()
        self.icons_busy = False
        self._icon_img = None
        self._small_icons = {}     # logo path -> small PhotoImage for the tree
        self.cue_info = {}         # ref.key -> [(standalone AWC name, stream id) or None] per cue of a mix
        self.game_titles = {}      # track number -> (title, artist) of the game's own table (awc_texts)
        self.sid_titles = {}       # stream id -> (title, artist) of the same table
        self.score_data = {}       # container path -> pieces of its score; None while they are read, [] if there are none
        self.score_refs = {}       # ScoreRef.key -> ScoreRef
        self.score_rows = {}       # container path -> the row that says the score is being read
        self.cache = {}            # (ref.key, stream_idx) -> (opus_path, seconds)  (playback/extract cache)
        self.loaded = []           # the scanned containers, in the order they were added
        self.station_data = {}     # container path -> what _stations_read() found, or None
        self.node_info = {}        # stream node of the view by station -> (category, number, entry, station)
        self.stream_nodes = {}     # (ref.key, stream_idx) -> its nodes there (an advert runs on several stations)
        self.cur_node = None       # the row that was played or chosen last, for its name and logo
        self.rebuild_pending = False
        self.busy = False
        self.cancel_flag = False
        self._i18n = []            # (widget, option, key) for live re-translation
        self._status = ("st_ready", {})

        # player state
        self.proc = None
        self.cur = None            # (AwcRef, AwcStream)
        self.cur_path = None
        self.duration = 0.0
        self.pos = 0.0
        self.t0 = 0.0
        self.playing = False
        self.dragging = False
        self.want_play = None

        self._build()
        self.retranslate()
        saved_theme = awc_i18n.get_setting("theme", "system")
        if saved_theme not in theme.THEMES:
            saved_theme = "system"
        self.theme_box.current(theme.THEMES.index(saved_theme))
        theme.apply(self, saved_theme)
        self.protocol("WM_DELETE_WINDOW", self._close)
        self.after(100, self._poll)
        self.after(200, self._tick)
        if not self.ffmpeg or not self.ffplay:
            messagebox.showwarning(tr("dlg_ffmpeg_title"), tr("dlg_ffmpeg_body"))
        if paths:
            self.after(300, lambda: self.start_scan(paths))

    # ------------------------------------------------------------ i18n helpers
    def _reg(self, widget, option, key):
        """Register a widget option that is filled from the translation table."""
        self._i18n.append((widget, option, key))
        widget.configure(**{option: tr(key)})
        return widget

    def set_status(self, key, **kw):
        self._status = (key, kw)
        self.status.config(text=tr(key, **kw))

    def _fmt_id(self):
        i = self.fmt.current()
        return FORMAT_IDS[i if i >= 0 else 0]

    def _set_fmt(self, fmt_id):
        self.fmt.current(FORMAT_IDS.index(fmt_id))

    def retranslate(self):
        """Apply the current language to every visible text."""
        self.title(tr("app_title"))
        for widget, option, key in self._i18n:
            widget.configure(**{option: tr(key)})
        self.tree.heading("#0", text=tr("h_tree"))
        for col, key in (("id", "h_id"), ("codec", "h_codec"), ("ch", "h_ch"), ("dur", "h_dur"), ("size", "h_size")):
            self.tree.heading(col, text=tr(key))
        idx = self.fmt.current()
        self.fmt.config(values=[tr("fmt_" + f) for f in FORMAT_IDS])
        self.fmt.current(idx if idx >= 0 else 0)
        tidx = self.theme_box.current()
        self.theme_box.config(values=[tr("theme_" + t) for t in theme.THEMES])
        self.theme_box.current(tidx if tidx >= 0 else 0)
        self._set_play_btn()
        self.status.config(text=tr(self._status[0], **self._status[1]))
        if self.cur:
            self.lbl_now.config(text="%s  –  %s" % (self.cur[0].name, self._label_of(*self.cur)))
        else:
            self.lbl_now.config(text=tr("lbl_no_track"))
        self._retranslate_tree()
        if self.by_station.get() and any(self.station_data.values()):
            self._rebuild_tree()
        self._update_count()
        self._update_ui()

    @staticmethod
    def _gkey(cpath):
        return os.path.normcase(os.path.abspath(cpath))

    def _gname(self, cpath, g):
        return self.group_names.get(self._gkey(cpath), {}).get(str(g), "")

    def _node_of(self, ref, s):
        """The row of the view by station that stands for a stream: the one used last, else its first; or None."""
        nodes = self.stream_nodes.get((ref.key, s.index))
        if not nodes:
            return None
        return self.cur_node if self.cur_node in nodes else nodes[0]

    def _label_of(self, ref, s):
        node = self._node_of(ref, s)
        return self._station_label(*self.node_info[node][:3]) if node else self._stream_text(s)

    def _place(self, iid):
        """(name, station, output sub folder) of a row of the view by station."""
        category, number, entry, station = self.node_info[iid]
        if category == "score":
            folder = os.path.join(station, safe_name(tr("score_" + entry[4][0])), safe_name(entry[4][1]))
        elif category == "podcast":
            folder = os.path.join(tr("grp_podcasts"), safe_name(station))
        else:
            folder = os.path.join(safe_name(station), safe_name(tr("cat_" + category)))
        return self._station_label(category, number, entry), station, folder

    def _game_label(self, found):
        """"Artist - Title" of an entry of the game's table, or ""."""
        if not found:
            return ""
        title, artist = texts.pretty(found[0]), texts.pretty(found[1])
        return "%s – %s" % (artist, title) if artist else title

    def _stream_text(self, s):
        label = names.track_label(self.names.get(s.id)) or self._game_label(self.sid_titles.get(s.id))
        return "%s   [%s]" % (label, s.label) if label else s.label

    def _station(self, ref, s):
        node = self._node_of(ref, s)
        if node:
            return self.node_info[node][3]
        rec = self.names.get(s.id) or {}
        st = rec.get("station")
        if st:
            return st
        st = self._inferred_station(ref)
        if st:
            return st
        name = self._gname(ref.path, ref.group) if ref.in_rpf and ref.group else ""
        return "" if " + " in name else name

    def _cue_label(self, ref, k):
        """Name of the track that starts at marker k of a mix: its title if known, else its number."""
        val = ref.cues[k][1]
        link = (self.cue_info.get(ref.key) or [None] * (k + 1))[k]
        title = names.track_label(self.names.get(link[1])) if link else ""
        title = title or self._game_label(self.game_titles.get(val))
        return title or tr("cue_track", v=val)

    def _cue_text(self, ref, k):
        return "%s  %s" % (fmt_time(ref.cues[k][0]), self._cue_label(ref, k))

    def _group_text(self, cpath, g):
        name = self._gname(cpath, g)
        return tr("grp_label_named", g=g, name=name) if name else tr("grp_label", g=g)

    def _group_dir(self, ref):
        """Output sub folder of an AWC inside an archive: group_03 or group_03_<custom name>."""
        if not ref.in_rpf or not ref.group:
            return ""
        name = self._gname(ref.path, ref.group)
        return "group_%02d" % ref.group + ("_" + safe_name(name) if name else "")

    def _retranslate_tree(self):
        for iid, (kind, obj) in self.nodes.items():
            if kind == "group":
                self.tree.item(iid, text=self._group_text(obj[0], obj[1]))
                self.tree.set(iid, "ch", tr("n_awc", n=obj[2]))
            elif kind == "stream":
                ref, s = obj
                if iid not in self.node_info:
                    self.tree.item(iid, text=self._stream_text(s))
                self.tree.set(iid, "ch", tr("stereo") if s.opus_channels == 2 else tr("mono"))
            elif kind == "cue":
                self.tree.item(iid, text=self._cue_text(obj[0], obj[2]))
            elif kind == "container":
                self.tree.set(iid, "ch", tr("n_awc", n=len(obj["items"])))

    def change_language(self, _e=None):
        code = list(LANGUAGES)[self.lang_box.current()]
        awc_i18n.set_lang(code)
        awc_i18n.save_lang(code)
        self.retranslate()

    def change_theme(self, _e=None):
        idx = self.theme_box.current()
        mode = theme.THEMES[idx if 0 <= idx < len(theme.THEMES) else 0]
        awc_i18n.set_setting("theme", mode)
        theme.apply(self, mode)

    # ------------------------------------------------------------------ GUI
    def _build(self):
        pad = {"padx": 8, "pady": 4}
        top = ttk.Frame(self)
        top.pack(fill="x", **pad)
        self._reg(ttk.Button(top, command=self.pick_folder), "text", "btn_scan_folder").pack(side="left")
        self._reg(ttk.Button(top, command=self.open_files), "text", "btn_open_files").pack(side="left", padx=6)
        self._reg(ttk.Button(top, command=self.clear), "text", "btn_clear").pack(side="left")
        self.use_cache = tk.BooleanVar(value=True)
        self._reg(ttk.Checkbutton(top, variable=self.use_cache), "text", "chk_cache").pack(side="left", padx=12)
        self.btn_scan_cancel = self._reg(ttk.Button(top, command=self.cancel, state="disabled"), "text", "btn_scan_cancel")
        self.btn_scan_cancel.pack(side="left")
        ttk.Separator(top, orient="vertical").pack(side="left", fill="y", padx=10)
        self._reg(ttk.Button(top, command=self.open_score), "text", "btn_score").pack(side="left")
        self._reg(ttk.Button(top, command=self.open_missions), "text", "score_btn_missions").pack(side="left", padx=(6, 0))
        self._reg(ttk.Button(top, command=self.open_archive), "text", "btn_rpf").pack(side="left", padx=(6, 0))
        # language and theme switches (right side)
        self.lang_box = ttk.Combobox(top, values=list(LANGUAGES.values()), state="readonly", width=10)
        self.lang_box.current(list(LANGUAGES).index(awc_i18n.get_lang()))
        self.lang_box.pack(side="right")
        self.lang_box.bind("<<ComboboxSelected>>", self.change_language)
        self._reg(ttk.Label(top), "text", "lbl_language").pack(side="right", padx=(10, 4))
        self.theme_box = ttk.Combobox(top, values=[tr("theme_" + t) for t in theme.THEMES], state="readonly", width=8)
        self.theme_box.current(0)
        self.theme_box.pack(side="right")
        self.theme_box.bind("<<ComboboxSelected>>", self.change_theme)
        self._reg(ttk.Label(top), "text", "lbl_theme").pack(side="right", padx=(10, 4))
        self.lbl_count = ttk.Label(top, text="")
        self.lbl_count.pack(side="right", padx=8)

        mid = ttk.Frame(self)
        mid.pack(fill="both", expand=True, **pad)
        cols = ("id", "codec", "ch", "dur", "size")
        ttk.Style(self).configure("Treeview", rowheight=24)     # room for the small station logos
        self.tree = ttk.Treeview(mid, columns=cols, selectmode="extended")
        for c, w in (("id", 90), ("codec", 70), ("ch", 70), ("dur", 90), ("size", 90)):
            self.tree.column(c, width=w, anchor="center")
        self.tree.column("#0", width=470)
        sb = ttk.Scrollbar(mid, orient="vertical", command=self.tree.yview)
        self.tree.configure(yscrollcommand=sb.set)
        self.tree.pack(side="left", fill="both", expand=True)
        sb.pack(side="left", fill="y")
        self.tree.bind("<Double-1>", self._dbl)
        self.tree.bind("<Button-3>", self._context_menu)

        nf = self._reg(ttk.LabelFrame(self), "text", "lf_names")
        nf.pack(fill="x", **pad)
        nrow = ttk.Frame(nf)
        nrow.pack(fill="x", padx=8, pady=6)
        self._reg(ttk.Button(nrow, command=self.import_names), "text", "btn_names_import").pack(side="left")
        self._reg(ttk.Button(nrow, command=self.export_template), "text", "btn_names_template").pack(side="left", padx=6)
        self._reg(ttk.Button(nrow, command=self.clear_names), "text", "btn_names_clear").pack(side="left")
        self.write_playlist = tk.BooleanVar(value=True)
        self._reg(ttk.Checkbutton(nrow, variable=self.write_playlist), "text", "chk_playlist").pack(side="left", padx=14)
        self.lbl_named = ttk.Label(nrow, text="", foreground="gray40")
        self.lbl_named.pack(side="right")
        nrow2 = ttk.Frame(nf)
        nrow2.pack(fill="x", padx=8, pady=(0, 6))
        self._reg(ttk.Button(nrow2, command=self.read_game_names), "text", "btn_names_game").pack(side="left")
        self._reg(ttk.Button(nrow2, command=self.read_credits), "text", "btn_names_credits").pack(side="left", padx=(6, 0))
        self._reg(ttk.Button(nrow2, command=self.icons_button), "text", "btn_icons").pack(side="left", padx=(6, 0))
        self.split_mixes = tk.BooleanVar(value=False)
        self._reg(ttk.Checkbutton(nrow2, variable=self.split_mixes), "text", "chk_split").pack(side="left", padx=14)
        self.by_station = tk.BooleanVar(value=True)
        self._reg(ttk.Checkbutton(nrow2, variable=self.by_station, command=self._view_changed), "text",
                  "chk_by_station").pack(side="left")

        pl = self._reg(ttk.LabelFrame(self), "text", "lf_player")
        pl.pack(fill="x", **pad)
        row = ttk.Frame(pl)
        row.pack(fill="x", padx=8, pady=6)
        self.btn_play = ttk.Button(row, width=13, command=self.toggle_play)
        self.btn_play.pack(side="left")
        self._reg(ttk.Button(row, width=8, command=self.stop), "text", "btn_stop").pack(side="left", padx=4)
        self.lbl_time = ttk.Label(row, text="00:00 / 00:00", width=18, anchor="center")
        self.lbl_time.pack(side="left", padx=6)
        self.seek = ttk.Scale(row, from_=0, to=1, orient="horizontal")
        self.seek.pack(side="left", fill="x", expand=True)
        self.seek.bind("<ButtonPress-1>", self._seek_press)
        self.seek.bind("<B1-Motion>", self._seek_drag)
        self.seek.bind("<ButtonRelease-1>", self._seek_release)
        self._reg(ttk.Label(row), "text", "lbl_volume").pack(side="left", padx=(12, 4))
        self.vol = ttk.Scale(row, from_=0, to=100, orient="horizontal", length=110)
        self.vol.set(80)
        self.vol.pack(side="left")
        self.vol.bind("<ButtonRelease-1>", self._vol_release)
        info = ttk.Frame(pl)
        info.pack(fill="x", padx=10, pady=(0, 6))
        self.lbl_icon = ttk.Label(info)
        self.lbl_now = ttk.Label(info, foreground="gray40")
        self.lbl_now.pack(side="left")

        ex = self._reg(ttk.LabelFrame(self), "text", "lf_extract")
        ex.pack(fill="x", **pad)
        r1 = ttk.Frame(ex)
        r1.pack(fill="x", padx=8, pady=(6, 2))
        self._reg(ttk.Label(r1), "text", "lbl_format").pack(side="left")
        self.fmt = ttk.Combobox(r1, state="readonly", width=30)
        self.fmt.config(values=[tr("fmt_" + f) for f in FORMAT_IDS])
        self.fmt.current(0)
        self.fmt.pack(side="left", padx=6)
        self._reg(ttk.Label(r1), "text", "lbl_outdir").pack(side="left", padx=(12, 0))
        self.outdir = tk.StringVar(value=os.path.join(os.path.expanduser("~"), "Music", "AWC-Export"))
        ttk.Entry(r1, textvariable=self.outdir).pack(side="left", fill="x", expand=True, padx=6)
        ttk.Button(r1, text="…", width=3, command=self.pick_out).pack(side="left")
        r2 = ttk.Frame(ex)
        r2.pack(fill="x", padx=8, pady=(2, 6))
        self.btn_sel = self._reg(ttk.Button(r2, command=lambda: self.extract(False)), "text", "btn_extract_sel")
        self.btn_sel.pack(side="left")
        self.btn_all = self._reg(ttk.Button(r2, command=lambda: self.extract(True)), "text", "btn_extract_all")
        self.btn_all.pack(side="left", padx=6)
        self.btn_cancel = self._reg(ttk.Button(r2, command=self.cancel, state="disabled"), "text", "btn_cancel")
        self.btn_cancel.pack(side="left")
        ttk.Separator(r2, orient="vertical").pack(side="left", fill="y", padx=10)
        self.btn_flac = self._reg(ttk.Button(r2, command=lambda: self.extract(False, "flac")), "text", "btn_to_flac")
        self.btn_flac.pack(side="left")
        self.btn_wav = self._reg(ttk.Button(r2, command=lambda: self.extract(False, "wav")), "text", "btn_to_wav")
        self.btn_wav.pack(side="left", padx=6)
        self._reg(ttk.Button(r2, command=self.open_out), "text", "btn_open_out").pack(side="right")
        self.minsec = tk.StringVar(value="0")
        ttk.Spinbox(r2, from_=0, to=36000, increment=10, width=6, textvariable=self.minsec).pack(
            side="right", padx=(0, 4))
        self._reg(ttk.Label(r2), "text", "lbl_minsec").pack(side="right", padx=(10, 4))

        bot = ttk.Frame(self)
        bot.pack(fill="x", padx=8, pady=(0, 8))
        self.bar = ttk.Progressbar(bot, maximum=1.0)
        self.bar.pack(fill="x")
        self.status = ttk.Label(bot, text="")
        self.status.pack(anchor="w", pady=(2, 0))

    def open_score(self):
        import awc_score_ui  # noqa: PLC0415
        awc_score_ui.open_window(self)

    def open_missions(self):
        import awc_mission_ui  # noqa: PLC0415
        awc_mission_ui.open_window(self)

    def open_archive(self):
        import awc_rpf_ui  # noqa: PLC0415
        awc_rpf_ui.open_window(self)

    # ----------------------------------------------------------------- scanning
    def pick_folder(self):
        d = filedialog.askdirectory(title=tr("dlg_pick_folder"))
        if d:
            self.start_scan([d])

    def open_files(self):
        paths = filedialog.askopenfilenames(
            title=tr("dlg_pick_files"),
            filetypes=[(tr("ft_awc_rpf"), "*.awc *.rpf"), (tr("ft_awc"), "*.awc"), (tr("ft_rpf"), "*.rpf"),
                       (tr("ft_all"), "*.*")])
        if paths:
            self.start_scan(list(paths))

    def start_scan(self, paths):
        if self.busy:
            messagebox.showinfo(tr("dlg_busy_title"), tr("dlg_busy"))
            return
        files = []
        for p in paths:
            p = os.path.abspath(p)
            if os.path.isdir(p):
                files.extend(core.collect_files(p))
            elif os.path.isfile(p):
                files.append(p)
        files = [f for f in files if f not in self.containers]
        if not files:
            self.set_status("st_no_new_files")
            return
        self.cancel_flag = False
        self._set_busy(True, scanning=True)
        self.set_status("st_scanning_n", n=len(files))
        threading.Thread(target=self._scan_worker, args=(files, self.use_cache.get()), daemon=True).start()

    def _scan_worker(self, files, use_cache):
        try:
            res = core.scan_files(
                files,
                progress=lambda fr, nm, nt: self.q.put(("scanprog", fr, nm)),
                cancel=lambda: self.cancel_flag,
                status=lambda t: self.q.put(("status", t)),
                use_cache=use_cache)
            self.q.put(("scanned", res, files))
        except InterruptedError:
            self.q.put(("done", "st_scan_cancelled", {}))
        except Exception as e:  # noqa: BLE001
            core.log_exc("scan_files", e)
            self.q.put(("done", "st_scan_error", {"e": e}))

    def _add_containers(self, res, files):
        n_awc = n_str = 0
        for c in res:
            self.containers.add(c["path"])
            self.loaded.append(c)
            self._insert_container(c)
            n_awc += len(c["items"])
            n_str += sum(len(it["streams"]) for it in c["items"])
        self._update_count()
        self._refresh_names()
        self._group_icons()
        if not res:
            self.set_status("st_scan_none", n=len(files))
        else:
            self.set_status("st_scan_done", c=len(res), a=n_awc, s=n_str)
            if icons.missing_stations() and self._icons_pools():
                self._icons_start(quiet=True)
            if self.by_station.get():
                self._stations_start()

    def _insert_container(self, c, only=None, parent_node=None):
        """The view by position of a container: groups, AWCs, streams. `only` limits it to these AWC keys (what the
        view by station could not assign), below `parent_node`."""
        items = c["items"] if only is None else [it for it in c["items"] if AwcRef(it).key in only]
        if not items:
            return
        tot_sec = sum(max((s["sec"] for s in it["streams"]), default=0) for it in items)
        try:
            csize = fmt_size(os.path.getsize(c["path"]))
        except OSError:
            csize = ""
        if parent_node is None:
            cid = self.tree.insert("", "end", text="%s  [%s]" % (c["path"], c["kind"].upper()), open=False,
                                   values=("", "", tr("n_awc", n=len(items)), fmt_time(tot_sec), csize))
            self.nodes[cid] = ("container", c)
        else:
            cid = self.tree.insert(parent_node, "end", text=tr("grp_other_position"), open=False,
                                   values=("", "", tr("n_awc", n=len(items)), fmt_time(tot_sec), ""))
            self.nodes[cid] = ("folder", None)
        # per-group totals (groups = clusters of AWCs that sit together in the archive, see core.add_groups)
        gstat = {}
        for it in items:
            st = gstat.setdefault(it.get("g", 0), [0, 0.0, 0])
            st[0] += 1
            st[1] += max((s["sec"] for s in it["streams"]), default=0)
            st[2] += it["length"] or 0
        tids = {}          # (group, track number) -> standalone AWC item that carries that number
        for it in items:
            if it.get("tid") is not None:
                tids.setdefault((it.get("g", 0), it["tid"]), it)
        gnodes = {}
        for it in sorted(items, key=lambda x: x["base"]):
            ref = AwcRef(it)
            ref = self.refs.setdefault(ref.key, ref)
            nsec = max((s.est_seconds for s in ref.streams), default=0)
            if not ref.in_rpf:
                parent = cid          # standalone AWC: streams directly under the container node
                self.tree.item(cid, text=ref.path)
            else:
                gparent = cid
                if ref.group:
                    if ref.group not in gnodes:
                        n, sec, size = gstat[ref.group]
                        gnodes[ref.group] = self.tree.insert(
                            cid, "end", text=self._group_text(c["path"], ref.group), open=False,
                            values=("", "", tr("n_awc", n=n), fmt_time(sec), fmt_size(size)))
                        self.nodes[gnodes[ref.group]] = ("group", (c["path"], ref.group, n))
                    gparent = gnodes[ref.group]
                parent = self.tree.insert(gparent, "end", text=ref.name, open=False,
                                          values=("", "", len(ref.streams), "~" + fmt_time(nsec),
                                                  fmt_size(ref.size)))
                self.nodes[parent] = ("awc", ref)
            for s in ref.streams:
                sid = self.tree.insert(parent, "end", text=self._stream_text(s),
                                       values=("%08X" % s.id, s.codec_name,
                                               tr("stereo") if s.opus_channels == 2 else tr("mono"),
                                               "~" + fmt_time(s.est_seconds), ""))
                self.nodes[sid] = ("stream", (ref, s))
                if ref.cues:
                    links = self.cue_info.setdefault(ref.key, [])
                    for k, (t, val) in enumerate(ref.cues):
                        cand = tids.get((ref.group, val))
                        if len(links) <= k:
                            links.append((cand["name"], cand["streams"][0]["id"]) if cand else None)
                        cid2 = self.tree.insert(sid, "end", text="", values=("", "", "", fmt_time(t), ""))
                        self.nodes[cid2] = ("cue", (ref, s, k))
                        self.tree.item(cid2, text=self._cue_text(ref, k))

    # ------------------------------------------------------------------ view by radio station
    CATEGORY_ORDER = ("podcast", "music", "set", "speech", "advert", "ident", "banter", "show", "bed", "talk", "other")

    @staticmethod
    def _category(kind):
        if kind.startswith("music_bed"):
            return "bed"
        if kind.startswith("music"):
            return "music"
        for start, cat in (("dj_banter", "banter"), ("ident", "ident"), ("show", "show"), ("talk", "talk"), ("news", "talk"), ("segment", "talk")):
            if kind.startswith(start):
                return cat
        return kind if kind in ("advert", "set", "podcast") else "other"

    def _view_changed(self):
        if self.by_station.get():
            self._stations_start()
        self._rebuild_tree()

    @staticmethod
    def _station_cache_path(path):
        d = os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~"), "AWC-Tool", "cache")
        os.makedirs(d, exist_ok=True)
        return os.path.join(d, "stations_" + hashlib.sha1(os.path.abspath(path).lower().encode("utf-8")).hexdigest() + ".json")

    @staticmethod
    def _station_fp(path):
        st = os.stat(path)
        dp = os.path.join(os.path.dirname(os.path.abspath(path)), "data.rpf")
        if os.path.isfile(dp):
            dst = os.stat(dp)
            dfp = [dst.st_size, int(dst.st_mtime)]
        else:
            dfp = [0, 0]
        return [st.st_size, int(st.st_mtime)] + dfp

    def _load_station_cache(self, path):
        if not self.use_cache.get():
            return None
        try:
            cf = self._station_cache_path(path)
            if not os.path.isfile(cf):
                return None
            with open(cf, "r", encoding="utf-8") as fh:
                c = json.load(fh)
            if c.get("v") != 2 or c.get("fp") != self._station_fp(path):
                return None
            data = c.get("data")
            if data is None:
                return None
            # Rebase string AWC keys ("path@base") and restore integer dict keys after JSON round-trip
            stations = {}
            for st_name, cats in data["stations"].items():
                stations[st_name] = {
                    cat: [("%s@%s" % (path, e[0].rpartition("@")[2]), e[1], e[2], e[3], e[4], e[5]) for e in entries]
                    for cat, entries in cats.items()
                }
            speech_items = data["speech"]
            for it in speech_items:
                it["path"] = path
            titles = {int(k): tuple(v) for k, v in data.get("titles", {}).items()}
            named = {int(k): tuple(v) for k, v in data.get("named", {}).items()}
            return {"stations": stations, "speech": speech_items, "titles": titles, "named": named}
        except (OSError, ValueError, KeyError, TypeError):
            return None

    def _save_station_cache(self, path, data):
        if data is None:
            return
        try:
            cf = self._station_cache_path(path)
            with open(cf, "w", encoding="utf-8") as fh:
                json.dump({"v": 2, "fp": self._station_fp(path), "data": data}, fh, separators=(",", ":"))
        except OSError:
            pass

    def _stations_start(self):
        todo = [c for c in self.loaded if c["kind"] == "rpf" and c["path"] not in self.station_data]
        if not todo:
            return
        uncached = []
        for c in todo:
            cached = self._load_station_cache(c["path"])
            if cached is not None:
                self._stations_done(c["path"], cached)
            else:
                self.station_data[c["path"]] = None             # being read
                uncached.append(c)
        if not uncached:
            return
        self.set_status("st_stations_reading")
        titles = {rec.get("title", "") for rec in self.names.tracks.values()}
        threading.Thread(target=self._stations_worker, args=(uncached, titles), daemon=True).start()

    def _stations_worker(self, containers, titles):
        for c in containers:
            path = c["path"]
            try:
                data = self._stations_read(path, c["items"], titles, cancel=lambda p=path: p not in self.containers)
                if data is not None:
                    self._save_station_cache(path, data)
            except Exception as e:  # noqa: BLE001  (an archive without this config keeps the view by position)
                core.log_exc("read_stations " + path, e)
                self.q.put(("status", str(e)))
                data = None
            self.q.put(("stations", path, data))

    def _stations_read(self, path, items, titles, cancel=None):
        """{"stations": {station: {category: [(AWC key, stream index, kind, title, extra, stream id)]}},
        "speech": [scan items of the speech containers]} or None if the archive has no radio config.

        For music the extra is the list of artists, for DJ lines [number of the take]."""
        cfg_files = gamedata.config_files(path)
        stations = gamedata.catalog(cfg_files)
        if not stations:
            return None
        placed = gamedata.assign(items, stations)
        if not placed:
            return None
        out = {}
        talk = {v[0] for v in gamedata.TALK_STATIONS.values()}
        parts = gamedata.show_parts()
        adverts = {(item["base"], s["i"]) for _n, kind, _t, item, s in placed if kind == "advert"}
        for station, kind, track, item, s in placed:
            category, title, extra = self._category(kind), track.title, track.artists
            part = parts.get(s["id"] & names.STREAM_ID_MASK) if station in talk else None
            if (item["base"], s["i"]) in adverts:
                category, kind = "advert", "advert"
            elif part:
                category, kind, title, extra = "talk", "part", part[0], [part[1], part[2]]
            elif category == "other":                       # lists with a category of their own
                category = "talk" if station in talk else "ident" if s["sec"] <= gamedata.JINGLE_MAX else "other"
            out.setdefault(station, {}).setdefault(category, []).append(
                (AwcRef(item).key, s["i"], kind, title, extra, s["id"]))
        # the speech containers lie between the music banks of their station
        where = sorted((item["base"], station) for station, kind, _t, item, _s in placed if kind.startswith(("music", "ident")))
        found = speech.find(path, items, where[0][0], where[-1][0], cancel=cancel) if where else []
        song_of = {}                                            # song name as in the line names -> stations that play it
        for station, tracks in stations.items():
            for t in tracks:
                if t.title:
                    song_of.setdefault(t.title.lower(), set()).add(station)
        words = set(song_of)
        words |= {re.sub(r"[^a-z0-9]+", "_", t.lower()).strip("_") for t in titles if t}
        try:
            words |= {s.lower() for s in gamecfg.strings_from_blobs(cfg_files)[0] if re.fullmatch(r"[A-Z0-9_]{4,60}", s)}
        except (OSError, ValueError):
            pass
        lines = speech.line_names([s["id"] for it in found for s in it["streams"]], words - {""})
        bases = [b for b, _s in where]
        for it in found:
            # the station whose songs the lines announce; without such a line, the one around it in the archive
            votes = collections.Counter(st for s in it["streams"]
                                        for st in song_of.get(lines.get(s["id"], ("", "", 0))[1], ()))
            if votes:
                station = votes.most_common(1)[0][0]
            else:
                station = where[max(0, bisect.bisect_left(bases, it["base"]) - 1)][1]
            key = AwcRef(it).key
            for s in it["streams"]:
                kind, song, number = lines.get(s["id"], ("", "", 0))
                out.setdefault(station, {}).setdefault("speech", []).append((key, s["i"], kind, song, [number], s["id"]))
        wanted = texts.numbers(items)
        runs = {}                                               # podcast -> [(episode, item, stream)]
        for station, kind, track, item, s in placed:
            if kind == "podcast":
                runs.setdefault(station, []).append((int(track.artists[0]), item, s))
        numbered = {}
        for station, episodes in runs.items():
            episodes.sort(key=lambda x: x[0])
            numbered[station] = texts.fill_gaps([item.get("tid") for _n, item, _s in episodes])
            wanted |= {n for n in numbered[station] if n is not None}
        titles = texts.read_titles(path, wanted)
        named = {s["id"]: titles[it["tid"]] for it in items
                 if not it.get("cues") and it.get("tid") in titles for s in it["streams"]}
        for station, episodes in runs.items():
            for (_n, _item, s), number in zip(episodes, numbered[station]):
                if number in titles:
                    named[s["id"]] = titles[number]
        return {"stations": out, "speech": found, "titles": titles, "named": named}

    def _stations_done(self, path, data):
        if path not in self.containers:
            return                                              # cleared meanwhile
        self.station_data[path] = data
        if data is None:
            if not any(self.station_data.values()):
                self.set_status("st_stations_none")
            return
        for it in data["speech"]:
            ref = AwcRef(it)
            self.refs.setdefault(ref.key, ref)
        self.game_titles.update(data.get("titles", {}))
        self.sid_titles.update(data.get("named", {}))
        self._score_start(path)
        if self.by_station.get():
            self._rebuild_tree()
        adverts = {(e[0], e[1]) for v in data["stations"].values() for e in v.get("advert", ())}
        shows = sum(1 for v in data["stations"].values() if "podcast" in v)
        self.set_status("st_stations_done", s=len(data["stations"]) - shows, p=shows, a=len(adverts),
                        d=sum(len(v.get("speech", ())) for v in data["stations"].values()))
        if icons.missing_stations() and self._icons_pools():
            self._icons_start(quiet=True)

    # ------------------------------------------------------------------ the score in the view by station
    def _score_start(self, path):
        if path in self.score_data:
            return
        self.score_data[path] = None
        threading.Thread(target=self._score_worker, args=(path,), daemon=True).start()

    def _score_worker(self, path):
        last = [-1]

        def progress(fraction):
            percent = int(fraction * 100)
            if percent != last[0]:
                last[0] = percent
                self.q.put(("scoreprog", path, percent))
        try:
            pieces = score.load(path, progress=progress, cancel=lambda: path not in self.containers)
        except InterruptedError:
            return
        except Exception as e:  # noqa: BLE001  (an archive without a score simply gets no such folder)
            core.log_exc("load_score " + path, e)
            pieces = []
        self.q.put(("score", path, pieces))

    def _score_progress(self, path, percent):
        row = self.score_rows.get(path)
        if row and self.tree.exists(row):
            self.tree.item(row, text=" " + tr("score_node_reading", p=percent))

    def _score_done(self, path, pieces):
        if path not in self.containers:
            return                                              # cleared meanwhile
        self.score_data[path] = pieces
        row = self.score_rows.pop(path, None)
        if row and self.tree.exists(row):                       # in its place: the rows the user has opened stay open
            parent, at = self.tree.parent(row), self.tree.index(row)
            self.tree.delete(row)
            self.nodes.pop(row, None)
            self._insert_score(parent, path, at)
        if pieces and not self.busy and not self.playing:
            self.set_status("st_score_done", n=len(pieces))

    def _insert_score(self, parent, path, at="end"):
        """The folder "Score" of an archive: the four groups, their sub groups and the pieces."""
        if path not in self.score_data:
            return
        pieces = self.score_data[path]
        if pieces is None:
            row = self.tree.insert(parent, at, text=" " + tr("score_node_reading", p=0), values=("", "", "", "", ""))
            self.nodes[row] = ("folder", None)
            self.score_rows[path] = row
            return
        if not pieces:
            return

        def folder(where, index, text, inside):
            node = self.tree.insert(where, index, text=text, open=False, values=(
                "", "", tr("score_n", n=len(inside)), fmt_time(sum(p["sec"] for p in inside)), ""))
            self.nodes[node] = ("folder", None)
            return node
        top = folder(parent, at, " " + tr("grp_score"), pieces)
        for group in score.GROUPS:
            of_group = [p for p in pieces if p["group"] == group]
            if not of_group:
                continue
            gnode = folder(top, "end", tr("score_" + group), of_group)
            subs = {}
            for p in of_group:
                subs.setdefault(p["sub"], []).append(p)
            for sub, inside in subs.items():
                snode = folder(gnode, "end", sub, inside)
                for number, p in enumerate(inside, 1):
                    ref = ScoreRef(path, p, self.ffmpeg)
                    ref = self.score_refs.setdefault(ref.key, ref)
                    s = ref.streams[0]
                    node = self.tree.insert(snode, "end", text=p["title"], values=(
                        "", s.codec_name, tr("stereo"), "~" + fmt_time(p["sec"]), ""))
                    self.nodes[node] = ("stream", (ref, s))
                    self.node_info[node] = ("score", number, (ref.key, 0, "score", p["title"], [group, sub], 0), "Score")
                    self.stream_nodes[(ref.key, 0)] = [node]

    def _rebuild_tree(self):
        if self.busy:                       # an extraction reads the folders of the current view: rebuild afterwards
            self.rebuild_pending = True
            return
        self.rebuild_pending = False
        self.tree.delete(*self.tree.get_children())
        self.nodes.clear()
        self.node_info.clear()
        self.stream_nodes.clear()
        self.cur_node = None
        for c in self.loaded:
            data = self.station_data.get(c["path"])
            if self.by_station.get() and data:
                self._insert_station_view(c, data)
            else:
                self._insert_container(c)
        self._update_count()
        self._refresh_names()
        self._group_icons()

    def _station_label(self, category, number, entry):
        _key, _idx, kind, title, extra, sid = entry
        if category == "score":
            return title
        rec = self.names.get(sid)
        named = names.track_label(rec)                          # a name the user gave or imported comes first
        if category == "advert":
            name = named or gamedata.advert_name(sid)
            return tr("lbl_advert_named", name=name) if name else tr("lbl_advert", n="%03d" % number)
        game = self.sid_titles.get(sid)
        if named and not (category in ("music", "set") and not (rec and rec.get("artist")) and (game or extra)):
            return named
        if kind == "podcast":
            if game:
                return tr("lbl_episode_named", show=title, n=extra[0], name=game[0])
            return tr("lbl_episode", show=title, n=extra[0])
        if kind == "part":
            return tr("lbl_part", show=title, e=extra[0], p=extra[1])
        if category in ("music", "set") and game:
            return self._game_label(game)
        if category in ("music", "set") and title:
            artists = ", ".join(gamecfg.pretty(a) for a in extra if a != "SPECIAL")
            return ("%s – %s" % (artists, gamecfg.pretty(title))) if artists else gamecfg.pretty(title)
        if category == "speech":
            take = extra[0] or number
            if kind in ("intro", "outro") and title:
                return tr("lbl_" + kind, song=gamecfg.pretty(title), n=take)
            if kind in ("intro", "outro"):
                return tr("lbl_%s_general" % kind, n=take)
            return tr("lbl_" + kind, n=take) if kind else tr("lbl_line", n=number)
        return tr("lbl_item", kind=tr("one_" + category), n=number)

    def _insert_station_view(self, c, data):
        cid = self.tree.insert("", "end", text="%s  [%s]" % (c["path"], c["kind"].upper()), open=True,
                               values=("", "", tr("n_awc", n=len(c["items"])), "", ""))
        self.nodes[cid] = ("container", c)
        # the adverts are shared between the stations: one numbering for all, in archive order
        adverts = sorted({(self.refs[e[0]].base, e[1], e[0]) for v in data["stations"].values() for e in v.get("advert", ())})
        advert_no = {(key, i): n for n, (_b, i, key) in enumerate(adverts, 1)}
        used = set()

        def totals(entries):
            return sum(self.refs[e[0]].streams[e[1]].est_seconds for e in entries)
        shows = [n for n in data["stations"] if "podcast" in data["stations"][n]]
        pnode = None
        for station in sorted(data["stations"], key=lambda n: (n in shows, re.sub("^the ", "", n.lower()))):
            cats = data["stations"][station]
            everything = [e for v in cats.values() for e in v]
            if station in shows and pnode is None:                  # the podcasts have a group of their own, last
                episodes = [e for n in shows for v in data["stations"][n].values() for e in v]
                pnode = self.tree.insert(cid, "end", text=tr("grp_podcasts"), open=True, values=(
                    "", "", tr("n_streams", n=len(episodes)), fmt_time(totals(episodes)), ""))
                self.nodes[pnode] = ("folder", None)
            snode = self.tree.insert(pnode if station in shows else cid, "end", text=" " + station, open=False,
                                     values=("", "", tr("n_streams", n=len(everything)), fmt_time(totals(everything)), ""))
            self.nodes[snode] = ("folder", station)
            for category in self.CATEGORY_ORDER:
                entries = cats.get(category)
                if not entries:
                    continue
                if category == "speech":                        # intros, outros, links; by song and take
                    rank = {"intro": 0, "outro": 1, "to_ads": 2, "to_news": 3, "": 4}
                    entries = sorted(entries, key=lambda e: (rank[e[2]], not e[3], e[3], e[4][0], self.refs[e[0]].base, e[1]))
                elif category == "music":                       # songs sorted alphabetically by Artist – Title (talk parts by episode/part)
                    entries = sorted(entries, key=lambda e: (
                        (0, e[3], e[4], "") if e[2] == "part" else
                        (1, self._station_label(category, 0, e).lower(), [], "")
                    ) + (self.refs[e[0]].base, e[1]))
                else:                                           # talk shows by episode and part, the rest as stored
                    entries = sorted(entries, key=lambda e: ((0, e[3], e[4]) if e[2] == "part" else (1, "", []))
                                     + (self.refs[e[0]].base, e[1]))
                if category == "podcast":                    # the episodes stand directly below their podcast
                    cnode = snode
                else:
                    cnode = self.tree.insert(snode, "end", text=tr("cat_" + category), open=False,
                                             values=("", "", tr("n_streams", n=len(entries)), fmt_time(totals(entries)), ""))
                    self.nodes[cnode] = ("folder", None)
                for number, entry in enumerate(entries, 1):
                    ref = self.refs[entry[0]]
                    s = ref.streams[entry[1]]
                    used.add(ref.key)
                    if category == "advert":
                        number = advert_no[(entry[0], entry[1])]
                    label = self._station_label(category, number, entry)
                    node = self.tree.insert(cnode, "end", text=label, values=(
                        "%08X" % s.id, s.codec_name, tr("stereo") if s.opus_channels == 2 else tr("mono"),
                        "~" + fmt_time(s.est_seconds), ""))
                    self.nodes[node] = ("stream", (ref, s))
                    self.node_info[node] = (category, number, entry, station)
                    self.stream_nodes.setdefault((ref.key, s.index), []).append(node)
                    if ref.cues:                                # a DJ set keeps its track markers
                        links = self.cue_info.setdefault(ref.key, [])
                        for m, (t, _val) in enumerate(ref.cues):
                            if len(links) <= m:
                                links.append(None)
                            mark = self.tree.insert(node, "end", text="", values=("", "", "", fmt_time(t), ""))
                            self.nodes[mark] = ("cue", (ref, s, m))
                            self.tree.item(mark, text=self._cue_text(ref, m))
        self._insert_score(cid, c["path"])
        rest = {AwcRef(it).key for it in c["items"]} - used
        self._insert_container(c, only=rest, parent_node=cid)

    def _update_count(self):
        streams = [s for _r, s in self._all_streams()]
        if streams:
            self.lbl_count.config(text=tr("count_label", n=len(streams), t=fmt_time(sum(s.est_seconds for s in streams))))
        else:
            self.lbl_count.config(text="")

    def clear(self):
        if self.busy:
            return
        self.stop()
        self.cur = None
        self.lbl_now.config(text=tr("lbl_no_track"))
        self.lbl_icon.pack_forget()
        self.tree.delete(*self.tree.get_children())
        self.nodes.clear()
        self.refs.clear()
        self.containers.clear()
        self.loaded.clear()
        self.station_data.clear()
        self.node_info.clear()
        self.stream_nodes.clear()
        self.cur_node = None
        self.cue_info.clear()
        self.game_titles.clear()
        self.sid_titles.clear()
        self.score_data.clear()
        self.score_refs.clear()
        self.score_rows.clear()
        self.cache.clear()
        self._update_count()
        for f in os.listdir(self.cache_dir):
            try:
                os.remove(os.path.join(self.cache_dir, f))
            except OSError:
                pass

    def _streams_under(self, iid, out, seen):
        if self.nodes.get(iid, (None,))[0] == "stream":
            ref, s = self.nodes[iid][1]
            if (ref.key, s.index) not in seen:                  # an advert hangs under several stations
                seen.add((ref.key, s.index))
                out.append(self.nodes[iid][1])
            return
        for ch in self.tree.get_children(iid):
            self._streams_under(ch, out, seen)

    def _selected_streams(self):
        out, seen = [], set()
        for iid in self.tree.selection():
            self._streams_under(iid, out, seen)
        return out

    def _rows_under(self, iids):
        """The rows of the view by station among `iids` and below them, in the order of the tree."""
        out, seen, todo = [], set(), list(reversed(list(iids)))
        while todo:
            iid = todo.pop()
            if iid in seen:
                continue
            seen.add(iid)
            if iid in self.node_info:
                out.append(iid)
            else:
                todo.extend(reversed(self.tree.get_children(iid)))
        return out

    def _all_streams(self):
        return list({(v[1][0].key, v[1][1].index): v[1] for v in self.nodes.values()
                     if v[0] == "stream" and not getattr(v[1][0], "score", False)}.values())

    def _context_menu(self, e):
        iid = self.tree.identify_row(e.y)
        kind = self.nodes.get(iid, (None,))[0] if iid else None
        if kind == "stream" and not getattr(self.nodes[iid][1][0], "score", False):
            self.tree.selection_set(iid)
            s = self.nodes[iid][1][1]
            m = tk.Menu(self, tearoff=0)
            m.add_command(label=tr("ctx_set_track"), command=lambda: self.name_stream(iid))
            if self.names.get(s.id):
                m.add_command(label=tr("ctx_clear_track"), command=lambda: self.name_stream(iid, clear=True))
            m.tk_popup(e.x_root, e.y_root)
            return
        if kind != "group":
            return
        self.tree.selection_set(iid)
        m = tk.Menu(self, tearoff=0)
        m.add_command(label=tr("ctx_rename"), command=lambda: self.rename_group(iid))
        if self._gname(self.nodes[iid][1][0], self.nodes[iid][1][1]):
            m.add_command(label=tr("ctx_clear_name"), command=lambda: self.rename_group(iid, clear=True))
        theme.style_menu(m)
        m.tk_popup(e.x_root, e.y_root)

    def rename_group(self, iid, clear=False):
        cpath, g, _n = self.nodes[iid][1]
        if clear:
            name = ""
        else:
            guess = self._group_station_name(cpath, g)
            choices = ([guess] if guess else []) + [x for x in self.stations if x != guess]
            name = self._ask_name(tr("dlg_rename_title"), tr("dlg_rename_prompt", g=g),
                                  self._gname(cpath, g) or guess, choices)
            if name is None:
                return
        d = self.group_names.setdefault(self._gkey(cpath), {})
        if g in d.get("~auto", []):
            d["~auto"].remove(g)          # a name chosen by the user is never replaced automatically
        if name.strip():
            d[str(g)] = name.strip()
        else:
            d.pop(str(g), None)
        save_group_names(self.group_names)
        self.tree.item(iid, text=self._group_text(cpath, g))

    def _ask_name(self, title, prompt, initial, choices):
        """Ask for a text; with `choices` the entry is an editable drop-down. Returns None when cancelled."""
        if not choices:
            return simpledialog.askstring(title, prompt, initialvalue=initial, parent=self)
        dlg = tk.Toplevel(self)
        dlg.title(title)
        dlg.transient(self)
        dlg.resizable(False, False)
        ttk.Label(dlg, text=prompt, justify="left").pack(padx=12, pady=(12, 6), anchor="w")
        var = tk.StringVar(value=initial)
        cb = ttk.Combobox(dlg, textvariable=var, values=list(choices), width=42)
        cb.pack(padx=12, fill="x")
        res = []

        def ok(_e=None):
            res.append(var.get())
            dlg.destroy()

        row = ttk.Frame(dlg)
        row.pack(pady=12)
        ttk.Button(row, text=tr("btn_ok"), command=ok).pack(side="left", padx=4)
        ttk.Button(row, text=tr("btn_cancel"), command=dlg.destroy).pack(side="left", padx=4)
        dlg.bind("<Return>", ok)
        dlg.bind("<Escape>", lambda _e: dlg.destroy())
        theme.style_window(dlg)
        cb.focus_set()
        dlg.grab_set()
        self.wait_window(dlg)
        return res[0] if res else None

    # ------------------------------------------------------------------ station logos
    def icons_button(self):
        if self.busy:
            messagebox.showinfo(tr("dlg_busy_title"), tr("dlg_busy"))
        else:
            self._icons_start(report=True)

    def _icons_pools(self):
        pools = {}
        for ref in self.refs.values():
            if ref.in_rpf and ref.path not in pools:
                pools[ref.path] = icons.find_pool(ref.path)
        return [p for p in pools.values() if p]

    def _icons_start(self, report=False, quiet=False):
        """Cut the logos out of the game's texture pool (background thread)."""
        if self.icons_busy:
            return
        self.icons_busy = True
        if not quiet:
            self.set_status("st_icons_extracting")
        threading.Thread(target=self._icons_worker, args=(self._icons_pools(), report), daemon=True).start()

    def _icons_worker(self, pools, report):
        n, err = 0, ""
        try:
            for p in pools:
                if icons.missing_stations():
                    n += icons.extract(p)
        except ImportError:
            err = tr("dlg_icons_pillow")
        except Exception as e:  # noqa: BLE001
            core.log_exc("read_icons", e)
            err = str(e)
        self.q.put(("icons", n, err, report, bool(pools)))

    def _icons_done(self, n, err, report, had_pool):
        self.icons_busy = False
        # always leave the "reading ..." status, whatever happened
        if err:
            self.set_status("st_ready")
            messagebox.showerror(tr("dlg_icons_title"), tr("dlg_icons_error", e=err))
        elif not had_pool and not n:
            self.set_status("st_icons_wait")
            if report:
                messagebox.showinfo(tr("dlg_icons_title"), tr("dlg_icons_nopool"))
        else:
            self.set_status("st_icons_done", n=n)
            if report or n:
                total = len(icons.STATION_KEYS)
                messagebox.showinfo(tr("dlg_icons_title"), tr("dlg_icons_result", n=n,
                                                              t=total - len(icons.missing_stations()), all=total))
        if n:
            self._group_icons()
        if self.cur:
            self._set_icon(*self.cur)

    def _set_icon(self, ref, s):
        path = icons.icon_path(self._station(ref, s)) if ref.in_rpf else ""
        if not path:
            self.lbl_icon.pack_forget()
            return
        try:
            img = tk.PhotoImage(file=path)
            self._icon_img = img.subsample(2, 2)
        except tk.TclError:
            self.lbl_icon.pack_forget()
            return
        self.lbl_icon.config(image=self._icon_img)
        self.lbl_icon.pack(side="left", padx=(0, 8), before=self.lbl_now)

    # ------------------------------------------------------------------ credits page
    def read_credits(self):
        if self.busy:
            messagebox.showinfo(tr("dlg_busy_title"), tr("dlg_busy"))
            return
        ids = {st.id for _r, st in self._all_streams()}
        if not ids:
            messagebox.showinfo(tr("dlg_names_title"), tr("dlg_credits_none"))
            return
        self._set_busy(True)
        self.set_status("st_reading_credits")
        threading.Thread(target=self._credits_worker, args=(ids, None), daemon=True).start()

    def _credits_worker(self, ids, path):
        try:
            if path:
                with open(path, "r", encoding="utf-8", errors="replace") as f:
                    text = f.read()
            else:
                text = credits.download()
        except (OSError, ValueError) as e:
            self.q.put(("credits_fail", ids, str(e), path is not None))
            return
        songs = credits.parse(text)
        if not songs:
            self.q.put(("credits_fail", ids, "no songs found in the page", True))
            return
        self.q.put(("credits", credits.match(songs, ids), len(songs)))

    def _credits_failed(self, ids, err, from_file):
        self._set_busy(False)
        self.set_status("st_ready")
        if from_file:
            messagebox.showerror(tr("dlg_names_title"), tr("dlg_credits_error", e=err))
            return
        if not messagebox.askyesno(tr("dlg_names_title"), tr("dlg_credits_fail", e=err)):
            return
        path = filedialog.askopenfilename(title=tr("dlg_credits_pick"),
                                          filetypes=[("HTML", "*.html *.htm"), ("*", "*.*")])
        if path:
            self._set_busy(True)
            self.set_status("st_reading_credits")
            threading.Thread(target=self._credits_worker, args=(ids, path), daemon=True).start()

    def _apply_credits(self, found, n_songs):
        k = kept = 0
        stations = set()
        for sid, (title, artist, station) in found.items():
            cur = self.names.get(sid)
            if cur and (cur.get("artist") or cur.get("station")):
                kept += 1
                continue
            self.names.set(sid, title, artist, station)
            stations.add(station)
            k += 1
        self.names.save()
        if stations:
            self.stations = sorted(set(self.stations) | stations)
            names.save_stations(self.stations)
        self._runs = None
        self._refresh_names()
        gn = self._auto_name_groups()
        self.set_status("st_credits_read", k=k)
        total = len(self._all_streams())
        unnamed = sum(1 for _r, st in self._all_streams() if not self.names.get(st.id))
        messagebox.showinfo(tr("dlg_names_title"), tr("dlg_credits_result", k=k, kept=kept, s=n_songs,
                                                      m=len(found), st=len(stations), gn=gn, n=unnamed, t=total))

    def _station_of(self, sid):
        st = (self.names.get(sid) or {}).get("station")
        return st if st and credits.is_radio(st) else ""

    def _station_runs(self):
        """{archive path: [(base offset, station)]} for the AWCs whose tracks carry a station, in archive order.
        The stations lie in the archive one after the other, so an unnamed AWC between two AWCs of the same station
        belongs to that station."""
        if self._runs is None:
            runs = {}
            for ref in self.refs.values():
                if not ref.in_rpf:
                    continue
                count = {}
                for s in ref.streams:
                    st = self._station_of(s.id)
                    if st:
                        count[st] = count.get(st, 0) + 1
                if count:
                    runs.setdefault(ref.path, []).append((ref.base, max(count, key=count.get)))
            for v in runs.values():
                v.sort()
            self._runs = runs
        return self._runs

    def _inferred_station(self, ref):
        run = self._station_runs().get(ref.path) if ref.in_rpf else None
        if not run:
            return ""
        i = bisect.bisect_left([b for b, _s in run], ref.base)
        before = run[i - 1][1] if i > 0 else None
        after = run[i][1] if i < len(run) else None
        return before if before and before == after else ""

    def _group_station_name(self, cpath, g):
        """Station name(s) of a group from its tracks, in archive order ('A + B' if the group spans two)."""
        count, first = {}, {}
        for ref in self.refs.values():
            if ref.in_rpf and ref.path == cpath and ref.group == g:
                for s in ref.streams:
                    st = self._station_of(s.id)
                    if st:
                        count[st] = count.get(st, 0) + 1
                        first[st] = min(first.get(st, ref.base), ref.base)
        if not count:
            return ""
        total = sum(count.values())
        keep = [st for st, n in count.items() if n >= 2 and n >= 0.2 * total] or [max(count, key=count.get)]
        return " + ".join(sorted(keep, key=first.get))

    def _auto_name_groups(self):
        """Name every group after the station(s) of its tracks, unless the user named it. Returns how many."""
        done = 0
        seen = sorted({(ref.path, ref.group) for ref in self.refs.values() if ref.in_rpf and ref.group})
        for cpath, g in seen:
            d = self.group_names.setdefault(self._gkey(cpath), {})
            auto = d.setdefault("~auto", [])
            cur = d.get(str(g), "")
            if cur and g not in auto:
                continue
            name = self._group_station_name(cpath, g)
            if name:
                if name != cur:
                    done += 1
                d[str(g)] = name
                if g not in auto:
                    auto.append(g)
        save_group_names(self.group_names)
        for iid, (kind, obj) in self.nodes.items():
            if kind == "group":
                self.tree.item(iid, text=self._group_text(obj[0], obj[1]))
        self._group_icons()
        return done

    def _group_icons(self):
        """Small station logo in front of every group row (the first station of the group) and every station row."""
        for iid, (kind, obj) in self.nodes.items():
            if kind == "group":
                first = self._group_station_name(obj[0], obj[1]).split(" + ")[0]
            elif kind == "folder" and obj:
                first = obj
            else:
                continue
            path = icons.icon_path(first)
            if not path:
                continue
            if path not in self._small_icons:
                try:
                    image = tk.PhotoImage(file=path)
                    step = max(1, -(-max(image.width(), image.height()) // 21))             # fits into a tree row
                    self._small_icons[path] = image.subsample(step, step)
                except tk.TclError:
                    continue
            self.tree.item(iid, image=self._small_icons[path])

    # ------------------------------------------------------------------ names
    def read_game_names(self):
        if self.busy:
            messagebox.showinfo(tr("dlg_busy_title"), tr("dlg_busy"))
            return
        by_path = {}
        for ref in self.refs.values():
            if ref.in_rpf:
                by_path.setdefault(ref.path, set()).update(s.id for s in ref.streams)
        if not by_path:
            messagebox.showinfo(tr("dlg_names_title"), tr("dlg_gamenames_none"))
            return
        self._set_busy(True)
        self.set_status("st_reading_names")
        marked = {}                                       # path -> (numbers, {number: stream ids})
        for ref in self.refs.values():
            if ref.in_rpf:
                wanted, single = marked.setdefault(ref.path, (set(), {}))
                if ref.tid is not None and not ref.cues:
                    wanted.add(ref.tid)
                    single.setdefault(ref.tid, []).extend(s.id for s in ref.streams)
                wanted.update(v for _t, v in ref.cues)
        threading.Thread(target=self._gamenames_worker, args=(by_path, marked), daemon=True).start()

    def _gamenames_worker(self, by_path, marked):
        found, stations, failed = {}, set(), []
        for path, ids in by_path.items():
            try:
                n, st, _cnt = gamecfg.read_names(path, ids)
                found.update(n)
                stations.update(st)
            except (OSError, ValueError) as e:
                failed.append("%s (%s)" % (path, e))
        titles, named = {}, {}
        for path, (wanted, single) in marked.items():
            got = texts.read_titles(path, wanted)
            titles.update(got)
            for number, ids in single.items():
                if number in got:
                    named.update((sid, got[number]) for sid in ids)
        self.q.put(("gamenames", found, sorted(stations), failed, titles, named))

    def _apply_game_names(self, found, stations, failed, titles=(), named=()):
        self.game_titles.update(titles)
        self.sid_titles.update(named)
        new = {sid: (title, "") for sid, title in found.items()}
        new.update({sid: (texts.pretty(t), texts.pretty(a)) for sid, (t, a) in dict(named).items()})
        k = kept = 0
        for sid, (title, artist) in new.items():
            cur = self.names.get(sid)
            if cur and (cur.get("artist") or not artist):      # an internal name gives way to title and artist
                kept += 1
            else:
                self.names.set(sid, title, artist, (cur or {}).get("station", ""))
                k += 1
        self.names.save()
        if stations:
            self.stations = sorted(set(self.stations) | set(stations))
            names.save_stations(self.stations)
        self._refresh_names()
        self.set_status("st_names_read", k=k)
        streams = self._all_streams()
        total = len(streams)
        missing = sum(1 for _r, st in streams if st.id not in new)
        if failed:
            messagebox.showwarning(tr("dlg_names_title"), tr("dlg_gamenames_error", paths="\n".join(failed)))
        messagebox.showinfo(tr("dlg_names_title"), tr("dlg_gamenames_result", k=k, kept=kept, st=len(stations),
                                                      n=missing, t=total))

    def _refresh_names(self):
        self._runs = None
        for iid, (kind, obj) in self.nodes.items():
            if kind == "stream" and iid in self.node_info:
                self.tree.item(iid, text=self._station_label(*self.node_info[iid][:3]))
            elif kind == "stream":
                self.tree.item(iid, text=self._stream_text(obj[1]))
            elif kind == "cue":
                self.tree.item(iid, text=self._cue_text(obj[0], obj[2]))
        streams = self._all_streams()
        known = sum(1 for _r, s in streams if self.names.get(s.id))
        self.lbl_named.config(text=tr("lbl_named", k=known, n=len(streams)) if streams else "")
        if self.cur:
            self.lbl_now.config(text="%s  –  %s" % (self.cur[0].name, self._label_of(*self.cur)))

    def name_stream(self, iid, clear=False):
        s = self.nodes[iid][1][1]
        if clear:
            self.names.set(s.id)
        else:
            rec = self.names.get(s.id) or {}
            cur = "%s - %s" % (rec["artist"], rec["title"]) if rec.get("artist") else rec.get("title", "")
            txt = simpledialog.askstring(tr("dlg_track_title"), tr("dlg_track_prompt", id="%08X" % s.id),
                                         initialvalue=cur, parent=self)
            if txt is None:
                return
            a, t = names.split_artist_title(txt)
            self.names.set(s.id, t, a, rec.get("station", ""))
        self.names.save()
        self._refresh_names()

    def import_names(self):
        path = filedialog.askopenfilename(
            title=tr("dlg_names_import"),
            filetypes=[(tr("ft_names"), "*.csv *.tsv *.txt *.json"), (tr("ft_all"), "*.*")])
        if not path:
            return
        known = [s.id for _r, s in self._all_streams()]
        try:
            ok, skipped = self.names.import_file(path, known)
        except (OSError, ValueError) as e:
            messagebox.showerror(tr("err_title"), str(e))
            return
        self._refresh_names()
        messagebox.showinfo(tr("dlg_names_title"), tr("dlg_names_result", ok=ok, skipped=skipped))

    def export_template(self):
        streams = self._all_streams()
        if not streams:
            messagebox.showinfo(tr("dlg_nothing_title"), tr("dlg_names_noscan"))
            return
        path = filedialog.asksaveasfilename(title=tr("dlg_names_template"), defaultextension=".csv",
                                            initialfile="track_names.csv", filetypes=[("CSV", "*.csv")])
        if not path:
            return
        rows = [(s.id, ref.name, self._group_text(ref.path, ref.group) if ref.in_rpf and ref.group else "",
                 self._gname(ref.path, ref.group) if ref.in_rpf and ref.group else "")
                for ref, s in streams]
        try:
            names.NameStore.write_template(path, rows, self.names)
        except OSError as e:
            messagebox.showerror(tr("err_title"), str(e))
            return
        messagebox.showinfo(tr("dlg_names_title"), tr("dlg_names_template_done", n=len(rows), path=path))

    def clear_names(self):
        if self.names.tracks and messagebox.askyesno(tr("dlg_names_title"), tr("dlg_names_clear_q")):
            self.names.clear()
            self.names.save()
            self._refresh_names()

    def _dbl(self, e):
        iid = self.tree.identify_row(e.y)
        kind = self.nodes.get(iid, (None,))[0] if iid else None
        if kind == "stream":
            self.cur_node = iid
            self._load_and_play(*self.nodes[iid][1], start=0.0)
        elif kind == "cue":
            ref, s, k = self.nodes[iid][1]
            self._load_and_play(ref, s, start=ref.cues[k][0])

    # --------------------------------------------------------------- extraction
    def pick_out(self):
        d = filedialog.askdirectory(title=tr("dlg_pick_out"), initialdir=self.outdir.get() or None)
        if d:
            self.outdir.set(d)

    def open_out(self):
        d = self.outdir.get()
        if os.path.isdir(d):
            os.startfile(d)
        else:
            messagebox.showinfo(tr("dlg_folder_title"), tr("dlg_folder_missing"))

    def cancel(self):
        self.cancel_flag = True
        self.set_status("st_cancelling")

    def _set_busy(self, busy, scanning=False):
        self.busy = busy
        st = "disabled" if busy else "normal"
        for b in (self.btn_sel, self.btn_all, self.btn_flac, self.btn_wav):
            b.config(state=st)
        self.btn_cancel.config(state="normal" if busy and not scanning else "disabled")
        self.btn_scan_cancel.config(state="normal" if busy and scanning else "disabled")
        if not busy and self.rebuild_pending:
            self._rebuild_tree()

    def extract(self, everything, fmt_id=None):
        if self.busy:
            return
        items = self._all_streams() if everything else self._selected_streams()
        if not items:
            messagebox.showinfo(tr("dlg_nothing_title"), tr("dlg_nothing"))
            return
        if fmt_id:
            self._set_fmt(fmt_id)
        fmt_id = self._fmt_id()
        ext, ff_args, bps = FORMATS[fmt_id]
        split = self.split_mixes.get()
        if (ff_args or split or any(getattr(a, "score", False) for a, _s in items)) and not self.ffmpeg:
            messagebox.showerror(tr("dlg_ffmpeg_title"), tr("dlg_need_ffmpeg"))
            return
        try:
            min_sec = float(self.minsec.get().replace(",", "."))
        except ValueError:
            min_sec = 0.0
        if min_sec > 0:
            items = [(a, s) for a, s in items if s.est_seconds >= min_sec]
            if not items:
                messagebox.showinfo(tr("dlg_filter_title"), tr("dlg_filter_none", s=int(min_sec)))
                return
        items = [(a, s) for a, s in items if s.supported]
        if not items:
            messagebox.showwarning(tr("dlg_unsupported_title"), tr("dlg_all_unsupported"))
            return
        out = self.outdir.get().strip()
        sec = sum(s.est_seconds for _a, s in items)
        est = sec * bps
        try:
            os.makedirs(out, exist_ok=True)
            free = shutil.disk_usage(out).free
        except OSError as e:
            messagebox.showerror(tr("dlg_outdir_title"), str(e))
            return
        msg = tr("dlg_confirm_body", n=len(items), dur=fmt_time(sec), size=fmt_size(est), free=fmt_size(free),
                 fmt=tr("fmt_" + fmt_id), out=out)
        if est > free * 0.95:
            messagebox.showerror(tr("dlg_no_space"), msg)
            return
        if len(items) > 20 or est > 5e9:
            if not messagebox.askyesno(tr("dlg_confirm_title"), msg + "\n\n" + tr("dlg_continue")):
                return
        # name, station and folder of every stream: from the rows that were chosen (all rows for "extract all")
        wanted = {(a.key, s.index) for a, s in items}
        places = {}
        for iid in self._rows_under(self.tree.get_children() if everything else self.tree.selection()):
            a, s = self.nodes[iid][1]
            if (a.key, s.index) in wanted:
                place = self._place(iid)
                have = places.setdefault((a.key, s.index), [])
                if all(p[2] != place[2] for p in have):
                    have.append(place)
        self.cancel_flag = False
        self._set_busy(True)
        threading.Thread(target=self._extract_worker,
                         args=(items, out, ext, ff_args, self.write_playlist.get(), split, places), daemon=True).start()

    def _extract_worker(self, items, out, ext, ff_args, playlist=True, split=False, places=None):
        try:
            # group by AWC so that every AWC is read only once
            groups, order = {}, []
            for ref, s in items:
                if ref.key not in groups:
                    groups[ref.key] = (ref, [])
                    order.append(ref.key)
                groups[ref.key][1].append(s)
            total = sum(max(1, ref.size) for ref, _ in groups.values()) or 1
            done = 0.0
            made = 0
            used, lists = set(), {}        # file names handed out per folder / playlist entries per folder
            later = []                     # pieces of the score: mixed at the end, several at once
            converts = []                  # FFmpeg conversion tasks run in parallel across CPU cores
            for gi, k in enumerate(order):
                ref, streams = groups[k]
                w = max(1, ref.size) / float(total)
                jobs, final, tags, labels, copies = {}, {}, {}, {}, {}
                for s in streams:
                    shown = (places or {}).get((ref.key, s.index)) or [(None, None, self._group_dir(ref))]
                    for where, (label, station, sub) in enumerate(shown):
                        folder = os.path.join(out, safe_name(ref.container), sub) if ref.in_rpf else out
                        os.makedirs(folder, exist_ok=True)
                        rec = self.names.get(s.id)
                        if label and not rec:
                            rec = {"title": label}
                        entries = lists.setdefault(folder, [])
                        if rec:
                            text = label or names.track_label(rec)
                            stem = names.safe_filename(text.replace(" – ", " - ").replace(": ", " - "))
                            n, name = 2, stem
                            while (folder, name.lower()) in used:
                                name = "%s (%d)" % (stem, n)
                                n += 1
                            used.add((folder, name.lower()))
                            name += "." + ext
                        else:
                            text = ""
                            base = ref.name if ref.in_rpf else os.path.splitext(ref.name)[0]
                            name = "%s_stream%d_%08X.%s" % (safe_name(base), s.index, s.id, ext)
                        entries.append((name, s.est_seconds, text))
                        if where:                      # the same audio for another station: copied when it is done
                            copies.setdefault(s.index, []).append(os.path.join(folder, name))
                            continue
                        final[s.index] = os.path.join(folder, name)
                        if rec:
                            labels[s.index] = text
                            tags[s.index] = names.make_tags(rec, station or self._station(ref, s), len(entries))
                    jobs[s.index] = final[s.index] if ext == "opus" else os.path.join(
                        self.cache_dir, "x_%d_%d_%d.opus" % (os.getpid(), gi, s.index))
                if ext in ("opus", "lof") and getattr(ref, "score", False):
                    target = os.path.splitext(final[0])[0] if ext == "lof" else final[0]
                    later.append((ref, target, tags.get(0)))
                    continue
                self.q.put(("statuskey", "st_group", {"i": gi + 1, "n": len(order), "name": ref.name,
                                                      "k": len(streams)}))
                share = w if ext == "opus" else w * 0.5
                need = dict(jobs)
                for i in list(need):   # already in the playback cache?
                    c = self.cache.get((ref.key, i))
                    if c and os.path.isfile(c[0]) and not (ext == "opus" and i in tags):
                        if ext == "opus":
                            shutil.copyfile(c[0], final[i])
                        else:
                            jobs[i] = c[0]
                        del need[i]
                if need:
                    ref.extract(need, progress=lambda f, d=done, sh=share: self.q.put(("progress", d + f * sh)),
                                cancel=lambda: self.cancel_flag, tags=tags)
                if ext == "lof":
                    dst_dir = os.path.splitext(final[streams[0].index])[0]
                    raw_dir = os.path.join(dst_dir, "raw")
                    os.makedirs(raw_dir, exist_ok=True)
                    lof_lines = ["window"]
                    for idx, s in enumerate(streams, 1):
                        wav_name = "%02d_%s.wav" % (idx, score._safe_stem(os.path.splitext(os.path.basename(final[s.index]))[0]))
                        wav_path = os.path.join(dst_dir, wav_name)
                        lof_lines.append('file "%s" offset 0.000000' % wav_name)
                        src_path = jobs[s.index]
                        args = ff_args + names.ffmpeg_meta_args(tags.get(s.index))
                        raw_path = os.path.join(raw_dir, wav_name)
                        converts.append((src_path, wav_path, args, s.est_seconds, "", raw_path, (), None, None))
                    lof_path = os.path.join(dst_dir, os.path.basename(dst_dir) + ".lof")
                    with open(lof_path, "w", encoding="utf-8") as fh:
                        fh.write("\n".join(lof_lines) + "\n")
                elif ext != "opus":
                    for s in streams:
                        shown = (places or {}).get((ref.key, s.index))
                        station = shown[0][1] if shown else self._station(ref, s)
                        cover = icons.icon_path(station) if ext in ("flac", "mp3") and ref.in_rpf else ""
                        src_path = jobs[s.index]
                        args = ff_args + names.ffmpeg_meta_args(tags.get(s.index))
                        s_copies = tuple(copies.get(s.index, ()))
                        converts.append((src_path, final[s.index], args, s.est_seconds, cover, None, s_copies,
                                         ref if (split and ref.cues) else None, s if (split and ref.cues) else None))
                else:
                    for index, targets in copies.items():
                        for target in targets:
                            shutil.copyfile(final[index], target)
                    if split and ref.cues:
                        for s in streams:
                            self._split_mix(final[s.index], ref, s)
                made += len(streams)
                done += share
                self.q.put(("progress", done))
            if converts:
                self._run_converts(converts, done, (1.0 - done) * (0.5 if later else 1.0))
                done += (1.0 - done) * (0.5 if later else 1.0)
            if later:
                made += self._mix_pieces(later, done, as_audacity=(ext == "lof"))
            if playlist and ext != "lof":
                for folder, entries in lists.items():
                    names.write_m3u8(folder, entries)
            self.q.put(("done", "st_extract_done", {"n": made, "out": out}))
        except InterruptedError:
            self.q.put(("done", "st_cancelled", {}))
        except Exception as e:  # noqa: BLE001
            core.log_exc("extract", e)
            self.q.put(("error", str(e)))

    def _run_converts(self, converts, done, span):
        """Run queued FFmpeg conversion tasks in parallel across CPU cores."""
        def one(job):
            src, dst, args, dur, cover, raw_path, s_copies, split_ref, split_s = job
            if self.cancel_flag:
                raise InterruptedError()
            self._ffmpeg_convert(src, dst, args, dur, done, 0.0, cover=cover)
            if raw_path:
                shutil.copy2(dst, raw_path)
            for target in s_copies:
                shutil.copyfile(dst, target)
            if split_ref is not None:
                self._split_mix(dst, split_ref, split_s)
            if os.path.basename(src).startswith("x_"):
                try:
                    os.remove(src)
                except OSError:
                    pass
        with ThreadPoolExecutor(max_workers=score.worker_count()) as pool:
            futures = [pool.submit(one, job) for job in converts]
            try:
                for n, future in enumerate(futures, 1):
                    future.result()
                    self.q.put(("progress", done + span * n / len(converts)))
            except BaseException:
                for future in futures:
                    future.cancel()
                raise

    def _mix_pieces(self, pieces, done, as_audacity=False):
        """Mix [(ScoreRef, file_or_dir, tags)] on several processors; `done` is the share of the progress bar already filled."""
        def one(job):
            ref, target, tags = job
            if self.cancel_flag:
                raise InterruptedError()
            if as_audacity:
                score.export_audacity(ref.path, ref.piece, target, ref.ffmpeg, cancel=lambda: self.cancel_flag)
            else:
                ref.extract({0: target}, cancel=lambda: self.cancel_flag, tags={0: tags} if tags else None)
        self.q.put(("statuskey", "score_saving", {"i": 0, "n": len(pieces)}))
        with ThreadPoolExecutor(max_workers=score.worker_count()) as pool:
            futures = [pool.submit(one, job) for job in pieces]
            try:
                for n, future in enumerate(futures, 1):
                    future.result()
                    self.q.put(("statuskey", "score_saving", {"i": n, "n": len(pieces)}))
                    self.q.put(("progress", done + (1.0 - done) * n / len(pieces)))
            except BaseException:
                for future in futures:
                    future.cancel()
                raise
        return len(pieces)

    def _split_mix(self, path, ref, s):
        """Cut an exported station mix at its track markers (stream copy, no re-encode)."""
        stem, ext = os.path.splitext(path)
        folder = stem + " (tracks)"
        os.makedirs(folder, exist_ok=True)
        n = len(ref.cues)
        for k, (t, _val) in enumerate(ref.cues):
            if self.cancel_flag:
                raise InterruptedError()
            label = self._cue_label(ref, k)
            dst = os.path.join(folder, "%02d %s%s" % (k + 1, names.safe_filename(label), ext))
            cmd = [self.ffmpeg, "-y", "-v", "error", "-ss", "%.3f" % t, "-i", path]
            if k + 1 < n:
                cmd += ["-t", "%.3f" % max(0.1, ref.cues[k + 1][0] - t)]
            cmd += ["-c", "copy", "-metadata", "title=" + label, "-metadata", "track=%d/%d" % (k + 1, n), dst]
            r = subprocess.run(cmd, capture_output=True, text=True, creationflags=NO_WINDOW)
            if r.returncode != 0:
                raise RuntimeError(tr("err_ffmpeg", e=r.stderr[-800:]))

    def _ffmpeg_convert(self, src, dst, ff_args, dur, lo, span, cover=""):
        cmd = [self.ffmpeg, "-y", "-v", "error", "-nostats", "-progress", "pipe:1", "-i", src]
        if cover:      # station logo as cover picture (FLAC / MP3)
            cmd += ["-i", cover, "-map", "0:a", "-map", "1:v", "-c:v", "copy", "-disposition:v", "attached_pic"]
            if dst.lower().endswith(".mp3"):
                cmd += ["-id3v2_version", "3"]
        cmd += ff_args + [dst]
        p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                             creationflags=NO_WINDOW)
        for line in p.stdout:
            if self.cancel_flag:
                p.kill()
                p.wait()
                try:
                    os.remove(dst)
                except OSError:
                    pass
                raise InterruptedError()
            if line.startswith("out_time_us=") and dur > 0:
                try:
                    t = int(line.split("=")[1]) / 1e6
                    self.q.put(("progress", lo + min(1.0, t / dur) * span))
                except ValueError:
                    pass
        err = p.stderr.read()
        if p.wait() != 0:
            raise RuntimeError(tr("err_ffmpeg", e=err[-800:]))

    # ------------------------------------------------------------------- player
    def _set_play_btn(self):
        self.btn_play.config(text=tr("btn_pause") if self.playing else tr("btn_play"))

    def _load_and_play(self, ref, s, start=0.0):
        if not s.supported:
            messagebox.showinfo(tr("dlg_unsupported_title"), tr("dlg_codec_play", c=s.codec_name))
            return
        if not self.ffplay:
            messagebox.showerror(tr("dlg_ffplay_title"), tr("dlg_ffplay"))
            return
        if getattr(ref, "score", False) and not self.ffmpeg:
            messagebox.showerror(tr("dlg_ffmpeg_title"), tr("dlg_need_ffmpeg"))
            return
        self._kill()
        self.playing = False
        self._set_play_btn()
        self.cur = (ref, s)
        self.duration = s.est_seconds
        self.pos = start
        self.lbl_now.config(text="%s  –  %s" % (ref.name, self._label_of(ref, s)))
        self._set_icon(ref, s)
        c = self.cache.get((ref.key, s.index))
        if c and os.path.isfile(c[0]):
            self.cur_path = c[0]
            self.duration = c[1]
            self._start_ffplay(start)
            return
        if self.busy:
            self.set_status("st_wait_other")
            return
        self.cancel_flag = False
        self._set_busy(True)
        self.set_status("st_preparing")
        self.want_play = (ref.key, s.index, start)
        threading.Thread(target=self._cache_worker, args=(ref, s), daemon=True).start()

    def _cache_worker(self, ref, s):
        try:
            dst = os.path.join(self.cache_dir, "play_%d_%d.opus" % (abs(hash(ref.key)), s.index))
            secs = ref.extract({s.index: dst}, progress=lambda f: self.q.put(("progress", f)),
                               cancel=lambda: self.cancel_flag)[s.index]
            self.q.put(("cached", (ref.key, s.index), dst, secs))
        except InterruptedError:
            self.q.put(("done", "st_cancelled", {}))
        except Exception as e:  # noqa: BLE001
            core.log_exc("play", e)
            self.q.put(("error", str(e)))

    def toggle_play(self):
        if self.playing:
            self._pause()
            return
        sel = self._selected_streams()
        if self.cur is None or (sel and (sel[0][0].key, sel[0][1].index) != (self.cur[0].key, self.cur[1].index)):
            if not sel:
                messagebox.showinfo(tr("dlg_player_title"), tr("dlg_select_first"))
                return
            self.cur_node = next(iter(self._rows_under(self.tree.selection())), None)
            self._load_and_play(*sel[0], start=0.0)
        else:
            self._load_and_play(self.cur[0], self.cur[1], start=self.pos)

    def _start_ffplay(self, start):
        self._kill()
        if start >= self.duration - 0.5:
            start = 0.0
        cmd = [self.ffplay, "-nodisp", "-autoexit", "-loglevel", "quiet", "-ss", "%.3f" % start,
               "-volume", str(int(self.vol.get())), self.cur_path]
        core.log_info("play(main): track=%r start=%.2fs dur=%.2fs vol=%d file=%s"
                      % (self.cur[0].name if self.cur else "", start, self.duration, int(self.vol.get()), self.cur_path))
        try:
            self.proc = subprocess.Popen(cmd, creationflags=NO_WINDOW)
        except OSError as e:
            messagebox.showerror("ffplay", str(e))
            return
        self.pos = start
        self.t0 = time.monotonic()
        self.playing = True
        self._set_play_btn()
        self.set_status("st_playing")

    def _kill(self):
        if self.proc and self.proc.poll() is None:
            self.proc.kill()
            try:
                self.proc.wait(timeout=2)
            except subprocess.TimeoutExpired:
                pass
        self.proc = None

    def _pause(self):
        if self.playing:
            self.pos = min(self.duration, self.pos + time.monotonic() - self.t0)
        self._kill()
        self.playing = False
        self._set_play_btn()
        self.set_status("st_paused")

    def stop(self):
        self.want_play = None
        self._kill()
        self.playing = False
        self.pos = 0.0
        self._set_play_btn()
        self._update_ui()

    def _seek_press(self, e):
        self.dragging = True
        return self._seek_drag(e)

    def _seek_drag(self, e):
        w = max(1, self.seek.winfo_width())
        frac = max(0.0, min(1.0, e.x / float(w)))
        self.seek.set(frac)
        if self.duration > 0:
            self.lbl_time.config(text="%s / %s" % (fmt_time(frac * self.duration), fmt_time(self.duration)))
        return "break"

    def _seek_release(self, e):
        self.dragging = False
        if self.cur is None or self.duration <= 0:
            return "break"
        w = max(1, self.seek.winfo_width())
        frac = max(0.0, min(1.0, e.x / float(w)))
        self.seek.set(frac)
        target = frac * self.duration
        self.pos = target
        if self.playing:
            self._start_ffplay(target)
        else:
            self._update_ui()
        return "break"

    def _vol_release(self, _e):
        if self.playing:
            self.pos = min(self.duration, self.pos + time.monotonic() - self.t0)
            self._start_ffplay(self.pos)

    def _tick(self):
        if self.playing:
            cur = self.pos + (time.monotonic() - self.t0)
            if self.proc is not None and self.proc.poll() is not None:
                self.playing = False
                self.pos = 0.0
                self._set_play_btn()
                self.set_status("st_ended")
            else:
                self._update_ui(cur)
        self.after(200, self._tick)

    def _update_ui(self, cur=None):
        cur = self.pos if cur is None else cur
        cur = min(cur, self.duration) if self.duration else cur
        self.lbl_time.config(text="%s / %s" % (fmt_time(cur), fmt_time(self.duration)))
        if not self.dragging and self.duration > 0:
            self.seek.set(cur / self.duration)

    # --------------------------------------------------------------- event pump
    def _poll(self):
        try:
            while True:
                msg = self.q.get_nowait()
                kind = msg[0]
                if kind == "progress":
                    self.bar["value"] = msg[1]
                elif kind == "scanprog":
                    self.bar["value"] = msg[1]
                    self.lbl_count.config(text=tr("scan_progress", p=int(msg[1] * 100), n=msg[2]))
                elif kind == "status":                 # already translated text (from core)
                    self.status.config(text=msg[1])
                elif kind == "statuskey":
                    self.set_status(msg[1], **msg[2])
                elif kind == "scanned":
                    self._set_busy(False)
                    self.bar["value"] = 0
                    self._add_containers(msg[1], msg[2])
                elif kind == "gamenames":
                    self._set_busy(False)
                    self._apply_game_names(*msg[1:])
                elif kind == "credits":
                    self._set_busy(False)
                    self._apply_credits(msg[1], msg[2])
                elif kind == "credits_fail":
                    self._credits_failed(msg[1], msg[2], msg[3])
                elif kind == "stations":
                    self._stations_done(msg[1], msg[2])
                elif kind == "scoreprog":
                    self._score_progress(msg[1], msg[2])
                elif kind == "score":
                    self._score_done(msg[1], msg[2])
                elif kind == "icons":
                    self._icons_done(*msg[1:])
                elif kind == "done":
                    cancelled = msg[1] in ("st_cancelled", "st_scan_cancelled", "st_scan_error")
                    self.bar["value"] = 0 if cancelled else 1.0
                    self.set_status(msg[1], **msg[2])
                    self._set_busy(False)
                    self._update_count()
                elif kind == "error":
                    self.bar["value"] = 0
                    self._set_busy(False)
                    self.set_status("st_error")
                    self._update_count()
                    messagebox.showerror(tr("err_title"), msg[1])
                elif kind == "cached":
                    self.cache[msg[1]] = (msg[2], msg[3])
                    self._set_busy(False)
                    self.bar["value"] = 0
                    w = self.want_play
                    self.want_play = None
                    if w and self.cur and (self.cur[0].key, self.cur[1].index) == (w[0], w[1]):
                        self.cur_path = msg[2]
                        self.duration = msg[3]
                        self._start_ffplay(w[2])
        except queue.Empty:
            pass
        self.after(100, self._poll)

    def _close(self):
        self.cancel_flag = True
        win = getattr(self, "score_window", None)
        if win is not None and win.winfo_exists():
            win.close()
        self._kill()
        shutil.rmtree(self.cache_dir, ignore_errors=True)
        self.destroy()


def selftest(out_path, awc_path):
    """Check mode for the built exe: writes tool paths and a parser/ffmpeg check to a file."""
    lines = []
    ff, fp = find_tool("ffmpeg"), find_tool("ffplay")
    lines.append("ffmpeg=%s" % ff)
    lines.append("ffplay=%s" % fp)
    lines.append("lang=%s" % awc_i18n.get_lang())
    try:
        a = AwcFile(awc_path)
        lines.append("awc streams=%d blocks=%d" % (len(a.streams), a.n_blocks))
        lines.append("parse ok")
    except Exception as e:  # noqa: BLE001
        lines.append("awc error: %r" % e)
    if ff:
        r = subprocess.run([ff, "-version"], capture_output=True, text=True, creationflags=NO_WINDOW)
        lines.append("ffmpeg -version rc=%d: %s" % (r.returncode, r.stdout.splitlines()[0] if r.stdout else ""))
    with open(out_path, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")


def main():
    awc_i18n.load_saved_lang()
    args, score = [], False
    for a in sys.argv[1:]:
        if a == "--score":
            score = True
        elif a.startswith("--lang="):
            awc_i18n.set_lang(a.split("=", 1)[1])
        else:
            args.append(a)
    if len(args) >= 3 and args[0] == "--selftest":
        selftest(args[1], args[2])
        return
    app = App([a for a in args if os.path.exists(a)])
    if score:
        app.after(400, app.open_score)
    app.mainloop()


if __name__ == "__main__":
    core.setup_logging("AWC-Tool")
    core.attach_kill_on_close()
    main()
