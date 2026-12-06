"""Modern Vice City UI theme & custom widgets for Windows AWC-Radio:
- Android Vice City Evening palette (Night / Surface / Raised / Sun)
- Windows 11 DWM dark title bar + custom caption color
- Private Poiret One display font loading (from android/assets or PyInstaller bundle)
- Pillow rounded-corner logos & StationColor dominant-color extraction
- Custom Canvas SeekBar (click + drag), PillButton, and GradientHeader
- Borderless dark ttk.Treeview & slim arrowless scrollbars
"""
import ctypes
import math
import os
import sys
import tkinter as tk
from tkinter import ttk

# Vice City Evening palette (matches Android Ui.kt)
NIGHT = "#15122A"
SURFACE = "#211D3C"
RAISED = "#2E2951"
RAISED_HOVER = "#393364"
BORDER = "#352F5C"
TEXT = "#F5F2FF"
MUTED = "#ABA4CC"
SUN = "#FF8A6C"
SUN_HOVER = "#FFA088"
WARN = "#FFC46B"

_FONT_LOADED = False
_DISPLAY_FAMILY = "Segoe UI Light"
_COLOR_CACHE = {}


def _find_font():
    roots = []
    if getattr(sys, "frozen", False):
        if getattr(sys, "_MEIPASS", None):
            roots.append(sys._MEIPASS)
        roots.append(os.path.dirname(sys.executable))
    here = os.path.dirname(os.path.abspath(__file__))
    roots.extend([here, os.path.join(here, "android", "assets")])
    for r in roots:
        cand = os.path.join(r, "PoiretOne-Regular.ttf")
        if os.path.isfile(cand):
            return cand
    return None


def load_display_font():
    """Register PoiretOne-Regular.ttf privately for this process on Windows; returns font family name."""
    global _FONT_LOADED, _DISPLAY_FAMILY
    if _FONT_LOADED:
        return _DISPLAY_FAMILY
    _FONT_LOADED = True
    if os.name == "nt":
        path = _find_font()
        if path:
            try:
                FR_PRIVATE = 0x10
                added = ctypes.windll.gdi32.AddFontResourceExW(path, FR_PRIVATE, 0)
                if added > 0:
                    _DISPLAY_FAMILY = "Poiret One"
            except Exception:  # noqa: BLE001
                pass
    return _DISPLAY_FAMILY


def apply_dwm_dark_titlebar(win, caption_hex=NIGHT):
    """Enable Windows 10/11 dark title bar and custom Night caption color."""
    if os.name != "nt":
        return
    try:
        win.update_idletasks()
        hwnd = ctypes.windll.user32.GetParent(win.winfo_id()) or win.winfo_id()
        dwm = ctypes.windll.dwmapi.DwmSetWindowAttribute
        val = ctypes.c_int(1)
        for attr in (20, 19):  # DWMWA_USE_IMMERSIVE_DARK_MODE (Win11 / Win10 1903)
            dwm(hwnd, attr, ctypes.byref(val), ctypes.sizeof(val))
        # DWMWA_CAPTION_COLOR = 35 (COLORREF is 0x00BBGGRR)
        h = caption_hex.lstrip("#")
        r, g, b = int(h[0:2], 16), int(h[2:4], 16), int(h[4:6], 16)
        cref = ctypes.c_int((b << 16) | (g << 8) | r)
        dwm(hwnd, 35, ctypes.byref(cref), ctypes.sizeof(cref))
    except Exception:  # noqa: BLE001
        pass


