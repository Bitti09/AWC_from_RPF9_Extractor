"""Mission Mixes window for AWC Tool: match exported SixNG / SparkIV script dumps
against loaded score.json pieces, inspect music events and suggested branches,
export Markdown reports, and render chaptered Ogg Opus branch mixes.
"""
import json
import os
import queue
import threading
import tkinter as tk
from tkinter import filedialog, messagebox, ttk

import awc_mission as mission
import awc_score as score
import awc_theme as theme
from awc_i18n import tr


def _clock(sec: float) -> str:
    sec = int(round(sec))
    return "%d:%02d" % (sec // 60, sec % 60)


def _safe(name: str) -> str:
    out = "".join(c if c not in '<>:"/\\|?*' and ord(c) >= 32 else "_" for c in name).strip(" .")
    return out[:90] or "mix"


def _load_score_state(app) -> tuple[str, list]:
    """Return (audio_rpf_path, pieces) from an open ScoreWindow or cached score.json."""
    sw = getattr(app, "score_window", None)
    if sw is not None and sw.winfo_exists() and getattr(sw, "pieces", None):
        return sw.archive.get().strip(), list(sw.pieces)
    cache = score.cache_file()
    if os.path.isfile(cache):
        try:
            with open(cache, "r", encoding="utf-8") as f:
                data = json.load(f)
            pieces = data.get("pieces") or []
            rpf_path = data.get("path") or ""
            if pieces:
                return rpf_path, pieces
        except (OSError, ValueError):
            pass
    return "", []


class MissionMixWindow(tk.Toplevel):
    def __init__(self, app):
        super().__init__(app)
        self.app = app
        self.title(tr("mm_title"))
        self.geometry("1120x720")
        self.minsize(880, 560)
        self.q = queue.Queue()
        self.cancel = threading.Event()
        self.busy = False

        self.scripts_dir = tk.StringVar()
        self.names_file = tk.StringVar()
        self.search = tk.StringVar()
        self.only_matched = tk.BooleanVar(value=True)
        self.branch_var = tk.StringVar()

        self.audio_rpf, self.score_pieces = _load_score_state(app)
        self.scan_result = None
        self.missions = []
        self.row_map = {}           # tree iid -> mission dict
        self.cur_mission = None
        self.cur_sequence = []      # list[str]: piece names or "_SILENCE_"
        self.pieces_by_name = {p["name"]: p for p in self.score_pieces if p.get("name")}

        self._build()
        theme.style_window(self)
        cached = mission.load_cache(self.score_pieces)
        if cached:
            self.scripts_dir.set(cached.get("scripts_dir", ""))
            self.names_file.set(cached.get("names_path", ""))
            self.scan_result = cached
            self.missions = cached.get("missions", [])
            self._fill_missions()
            self.btn_md.config(state="normal")
            self.status.config(
                text=f"Loaded cached scan: {len(self.missions)} music scripts "
                     f"({cached.get('matched_count', 0)} matched, {cached.get('subgroup_count', 0)} linked)."
            )
        elif self.score_pieces:
            self._fill_missions()
            self.status.config(text=tr("mm_ready"))
        else:
            self.status.config(text=tr("score_pick"))
        self.protocol("WM_DELETE_WINDOW", self._close)
        self.after(120, self._poll)

    # ------------------------------------------------------------------ layout
    def _build(self):
        pad = {"padx": 8, "pady": 4}

        # Top path selectors
        top1 = ttk.Frame(self)
        top1.pack(fill="x", **pad)
        ttk.Label(top1, text=tr("mm_scripts_dir"), width=16, anchor="w").pack(side="left")
        ttk.Entry(top1, textvariable=self.scripts_dir).pack(side="left", fill="x", expand=True, padx=4)
        self.btn_pick_dir = ttk.Button(top1, text="…", width=3, command=self._pick_dir)
        self.btn_pick_dir.pack(side="left")
        self.btn_scan = ttk.Button(top1, text=tr("mm_scan"), command=self._start_scan)
        self.btn_scan.pack(side="left", padx=(6, 0))
        self.btn_md = ttk.Button(top1, text=tr("mm_export_md"), command=self._export_md, state="disabled")
        self.btn_md.pack(side="left", padx=(6, 0))

        top2 = ttk.Frame(self)
        top2.pack(fill="x", padx=8, pady=(0, 4))
        ttk.Label(top2, text=tr("mm_names_file"), width=18, anchor="w").pack(side="left")
        ttk.Entry(top2, textvariable=self.names_file).pack(side="left", fill="x", expand=True, padx=4)
        self.btn_pick_names = ttk.Button(top2, text="…", width=3, command=self._pick_names)
        self.btn_pick_names.pack(side="left")
        self.btn_pick_names_dir = ttk.Button(top2, text=tr("mm_names_folder"), command=self._pick_names_dir)
        self.btn_pick_names_dir.pack(side="left", padx=(4, 0))
        ttk.Label(top2, text=tr("mm_search")).pack(side="left", padx=(12, 4))
        ttk.Entry(top2, textvariable=self.search, width=22).pack(side="left")
        ttk.Checkbutton(top2, text=tr("mm_only_matched"), variable=self.only_matched,
                        command=self._fill_missions).pack(side="left", padx=(8, 0))
        self.search.trace_add("write", lambda *_: self._fill_missions())

        # Bottom status + progress
        bot = ttk.Frame(self)
        bot.pack(side="bottom", fill="x", padx=8, pady=(2, 8))
        self.status = ttk.Label(bot, text=tr("mm_ready"), anchor="w")
        self.status.pack(side="left", fill="x", expand=True)
        self.btn_cancel = ttk.Button(bot, text=tr("btn_cancel"), command=self.cancel.set, state="disabled")
        self.btn_cancel.pack(side="right", padx=(6, 0))

        self.bar = ttk.Progressbar(self, maximum=1.0)
        self.bar.pack(side="bottom", fill="x", padx=8, pady=(2, 0))

        # Main split pane: Left = missions table, Right = events + branch builder
        paned = ttk.PanedWindow(self, orient="horizontal")
        paned.pack(fill="both", expand=True, **pad)

        # Left pane
        left = ttk.Frame(paned)
        mcols = ("sub", "fmt", "events")
        self.tree = ttk.Treeview(left, columns=mcols, selectmode="browse")
        self.tree.heading("#0", text=tr("mm_h_script"))
        self.tree.heading("sub", text=tr("mm_h_sub"))
        self.tree.heading("fmt", text=tr("mm_h_fmt"))
        self.tree.heading("events", text=tr("mm_h_events"))
        self.tree.column("#0", width=210, stretch=True)
        self.tree.column("sub", width=130, anchor="w", stretch=True)
        self.tree.column("fmt", width=65, anchor="center", stretch=False)
        self.tree.column("events", width=65, anchor="center", stretch=False)
        sb = ttk.Scrollbar(left, orient="vertical", command=self.tree.yview)
        self.tree.configure(yscrollcommand=sb.set)
        self.tree.pack(side="left", fill="both", expand=True)
        sb.pack(side="left", fill="y")
        self.tree.bind("<<TreeviewSelect>>", self._on_select)
        paned.add(left, weight=2)

        # Right pane (vertical split: events on top, branch playlist on bottom)
        right = ttk.PanedWindow(paned, orient="vertical")

        ev_frame = ttk.LabelFrame(right, text=tr("mm_lf_events"))
        ecols = ("hash", "event", "sub")
        self.ev_tree = ttk.Treeview(ev_frame, columns=ecols, show="headings", height=7)
        self.ev_tree.heading("hash", text="Hash")
        self.ev_tree.heading("event", text="Event Name")
        self.ev_tree.heading("sub", text=tr("mm_h_sub"))
        self.ev_tree.column("hash", width=105, anchor="center", stretch=False)
        self.ev_tree.column("event", width=280, anchor="w", stretch=True)
        self.ev_tree.column("sub", width=130, anchor="w", stretch=False)
        esb = ttk.Scrollbar(ev_frame, orient="vertical", command=self.ev_tree.yview)
        self.ev_tree.configure(yscrollcommand=esb.set)
        self.ev_tree.pack(side="left", fill="both", expand=True, padx=(6, 0), pady=4)
        esb.pack(side="left", fill="y", padx=(0, 6), pady=4)
        right.add(ev_frame, weight=2)

        br_frame = ttk.LabelFrame(right, text=tr("mm_lf_branch"))
        btop = ttk.Frame(br_frame)
        btop.pack(fill="x", padx=6, pady=4)
        ttk.Label(btop, text=tr("mm_branch_preset")).pack(side="left")
        self.cmb_branch = ttk.Combobox(btop, textvariable=self.branch_var, state="readonly", width=36)
        self.cmb_branch.pack(side="left", fill="x", expand=True, padx=6)
        self.cmb_branch.bind("<<ComboboxSelected>>", self._on_branch_preset)
        self.lbl_dur = ttk.Label(btop, text="0:00", width=8, anchor="e")
        self.lbl_dur.pack(side="right")

        bmid = ttk.Frame(br_frame)
        bmid.pack(fill="both", expand=True, padx=6, pady=(0, 4))
        self.seq_list = tk.Listbox(bmid, selectmode="single", activestyle="none")
        lsb = ttk.Scrollbar(bmid, orient="vertical", command=self.seq_list.yview)
        self.seq_list.configure(yscrollcommand=lsb.set)
        self.seq_list.pack(side="left", fill="both", expand=True)
        lsb.pack(side="left", fill="y")

        bbtn = ttk.Frame(br_frame)
        bbtn.pack(fill="x", padx=6, pady=(0, 6))
        ttk.Button(bbtn, text=tr("mm_btn_up"), width=8, command=lambda: self._move_item(-1)).pack(side="left")
        ttk.Button(bbtn, text=tr("mm_btn_down"), width=9, command=lambda: self._move_item(1)).pack(side="left", padx=4)
        ttk.Button(bbtn, text=tr("mm_btn_pause"), command=self._add_pause).pack(side="left", padx=4)
        ttk.Button(bbtn, text=tr("mm_btn_remove"), command=self._remove_item).pack(side="left", padx=4)
        self.btn_mix = ttk.Button(bbtn, text=tr("mm_btn_export_mix"), command=self._export_mix, state="disabled")
        self.btn_mix.pack(side="right")
        right.add(br_frame, weight=3)

        paned.add(right, weight=3)

    # ------------------------------------------------------------------ actions
    def _pick_dir(self):
        d = filedialog.askdirectory(parent=self, title=tr("mm_pick_scripts"),
                                    initialdir=self.scripts_dir.get() or None)
        if d:
            self.scripts_dir.set(d)

    def _pick_names(self):
        p = filedialog.askopenfilename(
            parent=self,
            title=tr("mm_pick_names"),
            filetypes=[("Name lists", "*.txt *.tsv *.csv"), (tr("ft_all"), "*.*")],
        )
        if p:
            self.names_file.set(p)

    def _pick_names_dir(self):
        d = filedialog.askdirectory(
            parent=self,
            title=tr("mm_pick_names_dir"),
            initialdir=self.names_file.get() if os.path.isdir(self.names_file.get()) else None,
        )
        if d:
            self.names_file.set(d)

    def _set_busy(self, busy: bool):
        self.busy = busy
        st = "disabled" if busy else "normal"
        for w in (self.btn_pick_dir, self.btn_pick_names, self.btn_pick_names_dir, self.btn_scan):
            w.config(state=st)
        self.btn_cancel.config(state="normal" if busy else "disabled")
        self.btn_md.config(state="normal" if (not busy and self.scan_result) else "disabled")
        self.btn_mix.config(state="normal" if (not busy and self.cur_sequence) else "disabled")

    def _start_scan(self):
        folder = self.scripts_dir.get().strip()
        if not folder or not os.path.isdir(folder):
            messagebox.showwarning(tr("mm_title"), tr("mm_need_dir"), parent=self)
            return
        self.audio_rpf, self.score_pieces = _load_score_state(self.app)
        self.pieces_by_name = {p["name"]: p for p in self.score_pieces if p.get("name")}
        self.cancel.clear()
        self._set_busy(True)
        self.bar["value"] = 0.0
        names_path = self.names_file.get().strip() or None
        pieces = list(self.score_pieces)

        def worker():
            try:
                res = mission.scan_script_folder(
                    folder,
                    pieces,
                    names_path=names_path,
                    on_progress=lambda frac, msg: self.q.put(("prog", frac, msg)),
                    cancel=self.cancel,
                )
                self.q.put(("scan_done", res))
            except Exception as exc:  # noqa: BLE001
                self.q.put(("err", str(exc)))

        threading.Thread(target=worker, daemon=True).start()

    def _score_only_entries(self) -> list[dict]:
        """Build [Score] entries for multi-piece score.json subgroups not linked to a script."""
        linked_subs = {m.get("score_sub") for m in self.missions if m.get("score_sub")}
        by_sub = {}
        for p in self.score_pieces:
            sub = (p.get("sub") or "").strip()
            if not sub or sub in linked_subs:
                continue
            by_sub.setdefault(sub, []).append(p)
        entries = []
        for sub in sorted(by_sub, key=str.lower):
            sub_pieces = by_sub[sub]
            if len(sub_pieces) < 2:
                continue
            entries.append({
                "id": f"score:{sub}",
                "name": f"[Score] {sub}",
                "format": "score",
                "file": "",
                "functions": 0,
                "call_sites": 0,
                "hashes": [],
                "matched_events": [],
                "score_sub": sub,
                "pieces": sub_pieces,
                "branches": mission.suggest_branches(sub_pieces),
            })
        return entries

    def _fill_missions(self):
        self.tree.delete(*self.tree.get_children())
        self.row_map.clear()
        needle = self.search.get().strip().lower()
        only_m = self.only_matched.get()

        all_rows = list(self.missions) + self._score_only_entries()
        for m in all_rows:
            is_score = m["format"] == "score"
            if only_m and not is_score and not m["matched_events"]:
                continue
            label = m["name"] if is_score else (f"{m['name']} ({m['id']})" if m["name"] else m["id"])
            if needle:
                hay = f"{label} {m['score_sub']} " + " ".join(ev for _, ev, _ in m["matched_events"])
                if needle not in hay.lower():
                    continue
            ev_txt = f"{len(m['pieces'])} pcs" if is_score else f"{len(m['matched_events'])}/{len(m['hashes'])}"
            iid = self.tree.insert("", "end", text=label, values=(m["score_sub"] or "—", m["format"], ev_txt))
            self.row_map[iid] = m

    def _on_select(self, _evt=None):
        sel = self.tree.selection()
        if not sel or sel[0] not in self.row_map:
            return
        m = self.row_map[sel[0]]
        self.cur_mission = m

        # Populate events tree
        self.ev_tree.delete(*self.ev_tree.get_children())
        matched_map = {h: (ev, sub) for h, ev, sub in m["matched_events"]}
        for h in m["hashes"]:
            ev, sub = matched_map.get(h, ("(unmatched)", "—"))
            self.ev_tree.insert("", "end", values=(f"0x{h:08x}", ev, sub or "—"))

        # Populate branch presets
        branches = m.get("branches") or []
        if branches:
            self.cmb_branch["values"] = [b["label"] for b in branches]
            self.cmb_branch.current(0)
            self.cur_sequence = list(branches[0]["items"])
        else:
            self.cmb_branch["values"] = []
            self.branch_var.set("")
            self.cur_sequence = []
        self._refresh_sequence()

    def _on_branch_preset(self, _evt=None):
        if not self.cur_mission:
            return
        idx = self.cmb_branch.current()
        branches = self.cur_mission.get("branches") or []
        if 0 <= idx < len(branches):
            self.cur_sequence = list(branches[idx]["items"])
            self._refresh_sequence()

    def _refresh_sequence(self):
        self.seq_list.delete(0, "end")
        total = 0.0
        for i, item in enumerate(self.cur_sequence, 1):
            if item == "_SILENCE_":
                total += 2.0
                self.seq_list.insert("end", f"{i:02d}. [0:02]  — Pause (2.0s) —")
            else:
                p = self.pieces_by_name.get(item)
                sec = float(p.get("sec") or 0.0) if p else 0.0
                bpm = float(p.get("bpm") or 0.0) if p else 0.0
                total += sec
                self.seq_list.insert("end", f"{i:02d}. [{_clock(sec)} · {bpm:.1f} BPM]  {item}")
        self.lbl_dur.config(text=_clock(total))
        self.btn_mix.config(state="normal" if (not self.busy and self.cur_sequence) else "disabled")

    def _move_item(self, delta: int):
        sel = self.seq_list.curselection()
        if not sel:
            return
        i = sel[0]
        j = i + delta
        if 0 <= j < len(self.cur_sequence):
            self.cur_sequence[i], self.cur_sequence[j] = self.cur_sequence[j], self.cur_sequence[i]
            self._refresh_sequence()
            self.seq_list.selection_set(j)

    def _add_pause(self):
        sel = self.seq_list.curselection()
        pos = (sel[0] + 1) if sel else len(self.cur_sequence)
        self.cur_sequence.insert(pos, "_SILENCE_")
        self._refresh_sequence()
        self.seq_list.selection_set(pos)

    def _remove_item(self):
        sel = self.seq_list.curselection()
        if not sel:
            return
        del self.cur_sequence[sel[0]]
        self._refresh_sequence()

    def _export_md(self):
        if not self.scan_result:
            return
        path = filedialog.asksaveasfilename(
            parent=self,
            title=tr("mm_export_md"),
            defaultextension=".md",
            initialfile="mission_music_map.md",
            filetypes=[("Markdown", "*.md"), (tr("ft_all"), "*.*")],
        )
        if not path:
            return
        try:
            mission.export_markdown(self.scan_result, path)
            messagebox.showinfo(tr("mm_title"), tr("mm_saved_md", path=path), parent=self)
        except OSError as exc:
            messagebox.showerror(tr("err_title"), str(exc), parent=self)

    def _export_mix(self):
        if not self.cur_mission or not self.cur_sequence:
            messagebox.showwarning(tr("mm_title"), tr("mm_need_branch"), parent=self)
            return
        audio_rpf = self.audio_rpf
        if not audio_rpf or not os.path.isfile(audio_rpf):
            audio_rpf, _ = _load_score_state(self.app)
            self.audio_rpf = audio_rpf
        if not audio_rpf or not os.path.isfile(audio_rpf):
            messagebox.showwarning(tr("mm_title"), tr("score_pick"), parent=self)
            return

        m = self.cur_mission
        base_name = _safe(f"{m['score_sub'] or m['name'] or m['id']}_{self.branch_var.get() or 'mix'}")
        out_path = filedialog.asksaveasfilename(
            parent=self,
            title=tr("mm_btn_export_mix"),
            defaultextension=".opus",
            initialfile=f"{base_name}.opus",
            filetypes=[("Ogg Opus", "*.opus"), (tr("ft_all"), "*.*")],
        )
        if not out_path:
            return

        seq = list(self.cur_sequence)
        title = f"{m['score_sub'] or m['name'] or m['id']} — {self.branch_var.get() or 'Mix'}"
        album = m["name"] or m["score_sub"] or m["id"]
        ffmpeg = getattr(self.app, "ffmpeg", None)

        self.cancel.clear()
        self._set_busy(True)
        self.bar["value"] = 0.0

        def worker():
            try:
                res = mission.render_mix(
                    audio_rpf,
                    self.pieces_by_name,
                    seq,
                    out_path,
                    title=title,
                    album=album,
                    ffmpeg=ffmpeg,
                    on_progress=lambda frac, msg: self.q.put(("prog", frac, msg)),
                    cancel=self.cancel,
                )
                self.q.put(("mix_done", res))
            except InterruptedError:
                self.q.put(("cancelled", None))
            except Exception as exc:  # noqa: BLE001
                self.q.put(("err", str(exc)))

        threading.Thread(target=worker, daemon=True).start()

    # ------------------------------------------------------------------ polling
    def _poll(self):
        try:
            while True:
                msg = self.q.get_nowait()
                kind = msg[0]
                if kind == "prog":
                    self.bar["value"] = max(0.0, min(1.0, float(msg[1])))
                    self.status.config(text=msg[2])
                elif kind == "scan_done":
                    self.scan_result = msg[1]
                    self.missions = self.scan_result["missions"]
                    try:
                        mission.save_cache(
                            self.scan_result,
                            scripts_dir=self.scripts_dir.get().strip(),
                            names_path=self.names_file.get().strip(),
                        )
                    except OSError:
                        pass
                    self._fill_missions()
                    self._set_busy(False)
                    self.bar["value"] = 1.0
                    self.status.config(
                        text=f"{len(self.missions)} music scripts ({self.scan_result['matched_count']} matched, "
                             f"{self.scan_result['subgroup_count']} linked to score subgroups) — cached."
                    )
                elif kind == "mix_done":
                    res = msg[1]
                    self._set_busy(False)
                    self.bar["value"] = 1.0
                    self.status.config(text=f"Saved {os.path.basename(res['path'])}")
                    messagebox.showinfo(
                        tr("mm_title"),
                        tr("mm_saved_mix", dur=_clock(res["duration_sec"]), ch=res["chapters"], path=res["path"]),
                        parent=self,
                    )
                elif kind == "cancelled":
                    self._set_busy(False)
                    self.status.config(text=tr("st_cancelled"))
                elif kind == "err":
                    self._set_busy(False)
                    self.status.config(text=tr("st_error"))
                    messagebox.showerror(tr("err_title"), msg[1], parent=self)
        except queue.Empty:
            pass
        if self.winfo_exists():
            self.after(120, self._poll)

    def _close(self):
        self.cancel.set()
        self.destroy()


def open_window(app):
    """One mission mixes window at a time."""
    win = getattr(app, "mission_window", None)
    if win is not None and win.winfo_exists():
        win.lift()
        win.focus_set()
        return win
    app.mission_window = MissionMixWindow(app)
    return app.mission_window
