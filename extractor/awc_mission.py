"""Clean-room mission script music-event matcher and chaptered branch mixer.

Reads user-supplied plain-text script dumps (SixNG disassemblies or SparkIV
decompiled .zscript/.txt files), extracts TRIGGER_MUSIC_EVENT hashes, matches
them dynamically against the loaded score.json pieces (plus an optional
user-supplied name list), suggests mission branch playlists, and renders
chaptered Ogg Opus mixes via awc_score + ffmpeg.

No decryption, no executable access, and no copyrighted game data.
"""
import csv
import json
import os
import pathlib
import re
import shutil
import subprocess
import tempfile
from collections import defaultdict

import awc_score as score

NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)

# Native address in SixNG disassembly and native names/hashes in SparkIV / OpenRAGE C output
SIXNG_TRIGGER_MUSIC_NATIVE = "4bfa2b0"
C_TRIGGER_PATTERNS = (
    re.compile(
        r"\b(?:_0x4B2BD70BFA29E6A0|_?TRIGGER_MUSIC_EVENT|_?PREPARE_MUSIC_EVENT|native_(?:0x)?4bfa2b0)\s*\(([^)]*)\)",
        re.IGNORECASE,
    ),
)

RE_SIXNG_FUNC = re.compile(r"^function\s+0x([0-9a-fA-F]+)", re.MULTILINE)
RE_SIXNG_NATIVE = re.compile(rf"\bnative\s+0x{SIXNG_TRIGGER_MUSIC_NATIVE}\b", re.IGNORECASE)
RE_SIXNG_CALL = re.compile(r"\bcall(?:\.s)?\s+0x([0-9a-fA-F]+)")
RE_SIXNG_CONST32 = re.compile(r"\bconst\.u32\s+0x([0-9a-fA-F]+)")

RE_C_FUNC_DEF = re.compile(r"(?:^|\n)[^\n]*\b(func_[0-9a-fA-F]+)\s*\([^)]*\)\s*\{")
RE_C_HEX32 = re.compile(r"\b0x([0-9a-fA-F]{6,8})\b")
RE_C_HELPER_CALL = re.compile(r"\b(func_[0-9a-fA-F]+)\s*\(")

# Generic music cue suffixes combined dynamically with user's score.json prefixes
GENERIC_SUFFIXES = (
    "", "START", "STOP", "FAIL", "FAILED", "END", "FINISH", "COMPLETE", "OUTRO", "INTRO",
    "FIGHT", "COMBAT", "ACTION", "SHOOTOUT", "GUNFIGHT", "AMBUSH", "ATTACK", "DEFEND",
    "ESCAPE", "ESCAPED", "FLEE", "CHASE", "PURSUIT", "RUN", "DRIVE", "DRIVING",
    "DRIVE_BACK", "DRIVE_HOME", "STEALTH", "SNEAK", "INFILTRATE", "APPROACH",
    "ARRIVE", "ARRIVAL", "ENTER", "EXIT", "LEAVE", "CAUGHT", "SPOTTED", "ALERT",
    "ALARM", "AGGRO", "WANTED", "COPS", "POLICE", "LOSE_COPS", "COPS_LOST",
    "GET_IN_CAR", "IN_CAR", "CAR", "BOAT", "HELI", "PLANE", "BIKE", "TRUCK", "VAN",
    "CHECKPOINT", "ROADBLOCK", "PASSED_CHECKPOINT", "EXPLODE", "EXPLOSION", "FIRE",
    "CRASH", "CUTSCENE", "CS", "ENDING", "ENDING_CS", "INTRO_CS", "OUTRO_CS",
    "TENSION", "SUSPENSE", "SEARCH", "WAIT", "HOLD", "IDLE", "CALM", "QUIET",
    "LOW", "MED", "HIGH", "INTENSE", "CLIMAX", "FINALE", "BOSS", "KILL", "DEAD",
    "RESCUE", "SAVE", "GRAB", "STEAL", "DELIVER", "DROP", "PICKUP", "MEET",
    "FOLLOW", "TAIL", "TRACK", "HACK", "CRACK", "SAFE", "VAULT", "LOOT", "JUMP",
    "START_RESTART", "FIGHT_RESTART", "ESCAPE_RESTART", "CHASE_RESTART",
    "STEALTH_RESTART", "ACTION_RESTART", "COMBAT_RESTART", "DRIVE_RESTART",
    "ENTER_RESTART", "LOSE_COPS_RESTART", "RESTART", "REPLAY",
    "1", "2", "3", "4", "A", "B", "C", "ALT",
    "PHASE_1", "PHASE_2", "PHASE_3", "STAGE_1", "STAGE_2", "STAGE_3",
    "WAVE_1", "WAVE_2", "WAVE_3", "PART_1", "PART_2", "PART_3",
)