def configure_style(root):
    """Configure a modern flat dark ttk theme (no Win2k borders or scrollbar arrows)."""
    s = ttk.Style(root)
    try:
        s.theme_use("clam")
    except tk.TclError:
        pass
    s.configure(".", background=NIGHT, foreground=TEXT, fieldbackground=SURFACE,
                bordercolor=BORDER, darkcolor=SURFACE, lightcolor=SURFACE,
                font=("Segoe UI", 10))
    s.configure("TFrame", background=NIGHT)
    s.configure("Surface.TFrame", background=SURFACE)
    s.configure("TLabel", background=NIGHT, foreground=TEXT)
    s.configure("Dim.TLabel", background=NIGHT, foreground=MUTED)
    s.configure("TCheckbutton", background=SURFACE, foreground=TEXT, indicatorcolor=RAISED,
                indicatorrelief="flat", focuscolor=SURFACE)
    s.map("TCheckbutton", background=[("active", SURFACE)],
          indicatorcolor=[("selected", SUN), ("active", RAISED_HOVER)])
    s.configure("TButton", background=RAISED, foreground=TEXT, borderwidth=0, padding=(12, 6),
                relief="flat", focuscolor=RAISED)
    s.map("TButton", background=[("active", RAISED_HOVER), ("pressed", BORDER), ("disabled", SURFACE)],
          foreground=[("disabled", MUTED)])
    s.configure("Accent.TButton", background=SUN, foreground=NIGHT, borderwidth=0, padding=(14, 6),
                font=("Segoe UI", 10, "bold"), relief="flat", focuscolor=SUN)
    s.map("Accent.TButton", background=[("active", SUN_HOVER), ("pressed", "#E57558")])
    s.configure("TMenubutton", background=RAISED, foreground=TEXT, borderwidth=0, padding=(10, 6),
                arrowcolor=MUTED, relief="flat")
    s.map("TMenubutton", background=[("active", RAISED_HOVER)])
    s.configure("TEntry", fieldbackground=SURFACE, foreground=TEXT, insertcolor=TEXT,
                bordercolor=BORDER, lightcolor=BORDER, darkcolor=BORDER, padding=(8, 6))
    s.map("TEntry", bordercolor=[("focus", SUN)], lightcolor=[("focus", SUN)], darkcolor=[("focus", SUN)])
    s.configure("TCombobox", fieldbackground=SURFACE, background=RAISED, foreground=TEXT,
                arrowcolor=TEXT, selectbackground=RAISED, selectforeground=TEXT,
                bordercolor=BORDER, lightcolor=BORDER, darkcolor=BORDER, padding=(8, 5))
    s.map("TCombobox", fieldbackground=[("readonly", SURFACE), ("disabled", NIGHT)],
          background=[("active", RAISED_HOVER)],
          foreground=[("readonly", TEXT), ("disabled", MUTED)])
    root.option_add("*TCombobox*Listbox.background", SURFACE)
    root.option_add("*TCombobox*Listbox.foreground", TEXT)
    root.option_add("*TCombobox*Listbox.selectBackground", RAISED_HOVER)
    root.option_add("*TCombobox*Listbox.selectForeground", TEXT)
    root.option_add("*TCombobox*Listbox.font", ("Segoe UI", 10))
    root.option_add("*TCombobox*Listbox.borderWidth", 0)

    # Borderless dark Treeview for On-Demand Music & Podcasts
    s.configure("Modern.Treeview", background=SURFACE, fieldbackground=SURFACE, foreground=TEXT,
                borderwidth=0, relief="flat", rowheight=30, font=("Segoe UI", 10))
    s.map("Modern.Treeview", background=[("selected", RAISED_HOVER)], foreground=[("selected", TEXT)])
    s.configure("Modern.Treeview.Heading", background=NIGHT, foreground=MUTED, borderwidth=0,
                relief="flat", padding=(10, 7), font=("Segoe UI", 9, "bold"))
    s.map("Modern.Treeview.Heading", background=[("active", RAISED)], foreground=[("active", TEXT)])
    s.layout("Modern.Treeview", [("Treeview.treearea", {"sticky": "nswe"})])

    # Slim arrowless vertical scrollbar
    s.layout("Vertical.TScrollbar", [
        ("Vertical.Scrollbar.trough", {"sticky": "ns", "children": [
            ("Vertical.Scrollbar.thumb", {"expand": "1", "sticky": "nswe"}),
        ]}),
    ])
    s.configure("Vertical.TScrollbar", background=RAISED, troughcolor=NIGHT, bordercolor=NIGHT,
                lightcolor=RAISED, darkcolor=RAISED, relief="flat", width=8)
    s.map("Vertical.TScrollbar", background=[("active", RAISED_HOVER), ("pressed", SUN)])

    s.configure("TProgressbar", background=SUN, troughcolor=RAISED, bordercolor=NIGHT,
                lightcolor=SUN, darkcolor=SUN, thickness=5)
    return s


# ---------------------------------------------------------------------------- StationColor (port of StationColor.kt)
def _to_hsl(r, g, b):
    rf, gf, bf = r / 255.0, g / 255.0, b / 255.0
    mx, mn = max(rf, gf, bf), min(rf, gf, bf)
    d = mx - mn
    l = (mx + mn) / 2.0
    if d == 0.0:
        return 0.0, 0.0, l
    s = d / (2.0 - mx - mn) if l > 0.5 else d / (mx + mn)
    if mx == rf:
        h = ((gf - bf) / d + (6.0 if gf < bf else 0.0)) * 60.0
    elif mx == gf:
        h = ((bf - rf) / d + 2.0) * 60.0
    else:
        h = ((rf - gf) / d + 4.0) * 60.0
    return h % 360.0, s, l


