"""Light / Dark theme support for AWC Tool (Tkinter / ttk).

Supports 'system' (reads Windows AppsUseLightTheme), 'light', and 'dark'.
Uses the built-in 'clam' ttk theme in dark mode so all controls (Treeview,
Buttons, Comboboxes, Scrollbars, Scales, LabelFrames) honor dark colors on
Windows, and sets the Windows DWM dark title bar attribute when available.
"""
import ctypes
import sys
import tkinter as tk
from tkinter import ttk

THEMES = ("system", "light", "dark")

DARK = {
    "bg": "#1e1e1e",
    "surface": "#252526",
    "control": "#2d2d30",
    "hover": "#3e3e42",
    "pressed": "#333337",
    "border": "#3f3f46",
    "fg": "#e8e8e8",
    "muted": "#9d9d9d",
    "disabled": "#6b6b6b",
    "accent": "#0078d4",
    "accent_fg": "#ffffff",
}

LIGHT = {
    "bg": "#f0f0f0",
    "surface": "#ffffff",
    "fg": "#000000",
    "muted": "gray40",
    "accent": "#0078d4",
    "accent_fg": "#ffffff",
}

_MUTED_MARKERS = {"gray35", "gray40", "gray45", "gray50", "#9d9d9d", "#666666"}
_current_mode = "system"
_current_dark = False
_light_theme = None


def system_is_dark():
    """Return True if Windows dark app mode is enabled; False otherwise."""
    if sys.platform != "win32":
        return False
    try:
        import winreg
        with winreg.OpenKey(
            winreg.HKEY_CURRENT_USER,
            r"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
        ) as key:
            val, _ = winreg.QueryValueEx(key, "AppsUseLightTheme")
            return int(val) == 0
    except OSError:
        return False


def resolve(mode):
    if mode == "dark":
        return True
    if mode == "light":
        return False
    return system_is_dark()


def is_dark():
    return _current_dark


def current_mode():
    return _current_mode


def _set_win_titlebar(win, dark):
    if sys.platform != "win32":
        return
    try:
        win.update_idletasks()
        hwnd = ctypes.windll.user32.GetParent(win.winfo_id())
        if not hwnd:
            hwnd = win.winfo_id()
        val = ctypes.c_int(1 if dark else 0)
        dwm = ctypes.windll.dwmapi.DwmSetWindowAttribute
        # 20 = DWMWA_USE_IMMERSIVE_DARK_MODE (Win10 20H1+ / Win11), 19 = older Win10
        if dwm(hwnd, 20, ctypes.byref(val), ctypes.sizeof(val)) != 0:
            dwm(hwnd, 19, ctypes.byref(val), ctypes.sizeof(val))
    except Exception:  # noqa: BLE001
        pass


def _style_tk_widgets(widget, dark):
    p = DARK if dark else LIGHT
    try:
        if isinstance(widget, (tk.Tk, tk.Toplevel)):
            widget.configure(bg=p["bg"])
        elif isinstance(widget, tk.Menu):
            if dark:
                widget.configure(
                    bg=DARK["control"], fg=DARK["fg"],
                    activebackground=DARK["accent"], activeforeground=DARK["accent_fg"],
                    disabledforeground=DARK["disabled"],
                )
            else:
                widget.configure(
                    bg="SystemMenu", fg="SystemMenuText",
                    activebackground="SystemHighlight", activeforeground="SystemHighlightText",
                    disabledforeground="SystemDisabledText",
                )
        elif isinstance(widget, (tk.Listbox, tk.Text)):
            widget.configure(
                bg=p["surface"], fg=p["fg"],
                selectbackground=p["accent"], selectforeground=p["accent_fg"],
                highlightbackground=DARK["border"] if dark else "#d0d0d0",
            )
            if isinstance(widget, tk.Text):
                widget.configure(insertbackground=p["fg"])
        elif isinstance(widget, tk.Canvas):
            widget.configure(bg=p["bg"], highlightbackground=p["bg"])
        elif isinstance(widget, ttk.Label):
            fg = str(widget.cget("foreground") or "")
            if fg in _MUTED_MARKERS:
                widget.configure(foreground=p["muted"])
    except tk.TclError:
        pass
    for child in widget.winfo_children():
        _style_tk_widgets(child, dark)


def style_menu(menu):
    """Apply current theme colors to a tk.Menu popup."""
    _style_tk_widgets(menu, _current_dark)


def style_window(win, dark=None):
    """Apply current theme colors and Windows dark title bar to a Tk/Toplevel window."""
    if dark is None:
        dark = _current_dark
    _style_tk_widgets(win, dark)
    _set_win_titlebar(win, dark)