GENERIC_GLOBAL_EVENTS = (
    "GLOBAL_KILL_MUSIC", "MP_MC_START", "SILENCE", "STOP_MUSIC", "KILL_MUSIC",
    "DEFAULT_STOP", "MISSION_FAIL", "MISSION_PASS", "MISSION_STOP",
    "WANTED_START", "WANTED_STOP", "WANTED_EVADE", "WANTED_SEARCH",
    "CMN_STOP", "CMN_FAIL", "CMN_START", "AUDIO_STOP",
)


def joaat(text: str) -> int:
    """Jenkins one-at-a-time 32-bit hash (lowercase UTF-8)."""
    h = 0
    for b in text.lower().encode("utf-8"):
        h = (h + b) & 0xFFFFFFFF
        h = (h + (h << 10)) & 0xFFFFFFFF
        h ^= (h >> 6)
    h = (h + (h << 3)) & 0xFFFFFFFF
    h ^= (h >> 11)
    h = (h + (h << 15)) & 0xFFFFFFFF
    return h


def _clean_alias(s: str) -> str:
    """Take primary name from 'FOO | foo' style alias strings."""
    if " | " in s:
        return s.split(" | ", 1)[0].strip()
    return s.strip()


def _load_single_name_file(path: str, out: dict, needed: set | None = None) -> None:
    """Load one .txt/.tsv/.csv name list into out ({joaat_int: name}).

    When needed is provided (set of uint32 hashes), only matching hashes are kept.
    """
    low = path.lower()
    base = os.path.basename(low)
    if base in ("readme.md", "license", "license.txt", "contributing.md", "citation.cff"):
        return

    def _is_hex_hash(s: str) -> bool:
        t = s[2:] if s.lower().startswith("0x") else s
        return 6 <= len(t) <= 8 and all(c in "0123456789abcdefABCDEF" for c in t)

    def _put(h: int, name: str) -> None:
        if needed is not None and h not in needed:
            return
        if h not in out and name:
            out[h] = name

    with open(path, "r", encoding="utf-8", errors="replace") as f:
        if low.endswith(".csv") or low.endswith(".tsv"):
            delim = "\t" if low.endswith(".tsv") else ","
            first_line = True
            name_col = 1
            for raw in f:
                line = raw.rstrip("\r\n")
                if not line or line.startswith("#"):
                    continue
                row = line.split(delim) if delim == "\t" else next(csv.reader([line]))
                if not row:
                    continue
                c0 = row[0].strip()
                if first_line:
                    first_line = False
                    low_row = [c.strip().lower() for c in row]
                    if low_row[0] in ("hash", "hash32", "joaat", "id", "key", "name"):
                        # Detect which column holds the name (e.g. game_data.tsv has hash, kind, name; song_names.tsv has hash32, hash29, text)
                        for want_col in ("names", "name", "text", "string", "title"):
                            if want_col in low_row:
                                idx = low_row.index(want_col)
                                if idx != 0:
                                    name_col = idx
                                break
                        continue
                if len(row) > name_col and _is_hex_hash(c0):
                    h = int(c0, 16) & 0xFFFFFFFF
                    if needed is not None and h not in needed:
                        continue
                    cand = _clean_alias(row[name_col])
                    if cand:
                        _put(h, cand)
                    continue
                if len(row) >= 2:
                    c1 = _clean_alias(row[1])
                    if _is_hex_hash(c0) and c1:
                        _put(int(c0, 16) & 0xFFFFFFFF, c1)
                        continue
                    if _is_hex_hash(c1) and c0:
                        _put(int(c1, 16) & 0xFFFFFFFF, _clean_alias(c0))
                        continue
                    cand = c1 or _clean_alias(c0)
                else:
                    cand = _clean_alias(c0)
                if cand:
                    _put(joaat(cand), cand)
        else:
            for line in f:
                cand = line.strip()
                if not cand or cand.startswith("#") or cand.startswith("//"):
                    continue
                # Strip trailing confidence markers like ' ?' or ' ??'
                if cand.endswith(" ??"):
                    cand = cand[:-3].strip()
                elif cand.endswith(" ?"):
                    cand = cand[:-2].strip()
                if not cand:
                    continue
                # Handle '@HASH Name' format
                if cand.startswith("@"):
                    parts = cand[1:].split(None, 1)
                    if len(parts) == 2:
                        try:
                            _put(int(parts[0], 16) & 0xFFFFFFFF, parts[1].strip())
                        except ValueError:
                            pass
                        cand = parts[1].strip()
                # Handle '$literal' format
                elif cand.startswith("$"):
                    cand = cand[1:].strip()
                if not cand:
                    continue
                # Strip optional extension (e.g. foo.zscript -> foo)
                if "." in cand and " " not in cand:
                    stem = cand.rsplit(".", 1)[0]
                    _put(joaat(stem), stem)
                _put(joaat(cand), cand)