def _hsl_to_rgb(h, s, l):
    c = (1.0 - abs(2.0 * l - 1.0)) * s
    x = c * (1.0 - abs((h / 60.0) % 2.0 - 1.0))
    m = l - c / 2.0
    if h < 60:
        r, g, b = c, x, 0.0
    elif h < 120:
        r, g, b = x, c, 0.0
    elif h < 180:
        r, g, b = 0.0, c, x
    elif h < 240:
        r, g, b = 0.0, x, c
    elif h < 300:
        r, g, b = x, 0.0, c
    else:
        r, g, b = c, 0.0, x
    return int(round((r + m) * 255)), int(round((g + m) * 255)), int(round((b + m) * 255))


def _luminance(r, g, b):
    def lin(v):
        s = v / 255.0
        return s / 12.92 if s <= 0.04045 else ((s + 0.055) / 1.055) ** 2.4
    return 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b)


def _contrast(rgb1, rgb2):
    l1, l2 = _luminance(*rgb1), _luminance(*rgb2)
    return (max(l1, l2) + 0.05) / (min(l1, l2) + 0.05)


def _readable_under_white(h, s):
    l = 0.30
    while l > 0.08:
        rgb = _hsl_to_rgb(h, s, l)
        if _contrast((255, 255, 255), rgb) >= 8.0:
            return rgb
        l -= 0.01
    return _hsl_to_rgb(h, s, 0.08)


def _rgb_hex(rgb):
    return "#%02x%02x%02x" % rgb


def station_colors(icon_path):
    """Extract (tint_hex, light_hex) from a station logo PNG (matches Android StationColor.kt)."""
    if not icon_path or not os.path.isfile(icon_path):
        return "#262048", SUN
    cached = _COLOR_CACHE.get(icon_path)
    if cached is not None:
        return cached
    try:
        from PIL import Image  # noqa: PLC0415
        im = Image.open(icon_path).convert("RGBA").resize((32, 32), Image.LANCZOS)
        buckets = 24
        w_sum = [0.0] * buckets
        r_sum = [0.0] * buckets
        g_sum = [0.0] * buckets
        b_sum = [0.0] * buckets
        seen = 0
        for r, g, b, a in im.getdata():
            if a < 200:
                continue
            seen += 1
            h, s, l = _to_hsl(r, g, b)
            chroma = s * (1.0 - abs(2.0 * l - 1.0))
            if chroma < 0.22:
                continue
            k = int(h / 360.0 * buckets) % buckets
            w = chroma * chroma * (0.55 if 22.0 <= h < 70.0 else 1.0)
            w_sum[k] += w
            r_sum[k] += w * r
            g_sum[k] += w * g
            b_sum[k] += w * b
        best, best_s, total = -1, 0.0, sum(w_sum)
        for k in range(buckets):
            sm = w_sum[k] + 0.6 * (w_sum[(k + 1) % buckets] + w_sum[(k - 1) % buckets])
            if w_sum[k] > 0 and sm > best_s:
                best, best_s = k, sm
        if best < 0 or total < 0.012 * max(1, seen):
            res = ("#262048", SUN)
        else:
            mr = r_sum[best] / w_sum[best]
            mg = g_sum[best] / w_sum[best]
            mb = b_sum[best] / w_sum[best]
            h, s, _l = _to_hsl(mr, mg, mb)
            tint = _rgb_hex(_readable_under_white(h, min(0.62, s)))
            light = _rgb_hex(_hsl_to_rgb(h, s if s < 0.3 else max(0.75, s), 0.72))
            res = (tint, light)
    except Exception:  # noqa: BLE001
        res = ("#262048", SUN)
    _COLOR_CACHE[icon_path] = res
    return res


def rounded_logo_photo(icon_path, size, radius=None):
    """Return a tk.PhotoImage with smooth Pillow antialiasing and rounded corners, or None."""
    if not icon_path or not os.path.isfile(icon_path):
        return None
    if radius is None:
        radius = max(6, int(round(size * 0.18)))
    try:
        import base64  # noqa: PLC0415
        import io  # noqa: PLC0415
        from PIL import Image, ImageDraw  # noqa: PLC0415
        im = Image.open(icon_path).convert("RGBA").resize((size, size), Image.LANCZOS)
        # 2x supersampled rounded mask for crisp anti-aliased corners
        mask = Image.new("L", (size * 2, size * 2), 0)
        ImageDraw.Draw(mask).rounded_rectangle((0, 0, size * 2 - 1, size * 2 - 1), radius=radius * 2, fill=255)
        mask = mask.resize((size, size), Image.LANCZOS)
        out = Image.new("RGBA", (size, size), (0, 0, 0, 0))
        out.paste(im, (0, 0), mask)
        buf = io.BytesIO()
        out.save(buf, format="PNG")
        return tk.PhotoImage(data=base64.b64encode(buf.getvalue()).decode("ascii"))
    except Exception:  # noqa: BLE001
        return None


