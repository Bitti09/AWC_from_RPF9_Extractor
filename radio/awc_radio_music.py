"""On-Demand Music in AWC Radio on the PC: browse All Songs, per-station playlists, the soundtrack album,
and jukeboxes; search by title/artist/station; play with seekbar, prev/next, shuffle, and repeat.

MusicQueue is pure logic (no Tkinter: testable with a stand-in player and clock), MusicPanel is the UI frame.
"""
import os
import random
import subprocess
import threading
import time
import tkinter as tk
from tkinter import ttk

import awc_icons as icons
import awc_radio_ui as ui

LONGEST_SONG = 1200.0
REPEAT_OFF = "off"
REPEAT_ALL = "all"
REPEAT_ONE = "one"
REPEAT_ORDER = (REPEAT_OFF, REPEAT_ALL, REPEAT_ONE)
ALL_KEY = "__all__"
SORT_KEYS = ("artist", "title", "station", "sec")


def sort_items(items, sort_by="artist", reverse=False):
    """Sort [(station_name, track_dict)] by artist (default), title, station, or duration."""
    if sort_by == "title":
        key = lambda pair: ((pair[1].get("title") or "").lower(), (pair[1].get("artist") or "").lower())
    elif sort_by == "station":
        key = lambda pair: (pair[0].lower(), (pair[1].get("artist") or "").lower(), (pair[1].get("title") or "").lower())
    elif sort_by == "sec":
        key = lambda pair: (float(pair[1].get("sec") or 0.0), (pair[1].get("title") or "").lower())
    else:
        key = lambda pair: ((pair[1].get("artist") or "").lower(), (pair[1].get("title") or "").lower())
    return sorted(items, key=key, reverse=reverse)


def is_song(tr_):
    """Matches Android Music.isSong: standalone song with real title & artist."""
    if not isinstance(tr_, dict):
        return False
    if tr_.get("m") or tr_.get("parts") or tr_.get("set"):
        return False
    sec = float(tr_.get("sec") or 0.0)
    title = (tr_.get("title") or "").strip()
    artist = (tr_.get("artist") or "").strip()
    return 0.0 < sec <= LONGEST_SONG and bool(title) and bool(artist) and title != "Unknown track"


def build_playlists(index):
    """Build On-Demand playlists from the radio index.
    Returns (ordered_keys, {key: [(station_name, track_dict), ...]})."""
    playlists = {}
    all_songs = []
    seen_all = set()

    for st_name, st in (index.get("stations") or {}).items():
        if st.get("rules", {}).get("talkradio"):
            continue
        items = []
        seen_st = set()
        for tr_ in st.get("songs", []):
            if not is_song(tr_):
                continue
            dedup = (tr_["title"].strip().lower(), tr_["artist"].strip().lower())
            if dedup not in seen_st:
                seen_st.add(dedup)
                items.append((st_name, tr_))
            if dedup not in seen_all:
                seen_all.add(dedup)
                all_songs.append((st_name, tr_))
        if items:
            items.sort(key=lambda pair: (pair[1]["title"].lower(), pair[1]["artist"].lower()))
            playlists[st_name] = items

    album = index.get("album") or []
    if album:
        try:
            import awc_album  # noqa: PLC0415
            alb_name = awc_album.NAME
        except ImportError:
            alb_name = "Soundtrack"
        alb_items = [(alb_name, tr_) for tr_ in album if tr_.get("title")]
        if alb_items:
            playlists[alb_name] = alb_items

    for jb_name, jb in (index.get("jukeboxes") or {}).items():
        jb_items = [(jb_name, tr_) for tr_ in jb.get("songs", []) if tr_.get("title")]
        if jb_items:
            playlists[jb_name] = jb_items

    all_songs.sort(key=lambda pair: (pair[1]["title"].lower(), pair[1]["artist"].lower()))
    playlists[ALL_KEY] = all_songs
    ordered = [ALL_KEY] + [k for k in playlists if k != ALL_KEY]
    return ordered, playlists