def load_name_file(path: str, needed: set | None = None) -> dict:
    """Load a user-provided .txt/.tsv/.csv file OR recursively load a folder of them."""
    out = {}
    if not path:
        return out
    if os.path.isfile(path):
        _load_single_name_file(path, out, needed=needed)
    elif os.path.isdir(path):
        for root, _dirs, files in os.walk(path):
            for fn in sorted(files):
                if fn.lower().endswith((".tsv", ".csv", ".txt")):
                    try:
                        _load_single_name_file(os.path.join(root, fn), out, needed=needed)
                    except OSError:
                        pass
    return out


def build_event_dict(pieces: list, extra_names: dict | None = None) -> tuple[dict, dict]:
    """Build {hash_int: (event_name, subgroup)} and {subgroup: [pieces]} from score.json."""
    sub_to_pieces = defaultdict(list)
    prefix_to_subs = defaultdict(set)
    all_prefixes = set()

    for p in pieces:
        name = (p.get("name") or "").strip()
        sub = (p.get("sub") or p.get("group") or "").strip()
        if not name:
            continue
        sub_to_pieces[sub].append(p)
        tokens = name.split("_")
        for k in range(1, min(5, len(tokens) + 1)):
            pref = "_".join(tokens[:k])
            if len(pref) >= 3:
                all_prefixes.add(pref)
                prefix_to_subs[pref].add(sub)

    hash_to_event = {}
    # 1. Exact piece names
    for p in pieces:
        name = (p.get("name") or "").strip()
        sub = (p.get("sub") or p.get("group") or "").strip()
        if name:
            hash_to_event[joaat(name)] = (name, sub)

    # 2. Prefix + generic suffix combinations
    for pref in all_prefixes:
        subs = sorted(s for s in prefix_to_subs[pref] if s)
        sub_label = subs[0] if len(subs) == 1 else (" / ".join(subs[:2]) if subs else "")
        for suf in GENERIC_SUFFIXES:
            cand = f"{pref}_{suf}" if suf else pref
            h = joaat(cand)
            if h not in hash_to_event:
                hash_to_event[h] = (cand, sub_label)

    # 3. User-supplied extra names (if any)
    if extra_names:
        for h, name in extra_names.items():
            if h not in hash_to_event:
                # Try to infer subgroup from prefix
                sub = ""
                tokens = name.upper().split("_")
                for k in range(min(4, len(tokens)), 0, -1):
                    pref = "_".join(tokens[:k])
                    if pref in prefix_to_subs:
                        subs = sorted(s for s in prefix_to_subs[pref] if s)
                        if subs:
                            sub = subs[0]
                            break
                hash_to_event[h] = (name, sub)

    # 4. Generic global cues
    for g in GENERIC_GLOBAL_EVENTS:
        hash_to_event.setdefault(joaat(g), (g, "Global"))

    return hash_to_event, dict(sub_to_pieces)


def detect_format(text: str, suffix: str = "") -> str:
    """Detect whether a script text dump is from SixNG, SparkIV, or OpenRAGE (.c / .cs)."""
    head = text[:8192]
    if RE_SIXNG_FUNC.search(head) or "native 0x" in head or "enter.w args=" in head or "enter args=" in head:
        return "sixng"
    if suffix.lower() in (".c", ".cs") or ("goto L_" in head and "func_" in head):
        return "openrage"
    if "_0x4B2BD70BFA29E6A0" in text or "TRIGGER_MUSIC_EVENT" in text or "func_" in head:
        return "spark"
    return "unknown"


def _parse_sixng(text: str) -> tuple[int, list[int]]:
    """Extract (call_sites, ordered_unique_hashes) from a SixNG disassembly."""
    funcs = {}
    cur_fn = None
    cur_lines = []
    for line in text.splitlines():
        m = RE_SIXNG_FUNC.match(line)
        if m:
            if cur_fn is not None:
                funcs[cur_fn] = cur_lines
            cur_fn = m.group(1).lower()
            cur_lines = []
        elif cur_fn is not None:
            cur_lines.append(line)
    if cur_fn is not None:
        funcs[cur_fn] = cur_lines

    direct_hashes = []
    helper_fns = set()
    call_sites = 0

    for flines in funcs.values():
        for idx, line in enumerate(flines):
            if RE_SIXNG_NATIVE.search(line):
                call_sites += 1
                for back in range(1, min(10, idx + 1)):
                    prev = flines[idx - back]
                    mc = RE_SIXNG_CALL.search(prev)
                    if mc:
                        helper_fns.add(mc.group(1).lower())
                        break
                    m32 = RE_SIXNG_CONST32.search(prev)
                    if m32:
                        val = int(m32.group(1), 16)
                        if val > 0xFFFF:
                            direct_hashes.append(val)
                        break

    helper_hashes = []
    for hfn in sorted(helper_fns):
        for line in funcs.get(hfn, []):
            m32 = RE_SIXNG_CONST32.search(line)
            if m32:
                val = int(m32.group(1), 16)
                if val > 0xFFFF:
                    helper_hashes.append(val)

    seen = set()
    ordered = []
    for h in helper_hashes + direct_hashes:
        if h not in seen:
            seen.add(h)
            ordered.append(h)
    return call_sites, ordered