def blend_hex(c1, c2, t):
    """Linearly interpolate two #rrggbb colors (t in 0..1)."""
    h1, h2 = c1.lstrip("#"), c2.lstrip("#")
    r = int(int(h1[0:2], 16) + (int(h2[0:2], 16) - int(h1[0:2], 16)) * t)
    g = int(int(h1[2:4], 16) + (int(h2[2:4], 16) - int(h1[2:4], 16)) * t)
    b = int(int(h1[4:6], 16) + (int(h2[4:6], 16) - int(h1[4:6], 16)) * t)
    return "#%02x%02x%02x" % (max(0, min(255, r)), max(0, min(255, g)), max(0, min(255, b)))


# ---------------------------------------------------------------------------- Custom Canvas Widgets
class GradientBanner(tk.Canvas):
    """Smooth vertical station-tint -> NIGHT gradient strip behind Now Playing headers."""

    def __init__(self, master, top_color="#262048", bottom_color=NIGHT, height=180, **kw):
        super().__init__(master, height=height, bg=NIGHT, highlightthickness=0, bd=0, **kw)
        self._top = top_color
        self._bot = bottom_color
        self.bind("<Configure>", lambda _e: self._redraw())

    def set_color(self, top_color, bottom_color=NIGHT):
        if top_color == self._top and bottom_color == self._bot:
            return
        self._top, self._bot = top_color, bottom_color
        self._redraw()

    def _redraw(self):
        self.delete("grad")
        w, h = max(1, self.winfo_width()), max(1, self.winfo_height())
        steps = min(48, max(8, h // 4))
        for i in range(steps):
            y0 = int(i * h / steps)
            y1 = int((i + 1) * h / steps) + 1
            frac = i / float(max(1, steps - 1))
            col = blend_hex(self._top, self._bot, frac)
            self.create_rectangle(0, y0, w, y1, fill=col, outline="", tags="grad")
        self.tag_lower("grad")


class SeekBar(tk.Canvas):
    """Modern rounded horizontal seekbar / slider with hover thumb and click+drag support."""

    def __init__(self, master, bg=NIGHT, track=RAISED, fill=SUN, interactive=True,
                 on_change=None, height=22, **kw):
        super().__init__(master, height=height, bg=bg, highlightthickness=0, bd=0,
                         cursor="hand2" if interactive else "", **kw)
        self._bg = bg
        self._track = track
        self._fill = fill
        self._interactive = interactive
        self._on_change = on_change
        self._value = 0.0
        self._hover = False
        self._dragging = False
        self.bind("<Configure>", lambda _e: self._redraw())
        if interactive:
            self.bind("<Enter>", self._enter)
            self.bind("<Leave>", self._leave)
            self.bind("<Button-1>", self._press)
            self.bind("<B1-Motion>", self._drag)
            self.bind("<ButtonRelease-1>", self._release)

    def set_fill_color(self, color):
        if color != self._fill:
            self._fill = color
            self._redraw()

    def set_bg(self, bg):
        if bg != self._bg:
            self._bg = bg
            self.configure(bg=bg)

    def get(self):
        return self._value

    def set(self, frac):
        if self._dragging:
            return
        f = max(0.0, min(1.0, float(frac)))
        if abs(f - self._value) > 0.0005:
            self._value = f
            self._redraw()

    def _frac_of(self, x):
        pad = 7
        span = max(1, self.winfo_width() - pad * 2)
        return max(0.0, min(1.0, (x - pad) / float(span)))

    def _enter(self, _e):
        self._hover = True
        self._redraw()

    def _leave(self, _e):
        self._hover = False
        self._redraw()

    def _press(self, e):
        self._dragging = True
        self._value = self._frac_of(e.x)
        self._redraw()

    def _drag(self, e):
        if self._dragging:
            self._value = self._frac_of(e.x)
            self._redraw()

    def _release(self, e):
        if self._dragging:
            self._dragging = False
            self._value = self._frac_of(e.x)
            self._redraw()
            if self._on_change:
                self._on_change(self._value)

    def _redraw(self):
        self.delete("all")
        w, h = max(16, self.winfo_width()), max(12, self.winfo_height())
        cy = h / 2.0
        pad = 7
        th = 5 if (self._hover or self._dragging) else 4
        r = th / 2.0
        # Rounded track
        self.create_line(pad, cy, w - pad, cy, fill=self._track, width=th, capstyle="round")
        fx = pad + (w - pad * 2) * self._value
        if self._value > 0.002:
            self.create_line(pad, cy, fx, cy, fill=self._fill, width=th, capstyle="round")
        if self._interactive and (self._hover or self._dragging):
            tr = 6 if self._dragging else 5
            self.create_oval(fx - tr, cy - tr, fx + tr, cy + tr, fill=TEXT, outline=self._fill, width=1.5)
