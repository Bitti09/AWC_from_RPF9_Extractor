"""Index of an RPF9 archive, made from what lies in it in the clear. Nothing is decrypted.

The table of contents behind the 64 byte header is encrypted and stays unread (its bytes are skipped), so there are no
names and no folders. What can be told without it:

    header     "9FPR", u32 at 4 = where the table ends and the data starts, u32 at 0x24 = declared number of entries
    members    start on a multiple of 16
    nested     an archive inside the archive starts with its own "9FPR" header
    AWC        "ADAT": its own chunk table says where it ends, so it is skipped over, not searched
    zlib       a file above 64 KiB is a row of streams that unpack to 64 KiB each, the last one shorter
    Bink 2     "KB2x", u32 at 4 = length behind the first 8 bytes

The list is not the table: the declared and the found number per archive differ where members are encrypted (they look
like noise and are missing) or where one file is stored as several streams below 64 KiB (a resource cut into pages; it
shows up as several entries). Two more guesses are involved: a member belongs to the last archive header before it, and
a file of exactly n * 64 KiB cannot be told apart from the start of the zlib file right behind it.

A file's type is guessed from its first bytes (file_type). Reading a large archive takes minutes, so cached_scan()
keeps the result in %APPDATA%/AWC-Tool/cache until the archive's size or date changes.

Own implementation; the format facts about the clear parts agree with the "recovery view" of openRAGE (GPL-3.0).
The window for it in AWC Tool is awc_rpf_ui.

    python awc_rpf.py <archive.rpf> [--list] [--fresh]
"""
import gzip
import hashlib
import json
import os
import re
import struct
import sys
import zlib
from collections import Counter
from dataclasses import dataclass, field

MAGIC = b"9FPR"
HEADER_LEN = 64
ALIGN = 16
CHUNK = 0x10000                  # unpacked size of every stream of a large file but the last
MAX_AWC_HEADER = 8 << 20
MAX_UNPACKED = 256 << 20         # of one stream; more is taken as a false hit
WINDOW_MIN, WINDOW_MAX = 64 << 10, 4 << 20
FIRST_BYTES = re.compile(rb"[x9AK]")             # zlib, "9FPR", "ADAT", "KB2x"
ZLIB_SECOND = b"\x01\x5e\x9c\xda"
# four bytes that tagged formats of the game start with; only these count, as any file can start with four letters
TAGS = (b"PSIN", b"PAMH", b"MHIU", b"RBF0", b"SPS1", b"RSC8", b"0DRP")
PRINTABLE = frozenset(range(0x20, 0x7F)) | {9, 10, 13}
CACHE_VERSION = 1


class RpfError(Exception):
    pass


@dataclass
class Archive:
    offset: int
    data_off: int                # length of header and table
    declared: int
    found: int = 0               # members listed here (nested archives included, for the one they lie in)


@dataclass
class Entry:
    kind: str                    # "rpf", "awc", "zlib" or "bk2"
    offset: int
    stored: int                  # bytes in the archive (an "rpf": header and table only)
    size: int                    # unpacked bytes
    archive: int                 # index into Index.archives
    parts: int = 1               # zlib streams
    head: bytes = b""            # first unpacked bytes


@dataclass
class Index:
    path: str
    size: int
    archives: list = field(default_factory=list)
    entries: list = field(default_factory=list)


def _align(pos):
    return (pos + ALIGN - 1) & ~(ALIGN - 1)


def header(raw):
    """(data offset, declared entries) of an archive header, or None."""
    if len(raw) < HEADER_LEN or raw[:4] != MAGIC:
        return None
    data_off = struct.unpack_from("<I", raw, 4)[0]
    if data_off < HEADER_LEN:
        return None
    return data_off, struct.unpack_from("<I", raw, 0x24)[0]