def _parse_c_like(text: str) -> tuple[int, list[int]]:
    """Extract (call_sites, ordered_unique_hashes) from SparkIV or OpenRAGE C-like output."""
    call_sites = 0
    direct_hashes = []
    helper_fns = set()

    for pat in C_TRIGGER_PATTERNS:
        for m in pat.finditer(text):
            call_sites += 1
            arg = m.group(1)
            mh = RE_C_HELPER_CALL.search(arg)
            if mh:
                helper_fns.add(mh.group(1))
            else:
                for hx in RE_C_HEX32.findall(arg):
                    val = int(hx, 16)
                    if val > 0xFFFF:
                        direct_hashes.append(val)

    # Extract hex constants inside helper functions (e.g. func_268 / func_00d58e switch table)
    helper_hashes = []
    if helper_fns:
        for m in RE_C_FUNC_DEF.finditer(text):
            fname = m.group(1)
            if fname not in helper_fns:
                continue
            start = m.end() - 1
            depth = 0
            end = start
            for i in range(start, min(len(text), start + 65536)):
                ch = text[i]
                if ch == "{":
                    depth += 1
                elif ch == "}":
                    depth -= 1
                    if depth == 0:
                        end = i + 1
                        break
            body = text[start:end]
            for hx in RE_C_HEX32.findall(body):
                val = int(hx, 16)
                if val > 0xFFFF:
                    helper_hashes.append(val)

    seen = set()
    ordered = []
    for h in helper_hashes + direct_hashes:
        if h not in seen:
            seen.add(h)
            ordered.append(h)
    return call_sites, ordered


