"""The score window of AWC Tool: read the game's score from audio.rpf, browse it by group and mission, listen to a
piece, save pieces as Ogg Opus files and write the score packs for the Android app. See awc_score.
"""
import csv
import io
import os
import queue
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import tkinter as tk
from concurrent.futures import ProcessPoolExecutor, ThreadPoolExecutor, as_completed
from tkinter import filedialog, messagebox, ttk

import awc_core as core
import awc_mission as mission
import awc_names as names
import awc_score as score
import awc_theme as theme
from awc_i18n import tr

try:
    import awc_android as android
except ImportError:                    # in the repository the writer of the app packs lives with the radio
    sys.path.append(os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "radio"))
    import awc_android as android

NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def clock(sec):
    sec = int(round(sec))
    return "%d:%02d" % (sec // 60, sec % 60)


def safe(name):
    out = "".join(c if c not in '<>:"/\\|?*' and ord(c) >= 32 else "_" for c in name).strip(" .")
    return out[:100] or "_"


def group_name(group):
    return tr("score_" + group)


def default_archive(app):
    """audio.rpf among the scanned files, else the one AWC Radio uses, else ""."""
    paths = [c["path"] for c in app.loaded if c["path"].lower().endswith(".rpf")]
    for p in paths:
        if os.path.basename(p).lower() == "audio.rpf":
            return p
    try:
        import awc_radio  # noqa: PLC0415
        p = awc_radio.load_settings().get("rpf", "")
        if p and os.path.isfile(p):
            return p
    except (ImportError, OSError, ValueError):
        pass
    return paths[0] if paths else ""


FMT_IDS = ("opus", "flac", "wav", "mp3", "audacity")


class ScoreWindow(tk.Toplevel):
    def __init__(self, app):
        super().__init__(app)
        self.app = app
        self.title(tr("score_title"))
        self.geometry("1040x740")
        self.minsize(820, 560)
        self.q = queue.Queue()
        self.cancel = threading.Event()
        self.busy = False
        self.pieces = []
        self.nodes = {}                    # tree row -> [pieces under it]
        self.stream_rows = {}              # stream_tree row -> (piece, stream_info)
        self.cur_label = ""
        self.proc = None
        self._wipe_stale_previews()
        self.preview = tempfile.mkdtemp(prefix="awcscore_")
        self.preview_dur = {}              # piece id -> rendered duration in seconds
        self.wanted = None                 # the piece that should play when it is mixed
        self.cur_piece = None
        self.cur_path = ""
        self.duration = 0.0
        self.pos = 0.0
        self.t0 = 0.0
        self.playing = False
        self.dragging = False
        self.archive = tk.StringVar(value=default_archive(app))
        self.search = tk.StringVar()
        self.minsec = tk.StringVar(value=str(int(score_min())))
        self.fmt = tk.StringVar(value=tr("score_fmt_opus"))
        self.stems_only = tk.BooleanVar(value=False)
        self.flat_headroom = tk.BooleanVar(value=False)
        self.branch_var = tk.StringVar()
        self._branch_sub = ""
        self._branch_list = []
        self._mission_cache = None
        self._build()
        theme.style_window(self)
        self.protocol("WM_DELETE_WINDOW", self.close)
        self.after(150, self._poll)
        if self.archive.get():
            self.after(200, self.read)
        else:
            self.status.config(text=tr("score_pick"))

    # ----------------------------------------------------------------- screen
    def _build(self):
        pad = {"padx": 8, "pady": 4}
        top = ttk.Frame(self)
        top.pack(fill="x", **pad)
        ttk.Label(top, text="audio.rpf:").pack(side="left")
        ttk.Entry(top, textvariable=self.archive).pack(side="left", fill="x", expand=True, padx=6)
        self.btn_pick = ttk.Button(top, text="…", width=3, command=self.pick)
        self.btn_pick.pack(side="left")
        self.btn_read = ttk.Button(top, text=tr("score_read"), command=lambda: self.read(force=True))
        self.btn_read.pack(side="left", padx=(6, 0))
        intro = ttk.Label(self, text=tr("score_intro"), foreground="gray35", wraplength=980, justify="left")
        intro.pack(fill="x", padx=10)
        intro.bind("<Configure>", lambda e: intro.config(wraplength=max(200, e.width - 8)))
        flt = ttk.Frame(self)
        flt.pack(fill="x", **pad)
        ttk.Label(flt, text=tr("score_search")).pack(side="left")
        ttk.Entry(flt, textvariable=self.search, width=30).pack(side="left", padx=6)
        ttk.Label(flt, text=tr("score_minsec")).pack(side="left", padx=(12, 4))
        ttk.Spinbox(flt, from_=0, to=600, increment=10, width=5, textvariable=self.minsec).pack(side="left")
        self.btn_export_names = ttk.Button(flt, text=tr("score_btn_export_names"), command=self.export_names)
        self.btn_export_names.pack(side="left", padx=(12, 0))
        self.branch_bar = ttk.Frame(flt)
        ttk.Label(self.branch_bar, text=tr("score_lbl_branch")).pack(side="left", padx=(12, 4))
        self.cmb_branch = ttk.Combobox(self.branch_bar, textvariable=self.branch_var, state="disabled", width=26)
        self.cmb_branch.pack(side="left")
        self.cmb_branch.bind("<<ComboboxSelected>>", self._on_branch_select)
        self.btn_play_branch = ttk.Button(self.branch_bar, text=tr("score_btn_play_branch"), command=self.play_branch_mix, state="disabled")
        self.btn_play_branch.pack(side="left", padx=(6, 0))
        self.btn_branch_mix = ttk.Button(self.branch_bar, text=tr("score_btn_branch_mix"), command=self.export_branch_mix, state="disabled")
        self.btn_branch_mix.pack(side="left", padx=(4, 0))
        self.lbl_count = ttk.Label(flt, text="")
        self.lbl_count.pack(side="right")
        for var in (self.search, self.minsec):
            var.trace_add("write", lambda *_: self._fill_soon())

        self.status = ttk.Label(self, text="", anchor="w", wraplength=980, justify="left")
        self.status.pack(side="bottom", fill="x", padx=10, pady=(2, 8))
        self.bar = ttk.Progressbar(self, maximum=1.0)
        self.bar.pack(side="bottom", fill="x", padx=8)
        act = ttk.Frame(self)
        act.pack(side="bottom", fill="x", **pad)
        self.btn_sel = ttk.Button(act, text=tr("btn_extract_sel"), command=lambda: self.extract(False))
        self.btn_sel.pack(side="left")
        self.btn_all = ttk.Button(act, text=tr("score_extract_all"), command=lambda: self.extract(True))
        self.btn_all.pack(side="left", padx=6)
        ttk.Label(act, text=tr("lbl_format")).pack(side="left", padx=(6, 4))
        self.cmb_fmt = ttk.Combobox(act, textvariable=self.fmt, state="readonly", width=22,
                                    values=[tr("score_fmt_" + f) for f in FMT_IDS])
        self.cmb_fmt.pack(side="left", padx=(0, 8))
        self.cmb_fmt.bind("<<ComboboxSelected>>", lambda _e: self._sync_fmt_widgets())
        self.chk_stems = ttk.Checkbutton(act, text=tr("score_chk_stems"), variable=self.stems_only)
        self.chk_stems.pack(side="left", padx=(0, 8))
        ttk.Checkbutton(act, text=tr("score_chk_flat_headroom"), variable=self.flat_headroom).pack(side="left", padx=(0, 8))
        self.btn_packs = ttk.Button(act, text=tr("score_packs"), command=self.packs)
        self.btn_packs.pack(side="left")
        self.btn_cancel = ttk.Button(act, text=tr("btn_cancel"), command=self.cancel.set, state="disabled")
        self.btn_cancel.pack(side="left", padx=6)
        out = ttk.Frame(self)
        out.pack(side="bottom", fill="x", **pad)
        ttk.Label(out, text=tr("lbl_outdir")).pack(side="left")
        ttk.Entry(out, textvariable=self.app.outdir).pack(side="left", fill="x", expand=True, padx=6)
        ttk.Button(out, text="…", width=3, command=self.app.pick_out).pack(side="left")

        pl = ttk.LabelFrame(self, text=tr("lf_player"))
        pl.pack(side="bottom", fill="x", **pad)
        prow = ttk.Frame(pl)
        prow.pack(fill="x", padx=8, pady=(6, 2))
        self.btn_play = ttk.Button(prow, text=tr("btn_play"), width=13, command=self.toggle_play)
        self.btn_play.pack(side="left")
        ttk.Button(prow, text=tr("btn_stop"), width=8, command=self.stop).pack(side="left", padx=4)
        self.lbl_time = ttk.Label(prow, text="0:00 / 0:00", width=16, anchor="center")
        self.lbl_time.pack(side="left", padx=6)
        self.seek = ttk.Scale(prow, from_=0, to=1, orient="horizontal")
        self.seek.pack(side="left", fill="x", expand=True)
        self.seek.bind("<ButtonPress-1>", self._seek_press)
        self.seek.bind("<B1-Motion>", self._seek_drag)
        self.seek.bind("<ButtonRelease-1>", self._seek_release)
        ttk.Label(prow, text=tr("lbl_volume")).pack(side="left", padx=(10, 4))
        self.vol = ttk.Scale(prow, from_=0, to=100, orient="horizontal", length=100)
        try:
            self.vol.set(int(self.app.vol.get()))
        except Exception:  # noqa: BLE001
            self.vol.set(80)
        self.vol.pack(side="left")
        self.vol.bind("<ButtonRelease-1>", self._vol_release)
        self.lbl_now = ttk.Label(pl, text="", foreground="gray35", anchor="w")
        self.lbl_now.pack(fill="x", padx=10, pady=(0, 6))

        paned = ttk.PanedWindow(self, orient="vertical")
        paned.pack(fill="both", expand=True, **pad)

        mid = ttk.Frame(paned)
        cols = ("len", "bpm", "parts", "name", "imported")
        self.tree = ttk.Treeview(mid, columns=cols, selectmode="extended")
        self.tree.heading("#0", text=tr("score_h_title"))
        for c, key, w in (("len", "h_dur", 65), ("bpm", "score_h_bpm", 55), ("parts", "score_h_parts", 75),
                          ("name", "score_h_name", 240), ("imported", "score_h_imported", 240)):
            self.tree.heading(c, text=tr(key))
            self.tree.column(c, width=w, anchor="w" if c in ("name", "imported") else "center",
                             stretch=c in ("name", "imported"))
        self.tree.column("#0", width=320)
        sb = ttk.Scrollbar(mid, orient="vertical", command=self.tree.yview)
        self.tree.configure(yscrollcommand=sb.set)
        self.tree.pack(side="left", fill="both", expand=True)
        sb.pack(side="left", fill="y")
        self.tree.bind("<Double-1>", self._double)
        self.tree.bind("<<TreeviewSelect>>", self._on_select)
        paned.add(mid, weight=3)

        det = ttk.LabelFrame(paned, text=tr("score_lf_details"))
        dtop = ttk.Frame(det)
        dtop.pack(fill="x", padx=8, pady=(4, 2))
        self.lbl_det = ttk.Label(dtop, text=tr("score_det_empty"), foreground="gray35", anchor="w")
        self.lbl_det.pack(side="left", fill="x", expand=True)
        self.btn_save_stem = ttk.Button(dtop, text=tr("score_btn_save_stem"), command=self.save_streams, state="disabled")
        self.btn_save_stem.pack(side="right", padx=(6, 0))
        self.btn_play_stem = ttk.Button(dtop, text=tr("score_btn_play_stem"), command=self.play_stream, state="disabled")
        self.btn_play_stem.pack(side="right", padx=(8, 0))
        sframe = ttk.Frame(det)
        sframe.pack(fill="both", expand=True, padx=6, pady=(0, 6))
        scols = ("num", "id", "stem", "ch", "dur", "bank")
        self.stream_tree = ttk.Treeview(sframe, columns=scols, show="headings", height=5, selectmode="extended")
        for c, key, w, anc in (
            ("num", "score_h_stream_num", 48, "center"),
            ("id", "score_h_stream_id", 95, "center"),
            ("stem", "score_h_stream_name", 220, "w"),
            ("ch", "h_ch", 65, "center"),
            ("dur", "h_dur", 70, "center"),
            ("bank", "score_h_stream_bank", 180, "w"),
        ):
            self.stream_tree.heading(c, text=tr(key))
            self.stream_tree.column(c, width=w, anchor=anc, stretch=c in ("stem", "bank"))
        ssb = ttk.Scrollbar(sframe, orient="vertical", command=self.stream_tree.yview)
        self.stream_tree.configure(yscrollcommand=ssb.set)
        self.stream_tree.pack(side="left", fill="both", expand=True)
        ssb.pack(side="left", fill="y")
        self.stream_tree.bind("<Double-1>", self._double_stream)
        self.stream_tree.bind("<<TreeviewSelect>>", self._on_stream_select)
        paned.add(det, weight=1)

        self._set_busy(False)

    def _selected_fmt(self):
        idx = self.cmb_fmt.current()
        return FMT_IDS[idx if 0 <= idx < len(FMT_IDS) else 0]

    def _sync_fmt_widgets(self):
        if self.busy:
            self.chk_stems.config(state="disabled")
            return
        if self._selected_fmt() == "audacity":
            self.chk_stems.config(state="disabled")
        else:
            self.chk_stems.config(state="normal")

    def _set_busy(self, busy):
        self.busy = busy
        ready = "disabled" if busy or not self.pieces else "normal"
        for w in (self.btn_sel, self.btn_all, self.btn_packs, self.btn_export_names):
            w.config(state=ready)
        for w in (self.btn_pick, self.btn_read):
            w.config(state="disabled" if busy else "normal")
        self.cmb_fmt.config(state="disabled" if busy else "readonly")
        self._sync_fmt_widgets()
        self._sync_branch_widgets()
        self.btn_play.config(state="normal" if self.pieces else "disabled")
        self.btn_cancel.config(state="normal" if busy else "disabled")

    def _min_seconds(self):
        try:
            return max(0.0, float(self.minsec.get().replace(",", ".") or 0))
        except ValueError:
            return 0.0

    def _fill_soon(self):
        if getattr(self, "_pending", None):
            self.after_cancel(self._pending)
        self._pending = self.after(300, self.fill)

    def _imported_name(self, piece, store):
        """Return translated/imported name for `piece` from NameStore (bank hash for score, stream ID for copy)."""
        if not store or not store.tracks:
            return ""
        sts = score.piece_streams(piece)
        if piece.get("copy"):
            for s in sts:
                if s.get("id"):
                    rec = store.get(int(s["id"], 16))
                    if rec and (rec.get("title") or rec.get("artist")):
                        return ("%s – %s" % (rec["artist"], rec["title"])) if rec.get("artist") else rec["title"]
            return ""
        seen = []
        for s in sts:
            bh = s.get("bank_hash")
            if bh and bh not in seen:
                rec = store.tracks.get(bh)
                if rec and rec.get("title"):
                    seen.append(rec["title"])
        return ", ".join(dict.fromkeys(seen))

    def _name_store(self):
        return getattr(self.app, "names", None) or names.NameStore()

    def shown(self):
        """The pieces that pass the filters, in their order."""
        words = self.search.get().lower().split()
        low = self._min_seconds()
        store = self._name_store() if words else None
        out = []
        for p in self.pieces:
            if p["sec"] < low:
                continue
            extra = (" ".join(s["id"] + " " + s["stem"] for s in score.piece_streams(p)) + " " +
                     self._imported_name(p, store)) if words else ""
            text = " ".join((group_name(p["group"]), p["sub"], p["title"], p["name"], extra)).lower()
            if all(w in text for w in words):
                out.append(p)
        return out

    def _sync_branch_widgets(self):
        has_cache = bool(self._mission_cache)
        if has_cache:
            if not self.branch_bar.winfo_ismapped():
                self.branch_bar.pack(side="left", before=self.lbl_count)
        else:
            if self.branch_bar.winfo_ismapped():
                self.branch_bar.pack_forget()
        ok = has_cache and (not self.busy) and bool(self._branch_list)
        self.cmb_branch.config(state="readonly" if ok else "disabled")
        self.btn_play_branch.config(state="normal" if ok else "disabled")
        self.btn_branch_mix.config(state="normal" if ok else "disabled")

    def _update_branches_for_selection(self, sel):
        self._branch_sub = ""
        self._branch_list = []
        self.cmb_branch["values"] = []
        self.branch_var.set("")
        if not sel:
            self._sync_branch_widgets()
            return
        row = sel[0]
        row_pieces = self.nodes.get(row) or []
        if not row_pieces:
            self._sync_branch_widgets()
            return
        subs = {p.get("sub") for p in row_pieces if p.get("sub")}
        if len(subs) != 1:
            self._sync_branch_widgets()
            return
        sub = next(iter(subs))
        sub_pieces = [p for p in self.pieces if p.get("sub") == sub]
        if len(sub_pieces) < 2:
            self._sync_branch_widgets()
            return
        if self._mission_cache is None:
            self._mission_cache = mission.load_cache(self.pieces) or {}
        self._sync_branch_widgets()
        if not self._mission_cache:
            self._sync_branch_widgets()
            return
        branches = mission.branches_for_subgroup(sub, sub_pieces, self._mission_cache)
        if branches:
            self._branch_sub = sub
            self._branch_list = branches
            self.cmb_branch["values"] = [b["label"] for b in branches]
            self.cmb_branch.current(0)
        self._sync_branch_widgets()

    def _show_branch_details(self):
        if not self._branch_list or not self._branch_sub:
            return
        idx = self.cmb_branch.current()
        if not (0 <= idx < len(self._branch_list)):
            return
        br = self._branch_list[idx]
        self.stream_tree.delete(*self.stream_tree.get_children())
        self.stream_rows.clear()
        self.btn_play_stem.config(state="disabled")
        self.btn_save_stem.config(state="disabled")
        pieces_by_name = {p["name"]: p for p in self.pieces if p.get("name")}
        total = 0.0
        for i, item in enumerate(br["items"], 1):
            if item == "_SILENCE_":
                total += 2.0
                self.stream_tree.insert("", "end", values=(i, "—", "— Pause (2.0s) —", "—", "0:02", "BPM transition"))
            else:
                p = pieces_by_name.get(item)
                sec = float(p.get("sec") or 0.0) if p else 0.0
                bpm = ("%g BPM" % p["bpm"]) if (p and p.get("bpm")) else "—"
                parts_n = len(p.get("parts") or []) if p else 0
                title = p.get("title", "") if p else ""
                info = ("%s (%d parts)" % (title, parts_n)) if parts_n else title
                total += sec
                self.stream_tree.insert("", "end", values=(i, bpm, item, "Stereo", clock(sec), info))
        self.lbl_det.config(
            text="Branch: %s — %s  ·  %d chapters  ·  %s"
                 % (self._branch_sub, br["label"], len(br["items"]), clock(total))
        )

    def _on_branch_select(self, _e=None):
        self._show_branch_details()

    def play_branch_mix(self):
        if not self._branch_list or not self._branch_sub:
            return
        idx = self.cmb_branch.current()
        if not (0 <= idx < len(self._branch_list)):
            return
        if not self.app.ffplay or not self.app.ffmpeg:
            messagebox.showerror(tr("dlg_ffmpeg_title"), tr("dlg_ffmpeg_body"), parent=self)
            return
        br = self._branch_list[idx]
        self.app.stop()
        self.stop()
        key = "branch_%s_%d" % (safe(self._branch_sub), idx)
        dst = os.path.join(self.preview, key + ".opus")
        label = "%s  —  %s" % (self._branch_sub, br["label"])
        if os.path.isfile(dst) and key in self.preview_dur:
            dur = self.preview_dur[key]
            self._start({"id": key, "sec": dur}, dst, start=0.0, label=label)
            return
        path = self.archive.get().strip()
        pieces_by_name = {p["name"]: p for p in self.pieces if p.get("name")}
        seq = list(br["items"])
        ffmpeg = self.app.ffmpeg

        def job():
            res = mission.render_mix(
                path,
                pieces_by_name,
                seq,
                dst,
                title=label,
                album=self._branch_sub,
                ffmpeg=ffmpeg,
                on_progress=lambda frac, msg: self.q.put(("packs", frac, msg)),
                cancel=self.cancel,
            )
            self.q.put(("branch_ready", key, dst, res["duration_sec"], label))

        self._work(job)

    def export_branch_mix(self):
        if not self._branch_list or not self._branch_sub:
            return
        idx = self.cmb_branch.current()
        if not (0 <= idx < len(self._branch_list)):
            return
        br = self._branch_list[idx]
        if not self.app.ffmpeg:
            messagebox.showerror(tr("dlg_ffmpeg_title"), tr("dlg_ffmpeg_body"), parent=self)
            return
        fmt = self._selected_fmt()
        if fmt == "audacity":
            fmt = "wav"
        fmt_labels = {
            "opus": ("Ogg Opus", "*.opus"),
            "flac": ("FLAC", "*.flac"),
            "wav": ("WAV", "*.wav"),
            "mp3": ("MP3", "*.mp3"),
        }
        ft_label, ft_glob = fmt_labels.get(fmt, ("Ogg Opus", "*.opus"))
        base_name = safe("%s_%s" % (self._branch_sub, br["label"]))
        out_path = filedialog.asksaveasfilename(
            parent=self,
            title=tr("score_btn_branch_mix"),
            defaultextension="." + fmt,
            initialfile=base_name + "." + fmt,
            filetypes=[(ft_label, ft_glob), (tr("ft_all"), "*.*")],
        )
        if not out_path:
            return
        path = self.archive.get().strip()
        pieces_by_name = {p["name"]: p for p in self.pieces if p.get("name")}
        seq = list(br["items"])
        title = "%s — %s" % (self._branch_sub, br["label"])
        album = self._branch_sub
        ffmpeg = self.app.ffmpeg

        def job():
            res = mission.render_mix(
                path,
                pieces_by_name,
                seq,
                out_path,
                title=title,
                album=album,
                ffmpeg=ffmpeg,
                fmt=fmt,
                on_progress=lambda frac, msg: self.q.put(("packs", frac, msg)),
                cancel=self.cancel,
            )
            self.q.put(("done", tr("mm_saved_mix", dur=clock(res["duration_sec"]), ch=res["chapters"], path=res["path"])))

        self._work(job)

    def _on_select(self, _e=None):
        self.stream_tree.delete(*self.stream_tree.get_children())
        self.stream_rows.clear()
        self.btn_play_stem.config(state="disabled")
        self.btn_save_stem.config(state="disabled")
        sel = self.tree.selection()
        self._update_branches_for_selection(sel)
        if not sel or self.tree.get_children(sel[0]):
            if self._branch_list:
                self._show_branch_details()
            else:
                self.lbl_det.config(text=tr("score_det_empty"))
            return
        piece = self.nodes.get(sel[0], [None])[0]
        if not piece:
            self.lbl_det.config(text=tr("score_det_empty"))
            return
        streams = score.piece_streams(piece)
        fname = os.path.basename(self.archive.get().strip()) or "audio.rpf"
        if piece.get("copy") and piece["copy"][0].get("name"):
            fname = "%s (%s)" % (fname, piece["copy"][0]["name"])
        grp = "%s / %s" % (group_name(piece["group"]), piece["sub"])
        self.lbl_det.config(text=tr("score_det_meta", grp=grp, name=piece["name"], file=fname, n=len(streams)))
        store = self._name_store()
        for s in streams:
            ch = "Stereo" if s["ch"] == 2 else ("Mono" if s["ch"] == 1 else str(s["ch"]))
            bank_txt = s["bank"]
            bh = s.get("bank_hash")
            if bh and bh in store.tracks and store.tracks[bh].get("title"):
                bank_txt = "%s (%s)" % (store.tracks[bh]["title"], s["bank"])
            iid = self.stream_tree.insert("", "end", values=(
                "" if s["num"] is None else s["num"],
                s["id"],
                s["stem"],
                ch,
                clock(s["sec"]),
                bank_txt,
            ))
            self.stream_rows[iid] = (piece, s)

    def _on_stream_select(self, _e=None):
        sel = [r for r in self.stream_tree.selection() if r in self.stream_rows]
        st = "normal" if sel and not self.busy else "disabled"
        self.btn_play_stem.config(state=st)
        self.btn_save_stem.config(state=st)

    def save_streams(self):
        sel = [self.stream_rows[r] for r in self.stream_tree.selection() if r in self.stream_rows]
        if not sel:
            return
        fmt = self._selected_fmt()
        if fmt == "audacity":
            fmt = "wav"
        path, ffmpeg = self.archive.get().strip(), self.app.ffmpeg
        if fmt != "opus" and not ffmpeg:
            messagebox.showerror(tr("dlg_ffmpeg_title"), tr("dlg_ffmpeg_body"), parent=self)
            return
        piece0 = sel[0][0]
        dst_dir = os.path.join(self.app.outdir.get().strip(), "Score",
                               safe(group_name(piece0["group"])), safe(piece0["sub"]),
                               safe(piece0["title"]) + "_stems")

        def job():
            done, kept = 0, 0
            for idx, (piece, s) in enumerate(sel, 1):
                if self.cancel.is_set():
                    raise InterruptedError()
                tag_id = ("_" + s["id"]) if s.get("id") else ""
                fname = "%02d_%s%s.%s" % (idx, safe(s["stem"]), tag_id, fmt)
                dst = os.path.join(dst_dir, fname)
                if os.path.isfile(dst):
                    kept += 1
                else:
                    tags = {"TITLE": "%s – %s" % (piece["title"], s["stem"]),
                            "ALBUM": "%s – %s" % (group_name(piece["group"]), piece["sub"]),
                            "COMMENT": s.get("id") or piece["name"]}
                    score.extract_stream(path, s, dst, cancel=self.cancel.is_set, fmt=fmt, ffmpeg=ffmpeg, tags=tags)
                done += 1
                self.q.put(("count", done, len(sel)))
            self.q.put(("done", tr("score_saved", n=done - kept, k=kept, p=dst_dir)))

        self.status.config(text=tr("score_saving", i=0, n=len(sel)))
        self._work(job)

    def _double_stream(self, e):
        row = self.stream_tree.identify_row(e.y)
        if row and row in self.stream_rows:
            self.stream_tree.selection_set(row)
            self.play_stream()

    def play_stream(self):
        sel = self.stream_tree.selection()
        if not sel or sel[0] not in self.stream_rows:
            return
        if not self.app.ffplay:
            messagebox.showerror(tr("dlg_ffmpeg_title"), tr("dlg_ffmpeg_body"), parent=self)
            return
        piece, s = self.stream_rows[sel[0]]
        self.app.stop()
        self.stop()
        key = "stem_%s_%s" % (piece["id"], s.get("pos", s.get("copy_layer", 0)))
        dst = os.path.join(self.preview, key + ".opus")
        label = "%s – %s – %s  [%s%s]  (%s)" % (
            group_name(piece["group"]), piece["sub"], piece["title"], s["stem"],
            (" #%s" % s["num"]) if s["num"] is not None else "", clock(s["sec"]),
        )
        try:
            if not os.path.isfile(dst):
                core.log_info("score_ui.play_stream: %s [%s]" % (piece["title"], s["stem"]))
                score.extract_stream(self.archive.get().strip(), s, dst)
        except Exception as e:  # noqa: BLE001
            core.log_exc("score_ui.play_stream", e)
            messagebox.showerror(tr("err_title"), str(e), parent=self)
            return
        self.preview_dur[key] = s["sec"]
        self._start({"id": key, "sec": s["sec"]}, dst, start=0.0, label=label)

    def export_names(self):
        pieces = self.shown()
        if not pieces:
            self.status.config(text=tr("score_select"))
            return
        path = filedialog.asksaveasfilename(
            parent=self, title=tr("score_dlg_export_names"),
            defaultextension=".csv", initialfile="score_names.csv",
            filetypes=[("CSV", "*.csv"), (tr("ft_all"), "*.*")],
        )
        if not path:
            return
        arch = os.path.basename(self.archive.get().strip()) or "audio.rpf"
        store = self._name_store()
        try:
            with io.open(path, "w", encoding="utf-8-sig", newline="") as fh:
                w = csv.writer(fh, delimiter=";")
                w.writerow(["id", "group", "sub", "title", "original_name", "imported_name", "file", "duration", "bpm", "streams", "stream_ids"])
                for p in pieces:
                    streams = score.piece_streams(p)
                    stems = ", ".join(dict.fromkeys(s["stem"] for s in streams if s["stem"]))
                    sids = ", ".join(dict.fromkeys(s["id"] for s in streams if s["id"]))
                    fname = p["copy"][0]["name"] if p.get("copy") and p["copy"][0].get("name") else arch
                    w.writerow([
                        p["id"], group_name(p["group"]), p["sub"], p["title"], p["name"],
                        self._imported_name(p, store), fname, clock(p["sec"]), "%g" % p["bpm"] if p["bpm"] else "", stems, sids,
                    ])
        except OSError as e:
            messagebox.showerror(tr("err_title"), str(e), parent=self)
            return
        messagebox.showinfo(tr("score_title"), tr("score_export_names_done", n=len(pieces), path=path), parent=self)

    def fill(self):
        self._pending = None
        self.tree.delete(*self.tree.get_children())
        self.nodes.clear()
        shown = self.shown()
        store = self._name_store()
        groups, subs = {}, {}
        for p in shown:
            g = p["group"]
            if g not in groups:
                groups[g] = self.tree.insert("", "end", text=group_name(g), open=bool(self.search.get()))
                self.nodes[groups[g]] = []
            key = (g, p["sub"])
            if key not in subs:
                subs[key] = self.tree.insert(groups[g], "end", text=p["sub"], open=bool(self.search.get()))
                self.nodes[subs[key]] = []
            row = self.tree.insert(subs[key], "end", text=p["title"],
                                   values=(clock(p["sec"]), "%g" % p["bpm"] if p["bpm"] else "", len(p["parts"]) or "",
                                           p["name"], self._imported_name(p, store)))
            self.nodes[row] = [p]
            self.nodes[groups[g]].append(p)
            self.nodes[subs[key]].append(p)
        if self._mission_cache is None:
            self._mission_cache = mission.load_cache(self.pieces) or {}
        self._sync_branch_widgets()
        sub_script = {}
        for m in (self._mission_cache.get("missions") or []):
            s = m.get("score_sub") or ""
            if s and (s not in sub_script or len(m.get("matched_events") or []) > sub_script[s][0]):
                sub_script[s] = (len(m.get("matched_events") or []), m.get("name") or m.get("id") or "")
        for row in list(groups.values()):
            total = sum(p["sec"] for p in self.nodes[row])
            self.tree.item(row, values=(clock(total), "", tr("score_n", n=len(self.nodes[row])), "", ""))
        for (_g, sub), row in subs.items():
            sub_pcs = self.nodes[row]
            total = sum(p["sec"] for p in sub_pcs)
            br_txt = ""
            scr_txt = ""
            if self._mission_cache and len(sub_pcs) >= 2:
                br = mission.branches_for_subgroup(sub, sub_pcs, self._mission_cache)
                if len(br) > 1:
                    br_txt = "%d branches" % len(br)
                elif len(br) == 1:
                    br_txt = "1 mix"
                if sub in sub_script and sub_script[sub][1]:
                    scr_txt = sub_script[sub][1]
            self.tree.item(row, values=(clock(total), "", tr("score_n", n=len(sub_pcs)), br_txt, scr_txt))
        self.lbl_count.config(text=tr("score_count", n=len(shown), t=len(self.pieces),
                                      h="%.1f" % (sum(p["sec"] for p in shown) / 3600)))

    # ----------------------------------------------------------------- reading
    def pick(self):
        p = filedialog.askopenfilename(parent=self, title="audio.rpf",
                                       filetypes=[("RPF", "*.rpf"), (tr("ft_all"), "*.*")])
        if p:
            self.archive.set(os.path.normpath(p))
            self.read()

    def _work(self, job):
        self.cancel.clear()
        self._set_busy(True)

        def run():
            try:
                job()
            except (InterruptedError, android.Cancelled):
                self.q.put(("done", tr("st_cancelled")))
            except Exception as e:  # noqa: BLE001
                core.log_exc("score_ui.worker", e)
                self.q.put(("error", str(e)))
        threading.Thread(target=run, daemon=True).start()

    def _wipe_stale_previews(self):
        """Remove any leftover preview directories from previous runs so playback is always fresh."""
        outdir = self.app.outdir.get().strip()
        if outdir:
            shutil.rmtree(os.path.join(outdir, ".score_preview"), ignore_errors=True)
        tmp = tempfile.gettempdir()
        try:
            for name in os.listdir(tmp):
                if name.startswith("awcscore_"):
                    shutil.rmtree(os.path.join(tmp, name), ignore_errors=True)
        except OSError:
            pass

    def read(self, force=False):
        path = self.archive.get().strip()
        if self.busy:
            return
        if not os.path.isfile(path):
            self.status.config(text=tr("score_pick"))
            return
        if force:
            self.stop()
            shutil.rmtree(self.preview, ignore_errors=True)
            self._wipe_stale_previews()
            self.preview = tempfile.mkdtemp(prefix="awcscore_")
            self.preview_dur.clear()
        self.status.config(text=tr("score_reading"))

        def job():
            pieces = score.load(path, progress=lambda f: self.q.put(("progress", f)), cancel=self.cancel.is_set,
                                use_cache=not force)
            self.q.put(("loaded", pieces))
        self._work(job)

    # ----------------------------------------------------------------- listening
    def _chosen(self):
        sel = self.tree.selection()
        return self.nodes.get(sel[0], [None])[0] if sel else None

    def _double(self, e):
        row = self.tree.identify_row(e.y)
        if row and not self.tree.get_children(row):
            self.tree.selection_set(row)
            self.play(start=0.0)

    def _set_play_btn(self):
        self.btn_play.config(text=tr("btn_pause") if self.playing else tr("btn_play"))

    def toggle_play(self):
        piece = self._chosen()
        if self.playing and (not piece or (self.cur_piece and piece["id"] == self.cur_piece["id"])):
            self._pause()
            return
        if not self.playing and self.cur_piece and (not piece or piece["id"] == self.cur_piece["id"]) \
                and self.cur_path and os.path.isfile(self.cur_path) and self.pos > 0:
            self._start(self.cur_piece, self.cur_path, start=self.pos)
            return
        self.play(start=0.0)

    def play(self, start=0.0):
        piece = self._chosen()
        if not piece:
            self.status.config(text=tr("score_select"))
            return
        if not self.app.ffplay or not self.app.ffmpeg:
            messagebox.showerror(tr("dlg_ffmpeg_title"), tr("dlg_ffmpeg_body"), parent=self)
            return
        self.app.stop()
        self.stop()
        self.wanted = piece["id"]
        dst = os.path.join(self.preview, piece["id"] + ".opus")
        if os.path.isfile(dst):
            self._start(piece, dst, start=start)
            return
        if self.busy:
            self.status.config(text=tr("st_wait_other"))
            return
        self.status.config(text=tr("score_mixing", name=piece["title"]))
        path, ffmpeg = self.archive.get().strip(), self.app.ffmpeg
        spare = os.path.join(self.app.outdir.get().strip(), ".score_preview")

        def job():
            folder = self.preview
            need = int(piece["sec"] * 2_500_000)          # generous: all layers of the piece unpacked
            if shutil.disk_usage(folder).free < need:     # the temporary folder is full: next to the output files
                if self.preview != spare:
                    shutil.rmtree(spare, ignore_errors=True)
                os.makedirs(spare, exist_ok=True)
                folder = self.preview = spare
            out = os.path.join(folder, piece["id"] + ".opus")
            sec = score.render(path, piece, out, ffmpeg, cancel=self.cancel.is_set, flat_headroom=self.flat_headroom.get())
            self.q.put(("mixed", piece, out, sec))
        self._work(job)

    def _kill(self):
        if self.proc and self.proc.poll() is None:
            self.proc.kill()
            try:
                self.proc.wait(timeout=2)
            except subprocess.TimeoutExpired:
                pass
        self.proc = None

    def _start(self, piece, path, start=0.0, label=None):
        self._kill()
        dur = self.preview_dur.get(piece["id"], piece["sec"])
        if start < 0 or (dur > 0 and start >= dur - 0.2):
            start = 0.0
        cmd = [self.app.ffplay, "-nodisp", "-autoexit", "-loglevel", "quiet",
               "-ss", "%.3f" % start, "-volume", str(int(self.vol.get())), path]
        core.log_info("play(score): piece=%s title=%r start=%.2fs dur=%.2fs vol=%d file=%s"
                      % (piece.get("name", ""), piece.get("title", label or ""), start, dur, int(self.vol.get()), path))
        try:
            self.proc = subprocess.Popen(cmd, creationflags=NO_WINDOW)
        except OSError as e:
            messagebox.showerror("ffplay", str(e), parent=self)
            return
        self.cur_piece = piece
        self.cur_path = path
        self.duration = dur
        self.pos = start
        self.t0 = time.monotonic()
        self.playing = True
        self._set_play_btn()
        self._update_player_ui(start)
        if label is not None:
            self.cur_label = label
        elif "group" in piece:
            self.cur_label = "%s – %s – %s  (%s)" % (group_name(piece["group"]), piece["sub"], piece["title"], clock(dur))
        self.lbl_now.config(text=self.cur_label)
        self.status.config(text=tr("st_playing"))

    def _pause(self):
        if self.playing:
            self.pos = min(self.duration, self.pos + time.monotonic() - self.t0)
        self._kill()
        self.playing = False
        self._set_play_btn()
        self._update_player_ui()
        self.status.config(text=tr("st_paused"))

    def stop(self, keep=False):
        if not keep:
            self.wanted = None
        self._kill()
        self.playing = False
        self.pos = 0.0
        self._set_play_btn()
        self._update_player_ui()
        if not keep:
            self.lbl_now.config(text="")

    def _seek_press(self, e):
        self.dragging = True
        return self._seek_drag(e)

    def _seek_drag(self, e):
        w = max(1, self.seek.winfo_width())
        frac = max(0.0, min(1.0, e.x / float(w)))
        self.seek.set(frac)
        if self.duration > 0:
            self.lbl_time.config(text="%s / %s" % (clock(frac * self.duration), clock(self.duration)))
        return "break"

    def _seek_release(self, e):
        self.dragging = False
        if not self.cur_piece or not self.cur_path or self.duration <= 0:
            return "break"
        w = max(1, self.seek.winfo_width())
        frac = max(0.0, min(1.0, e.x / float(w)))
        self.seek.set(frac)
        target = frac * self.duration
        self.pos = target
        if self.playing:
            self._start(self.cur_piece, self.cur_path, start=target)
        else:
            self._update_player_ui()
        return "break"

    def _vol_release(self, _e):
        try:
            self.app.vol.set(self.vol.get())
        except Exception:  # noqa: BLE001
            pass
        if self.playing and self.cur_piece and self.cur_path:
            self.pos = min(self.duration, self.pos + time.monotonic() - self.t0)
            self._start(self.cur_piece, self.cur_path, start=self.pos)

    def _update_player_ui(self, cur=None):
        cur = self.pos if cur is None else cur
        cur = min(cur, self.duration) if self.duration else cur
        self.lbl_time.config(text="%s / %s" % (clock(cur), clock(self.duration)))
        if not self.dragging:
            self.seek.set((cur / self.duration) if self.duration > 0 else 0.0)

    # ----------------------------------------------------------------- saving
    def extract(self, everything):
        if everything:
            pieces = self.shown()
        else:
            found = {}
            for row in self.tree.selection():
                for p in self.nodes.get(row, []):
                    found[p["id"]] = p
            pieces = list(found.values())
        if not pieces:
            self.status.config(text=tr("score_select"))
            return
        out = os.path.join(self.app.outdir.get().strip(), "Score")
        path, ffmpeg = self.archive.get().strip(), self.app.ffmpeg
        fmt = self._selected_fmt()
        as_audacity = fmt == "audacity"
        as_stems = (not as_audacity) and bool(self.stems_only.get())
        if not ffmpeg:
            messagebox.showerror(tr("dlg_ffmpeg_title"), tr("dlg_ffmpeg_body"), parent=self)
            return

        def job():
            done, kept = [0], [0]

            if not as_audacity and not as_stems and len(pieces) > 1:
                # Batch mode: skip existing, pre-decode unique clips per chunk, render in parallel
                todo_mix, todo_copy = [], []
                for p in pieces:
                    if self.cancel.is_set():
                        raise InterruptedError()
                    dst = os.path.join(out, safe(group_name(p["group"])), safe(p["sub"]), safe(p["title"]) + "." + fmt)
                    if os.path.isfile(dst):
                        kept[0] += 1
                        done[0] += 1
                        self.q.put(("count", done[0], len(pieces)))
                    else:
                        tags = {"TITLE": p["title"], "ALBUM": "%s – %s" % (group_name(p["group"]), p["sub"]),
                                "COMMENT": p["name"]}
                        (todo_copy if p.get("copy") else todo_mix).append((p, dst, tags))
                workers = score.worker_count()
                if todo_copy:
                    def one_copy(item):
                        p, dst, tags = item
                        if not self.cancel.is_set():
                            score.render(path, p, dst, ffmpeg, cancel=self.cancel.is_set, tags=tags, fmt=fmt, check_space=False, flat_headroom=self.flat_headroom.get())
                    with ThreadPoolExecutor(max_workers=min(workers, len(todo_copy))) as pool:
                        futures = [pool.submit(one_copy, x) for x in todo_copy]
                        try:
                            for f in as_completed(futures):
                                f.result()
                                done[0] += 1
                                self.q.put(("count", done[0], len(pieces)))
                        except BaseException:
                            for f in futures:
                                f.cancel()
                            raise
                if todo_mix:
                    by_id = {p["id"]: (dst, tags) for p, dst, tags in todo_mix}
                    chunks = android._chunk_score_pieces([p for p, _d, _t in todo_mix])
                    pool_cls = ProcessPoolExecutor if not getattr(sys, "frozen", False) else ThreadPoolExecutor
                    work_root = tempfile.mkdtemp(prefix=".score_batch_", dir=out if os.path.isdir(out) else None)
                    try:
                        with pool_cls(max_workers=min(workers, max(len(c) for c in chunks))) as pool:
                            for idx_c, chunk in enumerate(chunks):
                                if self.cancel.is_set():
                                    raise InterruptedError()
                                pcm_dir = os.path.join(work_root, "pcm_%d" % idx_c)
                                try:
                                    score.predecode_clips(path, chunk, pcm_dir, ffmpeg, cancel=self.cancel.is_set)
                                    job_args = [
                                        (path, p, by_id[p["id"]][0], ffmpeg, by_id[p["id"]][1], score.BITRATE, fmt, pcm_dir)
                                        for p in chunk
                                    ]
                                    futures = [pool.submit(score._render_worker, a) for a in job_args]
                                    try:
                                        for f in as_completed(futures):
                                            if self.cancel.is_set():
                                                raise InterruptedError()
                                            f.result()
                                            done[0] += 1
                                            self.q.put(("count", done[0], len(pieces)))
                                    except BaseException:
                                        for f in futures:
                                            f.cancel()
                                        raise
                                finally:
                                    shutil.rmtree(pcm_dir, ignore_errors=True)
                    finally:
                        shutil.rmtree(work_root, ignore_errors=True)
            else:
                def one(p):
                    if self.cancel.is_set():
                        return
                    tags = {"TITLE": p["title"], "ALBUM": "%s – %s" % (group_name(p["group"]), p["sub"]),
                            "COMMENT": p["name"]}
                    if as_audacity:
                        dst_dir = os.path.join(out, safe(group_name(p["group"])), safe(p["sub"]), safe(p["title"]))
                        lof = os.path.join(dst_dir, score._safe_stem(p.get("title") or p.get("name") or "project") + ".lof")
                        if os.path.isfile(lof):
                            kept[0] += 1
                        else:
                            score.export_audacity(path, p, dst_dir, ffmpeg, cancel=self.cancel.is_set, flat_headroom=self.flat_headroom.get())
                    elif as_stems:
                        dst_dir = os.path.join(out, safe(group_name(p["group"])), safe(p["sub"]), safe(p["title"]))
                        if os.path.isdir(dst_dir) and any(f.lower().endswith("." + fmt) for f in os.listdir(dst_dir)):
                            kept[0] += 1
                        else:
                            score.export_stems(path, p, dst_dir, fmt=fmt, ffmpeg=ffmpeg, cancel=self.cancel.is_set, tags=tags, flat_headroom=self.flat_headroom.get())
                    else:
                        dst = os.path.join(out, safe(group_name(p["group"])), safe(p["sub"]), safe(p["title"]) + "." + fmt)
                        if os.path.isfile(dst):
                            kept[0] += 1
                        else:
                            score.render(path, p, dst, ffmpeg, cancel=self.cancel.is_set, tags=tags, fmt=fmt, flat_headroom=self.flat_headroom.get())
                    done[0] += 1
                    self.q.put(("count", done[0], len(pieces)))
                with ThreadPoolExecutor(max_workers=score.worker_count()) as pool:
                    futures = [pool.submit(one, p) for p in pieces]
                    try:
                        for f in futures:
                            f.result()
                    except BaseException:
                        for f in futures:
                            f.cancel()
                        raise
            if self.cancel.is_set():
                raise InterruptedError()
            self.q.put(("done", tr("score_saved", n=done[0] - kept[0], k=kept[0], p=out)))
        self.status.config(text=tr("score_saving", i=0, n=len(pieces)))
        self._work(job)

    def packs(self):
        folder = filedialog.askdirectory(parent=self, title=tr("score_pick_packs"))
        if not folder:
            return
        path = self.archive.get().strip()
        low = self._min_seconds()

        def job():
            sources = android.score_sources(path, low)
            res = android.export_packs(sources, {}, path, os.path.normpath(folder),
                                       progress=lambda f, s: self.q.put(("packs", f, s)), cancel=self.cancel)
            self.q.put(("done", tr("score_packed", w=len(res["written"]), c=len(res["current"]), p=folder)))
        self._work(job)

    # ----------------------------------------------------------------- messages of the workers
    def _poll(self):
        try:
            while True:
                m = self.q.get_nowait()
                if m[0] == "progress":
                    self.bar["value"] = m[1]
                elif m[0] == "count":
                    self.bar["value"] = m[1] / float(m[2])
                    self.status.config(text=tr("score_saving", i=m[1], n=m[2]))
                elif m[0] == "packs":
                    self.bar["value"] = m[1]
                    self.status.config(text=m[2])
                elif m[0] == "loaded":
                    self.pieces = m[1]
                    self.bar["value"] = 0
                    self._set_busy(False)
                    self.fill()
                    self.status.config(text=tr("score_ready"))
                elif m[0] == "mixed":
                    self._set_busy(False)
                    self.preview_dur[m[1]["id"]] = m[3]
                    if self.wanted == m[1]["id"]:
                        self._start(m[1], m[2], start=0.0)
                elif m[0] == "branch_ready":
                    self.bar["value"] = 0
                    self._set_busy(False)
                    key, dst, dur, label = m[1], m[2], m[3], m[4]
                    self.preview_dur[key] = dur
                    self._start({"id": key, "sec": dur}, dst, start=0.0, label=label)
                elif m[0] in ("done", "error"):
                    self.bar["value"] = 0
                    self._set_busy(False)
                    self.status.config(text=m[1])
                    if m[0] == "error":
                        messagebox.showerror(tr("err_title"), m[1], parent=self)
        except queue.Empty:
            pass
        if self.playing:
            if self.proc and self.proc.poll() is not None:
                self.proc = None
                self.playing = False
                self.pos = 0.0
                self._set_play_btn()
                self._update_player_ui()
                self.status.config(text=tr("st_ended"))
            else:
                self._update_player_ui(self.pos + (time.monotonic() - self.t0))
        self.after(150, self._poll)

    def close(self):
        self.cancel.set()
        self.stop()
        shutil.rmtree(self.preview, ignore_errors=True)
        self.destroy()


def score_min():
    return android.SCORE_MIN


def open_window(app):
    """One score window at a time."""
    win = getattr(app, "score_window", None)
    if win is not None and win.winfo_exists():
        win.lift()
        win.focus_set()
        return win
    app.score_window = ScoreWindow(app)
    return app.score_window
