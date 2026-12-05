"""The archive window of AWC Tool: list what lies in an RPF9 archive in the clear (by nested archive and type) and save
files from it. Nothing is decrypted, so the files have no names, only their position. See awc_rpf.
"""
import os
import queue
import shutil
import threading
import tkinter as tk
from collections import Counter
from tkinter import filedialog, messagebox, ttk

import awc_rpf as rpf
import awc_theme as theme
from awc_i18n import tr

PAGE = 1000                  # rows below one row; more are split into ranges, filled when opened
ASK_FROM = 1000              # ask before saving more files than this


def fmt_size(n):
    n = float(n)
    for unit in ("B", "KB", "MB", "GB", "TB"):
        if n < 1024 or unit == "TB":
            return "%.0f %s" % (n, unit) if unit == "B" else "%.1f %s" % (n, unit)
        n /= 1024.0


def default_archive(app):
    """The first scanned archive, else ""."""
    return next((c["path"] for c in app.loaded if c["path"].lower().endswith(".rpf")), "")


def free_space(folder):
    """Free bytes where `folder` is or will be made."""
    folder = os.path.abspath(folder)
    while not os.path.isdir(folder) and os.path.dirname(folder) != folder:
        folder = os.path.dirname(folder)
    return shutil.disk_usage(folder).free