def filter_items(items, query):
    """Case-insensitive substring filter across title, artist, and station name."""
    q = (query or "").strip().lower()
    if not q:
        return list(items)
    tokens = q.split()
    out = []
    for st_name, tr_ in items:
        hay = "%s %s %s" % (tr_.get("title", ""), tr_.get("artist", ""), st_name)
        hay_l = hay.lower()
        if all(tok in hay_l for tok in tokens):
            out.append((st_name, tr_))
    return out


class MusicQueue:
    """On-demand playback queue with shuffle, repeat (off/all/one), seek, and auto-advance."""

    def __init__(self, player, prewarm=None, clock=time.time):
        self.player = player
        self.prewarm = prewarm
        self.clock = clock
        self.base_items = []          # [(station_name, track_dict)] in display order
        self.order = []               # indices into base_items (shuffled or sequential)
        self.pos_in_order = -1
        self.shuffle = False
        self.repeat = REPEAT_OFF
        self.proc = None
        self.wanted = False
        self.failed = False
        self.pos = 0.0
        self.since = 0.0

    @property
    def current_base_index(self):
        if 0 <= self.pos_in_order < len(self.order):
            return self.order[self.pos_in_order]
        return -1

    @property
    def current(self):
        idx = self.current_base_index
        return self.base_items[idx] if 0 <= idx < len(self.base_items) else None

    @property
    def duration(self):
        cur = self.current
        return float(cur[1]["sec"]) if cur else 0.0

    def position(self):
        if self.current is None:
            return 0.0
        p = self.pos + (self.clock() - self.since if self.proc is not None else 0.0)
        return max(0.0, min(self.duration, p))

    def _kill(self):
        if self.proc is not None:
            if self.proc.poll() is None:
                try:
                    self.proc.kill()
                except OSError:
                    pass
            self.proc = None

    def set_items(self, items, keep_current=True):
        """Replace the queue's base items; keeps the current song if it is still present."""
        cur = self.current if keep_current else None
        self.base_items = list(items)
        self.order = list(range(len(self.base_items)))
        if not self.base_items:
            self._kill()
            self.pos_in_order = -1
            self.wanted = False
            self.pos = 0.0
            return
        cur_idx = -1
        if cur is not None:
            for i, it in enumerate(self.base_items):
                if it[0] == cur[0] and it[1] is cur[1]:
                    cur_idx = i
                    break
        if self.shuffle:
            self._apply_shuffle(pin_base_index=cur_idx if cur_idx >= 0 else None)
        else:
            self.pos_in_order = cur_idx

    def _apply_shuffle(self, pin_base_index=None):
        n = len(self.base_items)
        if n == 0:
            self.order = []
            self.pos_in_order = -1
            return
        if pin_base_index is not None and 0 <= pin_base_index < n:
            rest = [i for i in range(n) if i != pin_base_index]
            random.shuffle(rest)
            self.order = [pin_base_index] + rest
            self.pos_in_order = 0
        else:
            self.order = list(range(n))
            random.shuffle(self.order)
            self.pos_in_order = 0 if self.pos_in_order >= 0 else -1

    def set_shuffle(self, on):
        on = bool(on)
        if on == self.shuffle:
            return
        self.shuffle = on
        cur_idx = self.current_base_index
        if on:
            self._apply_shuffle(pin_base_index=cur_idx if cur_idx >= 0 else None)
        else:
            self.order = list(range(len(self.base_items)))
            self.pos_in_order = cur_idx if 0 <= cur_idx < len(self.base_items) else -1
        self._prewarm_next()

    def cycle_repeat(self):
        i = REPEAT_ORDER.index(self.repeat) if self.repeat in REPEAT_ORDER else 0
        self.repeat = REPEAT_ORDER[(i + 1) % len(REPEAT_ORDER)]
        self._prewarm_next()
        return self.repeat

    def open_base_index(self, base_idx, play=True):
        if not 0 <= base_idx < len(self.base_items):
            return
        self._kill()
        if self.shuffle:
            self._apply_shuffle(pin_base_index=base_idx)
        else:
            self.order = list(range(len(self.base_items)))
            self.pos_in_order = base_idx
        self.pos = 0.0
        self.wanted = play
        self.failed = False
        self._prewarm_next()

    def play(self):
        if self.current is None and self.base_items:
            self.open_base_index(0, play=True)
            return
        if self.current is not None:
            self.failed = False
            self.wanted = True

    def pause(self):
        if self.current is None:
            return
        self.pos = self.position()
        self._kill()
        self.wanted = False

    def seek(self, seconds):
        if self.current is None:
            return
        self._kill()
        self.pos = max(0.0, min(max(0.0, self.duration - 0.5), float(seconds)))
        self.failed = False

    def restart(self):
        if self.proc is not None:
            self.pos = self.position()
            self._kill()

    def next_item(self):
        if not self.order or self.pos_in_order < 0:
            return None
        if self.repeat == REPEAT_ONE:
            return self.current
        if self.pos_in_order + 1 < len(self.order):
            return self.base_items[self.order[self.pos_in_order + 1]]
        if self.repeat == REPEAT_ALL:
            return self.base_items[self.order[0]]
        return None

    def _prewarm_next(self):
        if self.prewarm is None:
            return
        nxt = self.next_item()
        if nxt is not None:
            self.prewarm(nxt[1])

    def step(self, delta):
        if not self.order:
            return False
        if self.pos_in_order < 0:
            self.open_base_index(0, play=True)
            return True
        if delta < 0 and self.position() > 3.0:
            self.seek(0.0)
            return False
        to = self.pos_in_order + delta
        if to >= len(self.order):
            if self.repeat == REPEAT_ALL:
                to = 0
            else:
                return False
        elif to < 0:
            if self.repeat == REPEAT_ALL:
                to = len(self.order) - 1
            else:
                self.seek(0.0)
                return False
        self._kill()
        self.pos_in_order = to
        self.pos = 0.0
        self.failed = False
        self._prewarm_next()
        return True

    def tick(self):
        """Start ffplay when audio is ready and advance when a song finishes. Returns True on track change."""
        cur = self.current
        if cur is None or not self.wanted:
            return False
        if self.proc is None:
            proc = self.player(cur[1], self.pos)
            if proc is False:
                self.failed, self.wanted = True, False
            elif proc is not None:
                self.proc, self.since = proc, self.clock()
                self._prewarm_next()
            return False
        if self.proc.poll() is not None:
            at = self.position()
            started = self.clock() - self.since
            self._kill()
            if at < self.duration - 2.0 and started < 2.0:
                self.failed, self.wanted = True, False
                return False
            if self.repeat == REPEAT_ONE:
                self.pos = 0.0
                return True
            if self.pos_in_order + 1 < len(self.order):
                self.pos_in_order += 1
                self.pos = 0.0
                self._prewarm_next()
                return True
            if self.repeat == REPEAT_ALL and self.order:
                self.pos_in_order = 0
                self.pos = 0.0
                self._prewarm_next()
                return True
            self.pos, self.wanted = 0.0, False
            return False
        return False

    def leave(self):
        if self.wanted or self.proc is not None:
            self.pause()