def awc_length(f, pos, end):
    """Length of the audio container at `pos`, read from its own tables, or None. `end`: where the file ends."""
    f.seek(pos)
    head = f.read(16)
    if len(head) < 16 or head[:4] != b"ADAT":
        return None
    version, flags, count, info = struct.unpack_from("<HHII", head, 4)
    if version != 1 or not 1 <= count <= 65536 or not 16 <= info <= min(MAX_AWC_HEADER, end - pos):
        return None
    head += f.read(info - 16)
    at = 16                      # behind the fixed part: optional tables, chosen by the flags
    if flags & 0x01:
        at += 2 * count
    if flags & 0x20:
        at += 4 * (count + 1)
    if flags & 0x40:
        at += 4
    table = at + 4 * count       # behind one word per stream (top 3 bits: its number of chunks)
    if table > len(head):
        return None
    chunks = sum(word >> 29 for word in struct.unpack_from("<%dI" % count, head, at))
    if table + 8 * chunks > len(head):
        return None
    length = info
    for v in struct.unpack_from("<%dQ" % chunks, head, table):
        length = max(length, (v & 0x0FFFFFFF) + ((v >> 28) & 0x0FFFFFFF))
    return length if length <= end - pos else None


def _inflate(f, pos, end, sink=None):
    """(stored, size, first bytes) of the complete zlib stream at `pos`, or None. sink(bytes) gets the content."""
    d = zlib.decompressobj()
    f.seek(pos)
    read, size, head, step = 0, 0, b"", 4096
    while not d.eof:
        raw = f.read(min(step, end - pos - read))
        if not raw:
            return None
        read += len(raw)
        step = 65536
        while raw and not d.eof:             # bounded output: a false hit must not unpack without end
            try:
                out = d.decompress(raw, 1 << 20)
            except zlib.error:
                return None
            raw = d.unconsumed_tail
            size += len(out)
            if size > MAX_UNPACKED:
                return None
            if len(head) < 16:
                head += out[:16 - len(head)]
            if sink:
                sink(out)
    return (read - len(d.unused_data), size, head) if size else None


def _bink(raw, room):
    """Length of the Bink 2 video whose first 28 bytes are `raw`, or None."""
    if len(raw) < 28 or raw[:3] != b"KB2" or not raw[3:4].islower():
        return None
    length, frames = struct.unpack_from("<II", raw, 4)
    width, height = struct.unpack_from("<II", raw, 20)
    length += 8
    plausible = 1 <= frames <= 10_000_000 and 1 <= width <= 16384 and 1 <= height <= 16384
    return length if plausible and 28 <= length <= room else None


def _member(f, pos, end):
    """(kind, stored, size, head, header) of what starts at `pos`, or None."""
    f.seek(pos)
    raw = f.read(HEADER_LEN)
    if raw[:1] == b"x" and len(raw) > 1 and raw[1] in ZLIB_SECOND:
        got = _inflate(f, pos, end)
        return got and ("zlib", got[0], got[1], got[2], None)
    if raw[:4] == MAGIC:
        got = header(raw)
        if got and got[0] <= end - pos:
            return "rpf", got[0], got[0], raw[:16], got
    elif raw[:4] == b"ADAT":
        length = awc_length(f, pos, end)
        return length and ("awc", length, length, raw[:16], None)
    elif raw[:3] == b"KB2":
        length = _bink(raw, end - pos)
        return length and ("bk2", length, length, raw[:16], None)
    return None