def suggest_branches(sub_pieces: list, matched_events: list | None = None) -> list[dict]:
    """Build suggested branch playlists from a mission subgroup's score.json pieces.

    matched_events is completely optional: when provided, its trigger order is used
    as an ordering hint for same-BPM pieces; when omitted, pieces are ordered
    purely from score.json metadata.

    Returns a list of {"label": str, "items": [piece_name | "_SILENCE_"]}.
    """
    if not sub_pieces:
        return []

    def _role(name: str) -> str:
        u = name.upper()
        if any(k in u for k in ("ENDING", "OUTRO", "COMPLETE", "WIN")):
            return "ending"
        if any(k in u for k in ("CAUGHT", "SPOTTED", "ALERT", "ALARM", "WANTED", "CHASE", "COPS_LOST", "LOSE_COPS")):
            return "caught"
        if any(k in u for k in ("EXPLODE", "EXPLOSION", "STINGER")):
            return "transition"
        if any(k in u for k in ("ALT", "RESTART", "REPLAY")):
            return "alt"
        if any(k in u for k in ("INTRO", "START", "SURPRISED", "APPROACH")):
            return "opening"
        if "PASSED_" in u or "PASS_" in u:
            return "post_main"
        return "main"

    # Optional trigger-order hint from matched_events: [(hash, event_name, sub), ...]
    ev_order = []
    if matched_events:
        for idx, (_h, ev_name, _sub) in enumerate(matched_events):
            ev_order.append((idx, ev_name.upper()))

    def _event_rank(piece_name: str) -> int:
        if not ev_order:
            return 999
        u = piece_name.upper()
        # Exact match first
        for idx, ev in ev_order:
            if ev == u:
                return idx
        # Token overlap (ignoring common prefix tokens and generic TS/A/B)
        p_toks = {t for t in u.split("_") if len(t) >= 3 and t not in ("TS", "OS", "MA", "LOOP", "SONG")}
        best = 999
        for idx, ev in ev_order:
            e_toks = {t for t in ev.split("_") if len(t) >= 3 and t not in ("START", "STOP", "FAIL", "RESTART")}
            # Direct stem/keyword match (e.g. GET_IN_CAR -> HIDING_IN_CAR, ESCAPE -> SONG_A)
            if p_toks & e_toks:
                best = min(best, idx)
                continue
            if "SONG" in u and "ESCAPE" in ev:
                best = min(best, idx)
            elif "HIDING" in u and "CAR" in ev:
                best = min(best, idx)
            elif "CHECKPOINT" in u and "CHECKPOINT" in ev:
                best = min(best, idx)
        return best

    # Sort pieces by BPM group (preserve first-seen BPM order, then logical role + optional event order)
    role_order = {
        "opening": 0, "main": 1, "post_main": 2, "transition": 3,
        "alt": 4, "caught": 5, "ending": 6,
    }
    bpm_groups = []
    bpm_map = {}
    for p in sub_pieces:
        bpm = round(float(p.get("bpm") or 0.0), 1)
        if bpm not in bpm_map:
            bpm_map[bpm] = []
            bpm_groups.append(bpm)
        bpm_map[bpm].append(p)

    def _sort_grp(grp: list) -> list:
        return sorted(
            grp,
            key=lambda p: (
                role_order[_role(p["name"])],
                _event_rank(p["name"]),
                0 if "SONG" in p["name"].upper() else (1 if "HIDING" in p["name"].upper() or "CAR" in p["name"].upper() else 2),
                p["name"],
            ),
        )

    # Full chronological sequence across all pieces (with 2s pause on BPM change)
    full_seq = []
    for gi, bpm in enumerate(bpm_groups):
        if gi > 0:
            full_seq.append("_SILENCE_")
        full_seq.extend(p["name"] for p in _sort_grp(bpm_map[bpm]))

    branches = [{"label": "All Pieces (Full Sequence)", "items": full_seq}]

    # If there are both non-caught main pieces and caught/alert pieces, split into Stealth/Main vs Caught
    has_caught = any(_role(p["name"]) == "caught" for p in sub_pieces)
    has_main = any(_role(p["name"]) in ("main", "opening") for p in sub_pieces)
    has_alt = any(_role(p["name"]) == "alt" for p in sub_pieces)

    if has_caught and has_main:
        main_seq = []
        caught_seq = []
        for bpm in bpm_groups:
            grp = _sort_grp(bpm_map[bpm])
            m_items = [p["name"] for p in grp if _role(p["name"]) not in ("caught", "alt")]
            c_items = [p["name"] for p in grp if _role(p["name"]) in ("opening", "transition", "caught", "ending")]
            if m_items:
                if main_seq:
                    main_seq.append("_SILENCE_")
                main_seq.extend(m_items)
            if c_items:
                if caught_seq:
                    caught_seq.append("_SILENCE_")
                caught_seq.extend(c_items)
        if main_seq and main_seq != full_seq:
            branches.insert(0, {"label": "Branch 1 — Main / Stealth Path", "items": main_seq})
        # Only use a standalone Caught-only path when it forms a real multi-piece arc (>= 4 real pieces);
        # otherwise include main + caught cues together so Branch 2 isn't a tiny 1-2 piece stub.
        caught_real = [x for x in caught_seq if x != "_SILENCE_"]
        if len(caught_real) >= 4 and caught_seq != main_seq and caught_seq != full_seq:
            branches.append({"label": "Branch 2 — Caught / Alert Path", "items": caught_seq})
        else:
            merged_caught = []
            for bpm in bpm_groups:
                grp = _sort_grp(bpm_map[bpm])
                mc_items = [p["name"] for p in grp if _role(p["name"]) != "alt"]
                if mc_items:
                    if merged_caught:
                        merged_caught.append("_SILENCE_")
                    merged_caught.extend(mc_items)
            if merged_caught and merged_caught != main_seq and merged_caught != full_seq:
                branches.append({"label": "Branch 2 — Main + Caught / Alert Cues", "items": merged_caught})

    if has_alt and len(branches) >= 1:
        alt_seq = []
        for bpm in bpm_groups:
            grp = _sort_grp(bpm_map[bpm])
            a_items = [p["name"] for p in grp if _role(p["name"]) != "caught"]
            if a_items:
                if alt_seq:
                    alt_seq.append("_SILENCE_")
                alt_seq.extend(a_items)
        if alt_seq and all(b["items"] != alt_seq for b in branches):
            branches.append({"label": "Branch Alt — With Alt / Restart Cues", "items": alt_seq})

    return branches