class ArchiveWindow(tk.Toplevel):
    def __init__(self, app):
        super().__init__(app)
        self.app = app
        self.title(tr("rpf_title"))
        self.geometry("900x620")
        self.minsize(720, 460)
        self.q = queue.Queue()
        self.cancel = threading.Event()
        self.busy = False
        self.index = None
        self.rows = {}                      # tree row -> [entries under it]
        self.closed_rows = set()            # rows whose children are not filled in yet
        self.types = [""]                   # the choices of the type filter, "" = all
        self.archive = tk.StringVar(value=default_archive(app))
        self.use_cache = tk.BooleanVar(value=True)
        self._build()
        theme.style_window(self)
        self.protocol("WM_DELETE_WINDOW", self.close)
        self._timer = self.after(150, self._poll)
        if self.archive.get() and os.path.isfile(rpf.cache_file(self.archive.get())):
            self.after(200, self.read)      # already read once: show it right away
        else:
            self.status.config(text=tr("rpf_pick"))

    # ----------------------------------------------------------------- screen
    def _build(self):
        pad = {"padx": 8, "pady": 4}
        top = ttk.Frame(self)
        top.pack(fill="x", **pad)
        ttk.Label(top, text="RPF:").pack(side="left")
        ttk.Entry(top, textvariable=self.archive).pack(side="left", fill="x", expand=True, padx=6)
        self.btn_pick = ttk.Button(top, text="…", width=3, command=self.pick)
        self.btn_pick.pack(side="left")
        self.btn_read = ttk.Button(top, text=tr("rpf_read"), command=self.read)
        self.btn_read.pack(side="left", padx=6)
        ttk.Checkbutton(top, text=tr("chk_cache"), variable=self.use_cache).pack(side="left")
        intro = ttk.Label(self, text=tr("rpf_intro"), foreground="gray35", wraplength=860, justify="left")
        intro.pack(fill="x", padx=10)
        intro.bind("<Configure>", lambda e: intro.config(wraplength=max(200, e.width - 8)))
        flt = ttk.Frame(self)
        flt.pack(fill="x", **pad)
        ttk.Label(flt, text=tr("rpf_type")).pack(side="left")
        self.type_box = ttk.Combobox(flt, state="readonly", width=24, values=[tr("rpf_all_types")])
        self.type_box.current(0)
        self.type_box.pack(side="left", padx=6)
        self.type_box.bind("<<ComboboxSelected>>", lambda _e: self.fill())
        self.lbl_count = ttk.Label(flt, text="")
        self.lbl_count.pack(side="right")

        self.status = ttk.Label(self, text="", anchor="w", wraplength=860, justify="left")
        self.status.pack(side="bottom", fill="x", padx=10, pady=(2, 8))
        self.bar = ttk.Progressbar(self, maximum=1.0)
        self.bar.pack(side="bottom", fill="x", padx=8)
        act = ttk.Frame(self)
        act.pack(side="bottom", fill="x", **pad)
        self.btn_sel = ttk.Button(act, text=tr("btn_extract_sel"), command=lambda: self.extract(False))
        self.btn_sel.pack(side="left")
        self.btn_all = ttk.Button(act, text=tr("rpf_extract_all"), command=lambda: self.extract(True))
        self.btn_all.pack(side="left", padx=6)
        self.btn_cancel = ttk.Button(act, text=tr("btn_cancel"), command=self.cancel.set)
        self.btn_cancel.pack(side="left")
        ttk.Button(act, text=tr("btn_open_out"), command=self.app.open_out).pack(side="right")
        out = ttk.Frame(self)
        out.pack(side="bottom", fill="x", **pad)
        ttk.Label(out, text=tr("lbl_outdir")).pack(side="left")
        ttk.Entry(out, textvariable=self.app.outdir).pack(side="left", fill="x", expand=True, padx=6)
        ttk.Button(out, text="…", width=3, command=self.app.pick_out).pack(side="left")

        mid = ttk.Frame(self)
        mid.pack(fill="both", expand=True, **pad)
        self.tree = ttk.Treeview(mid, columns=("size", "stored", "parts"), selectmode="extended")
        self.tree.heading("#0", text=tr("rpf_h_name"))
        for c, key, w in (("size", "h_size", 100), ("stored", "rpf_h_stored", 130), ("parts", "rpf_h_parts", 90)):
            self.tree.heading(c, text=tr(key))
            self.tree.column(c, width=w, anchor="e", stretch=False)
        self.tree.column("#0", width=420)
        sb = ttk.Scrollbar(mid, orient="vertical", command=self.tree.yview)
        self.tree.configure(yscrollcommand=sb.set)
        self.tree.pack(side="left", fill="both", expand=True)
        sb.pack(side="left", fill="y")
        self.tree.bind("<<TreeviewOpen>>", lambda _e: self.open_row(self.tree.focus()))

        self._set_busy(False)

    def _set_busy(self, busy):
        self.busy = busy
        ready = "disabled" if busy or not self.index else "normal"
        for w in (self.btn_sel, self.btn_all):
            w.config(state=ready)
        for w in (self.btn_pick, self.btn_read):
            w.config(state="disabled" if busy else "normal")
        self.btn_cancel.config(state="normal" if busy else "disabled")

    # ----------------------------------------------------------------- the list
    def wanted_type(self):
        i = self.type_box.current()
        return self.types[i] if 0 <= i < len(self.types) else ""

    def shown(self):
        """The files that pass the type filter. Nested archives are rows of their own, not files."""
        if not self.index:
            return []
        kind = self.wanted_type()
        ft = self._file_types
        return [e for e in self.index.entries if e.kind != "rpf" and (not kind or ft.get(e.offset, rpf.file_type(e)) == kind)]

    def _row(self, parent, text, entries, values=None, opened=False):
        if values is None:
            values = (fmt_size(sum(e.size for e in entries)), fmt_size(sum(e.stored for e in entries)), "")
        row = self.tree.insert(parent, "end", text=text, values=values, open=opened)
        self.rows[row] = entries
        return row

    def fill(self):
        self.tree.delete(*self.tree.get_children())
        self.rows.clear()
        self.closed_rows.clear()
        shown = self.shown()
        archives = {}
        for e in shown:
            archives.setdefault(e.archive, []).append(e)
        for number in sorted(archives):
            members = archives[number]
            a = self.index.archives[number]
            text = tr("rpf_main", n=len(members)) if not number else tr("rpf_nested", p="%012x" % a.offset,
                                                                        n=len(members))
            top = self._row("", text, members, opened=len(archives) == 1)
            kinds = {}
            ft = self._file_types
            for e in members:
                kinds.setdefault(ft.get(e.offset, rpf.file_type(e)), []).append(e)
            for kind in sorted(kinds):
                row = self._row(top, tr("rpf_of_type", t=kind, n=len(kinds[kind])), kinds[kind])
                self._later(row)
        self.lbl_count.config(text=tr("rpf_count", n=len(shown), s=fmt_size(sum(e.size for e in shown))))

    def _later(self, row):
        """Fill the row only when it is opened: the largest archives have far too many files to list at once."""
        self.tree.insert(row, "end", text="…")
        self.closed_rows.add(row)

    def open_row(self, row):
        if row not in self.closed_rows:
            return
        self.closed_rows.remove(row)
        self.tree.delete(*self.tree.get_children(row))
        entries = self.rows[row]
        if len(entries) > PAGE:
            step = PAGE
            while len(entries) > step * PAGE:
                step *= PAGE
            for i in range(0, len(entries), step):
                part = entries[i:i + step]
                self._later(self._row(row, "%d – %d" % (i + 1, i + len(part)), part))
        else:
            ft = self._file_types
            for e in entries:
                self._row(row, "%012x.%s" % (e.offset, ft.get(e.offset, rpf.file_type(e))), [e],
                          (fmt_size(e.size), fmt_size(e.stored), e.parts))

    # ----------------------------------------------------------------- reading
    def pick(self):
        p = filedialog.askopenfilename(parent=self, title="RPF", filetypes=[("RPF", "*.rpf"), (tr("ft_all"), "*.*")])
        if p:
            self.archive.set(os.path.normpath(p))
            self.read()

    def _work(self, job):
        self.cancel.clear()
        self._set_busy(True)

        def run():
            try:
                job()
            except InterruptedError:
                self.q.put(("done", tr("st_cancelled")))
            except Exception as e:  # noqa: BLE001
                self.q.put(("error", str(e)))
        threading.Thread(target=run, daemon=True).start()

    def read(self):
        path = self.archive.get().strip()
        if self.busy:
            return
        if not os.path.isfile(path):
            self.status.config(text=tr("rpf_pick"))
            return
        self.index = None
        self.fill()
        self.status.config(text=tr("rpf_reading"))
        use_cache = self.use_cache.get()

        def job():
            index, cached = rpf.cached_scan(path, progress=lambda f: self.q.put(("progress", f)),
                                            cancel=self.cancel.is_set, use_cache=use_cache)
            self.q.put(("loaded", index, cached))
        self._work(job)

    def _loaded(self, index, cached):
        self.index = index
        self._file_types = {e.offset: rpf.file_type(e) for e in index.entries if e.kind != "rpf"}
        counts = Counter(self._file_types.values())
        self.types = [""] + [t for t, _n in counts.most_common()]
        self.type_box.config(values=[tr("rpf_all_types")] + ["%s  (%d)" % (t, counts[t]) for t in self.types[1:]])
        self.type_box.current(0)
        self.fill()
        self.status.config(text=tr("rpf_ready_cached" if cached else "rpf_ready", d=index.archives[0].declared,
                                   a=len(index.archives) - 1))

    # ----------------------------------------------------------------- saving
    def chosen(self):
        """The files under the selected rows, each once."""
        found = {}
        for row in self.tree.selection():
            for e in self.rows.get(row, []):
                found[e.offset] = e
        return [found[k] for k in sorted(found)]

    def extract(self, everything):
        if self.busy or not self.index:
            return
        entries = self.shown() if everything else self.chosen()
        if not entries:
            self.status.config(text=tr("rpf_select"))
            return
        index = self.index
        stem = os.path.splitext(os.path.basename(index.path))[0]
        out = os.path.join(self.app.outdir.get().strip(), "RPF", stem)
        total = sum(e.size for e in entries)
        try:
            free = free_space(out)
        except OSError as e:
            messagebox.showerror(tr("err_title"), str(e), parent=self)
            return
        if total >= free:
            messagebox.showerror(tr("err_title"), tr("rpf_no_space", s=fmt_size(total), f=fmt_size(free), p=out),
                                 parent=self)
            return
        if len(entries) > ASK_FROM and not messagebox.askyesno(
                tr("rpf_title"), tr("rpf_ask", n=len(entries), s=fmt_size(total), p=out), parent=self):
            return

        def job():
            from concurrent.futures import ThreadPoolExecutor
            kept, failed, done = 0, [], 0
            lock = threading.Lock()
            made_dirs = set()
            tls = threading.local()
            handles = []

            def get_fh():
                fh = getattr(tls, "fh", None)
                if fh is None:
                    fh = open(index.path, "rb")
                    tls.fh = fh
                    with lock:
                        handles.append(fh)
                return fh

            def one(e):
                nonlocal kept, done
                if self.cancel.is_set():
                    raise InterruptedError()
                target = os.path.join(out, *rpf.member_name(index, e).split("/"))
                parent = os.path.dirname(os.path.abspath(target))
                if parent not in made_dirs:
                    os.makedirs(parent, exist_ok=True)
                    with lock:
                        made_dirs.add(parent)
                if os.path.isfile(target) and os.path.getsize(target) == e.size:
                    with lock:
                        kept += 1
                else:
                    try:
                        rpf.extract(index.path, e, target, cancel=self.cancel.is_set, fh=get_fh(), make_dir=False)
                    except rpf.RpfError as error:          # one broken file does not stop the others
                        with lock:
                            failed.append(str(error))
                with lock:
                    done += 1
                    n = done
                if n % 20 == 0 or n == len(entries):
                    self.q.put(("count", n, len(entries)))

            workers = min(8, max(2, os.cpu_count() or 4))
            try:
                with ThreadPoolExecutor(max_workers=workers) as pool:
                    futs = [pool.submit(one, e) for e in entries]
                    for fut in futs:
                        fut.result()
            finally:
                for fh in handles:
                    try:
                        fh.close()
                    except OSError:
                        pass
            text = tr("rpf_saved", n=len(entries) - kept - len(failed), k=kept, p=out)
            if failed:
                text += " " + tr("rpf_failed", n=len(failed), e=failed[0])
            self.q.put(("done", text))
        self.status.config(text=tr("rpf_saving", i=0, n=len(entries)))
        self._work(job)

    # ----------------------------------------------------------------- messages of the workers
    def _poll(self):
        last_progress = None
        last_count = None
        try:
            while True:
                m = self.q.get_nowait()
                if m[0] == "progress":
                    last_progress = m[1]
                elif m[0] == "count":
                    last_count = (m[1], m[2])
                elif m[0] == "loaded":
                    last_progress = None
                    self.bar["value"] = 0
                    self.index = m[1]
                    self._set_busy(False)
                    self._loaded(m[1], m[2])
                elif m[0] in ("done", "error"):
                    last_progress = last_count = None
                    self.bar["value"] = 0
                    self._set_busy(False)
                    self.status.config(text=m[1])
                    if m[0] == "error":
                        messagebox.showerror(tr("err_title"), m[1], parent=self)
        except queue.Empty:
            pass
        self._timer = self.after(150, self._poll)

    def close(self):
        self.cancel.set()
        self.after_cancel(self._timer)
        self.destroy()


def open_window(app):
    """One archive window at a time."""
    win = getattr(app, "rpf_window", None)
    if win is not None and win.winfo_exists():
        win.lift()
        win.focus_set()
        return win
    app.rpf_window = ArchiveWindow(app)
    return app.rpf_window