def scan(path, progress=None, cancel=None):
    """The Index of an RPF9 archive. progress(fraction); cancel() true stops with InterruptedError."""
    end = os.path.getsize(path)
    with open(path, "rb") as f, open(path, "rb") as probe:
        got = header(f.read(HEADER_LEN))
        if not got or got[0] > end:
            raise RpfError("not an RPF9 archive: %s" % path)
        index = Index(path, end, [Archive(0, *got)])
        pos, base, buf, firsts, window = _align(got[0]), 0, b"", b"", WINDOW_MIN
        last = 0                                 # unpacked size of the latest zlib stream
        while pos < end:
            if not base <= pos < base + len(buf):
                if cancel and cancel():
                    raise InterruptedError()
                window = min(window * 2, WINDOW_MAX) if pos == base + len(buf) else WINDOW_MIN
                f.seek(pos)
                base, buf = pos, f.read(window)
                if not buf:
                    break
                firsts = buf[::ALIGN]            # one byte per place a member can start at
                if progress:
                    progress(pos / float(end))
            m = FIRST_BYTES.search(firsts, (pos - base) // ALIGN)
            if not m:
                pos = base + len(firsts) * ALIGN
                continue
            at = base + m.start() * ALIGN
            rel = at - base
            if rel + 4 <= len(buf):
                b0 = buf[rel]
                if b0 == 0x78:
                    if buf[rel + 1] not in ZLIB_SECOND:
                        pos = at + ALIGN
                        continue
                elif b0 == 0x39:                                 # '9' -> MAGIC (9FPR)
                    if buf[rel:rel + 4] != MAGIC:
                        pos = at + ALIGN
                        continue
                elif b0 == 0x41:                                 # 'A' -> ADAT
                    if buf[rel:rel + 4] != b"ADAT":
                        pos = at + ALIGN
                        continue
                elif b0 == 0x4B:                                 # 'K' -> KB2
                    if buf[rel:rel + 3] != b"KB2":
                        pos = at + ALIGN
                        continue
            hit = _member(probe, at, end)
            if not hit:
                pos = at + ALIGN
                continue
            kind, stored, size, head, nested = hit
            prev = index.entries[-1] if index.entries else None
            if (kind == "zlib" and prev and prev.kind == "zlib" and last == CHUNK
                    and at == _align(prev.offset + prev.stored)):
                prev.stored = at + stored - prev.offset
                prev.size += size
                prev.parts += 1
            else:
                if kind == "rpf":                # lies in the root; what follows lies in it
                    index.archives[0].found += 1
                    index.archives.append(Archive(at, *nested))
                else:
                    index.archives[-1].found += 1
                index.entries.append(Entry(kind, at, stored, size, len(index.archives) - 1, 1, head))
            last = size if kind == "zlib" else 0
            pos = _align(at + stored)
        if progress:
            progress(1.0)
    return index


def file_type(entry):
    """What a member is, as an extension: its kind, or for a zlib file "xml", "txt", a known tag, else "bin"."""
    if entry.kind != "zlib":
        return entry.kind
    head = entry.head
    if head.startswith(b"ADAT"):
        return "awc"
    if head.startswith(b"KB2"):
        return "bk2"
    if head.startswith(MAGIC):
        return "rpf"
    text = head[3:] if head.startswith(b"\xef\xbb\xbf") else head
    if text and all(c in PRINTABLE for c in text):
        markup = text.startswith(b"<?xml") or (text[:1] == b"<" and text[1:2].isalpha())
        return "xml" if markup else "txt"
    return head[:4].decode("ascii").lower() if head[:4] in TAGS else "bin"


def member_name(index, entry):
    """A file name for a member, which has none: its type and position, below the nested archive it lies in."""
    kind = file_type(entry)
    parts = [kind, "%012x.%s" % (entry.offset, kind)]
    if entry.archive:
        parts.insert(0, "rpf_%012x" % index.archives[entry.archive].offset)
    return "/".join(parts)


def cache_file(path):
    folder = os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~"), "AWC-Tool", "cache")
    name = hashlib.sha1(os.path.abspath(path).lower().encode("utf-8")).hexdigest()
    return os.path.join(folder, name + ".rpf.json.gz")


def _stamp(path):
    st = os.stat(path)
    return st.st_size, int(st.st_mtime)


def load_index(path):
    """The saved Index of an archive, or None if there is none or the archive has changed since."""
    try:
        size, mtime = _stamp(path)
        with gzip.open(cache_file(path), "rt", encoding="utf-8") as f:
            c = json.load(f)
        if (c["v"], c["size"], c["mtime"]) != (CACHE_VERSION, size, mtime):
            return None
        return Index(path, size, [Archive(*a) for a in c["archives"]],
                     [Entry(*e[:6], bytes.fromhex(e[6])) for e in c["entries"]])
    except (OSError, EOFError, ValueError, KeyError, TypeError, IndexError, zlib.error):
        return None


def save_index(index, mtime):
    """Keeps an Index for the next time. A cache that cannot be written is no error."""
    target = cache_file(index.path)
    data = {"v": CACHE_VERSION, "path": index.path, "size": index.size, "mtime": mtime,
            "archives": [[a.offset, a.data_off, a.declared, a.found] for a in index.archives],
            "entries": [[e.kind, e.offset, e.stored, e.size, e.archive, e.parts, e.head.hex()] for e in index.entries]}
    try:
        os.makedirs(os.path.dirname(target), exist_ok=True)
        with gzip.open(target + ".part", "wt", encoding="utf-8", compresslevel=5) as f:
            f.write(json.dumps(data, separators=(",", ":")))
        os.replace(target + ".part", target)
    except OSError:
        try:
            os.remove(target + ".part")
        except OSError:
            pass


def cached_scan(path, progress=None, cancel=None, use_cache=True):
    """(Index, whether it is the saved one). Scans the archive if needed and saves the result."""
    found = load_index(path) if use_cache else None
    if found:
        return found, True
    before = _stamp(path)
    found = scan(path, progress, cancel)
    if _stamp(path) == before:                   # not while the archive is still being written
        save_index(found, before[1])
    return found, False


def _copy(f, entry, sink, cancel=None):
    """Hands the unpacked bytes of a member to sink(bytes), piece by piece."""
    done = 0

    def put(data):
        nonlocal done
        if cancel and cancel():
            raise InterruptedError()
        done += len(data)
        sink(data)

    if entry.kind != "zlib":
        f.seek(entry.offset)
        left = entry.stored
        while left:
            data = f.read(min(left, 1 << 20))
            if not data:
                break
            left -= len(data)
            put(data)
    else:
        pos = entry.offset
        for _part in range(entry.parts):
            got = _inflate(f, pos, entry.offset + entry.stored, put)
            if not got:
                raise RpfError("broken stream at %d" % pos)
            pos = _align(pos + got[0])
    if done != entry.size:
        raise RpfError("the member at %d changed since the scan" % entry.offset)


def read(path, entry):
    """The unpacked bytes of a listed member."""
    out = []
    with open(path, "rb") as f:
        _copy(f, entry, out.append)
    return b"".join(out)


def extract(path, entry, target, cancel=None, fh=None, make_dir=True):
    """Writes a member to the file `target`; nothing is left there if that fails."""
    part = target + ".part"
    if make_dir:
        os.makedirs(os.path.dirname(os.path.abspath(target)), exist_ok=True)
    try:
        if fh is not None:
            with open(part, "wb") as out:
                _copy(fh, entry, out.write, cancel)
        else:
            with open(path, "rb") as f, open(part, "wb") as out:
                _copy(f, entry, out.write, cancel)
        os.replace(part, target)
    finally:
        if os.path.exists(part):
            os.remove(part)


def summary(index):
    """Lines that say what was found, and where the declared numbers do not match."""
    kinds = Counter(e.kind for e in index.entries)
    root = index.archives[0]
    lines = ["%s: %d bytes, %d entries declared" % (os.path.basename(index.path), index.size, root.declared),
             "found: " + (", ".join("%d %s" % (n, k) for k, n in sorted(kinds.items())) or "nothing"),
             "types: " + (", ".join("%d %s" % (n, k) for k, n in Counter(map(file_type, index.entries)).most_common())
                          or "none"),
             "listed bytes: %.1f %%" % (100.0 * sum(e.stored for e in index.entries) / max(1, index.size))]
    nested = index.archives[1:]
    if nested:
        off = [a for a in nested if a.found != a.declared]
        lines.append("nested archives: %d, declared %d members, found %d, exact in %d"
                     % (len(nested), sum(a.declared for a in nested), sum(a.found for a in nested),
                        len(nested) - len(off)))
        lines += ["  at %d: declared %d, found %d" % (a.offset, a.declared, a.found) for a in off[:20]]
        if len(off) > 20:
            lines.append("  ... %d more" % (len(off) - 20))
    return lines


def main(argv):
    paths = [a for a in argv if not a.startswith("--")]
    if len(paths) != 1:
        print(__doc__.strip().splitlines()[-1].strip())
        return 2
    try:
        index = cached_scan(paths[0], use_cache="--fresh" not in argv)[0]
    except (OSError, RpfError) as e:
        print(e)
        return 1
    if "--list" in argv:
        for e in index.entries:
            print("%014X %-4s %12d %12d  archive %d  %-4s %s"
                  % (e.offset, e.kind, e.stored, e.size, e.archive, file_type(e), e.head[:8].hex()))
    print("\n".join(summary(index)))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