def scan_script_folder(
    folder: str,
    pieces: list,
    names_path: str | None = None,
    on_progress=None,
    cancel=None,
) -> dict:
    """Scan a folder of SixNG and/or SparkIV script dumps and match to score.json."""
    root = pathlib.Path(folder)

    # Optional SixNG index.jsonl pre-filter & metadata
    index_meta = {}
    idx_file = root / "index.jsonl"
    if idx_file.is_file():
        with idx_file.open("r", encoding="utf-8", errors="replace") as f:
            for line in f:
                line = line.strip()
                if not line:
                    continue
                try:
                    rec = json.loads(line)
                    sid = str(rec.get("id", "")).lower()
                    if sid:
                        index_meta[sid] = rec
                except ValueError:
                    pass

    # Collect candidate script files (.txt, .zscript, .c, .cs)
    candidates = sorted(
        p for p in root.iterdir()
        if p.is_file()
        and p.suffix.lower() in (".txt", ".zscript", ".c", ".cs")
        and p.name.lower() != "_summary.txt"
    )

    # Pass 1: parse scripts & collect all needed hashes (so multi-million-row name folders load fast)
    raw_scripts = []
    needed_hashes = set()
    total = max(1, len(candidates))
    for i, path in enumerate(candidates):
        if cancel is not None and cancel.is_set():
            break
        if on_progress:
            on_progress((i / total) * 0.85, f"Scanning {path.name} ({i + 1}/{len(candidates)})…")

        stem = path.stem
        sid_low = stem.lower()
        meta = index_meta.get(sid_low)
        if meta is not None and SIXNG_TRIGGER_MUSIC_NATIVE not in meta.get("natives", ()):
            continue

        try:
            text = path.read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue

        fmt = detect_format(text, path.suffix)
        if fmt == "sixng":
            call_sites, hashes = _parse_sixng(text)
        elif fmt in ("spark", "openrage"):
            call_sites, hashes = _parse_c_like(text)
        else:
            continue

        if call_sites == 0 and not hashes:
            continue

        hex_stem = sid_low[2:] if sid_low.startswith("0x") else sid_low
        if len(hex_stem) == 8 and all(c in "0123456789abcdef" for c in hex_stem):
            needed_hashes.add(int(hex_stem, 16) & 0xFFFFFFFF)
        needed_hashes.update(hashes)
        raw_scripts.append((path, stem, sid_low, meta, fmt, call_sites, hashes))

    if names_path and on_progress:
        on_progress(0.90, "Resolving hashes from names list…")
    extra_names = load_name_file(names_path, needed=needed_hashes) if names_path else {}
    hash_to_event, sub_to_pieces = build_event_dict(pieces, extra_names)

    missions = []
    for path, stem, sid_low, meta, fmt, call_sites, hashes in raw_scripts:
        hex_stem = sid_low[2:] if sid_low.startswith("0x") else sid_low
        if len(hex_stem) == 8 and all(c in "0123456789abcdef" for c in hex_stem):
            script_name = extra_names.get(int(hex_stem, 16) & 0xFFFFFFFF, "")
        else:
            script_name = stem

        matched_events = []
        sub_counts = defaultdict(int)
        for h in hashes:
            if h in hash_to_event:
                ev_name, ev_sub = hash_to_event[h]
                matched_events.append((h, ev_name, ev_sub))
                if ev_sub and ev_sub != "Global":
                    for part_sub in ev_sub.split(" / "):
                        if part_sub in sub_to_pieces:
                            sub_counts[part_sub] += 1

        top_sub = max(sub_counts.items(), key=lambda kv: kv[1])[0] if sub_counts else ""
        sub_pieces = sub_to_pieces.get(top_sub, []) if top_sub else []
        branches = suggest_branches(sub_pieces, matched_events) if sub_pieces else []

        missions.append({
            "id": sid_low,
            "name": script_name,
            "format": fmt,
            "file": str(path),
            "functions": int(meta.get("functions", 0)) if meta else 0,
            "call_sites": call_sites,
            "hashes": hashes,
            "matched_events": matched_events,
            "score_sub": top_sub,
            "pieces": sub_pieces,
            "branches": branches,
        })

    missions.sort(
        key=lambda m: (
            0 if m["score_sub"] else (1 if m["matched_events"] else 2),
            m["score_sub"].lower(),
            m["name"].lower() or m["id"],
        )
    )

    if on_progress:
        on_progress(1.0, f"Scanned {len(candidates)} files: {len(missions)} music scripts.")

    return {
        "total_indexed": len(index_meta) or len(candidates),
        "total_files": len(candidates),
        "missions": missions,
        "matched_count": sum(1 for m in missions if m["matched_events"]),
        "subgroup_count": sum(1 for m in missions if m["score_sub"]),
    }