def apply(root, mode="system"):
    """Apply 'system', 'light', or 'dark' theme to `root` and all open child windows."""
    global _current_mode, _current_dark, _light_theme
    if mode not in THEMES:
        mode = "system"
    _current_mode = mode
    dark = resolve(mode)
    _current_dark = dark

    style = ttk.Style(root)
    if _light_theme is None:
        _light_theme = style.theme_use()

    if dark:
        if "clam" in style.theme_names():
            style.theme_use("clam")
        d = DARK
        style.configure(
            ".",
            background=d["bg"],
            foreground=d["fg"],
            fieldbackground=d["surface"],
            troughcolor=d["control"],
            bordercolor=d["border"],
            darkcolor=d["border"],
            lightcolor=d["control"],
            focuscolor=d["accent"],
            selectbackground=d["accent"],
            selectforeground=d["accent_fg"],
        )
        style.configure("TFrame", background=d["bg"])
        style.configure("TLabel", background=d["bg"], foreground=d["fg"])
        style.configure("TLabelframe", background=d["bg"], bordercolor=d["border"])
        style.configure("TLabelframe.Label", background=d["bg"], foreground=d["fg"])
        style.configure("TSeparator", background=d["border"])
        style.configure(
            "TButton",
            background=d["control"],
            foreground=d["fg"],
            bordercolor=d["border"],
            padding=(8, 3),
        )
        style.map(
            "TButton",
            background=[("disabled", d["bg"]), ("pressed", d["pressed"]), ("active", d["hover"])],
            foreground=[("disabled", d["disabled"])],
            bordercolor=[("focus", d["accent"])],
        )
        style.configure(
            "TCheckbutton",
            background=d["bg"],
            foreground=d["fg"],
            indicatorbackground=d["surface"],
            indicatorforeground=d["fg"],
        )
        style.map(
            "TCheckbutton",
            background=[("active", d["bg"])],
            foreground=[("disabled", d["disabled"])],
            indicatorbackground=[("selected", d["accent"]), ("active", d["hover"])],
            indicatorforeground=[("selected", d["accent_fg"])],
        )
        style.configure(
            "TRadiobutton",
            background=d["bg"],
            foreground=d["fg"],
            indicatorbackground=d["surface"],
            indicatorforeground=d["fg"],
        )
        style.map(
            "TRadiobutton",
            background=[("active", d["bg"])],
            indicatorbackground=[("selected", d["accent"]), ("active", d["hover"])],
        )
        style.configure(
            "TEntry",
            fieldbackground=d["surface"],
            foreground=d["fg"],
            insertcolor=d["fg"],
            bordercolor=d["border"],
        )
        style.map(
            "TEntry",
            fieldbackground=[("disabled", d["bg"]), ("readonly", d["control"])],
            foreground=[("disabled", d["disabled"])],
            bordercolor=[("focus", d["accent"])],
        )
        style.configure(
            "TSpinbox",
            fieldbackground=d["surface"],
            background=d["control"],
            foreground=d["fg"],
            arrowcolor=d["fg"],
            insertcolor=d["fg"],
            bordercolor=d["border"],
        )
        style.map(
            "TSpinbox",
            fieldbackground=[("disabled", d["bg"])],
            background=[("active", d["hover"]), ("pressed", d["pressed"])],
            foreground=[("disabled", d["disabled"])],
            bordercolor=[("focus", d["accent"])],
        )
        style.configure(
            "TCombobox",
            fieldbackground=d["surface"],
            background=d["control"],
            foreground=d["fg"],
            arrowcolor=d["fg"],
            bordercolor=d["border"],
            selectbackground=d["accent"],
            selectforeground=d["accent_fg"],
        )
        style.map(
            "TCombobox",
            fieldbackground=[("readonly", d["surface"]), ("disabled", d["bg"])],
            background=[("active", d["hover"]), ("pressed", d["pressed"])],
            foreground=[("readonly", d["fg"]), ("disabled", d["disabled"])],
            selectbackground=[("readonly", d["surface"])],
            selectforeground=[("readonly", d["fg"])],
            bordercolor=[("focus", d["accent"])],
        )
        style.configure(
            "Treeview",
            background=d["surface"],
            fieldbackground=d["surface"],
            foreground=d["fg"],
            bordercolor=d["border"],
            rowheight=24,
        )
        style.map(
            "Treeview",
            background=[("selected", d["accent"])],
            foreground=[("selected", d["accent_fg"])],
        )
        style.configure(
            "Treeview.Heading",
            background=d["control"],
            foreground=d["fg"],
            bordercolor=d["border"],
            relief="flat",
        )
        style.map(
            "Treeview.Heading",
            background=[("active", d["hover"]), ("pressed", d["pressed"])],
        )
        style.configure(
            "Vertical.TScrollbar",
            background=d["control"],
            troughcolor=d["bg"],
            bordercolor=d["bg"],
            arrowcolor=d["fg"],
        )
        style.map("Vertical.TScrollbar", background=[("active", d["hover"]), ("pressed", d["pressed"])])
        style.configure(
            "Horizontal.TScrollbar",
            background=d["control"],
            troughcolor=d["bg"],
            bordercolor=d["bg"],
            arrowcolor=d["fg"],
        )
        style.map("Horizontal.TScrollbar", background=[("active", d["hover"]), ("pressed", d["pressed"])])
        style.configure(
            "Horizontal.TScale",
            background=d["bg"],
            troughcolor=d["control"],
            bordercolor=d["border"],
        )
        style.map("Horizontal.TScale", background=[("active", d["accent"])])
        style.configure(
            "Horizontal.TProgressbar",
            background=d["accent"],
            troughcolor=d["control"],
            bordercolor=d["border"],
        )
        # Combobox popdown listbox colors
        root.option_add("*TCombobox*Listbox.background", d["surface"])
        root.option_add("*TCombobox*Listbox.foreground", d["fg"])
        root.option_add("*TCombobox*Listbox.selectBackground", d["accent"])
        root.option_add("*TCombobox*Listbox.selectForeground", d["accent_fg"])
    else:
        if _light_theme and _light_theme in style.theme_names():
            style.theme_use(_light_theme)
        style.configure("Treeview", rowheight=24)
        root.option_add("*TCombobox*Listbox.background", LIGHT["surface"])
        root.option_add("*TCombobox*Listbox.foreground", LIGHT["fg"])
        root.option_add("*TCombobox*Listbox.selectBackground", LIGHT["accent"])
        root.option_add("*TCombobox*Listbox.selectForeground", LIGHT["accent_fg"])

    # Style root and all open child Toplevel windows
    style_window(root, dark)
    for w in root.winfo_children():
        if isinstance(w, tk.Toplevel) and w.winfo_exists():
            style_window(w, dark)