class MusicPanel(tk.Frame):
    """Right-hand On-Demand Music panel inside RadioApp (Vice City modern styling + sortable Artist/Title table)."""

    def __init__(self, app, radio, master):
        super().__init__(master, bg=radio.BG)
        self.app, self.radio = app, radio
        self.ordered_keys = []
        self.playlists = {}
        self.active_key = ALL_KEY
        self.visible_items = []
        self.sort_by = app.cfg.get("od_sort", "artist")
        if self.sort_by not in SORT_KEYS:
            self.sort_by = "artist"
        self.sort_rev = bool(app.cfg.get("od_sort_rev", False))
        self.ready = {}
        self.loading = set()
        self.cover_shown = None
        self.queue = MusicQueue(self._spawn, prewarm=self._prewarm)
        self.queue.shuffle = bool(app.cfg.get("od_shuffle", False))
        rep = app.cfg.get("od_repeat", REPEAT_OFF)
        self.queue.repeat = rep if rep in REPEAT_ORDER else REPEAT_OFF
        self._build()
        self.after(200, self._tick)

    def _build(self):
        radio, t = self.radio, self.radio.t
        bg, fg, dim = radio.BG, radio.FG, radio.DIM
        df = getattr(self.app, "display_font", "Segoe UI Light")

        # Station-tinted gradient header banner (native Canvas items = 100% true alpha transparency over gradient)
        self.banner = ui.GradientBanner(self, top_color="#262048", bottom_color=bg, height=136)
        self.banner.pack(fill="x")
        self._cover_ref = None
        self._cover_id = self.banner.create_image(16, 16, anchor="nw")
        self._txt_title = self.banner.create_text(136, 18, anchor="nw", text=t("od_title"), fill=fg,
                                                  font=(df, 22), width=460)
        self._txt_artist = self.banner.create_text(136, 68, anchor="nw", text="", fill=ui.SUN,
                                                   font=("Segoe UI", 11, "bold"))
        self._txt_summary = self.banner.create_text(136, 96, anchor="nw", text="", fill=dim,
                                                    font=("Segoe UI", 9))
        self.banner.bind("<Configure>", lambda e: self.banner.itemconfigure(self._txt_title, width=max(180, e.width - 156)), add="+")

        # All-music toggle + live search bar (stations are selected from the left sidebar)
        filt = tk.Frame(self, bg=bg)
        filt.pack(fill="x", padx=12, pady=(8, 8))
        self.btn_all = ttk.Button(filt, text=t("od_all"), command=lambda: self.select_station(ALL_KEY))
        self.btn_all.pack(side="left", padx=(0, 8))
        self.var_search = tk.StringVar()
        self.var_search.trace_add("write", lambda *_: self._apply_filter())
        self.ent_search = ttk.Entry(filt, textvariable=self.var_search)
        self.ent_search.pack(side="left", fill="x", expand=True)
        ttk.Button(filt, text="✕", width=3, command=lambda: self.var_search.set("")).pack(side="left", padx=(6, 0))

        # Bottom controls (packed before table so they stay visible in small windows)
        bottom = tk.Frame(self, bg=bg)
        bottom.pack(side="bottom", fill="x", padx=12, pady=(4, 4))
        self.lbl_next = tk.Label(bottom, text="", bg=bg, fg=dim, font=("Segoe UI", 9), anchor="w")
        self.lbl_next.pack(fill="x", pady=(4, 0))
        bar = tk.Frame(bottom, bg=bg)
        bar.pack(fill="x", pady=(4, 4))
        self.lbl_pos = tk.Label(bar, text="0:00", bg=bg, fg=dim, width=6, font=("Segoe UI", 9))
        self.lbl_pos.pack(side="left")
        self.bar = ui.SeekBar(bar, bg=bg, track=ui.RAISED, fill=ui.SUN, interactive=True,
                              on_change=self._seek_frac, height=20)
        self.bar.pack(side="left", fill="x", expand=True, padx=6)
        self.lbl_len = tk.Label(bar, text="0:00", bg=bg, fg=dim, width=6, font=("Segoe UI", 9))
        self.lbl_len.pack(side="left")

        ctl = tk.Frame(bottom, bg=bg)
        ctl.pack(fill="x", pady=(2, 6))
        ttk.Button(ctl, text="⏮", width=3, command=lambda: self.step(-1)).pack(side="left")
        self.btn_play = ttk.Button(ctl, text=t("btn_play_plain"), style="Accent.TButton", command=self.toggle)
        self.btn_play.pack(side="left", padx=6)
        ttk.Button(ctl, text="⏭", width=3, command=lambda: self.step(1)).pack(side="left")
        self.btn_shuffle = ttk.Button(ctl, text="", command=self._toggle_shuffle)
        self.btn_shuffle.pack(side="left", padx=(14, 4))
        self.btn_repeat = ttk.Button(ctl, text="", command=self._cycle_repeat)
        self.btn_repeat.pack(side="left")
        ttk.Label(ctl, text=t("lbl_volume"), style="Dim.TLabel").pack(side="left", padx=(18, 6))
        self.vol_bar = ui.SeekBar(ctl, bg=bg, track=ui.RAISED, fill=ui.SUN, interactive=True,
                                  on_change=self._vol_frac, width=110, height=20)
        self.vol_bar.set(self.app.vol.get() / 100.0)
        self.vol_bar.pack(side="left")
        ttk.Button(ctl, text="ⓘ", width=3, command=self.app.toggle_meta).pack(side="right")

        # Sortable multi-column dark Treeview (default sorted by Artist)
        mid = tk.Frame(self, bg=bg)
        mid.pack(fill="both", expand=True, padx=12)
        cols = ("artist", "title", "station", "sec")
        self.tree = ttk.Treeview(mid, columns=cols, show="headings", style="Modern.Treeview", selectmode="browse")
        self.tree.column("artist", width=190, anchor="w", stretch=True)
        self.tree.column("title", width=230, anchor="w", stretch=True)
        self.tree.column("station", width=130, anchor="w", stretch=False)
        self.tree.column("sec", width=76, anchor="e", stretch=False)
        self._update_headings()
        sb = ttk.Scrollbar(mid, orient="vertical", command=self.tree.yview)
        self.tree.configure(yscrollcommand=sb.set)
        sb.pack(side="right", fill="y")
        self.tree.pack(side="left", fill="both", expand=True)
        self.tree.bind("<Double-Button-1>", self._chosen)
        self.tree.bind("<Return>", self._chosen)
        self.tree.tag_configure("playing", foreground=ui.SUN)

    def _update_headings(self):
        arrow = " ▼" if self.sort_rev else " ▲"
        labels = {
            "artist": "Artist",
            "title": "Title",
            "station": "Station",
            "sec": "Time",
        }
        for col, base in labels.items():
            txt = base + (arrow if self.sort_by == col else "")
            self.tree.heading(col, text=txt, anchor="e" if col == "sec" else "w",
                              command=lambda c=col: self._sort_clicked(c))

    def _sort_clicked(self, col):
        if self.sort_by == col:
            self.sort_rev = not self.sort_rev
        else:
            self.sort_by = col
            self.sort_rev = False
        self.app.cfg["od_sort"] = self.sort_by
        self.app.cfg["od_sort_rev"] = self.sort_rev
        self.radio.save_settings(self.app.cfg)
        self._update_headings()
        self._apply_filter(reset_scroll=True)

    def _apply_banner_theme(self, st_name):
        tint, light = ui.station_colors(icons.icon_path(st_name) if st_name else None)
        bg = self.radio.BG
        self.banner.set_color(tint, bg)
        self.banner.itemconfigure(self._txt_artist, fill=light)
        self.bar.set_fill_color(light)
        self.vol_bar.set_fill_color(light)

    def _draw_cover(self, st_name):
        img = self.app._logo(st_name, 104) if st_name else None
        self._cover_ref = img
        self.banner.itemconfigure(self._cover_id, image=img if img is not None else "")

    def _display_name(self, key):
        return self.radio.t("od_all") if key == ALL_KEY else key

    def open_catalog(self, index, prefer_station=None):
        self.ordered_keys, self.playlists = build_playlists(index)
        target = prefer_station if prefer_station in self.playlists else (
            self.active_key if self.active_key in self.playlists else ALL_KEY
        )
        self.active_key = target
        self._update_all_button()
        self.vol_bar.set(self.app.vol.get() / 100.0)
        self._apply_filter(reset_scroll=True)
        self._refresh(full=True)

    def _update_all_button(self):
        self.btn_all.config(style="Accent.TButton" if self.active_key == ALL_KEY else "TButton")

    def select_station(self, name):
        self.active_key = ALL_KEY if name == ALL_KEY else name
        self._update_all_button()
        self._apply_filter(reset_scroll=True)
        self.app._mark_selected()
        self.app._refresh_meta()

    def _apply_filter(self, reset_scroll=False):
        self.tree["displaycolumns"] = ("artist", "title", "station", "sec") if self.active_key == ALL_KEY else ("artist", "title", "sec")
        raw = self.playlists.get(self.active_key, [])
        filtered = filter_items(raw, self.var_search.get())
        self.visible_items = sort_items(filtered, self.sort_by, self.sort_rev)
        self.queue.set_items(self.visible_items, keep_current=True)
        mins = int(round(sum(float(tr_.get("sec") or 0.0) for _st, tr_ in self.visible_items) / 60.0))
        self.banner.itemconfigure(self._txt_summary, text=self.radio.t("od_summary", n=len(self.visible_items), m=mins))
        self._refresh(full=True, reset_scroll=reset_scroll)

    def _refresh(self, full=False, reset_scroll=False):
        t, fmt = self.radio.t, self.radio.fmt_time
        cur_idx = self.queue.current_base_index
        if full:
            top = self.tree.yview()[0]
            self.tree.delete(*self.tree.get_children())
            for i, (st, tr_) in enumerate(self.visible_items):
                mark = "▶ " if i == cur_idx and self.queue.wanted else ""
                tags = ("playing",) if i == cur_idx else ()
                self.tree.insert("", "end", iid=str(i),
                                 values=(mark + tr_["artist"], tr_["title"], st, fmt(tr_["sec"])),
                                 tags=tags)
            if not self.visible_items:
                self.tree.insert("", "end", iid="empty", values=(t("od_empty"), "", "", ""))
            self.tree.yview_moveto(0.0 if reset_scroll else top)
            if self.visible_items and 0 <= cur_idx < len(self.visible_items):
                self.tree.selection_set(str(cur_idx))
        else:
            for iid in self.tree.get_children():
                if iid == "empty":
                    continue
                i = int(iid)
                if 0 <= i < len(self.visible_items):
                    st, tr_ = self.visible_items[i]
                    mark = "▶ " if i == cur_idx and self.queue.wanted else ""
                    want_artist = mark + tr_["artist"]
                    if self.tree.set(iid, "artist") != want_artist:
                        self.tree.set(iid, "artist", want_artist)
                    self.tree.item(iid, tags=("playing",) if i == cur_idx else ())

        cur = self.queue.current
        if cur is not None:
            st_name, tr_ = cur
            if st_name != self.cover_shown:
                self.cover_shown = st_name
                self._apply_banner_theme(st_name)
                self._draw_cover(st_name)
            state = t("od_error") if self.queue.failed else t("st_loading") \
                if self.queue.wanted and self.queue.proc is None else ""
            self.banner.itemconfigure(self._txt_title, text=tr_["title"])
            sub = "%s • %s" % (tr_["artist"], st_name)
            self.banner.itemconfigure(self._txt_artist, text="%s   (%s)" % (sub, state) if state else sub)
            self.lbl_pos.config(text=fmt(self.queue.position()))
            self.lbl_len.config(text=fmt(self.queue.duration))
            self.bar.set(self.queue.position() / max(1.0, self.queue.duration))
        else:
            self.banner.itemconfigure(self._txt_title, text=self._display_name(self.active_key))
            self.banner.itemconfigure(self._txt_artist, text="")
            self.lbl_pos.config(text="0:00")
            self.lbl_len.config(text="0:00")
            self.bar.set(0.0)
            target_art = self.active_key if self.active_key != ALL_KEY else None
            if target_art != self.cover_shown:
                self.cover_shown = target_art
                self._apply_banner_theme(target_art)
                self._draw_cover(target_art)

        nxt = self.queue.next_item()
        self.lbl_next.config(
            text=("%s %s – %s" % (t("lbl_next"), nxt[1]["artist"], nxt[1]["title"])) if nxt else ""
        )
        self.btn_play.config(text=t("btn_pause" if self.queue.wanted else "btn_play_plain"))
        self.btn_shuffle.config(text=t("od_shuffle_on" if self.queue.shuffle else "od_shuffle_off"))
        self.btn_repeat.config(text=t("od_repeat_" + self.queue.repeat))

    def _sync_last_station(self):
        cur = self.queue.current
        if cur is not None and cur[0] in self.app.stations:
            if self.app.cfg.get("last_station") != cur[0]:
                self.app.cfg["last_station"] = cur[0]
                self.radio.save_settings(self.app.cfg)

    def _chosen(self, _e=None):
        sel = self.tree.selection()
        if not sel or sel[0] == "empty" or not self.visible_items:
            return
        idx = int(sel[0])
        if not 0 <= idx < len(self.visible_items):
            return
        self.queue.open_base_index(idx, play=True)
        self.queue.tick()
        self._sync_last_station()
        self._refresh()

    def toggle(self):
        if self.queue.wanted:
            self.queue.pause()
        else:
            self.queue.play()
            self.queue.tick()
            self._sync_last_station()
        self._refresh()

    def step(self, delta):
        if self.queue.step(delta):
            self.queue.tick()
            self._sync_last_station()
        self._refresh()

    def _seek_frac(self, frac):
        if self.queue.current is None:
            return
        self.queue.seek(self.queue.duration * frac)
        self.queue.tick()
        self._refresh()

    def _toggle_shuffle(self):
        self.queue.set_shuffle(not self.queue.shuffle)
        self.app.cfg["od_shuffle"] = self.queue.shuffle
        self.radio.save_settings(self.app.cfg)
        self._refresh()

    def _cycle_repeat(self):
        rep = self.queue.cycle_repeat()
        self.app.cfg["od_repeat"] = rep
        self.radio.save_settings(self.app.cfg)
        self._refresh()

    def _vol_frac(self, frac):
        self.app.vol.set(frac * 100.0)
        self.app._save_prefs()
        self.queue.restart()

    def _extract(self, tr_, key, dst):
        try:
            if not (os.path.isfile(dst) and os.path.getsize(dst) > 0):
                self.radio.extract_track(self.app.index, self.app.cfg["rpf"], tr_, dst + ".part")
                os.replace(dst + ".part", dst)
            self.ready[key] = dst
        except Exception:  # noqa: BLE001
            self.ready[key] = ""
        finally:
            self.loading.discard(key)

    def _prewarm(self, tr_):
        key = self.radio._tkey(tr_)
        if key in self.ready or key in self.loading:
            return
        self.loading.add(key)
        dst = os.path.join(self.radio.cache_dir(), "r_%s.opus" % key)
        threading.Thread(target=self._extract, args=(tr_, key, dst), daemon=True).start()

    def _spawn(self, tr_, position):
        key = self.radio._tkey(tr_)
        path = self.ready.get(key)
        if path is None:
            self._prewarm(tr_)
            return None
        if not path or not os.path.isfile(path):
            self.ready.pop(key, None)
            return False
        cmd = [self.app.ffplay, "-nodisp", "-autoexit", "-loglevel", "quiet", "-volume", str(int(self.app.vol.get()))]
        if position > 0.5:
            cmd += ["-ss", "%.2f" % position]
        try:
            return subprocess.Popen(cmd + [path], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                    stderr=subprocess.DEVNULL, creationflags=self.radio.NO_WINDOW)
        except OSError:
            return False

    def _tick(self):
        try:
            if self.queue.wanted:
                changed = self.queue.tick()
                if changed:
                    self._sync_last_station()
                if self.winfo_ismapped() or changed:
                    self._refresh()
        finally:
            self.after(200, self._tick)

    def stop(self):
        self.queue.leave()
        self._refresh()