def render_mix(
    audio_rpf: str,
    pieces_by_name: dict,
    sequence: list[str],
    out_path: str,
    title: str = "",
    album: str = "",
    ffmpeg: str | None = None,
    bitrate: str = "192k",
    fmt: str = "opus",
    on_progress=None,
    cancel=None,
) -> dict:
    """Render each piece in sequence via awc_score, stitch cleanly, and embed chapters."""
    ff = ffmpeg or shutil.which("ffmpeg")
    if not ff:
        raise RuntimeError("ffmpeg not found on PATH.")
    ext, codec_args, container = score._fmt_spec(fmt, bitrate)

    items = [s for s in sequence if s == "_SILENCE_" or s in pieces_by_name]
    if not items:
        raise ValueError("No valid pieces in mix sequence.")

    cancel_fn = cancel.is_set if hasattr(cancel, "is_set") else cancel
    tmp_dir = tempfile.mkdtemp(prefix="awcmix_")
    try:
        unique_pieces = []
        seen = set()
        for s in items:
            if s != "_SILENCE_" and s not in seen:
                seen.add(s)
                unique_pieces.append(s)

        wav_paths = {}
        total_steps = len(unique_pieces) + 2
        for idx, name in enumerate(unique_pieces):
            if cancel_fn and cancel_fn():
                raise InterruptedError("Cancelled")
            if on_progress:
                on_progress(idx / total_steps, f"Rendering {name} ({idx + 1}/{len(unique_pieces)})…")
            wpath = os.path.join(tmp_dir, f"{idx:03d}.wav")
            score.render(audio_rpf, pieces_by_name[name], wpath, ffmpeg=ff, cancel=cancel_fn, fmt="wav")
            wav_paths[name] = wpath

        silence_wav = None
        if "_SILENCE_" in items:
            silence_wav = os.path.join(tmp_dir, "_silence_2s.wav")
            subprocess.run(
                [
                    ff, "-y", "-hide_banner", "-loglevel", "error",
                    "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
                    "-t", "2.0", "-c:a", "pcm_s16le", silence_wav,
                ],
                check=True,
                creationflags=NO_WINDOW,
            )

        if cancel_fn and cancel_fn():
            raise InterruptedError("Cancelled")

        if on_progress:
            on_progress(len(unique_pieces) / total_steps, f"Stitching mix & encoding {ext.upper()}…")

        # Build FFMETADATA1 chapter file using exact piece durations
        meta_path = os.path.join(tmp_dir, "chapters.ffmeta")
        meta_lines = [";FFMETADATA1"]
        if title:
            meta_lines.append(f"title={title}")
        if album:
            meta_lines.append(f"album={album}")
        t_ms = 0
        for item in items:
            if item == "_SILENCE_":
                d_ms = 2000
                ch_title = "Pause (BPM Transition)"
            else:
                d_ms = int(round(float(pieces_by_name[item].get("sec") or 0.0) * 1000))
                ch_title = item
            meta_lines += [
                "[CHAPTER]",
                "TIMEBASE=1/1000",
                f"START={t_ms}",
                f"END={t_ms + d_ms}",
                f"title={ch_title}",
            ]
            t_ms += d_ms
        with open(meta_path, "w", encoding="utf-8") as mf:
            mf.write("\n".join(meta_lines) + "\n")

        # Stitch & encode directly with chapters in one ffmpeg pass
        inputs = []
        for item in items:
            inputs += ["-i", silence_wav if item == "_SILENCE_" else wav_paths[item]]
        meta_idx = len(items)
        inputs += ["-i", meta_path]

        filter_in = "".join(f"[{i}:a]" for i in range(len(items)))
        fc = f"{filter_in}concat=n={len(items)}:v=0:a=1[out]"

        cmd = [
            ff, "-y", "-hide_banner", "-loglevel", "error",
            *inputs,
            "-filter_complex", fc,
            "-map", "[out]",
            "-map_metadata", str(meta_idx),
        ]
        if ext != "wav":
            cmd += ["-map_chapters", str(meta_idx)]
        cmd += [*codec_args, "-f", container, out_path]
        subprocess.run(cmd, check=True, creationflags=NO_WINDOW)

        if on_progress:
            on_progress(1.0, f"Saved {os.path.basename(out_path)}")

        return {
            "path": out_path,
            "chapters": len(items),
            "duration_sec": t_ms / 1000.0,
            "size": os.path.getsize(out_path),
        }
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)


def cache_file() -> str:
    """Path to the local Mission Mixes scan cache (%APPDATA%/AWC-Tool/missions.json)."""
    d = os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~"), "AWC-Tool")
    os.makedirs(d, exist_ok=True)
    return os.path.join(d, "missions.json")


def save_cache(scan_result: dict, scripts_dir: str = "", names_path: str = "") -> str:
    """Persist scan_result (without duplicating score.json piece dicts) to missions.json."""
    compact_missions = []
    for m in scan_result.get("missions", []):
        compact_missions.append({
            "id": m["id"],
            "name": m["name"],
            "format": m["format"],
            "file": m["file"],
            "functions": m["functions"],
            "call_sites": m["call_sites"],
            "hashes": m["hashes"],
            "matched_events": m["matched_events"],
            "score_sub": m["score_sub"],
            "branches": m["branches"],
        })
    payload = {
        "v": 1,
        "scripts_dir": scripts_dir,
        "names_path": names_path,
        "total_indexed": scan_result.get("total_indexed", 0),
        "total_files": scan_result.get("total_files", 0),
        "matched_count": scan_result.get("matched_count", 0),
        "subgroup_count": scan_result.get("subgroup_count", 0),
        "missions": compact_missions,
    }
    path = cache_file()
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(payload, f, indent=1)
    os.replace(tmp, path)
    return path


def load_cache(pieces: list | None = None) -> dict | None:
    """Load cached mission scan from missions.json and re-attach score.json pieces."""
    path = cache_file()
    if not os.path.isfile(path):
        return None
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
        if data.get("v") != 1:
            return None
    except (OSError, ValueError):
        return None

    sub_to_pieces = defaultdict(list)
    for p in (pieces or []):
        sub = (p.get("sub") or p.get("group") or "").strip()
        if sub and p.get("name"):
            sub_to_pieces[sub].append(p)

    for m in data.get("missions", []):
        sub = m.get("score_sub") or ""
        m["pieces"] = sub_to_pieces.get(sub, []) if sub else []
        if m["pieces"] and not m.get("branches"):
            m["branches"] = suggest_branches(m["pieces"], m.get("matched_events"))
    return data


def branches_for_subgroup(sub: str, sub_pieces: list, cached_scan: dict | None = None) -> list[dict]:
    """Return branch presets for a score subgroup (uses cached script events if present, else score.json only)."""
    if not sub_pieces:
        return []
    matched_events = None
    if cached_scan:
        # Pick the mission in cached_scan with the most matched events for this subgroup
        best = None
        for m in cached_scan.get("missions", []):
            if (m.get("score_sub") or "") == sub:
                if best is None or len(m.get("matched_events", [])) > len(best.get("matched_events", [])):
                    best = m
        if best is not None:
            if best.get("branches"):
                return best["branches"]
            matched_events = best.get("matched_events")
    return suggest_branches(sub_pieces, matched_events)


def export_markdown(scan_result: dict, out_path: str) -> None:
    """Write a Markdown summary table of matched mission scripts and music events."""
    missions = scan_result.get("missions", [])
    matched = [m for m in missions if m["matched_events"]]
    unmatched = [m for m in missions if not m["matched_events"]]
    unique_hashes = {h for m in missions for h in m["hashes"]}

    lines = [
        "# Mission Script ↔ Score Music Event Map",
        "",
        f"- **Scripts indexed / scanned:** `{scan_result.get('total_indexed', 0)}`",
        f"- **Scripts calling `TRIGGER_MUSIC_EVENT`:** `{len(missions)}`",
        f"- **Scripts matched to music event names:** `{len(matched)}`",
        f"- **Scripts linked to a `score.json` subgroup:** `{scan_result.get('subgroup_count', 0)}`",
        f"- **Total unique event hashes extracted:** `{len(unique_hashes)}`",
        "",
        "## 1. Matched Scripts",
        "",
        "| Script ID | Script Name | Format | Score Subgroup | Calls | Events | Matched Event Names | Unmatched Hashes |",
        "|---|---|---|---|---:|---:|---|---|",
    ]

    for m in matched:
        sname = f"`{m['name']}`" if m["name"] else "—"
        sub = m["score_sub"] or "—"
        m_names = ", ".join(f"`{ev}`" for _, ev, _ in m["matched_events"][:10])
        if len(m["matched_events"]) > 10:
            m_names += f" *(+{len(m['matched_events']) - 10} more)*"
        mset = {h for h, _, _ in m["matched_events"]}
        unm = [f"`0x{h:08x}`" for h in m["hashes"] if h not in mset]
        unm_str = ", ".join(unm[:6])
        if len(unm) > 6:
            unm_str += f" *(+{len(unm) - 6} more)*"
        if not unm_str:
            unm_str = "—"
        lines.append(
            f"| `{m['id']}` | {sname} | {m['format']} | {sub} | {m['call_sites']} | {len(m['hashes'])} | {m_names} | {unm_str} |"
        )

    if unmatched:
        lines += [
            "",
            "## 2. Other Scripts Calling `TRIGGER_MUSIC_EVENT`",
            "",
            "| Script ID | Script Name | Format | Functions | Calls | Extracted Event Hashes |",
            "|---|---|---|---:|---:|---|",
        ]
        for m in unmatched:
            sname = f"`{m['name']}`" if m["name"] else "—"
            h_str = ", ".join(f"`0x{h:08x}`" for h in m["hashes"][:8])
            if len(m["hashes"]) > 8:
                h_str += f" *(+{len(m['hashes']) - 8} more)*"
            if not h_str:
                h_str = "*(passed via arg/field)*"
            lines.append(
                f"| `{m['id']}` | {sname} | {m['format']} | {m['functions']} | {m['call_sites']} | {h_str} |"
            )

    with open(out_path, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")
