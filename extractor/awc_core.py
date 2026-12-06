"""AWC parser and extractor for multichannel music containers with the Opus codec (0x0B).

The Opus packets are written unchanged (no re-encoding) into Ogg Opus files.
"""
import os
import struct
import zlib

from awc_i18n import tr

BLOCK_CHUNK_TAGS = (0x48, 0x55, 0xA3, 0xBD)
# Chunk 0xBD holds 16-byte events: u32 type hash | f32 value | u32 time (samples @ 48 kHz) | u32 flags.
# The type 0xA6D93246 is joaat("trackid"): the value is a track number. A standalone track carries one such
# event; a long station mix carries one per track it plays, at the time that track starts.
TRACKID_EVENT = 0xA6D93246
CODEC_NAMES = {
    0x00: "PCM", 0x01: "PCM", 0x02: "Float32", 0x04: "IMA-ADPCM", 0x05: "XMA2", 0x07: "MPEG",
    0x08: "Vorbis", 0x0B: "Opus", 0x0C: "DSP", 0x0D: "Opus (RDR)", 0x0F: "ATRAC9",
    0x10: "DSP", 0x11: "MS-ADPCM",
}
SUPPORTED_CODECS = (0x0B,)


class AwcError(Exception):
    pass


_WIN_JOB = None
_LOG_FH = None
_LOG_LOCK = None


def log_info(msg):
    """Write a timestamped informational line to %APPDATA%\\AWC-Tool\\<app>.log."""
    fh = _LOG_FH
    if fh is None:
        return
    try:
        import datetime
        ts = datetime.datetime.now().isoformat(timespec="seconds")
        line = "[%s] [INFO] %s\n" % (ts, msg)
        if _LOG_LOCK is not None:
            with _LOG_LOCK:
                fh.write(line)
                fh.flush()
        else:
            fh.write(line)
            fh.flush()
    except Exception:  # noqa: BLE001
        pass


def log_exc(context, exc=None):
    """Write a timestamped error + full traceback to %APPDATA%\\AWC-Tool\\<app>.log."""
    fh = _LOG_FH
    if fh is None:
        return
    try:
        import datetime
        import traceback
        ts = datetime.datetime.now().isoformat(timespec="seconds")
        tb = traceback.format_exc()
        if tb.strip() == "NoneType: None" and exc is not None:
            tb = "".join(traceback.format_exception(type(exc), exc, exc.__traceback__))
        block = "\n[%s] [ERROR] %s:\n%s" % (ts, context, tb)
        if _LOG_LOCK is not None:
            with _LOG_LOCK:
                fh.write(block)
                fh.flush()
        else:
            fh.write(block)
            fh.flush()
    except Exception:  # noqa: BLE001
        pass


def setup_logging(app_name="AWC-Tool"):
    """Log uncaught exceptions, thread exceptions, Tkinter stderr tracebacks, and hard C crashes
    (via faulthandler) to %APPDATA%\\AWC-Tool\\<app_name>.log."""
    global _LOG_FH, _LOG_LOCK
    if _LOG_FH is not None:
        return
    try:
        import datetime
        import faulthandler
        import sys
        import threading
        import traceback

        log_dir = os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~"), "AWC-Tool")
        os.makedirs(log_dir, exist_ok=True)
        log_path = os.path.join(log_dir, "%s.log" % app_name)
        if os.path.isfile(log_path) and os.path.getsize(log_path) > 2 * 1024 * 1024:
            try:
                os.replace(log_path, log_path + ".old")
            except OSError:
                pass
        fh = open(log_path, "a", encoding="utf-8", buffering=1)
        _LOG_FH = fh
        _LOG_LOCK = threading.Lock()
        fh.write("\n=== %s started %s (PID %d, Python %s, frozen=%s) ===\n" % (
            app_name, datetime.datetime.now().isoformat(timespec="seconds"), os.getpid(),
            sys.version.split()[0], getattr(sys, "frozen", False)))
        try:
            faulthandler.enable(file=fh, all_threads=True)
        except Exception:  # noqa: BLE001
            pass

        def _log_exc(kind, exc_type, exc_value, exc_tb):
            ts = datetime.datetime.now().isoformat(timespec="seconds")
            fh.write("\n[%s] UNCAUGHT %s:\n" % (ts, kind))
            traceback.print_exception(exc_type, exc_value, exc_tb, file=fh)
            fh.flush()

        sys.excepthook = lambda t, v, tb: _log_exc("MAIN", t, v, tb)
        threading.excepthook = lambda args: _log_exc(
            "THREAD %s" % getattr(args.thread, "name", "?"), args.exc_type, args.exc_value, args.exc_traceback)

        if sys.stderr is None or getattr(sys, "frozen", False):
            sys.stderr = fh
    except Exception:  # noqa: BLE001
        pass


def attach_kill_on_close():
    """On Windows, bind this process to a Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE so that
    child processes (ffplay/ffmpeg) are automatically terminated if the app crashes or is force-killed."""
    global _WIN_JOB
    if os.name != "nt" or _WIN_JOB is not None:
        return
    try:
        import ctypes
        from ctypes import wintypes

        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.CreateJobObjectW.argtypes = [wintypes.LPVOID, wintypes.LPCWSTR]
        kernel32.CreateJobObjectW.restype = wintypes.HANDLE
        kernel32.SetInformationJobObject.argtypes = [wintypes.HANDLE, ctypes.c_int, wintypes.LPVOID, wintypes.DWORD]
        kernel32.SetInformationJobObject.restype = wintypes.BOOL
        kernel32.AssignProcessToJobObject.argtypes = [wintypes.HANDLE, wintypes.HANDLE]
        kernel32.AssignProcessToJobObject.restype = wintypes.BOOL
        kernel32.GetCurrentProcess.restype = wintypes.HANDLE

        class _IO_COUNTERS(ctypes.Structure):
            _fields_ = [(n, ctypes.c_uint64) for n in (
                "ReadOperationCount", "WriteOperationCount", "OtherOperationCount",
                "ReadTransferCount", "WriteTransferCount", "OtherTransferCount")]

        class _BASIC_LIMIT(ctypes.Structure):
            _fields_ = [
                ("PerProcessUserTimeLimit", ctypes.c_int64),
                ("PerJobUserTimeLimit", ctypes.c_int64),
                ("LimitFlags", wintypes.DWORD),
                ("MinimumWorkingSetSize", ctypes.c_size_t),
                ("MaximumWorkingSetSize", ctypes.c_size_t),
                ("ActiveProcessLimit", wintypes.DWORD),
                ("Affinity", ctypes.c_size_t),
                ("PriorityClass", wintypes.DWORD),
                ("SchedulingClass", wintypes.DWORD),
            ]

        class _EXTENDED_LIMIT(ctypes.Structure):
            _fields_ = [
                ("BasicLimitInformation", _BASIC_LIMIT),
                ("IoInfo", _IO_COUNTERS),
                ("ProcessMemoryLimit", ctypes.c_size_t),
                ("JobMemoryLimit", ctypes.c_size_t),
                ("PeakProcessMemoryUsed", ctypes.c_size_t),
                ("PeakJobMemoryUsed", ctypes.c_size_t),
            ]

        job = kernel32.CreateJobObjectW(None, None)
        if not job:
            return
        info = _EXTENDED_LIMIT()
        info.BasicLimitInformation.LimitFlags = 0x2000       # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if kernel32.SetInformationJobObject(job, 9, ctypes.byref(info), ctypes.sizeof(info)):
            if kernel32.AssignProcessToJobObject(job, kernel32.GetCurrentProcess()):
                _WIN_JOB = job
    except Exception:  # noqa: BLE001
        pass


# --------------------------------------------------------------------------- Ogg
_REV8 = bytes(int("{:08b}".format(i)[::-1], 2) for i in range(256))


def _ogg_crc(*parts):
    """Ogg CRC (poly 0x04C11DB7, not reflected) computed via zlib.crc32 -> very fast."""
    rev = _REV8
    crc = 0xFFFFFFFF
    for part in parts:
        crc = zlib.crc32(part.translate(rev), crc)
    raw = crc ^ 0xFFFFFFFF
    return (rev[raw & 0xFF] << 24) | (rev[(raw >> 8) & 0xFF] << 16) | (rev[(raw >> 16) & 0xFF] << 8) | rev[raw >> 24]


def opus_packet_samples(pkt):
    """Anzahl Samples (48 kHz) die ein Opus-Paket enthaelt, aus dem TOC-Byte."""
    toc = pkt[0]
    cfg = toc >> 3
    if cfg < 12:
        ms = (10, 20, 40, 60)[cfg & 3]
    elif cfg < 16:
        ms = (10, 20)[cfg & 1]
    else:
        ms = (2.5, 5, 10, 20)[cfg & 3]
    code = toc & 3
    if code == 0:
        frames = 1
    elif code in (1, 2):
        frames = 2
    else:
        frames = (pkt[1] & 0x3F) if len(pkt) > 1 else 1
    return int(ms * 48 * frames)


class OggOpusWriter:
    """Writes Opus packets 1:1 into an Ogg file (headers are created on the first packet)."""

    def __init__(self, path, serial, sample_rate=48000, tags=None, output_gain=0):
        self.tags = tags or {}
        self.fh = open(path, "wb")
        self.serial = serial
        self.rate = sample_rate
        self.output_gain = max(-32768, min(32767, int(output_gain)))
        self.seq = 0
        self.granule = 0
        self.pending = []
        self.packets = 0
        self.started = False

    def _page(self, packets, granule, flags):
        segs = []
        for p in packets:
            n = len(p)
            while n >= 255:
                segs.append(255)
                n -= 255
            segs.append(n)
        hdr = bytearray(b"OggS" + struct.pack("<BBqIIIB", 0, flags, granule, self.serial,
                                              self.seq, 0, len(segs)))
        hdr.extend(segs)
        body = b"".join(packets)
        crc = _ogg_crc(hdr, body)
        struct.pack_into("<I", hdr, 22, crc)
        self.fh.write(hdr)
        self.fh.write(body)
        self.seq += 1

    def add(self, pkt):
        if not self.started:
            channels = 2 if (pkt[0] & 4) else 1
            head = b"OpusHead" + struct.pack("<BBHIhB", 1, channels, 312, self.rate, self.output_gain, 0)
            items = [("%s=%s" % (k, v)).encode("utf-8") for k, v in self.tags.items() if v]
            tags = (b"OpusTags" + struct.pack("<I", 7) + b"AWCTool" + struct.pack("<I", len(items))
                    + b"".join(struct.pack("<I", len(i)) + i for i in items))
            self._page([head], 0, 0x02)
            self._page([tags], 0, 0)
            self.started = True
        self.pending.append(pkt)
        self.packets += 1
        self.granule += opus_packet_samples(pkt)
        if len(self.pending) >= 40:
            self.flush()

    def flush(self):
        if self.pending:
            self._page(self.pending, self.granule, 0)
            self.pending = []

    def close(self):
        if self.started:
            self.flush()
            self._page([], self.granule, 0x04)
        self.fh.close()

    @property
    def seconds(self):
        return self.granule / float(self.rate)


# --------------------------------------------------------------------------- AWC
def headroom_to_opus_gain(headroom):
    """Convert RAGE AWC signed i16 headroom (centibels) to RFC 7845 OpusHead output_gain (Q7.8 dB)."""
    if not headroom:
        return 0
    if headroom >= 32768:
        headroom -= 65536
    return max(-32768, min(32767, int(round(-headroom / 100.0 * 256.0))))


class AwcStream:
    def __init__(self, index, sid, sample_rate, codec):
        self.index = index
        self.id = sid
        self.sample_rate = sample_rate
        self.codec = codec
        self.opus_channels = 2
        self.header_samples = 0     # interleaved sample count from the stream format chunk (0x48)
        self.headroom = 0           # signed i16 centibels from 0x48 / 0x76 (gain = -headroom / 100 dB)
        self.est_seconds = 0.0

    @property
    def codec_name(self):
        return CODEC_NAMES.get(self.codec, "0x%02X" % self.codec)

    @property
    def supported(self):
        return self.codec in SUPPORTED_CODECS

    @property
    def label(self):
        return tr("stream_label", i=self.index, id="%08X" % self.id)


MUSIC_FLAGS = 0x25      # low byte of the header flags of a multichannel (music) AWC
MAX_AWC_HEADER = 4 << 20  # accept large ADAT headers past 64 KiB (up to 4 MiB)


def _chunk_places(head, flags, count, info_off):
    """Where a header may hold the chunks the music is found by: any 4 byte step, and - for a music AWC with an odd
    stream count, whose table does not lie on such a step - the places of its table (behind the stream starts, count + 1
    block numbers and the stream IDs)."""
    places = [range(0x10, info_off - 7, 4)]
    if flags & 0xFF == MUSIC_FLAGS and count & 1:
        places.append(range(20 + 10 * count, info_off - 7, 8))
    return places


class AwcFile:
    """An AWC file: either a standalone file or a slice (base/length) inside a larger
    file, e.g. an RPF archive."""

    def __init__(self, path, base=0, length=None, name=None, fh=None, file_size=None):
        self.path = path
        self.base = base
        total = os.path.getsize(path) if file_size is None else file_size
        self.size = (total - base) if length is None else min(length, total - base)
        self.name = name or os.path.basename(path)
        self.streams = []
        self.tid = None      # track number of a standalone track (one trackid event)
        self.cues = []       # [(seconds, track number)] of a mix (two or more trackid events)
        if fh is not None:
            self._parse_handle(fh)
        else:
            self._parse()

    @property
    def key(self):
        return "%s@%d" % (self.path, self.base)

    # -- header ---------------------------------------------------------------
    def _parse(self):
        with open(self.path, "rb") as f:
            self._parse_handle(f)

    def _parse_handle(self, f):
        f.seek(self.base)
        hdr = f.read(0x10)
        if len(hdr) < 0x10 or hdr[:4] != b"ADAT":
            raise AwcError(tr("err_not_awc"))
        _magic, _ver, flags, count, info_off = struct.unpack("<4sHHII", hdr)
        if info_off < 0x10 or info_off > min(MAX_AWC_HEADER, self.size):
            raise AwcError(tr("err_header"))
        head = hdr + f.read(info_off - 0x10)
        if len(head) < info_off:
            raise AwcError(tr("err_header"))
        for places in _chunk_places(head, flags, count, info_off):
            chunks = {}
            for i in places:
                v = struct.unpack_from("<Q", head, i)[0]
                tag = v >> 56
                off = v & 0xFFFFFFF
                size = (v >> 28) & 0xFFFFFFF
                if tag in BLOCK_CHUNK_TAGS and off >= info_off and off < self.size + 0x10000000:
                    chunks.setdefault(tag, (off, size))
            if 0x48 in chunks and 0x55 in chunks:
                break
        else:
            raise AwcError(tr("err_not_music"))
        f.seek(self.base + chunks[0x48][0])
        fmt = f.read(chunks[0x48][1])
        self.block_count, self.block_size, nch = struct.unpack_from("<III", fmt, 0)
        if nch == 0 or nch > 32 or self.block_size == 0:
            raise AwcError(tr("err_format_chunk"))
        self.data_off = chunks[0x55][0]
        self.data_size = min(chunks[0x55][1], self.size - self.data_off)
        for c in range(nch):
            sid, samples, headroom, sps, codec = struct.unpack_from("<IIhHB", fmt, 12 + 16 * c)
            st = AwcStream(c, sid, sps, codec)
            st.header_samples = samples
            st.headroom = headroom
            self.streams.append(st)
        self.n_blocks = (self.data_size + self.block_size - 1) // self.block_size
        self.truncated = self.data_size < chunks[0x55][1]
        self._estimate(f)
        self._read_cues(f, chunks.get(0xBD))

    def _read_cues(self, f, chunk):
        if not chunk or chunk[1] < 16 or chunk[1] > 0x100000 or chunk[0] + chunk[1] > self.size:
            return
        f.seek(self.base + chunk[0])
        b = f.read(chunk[1])
        ev = []
        for i in range(0, len(b) - 15, 16):
            typ, val, ts, _fl = struct.unpack_from("<IfII", b, i)
            if typ == TRACKID_EVENT and val == val and 0 <= val < 1e7:
                ev.append((ts / 48000.0, int(round(val))))
        if len(ev) == 1:
            self.tid = ev[0][1]
        elif len(ev) >= 2:
            self.cues = ev

    def _estimate(self, f):
        nch = len(self.streams)
        totals = [0] * nch
        need_blocks = any(st.header_samples <= 0 for st in self.streams)
        if need_blocks:
            for b in range(self.n_blocks):
                off = self.data_off + b * self.block_size
                f.seek(self.base + off)
                raw = f.read(0x18 * nch)
                if len(raw) < 0x18 * nch:
                    break
                avail = min(self.block_size, self.data_off + self.data_size - off)
                frac = 1.0 if avail >= self.block_size else avail / float(self.block_size)
                for c in range(nch):
                    totals[c] += struct.unpack_from("<i", raw, 0x18 * c + 0x0C)[0] * frac
        # Opus channel count from the first packet of each stream (avoid reading the whole block)
        blk_len = min(self.block_size, self.data_size)
        hdr_len = 0x18 * nch
        f.seek(self.base + self.data_off)
        hdr = f.read(min(hdr_len, blk_len))
        if len(hdr) >= hdr_len:
            ents = [struct.unpack_from("<i", hdr, 0x18 * c + 4)[0] for c in range(nch)]
            pos = ((hdr_len + 4 * sum(ents)) + 0x7FF) & ~0x7FF
            for c in range(nch):
                st = self.streams[c]
                if ents[c] > 0 and pos + 3 <= blk_len:
                    f.seek(self.base + self.data_off + pos)
                    pkt = f.read(3)
                    if len(pkt) == 3 and struct.unpack_from("<H", pkt, 0)[0] > 0:
                        st.opus_channels = 2 if (pkt[2] & 4) else 1
                st.est_seconds = totals[c] / float(st.sample_rate * st.opus_channels)
                if st.header_samples > 0:   # the format chunk holds the exact length (matches the game's config)
                    st.est_seconds = st.header_samples / float(st.sample_rate * st.opus_channels)
                pos += ents[c] * 0x800
        else:
            for c in range(nch):
                st = self.streams[c]
                st.est_seconds = (st.header_samples if st.header_samples > 0 else totals[c]) / float(
                    st.sample_rate * st.opus_channels)

    # -- extraction -------------------------------------------------------------
    def feed(self, writers, progress=None, cancel=None):
        """Hand the Opus packets of the wanted streams to their writers ({stream_index: OggOpusWriter})."""
        nch = len(self.streams)
        with open(self.path, "rb") as f:
            for b in range(self.n_blocks):
                if cancel and cancel():
                    raise InterruptedError()
                off = self.data_off + b * self.block_size
                f.seek(self.base + off)
                blk = f.read(min(self.block_size, self.data_off + self.data_size - off))
                if len(blk) < 0x18 * nch:
                    break
                ents = [struct.unpack_from("<i", blk, 0x18 * c + 4)[0] for c in range(nch)]
                if any(e < 0 or e > 4096 for e in ents):
                    break  # corrupt block (e.g. truncated file)
                pos = ((0x18 * nch + 4 * sum(ents)) + 0x7FF) & ~0x7FF
                mv = memoryview(blk)
                for c in range(nch):
                    if c in writers:
                        w = writers[c]
                        for e in range(ents[c]):
                            ent = mv[pos + e * 0x800: pos + (e + 1) * 0x800]
                            p = 0
                            while p + 2 <= len(ent):
                                n = struct.unpack_from("<H", ent, p)[0]
                                if n == 0 or p + 2 + n > len(ent):
                                    break
                                w.add(ent[p + 2:p + 2 + n])
                                p += 2 + n
                    pos += ents[c] * 0x800
                if progress:
                    progress((b + 1) / float(self.n_blocks))

    def extract(self, jobs, progress=None, cancel=None, tags=None, apply_headroom=True):
        """jobs: {stream_index: out_path.opus}; tags: optional {stream_index: {"TITLE": ...}} written as
        Opus comments. Returns {stream_index: seconds}."""
        tags = tags or {}
        nch = len(self.streams)
        for idx in jobs:
            if not self.streams[idx].supported:
                raise AwcError(tr("err_codec", c=self.streams[idx].codec_name))
        writers = {
            i: OggOpusWriter(
                p, 0x4157 + i, self.streams[i].sample_rate, tags.get(i),
                output_gain=headroom_to_opus_gain(self.streams[i].headroom) if apply_headroom else 0,
            )
            for i, p in jobs.items()
        }
        ok = False
        try:
            self.feed(writers, progress, cancel)
            ok = True
        finally:
            for w in writers.values():
                w.close()
            if not ok:
                for p in jobs.values():
                    try:
                        os.remove(p)
                    except OSError:
                        pass
        return {i: w.seconds for i, w in writers.items()}


def join_streams(parts, path, cancel=None, apply_headroom=True):
    """Write several streams one after the other into ONE Ogg Opus file (the parts of a talk show).
    parts: [(AwcFile, stream index)]. Returns the length in seconds."""
    for awc, idx in parts:
        if not awc.streams[idx].supported:
            raise AwcError(tr("err_codec", c=awc.streams[idx].codec_name))
    first = parts[0][0].streams[parts[0][1]]
    writer = OggOpusWriter(
        path, 0x4157, first.sample_rate,
        output_gain=headroom_to_opus_gain(first.headroom) if apply_headroom else 0,
    )
    ok = False
    try:
        for awc, idx in parts:
            awc.feed({idx: writer}, cancel=cancel)
        ok = True
    finally:
        writer.close()
        if not ok:
            try:
                os.remove(path)
            except OSError:
                pass
    return writer.seconds


# --------------------------------------------------------------------------- scanner
import hashlib
import json
import time

SCAN_CHUNK = 64 * 1024 * 1024


def _probe_adat(g, pos, container_size):
    """Check whether an AWC header starts at pos. Returns dict(length) or None."""
    g.seek(pos)
    hdr = g.read(0x10)
    if len(hdr) < 0x10 or hdr[:4] != b"ADAT":
        return None
    ver, flags, n, info_off = struct.unpack_from("<HHII", hdr, 4)
    if ver != 1 or not (1 <= n <= 65536) or not (0x10 <= info_off <= min(MAX_AWC_HEADER, container_size - pos)):
        return None
    head = hdr + g.read(info_off - 0x10)
    if len(head) < 0x20:
        return None
    for places in _chunk_places(head, flags, n, min(info_off, len(head))):
        end, found = 0, set()
        for i in places:
            v = struct.unpack_from("<Q", head, i)[0]
            tag, off, size = v >> 56, v & 0xFFFFFFF, (v >> 28) & 0xFFFFFFF
            if tag in BLOCK_CHUNK_TAGS and off >= info_off and pos + off + size <= container_size:
                end = max(end, off + size)
                found.add(tag)
        if 0x48 in found and 0x55 in found:
            break
    return {"length": end or None}


def item_from_awc(awc, ordinal):
    d = {
        "n": ordinal, "name": awc.name, "path": awc.path, "base": awc.base, "length": awc.size,
        "blocks": awc.n_blocks,
        "streams": [{"i": s.index, "id": s.id, "codec": s.codec, "ch": s.opus_channels,
                     "sps": s.sample_rate, "sec": round(s.est_seconds, 2)} for s in awc.streams],
    }
    if awc.tid is not None:
        d["tid"] = awc.tid
    if awc.cues:
        d["cues"] = [[round(t, 2), v] for t, v in awc.cues]
    return d


def scan_container(path, progress=None, cancel=None):
    """Search a file of any size (e.g. an RPF) for AWC headers ('ADAT').
    Returns (items, total_awc); items = music AWCs only (with stream info)."""
    size = os.path.getsize(path)
    base_name = os.path.splitext(os.path.basename(path))[0]
    items, total, last_hit = [], 0, -1
    pos = 0
    with open(path, "rb") as f, open(path, "rb") as g:
        while pos < size:
            if cancel and cancel():
                raise InterruptedError()
            f.seek(pos)
            buf = f.read(SCAN_CHUNK)
            if not buf:
                break
            jumped = False
            i = buf.find(b"ADAT")
            while i != -1:
                a = pos + i
                if a > last_hit:
                    last_hit = a
                    info = _probe_adat(g, a, size)
                    if info is not None:
                        total += 1
                        length = info.get("length")
                        awc = None
                        try:
                            awc = AwcFile(path, a, length, "%s_%d_at_%016X" % (base_name, total, a),
                                          fh=g, file_size=size)
                            items.append(item_from_awc(awc, total))
                        except (AwcError, struct.error, OSError, ValueError):
                            pass  # SFX/speech AWC or corrupt -> not a music stream
                        except Exception as e:  # noqa: BLE001
                            log_exc("scan_container: unexpected error on %s #%d @ 0x%016X (length=%r)"
                                    % (base_name, total, a, length), e)
                        if awc is not None and isinstance(awc.size, int) and awc.size > 4:
                            last_hit = a + awc.size - 1
                            next_at = a + awc.size
                            if next_at >= pos + len(buf):
                                pos = next_at
                                jumped = True
                                break
                            i = buf.find(b"ADAT", next_at - pos)
                            continue
                i = buf.find(b"ADAT", i + 1)
            if not jumped:
                pos += max(1, len(buf) - 3)
            if progress:
                progress(min(1.0, pos / float(size)), len(items), total)
    return items, total


GROUP_GAP = 0x10000   # byte gap between two music AWCs that starts a new group


def add_groups(items):
    """Cluster the AWCs of one archive into groups by their position in the archive.

    Files of one folder are stored back to back, so a new group starts where there is a larger gap
    (>= 64 KiB) or where the running AWC number jumps (a non-music AWC sits in between).
    Sets item["g"] (1-based group number) on every item and returns the number of groups.
    """
    prev = None
    g = 0
    for it in sorted(items, key=lambda x: x["base"]):
        if prev is None or it["base"] - (prev["base"] + (prev["length"] or 0)) >= GROUP_GAP                 or it.get("n", 0) - prev.get("n", 0) != 1:
            g += 1
        it["g"] = g
        prev = it
    return g


def _cache_file(path):
    d = os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~"), "AWC-Tool", "cache")
    os.makedirs(d, exist_ok=True)
    return os.path.join(d, hashlib.sha1(os.path.abspath(path).lower().encode("utf-8")).hexdigest() + ".json")


def scan_container_cached(path, progress=None, cancel=None, use_cache=True):
    st = os.stat(path)
    cf = _cache_file(path)
    if use_cache and os.path.isfile(cf):
        try:
            with open(cf, "r", encoding="utf-8") as fh:
                c = json.load(fh)
            if c.get("size") == st.st_size and c.get("mtime") == int(st.st_mtime) and c.get("v") == 7:
                for it in c["items"]:
                    it["path"] = path          # the archive may have been moved/renamed since the scan
                add_groups(c["items"])
                return c["items"], c["total"], True
        except (OSError, ValueError, KeyError):
            pass
    items, total = scan_container(path, progress, cancel)
    add_groups(items)
    try:
        with open(cf, "w", encoding="utf-8") as fh:
            json.dump({"v": 7, "path": path, "size": st.st_size, "mtime": int(st.st_mtime),
                       "total": total, "items": items}, fh)
    except OSError:
        pass
    return items, total, False


def collect_files(root):
    files = []
    for dp, _dn, fn in os.walk(root):
        for n in fn:
            if os.path.splitext(n)[1].lower() in (".rpf", ".awc"):
                files.append(os.path.join(dp, n))
    files.sort(key=lambda p: p.lower())
    return files


def scan_files(files, progress=None, cancel=None, status=None, use_cache=True):
    """Scan a list of *.rpf (header scan) and *.awc (direct) files.
    Returns a list of containers {"path","kind","items":[...]} (only those with music AWCs)."""
    weight = []
    for p in files:
        try:
            weight.append(max(1, os.path.getsize(p)))
        except OSError:
            weight.append(1)
    tot = float(sum(weight)) or 1.0
    done_w = 0.0
    out = []
    for p, w in zip(files, weight):
        if cancel and cancel():
            raise InterruptedError()
        ext = os.path.splitext(p)[1].lower()
        if status:
            status(tr("st_scanning", p=p))
        base_prog = done_w / tot
        sub = (lambda fr, nm, nt, bp=base_prog, w=w: progress(bp + fr * w / tot, nm, nt)) if progress else None
        items = []
        try:
            if ext == ".rpf":
                items, _total, _cached = scan_container_cached(p, sub, cancel, use_cache)
            else:
                try:
                    items = [item_from_awc(AwcFile(p), 1)]
                except (AwcError, struct.error, OSError, ValueError):
                    pass
        except InterruptedError:
            raise
        except OSError as e:
            if status:
                status(tr("st_scan_error_file", p=p, e=e))
        done_w += w
        if progress:
            progress(done_w / tot, sum(len(c["items"]) for c in out) + len(items), 0)
        if items:
            out.append({"path": p, "kind": ext[1:], "items": items})
    return out


def scan_folder(root, progress=None, cancel=None, status=None, use_cache=True):
    return scan_files(collect_files(root), progress, cancel, status, use_cache)


class AwcRef:
    """Lightweight reference to an AWC (standalone file or slice inside an RPF).
    The actual file is only opened on demand."""

    def __init__(self, item):
        self.item = item
        self.path = item["path"]
        self.base = item["base"]
        self.name = item["name"]
        self.size = item["length"] or 0
        self.n_blocks = item.get("blocks", 0)
        self.key = "%s@%d" % (self.path, self.base)
        self.in_rpf = self.path.lower().endswith(".rpf")
        self.group = item.get("g", 0)
        self.tid = item.get("tid")
        self.cues = [(t, v) for t, v in item.get("cues", [])]
        self.container = os.path.splitext(os.path.basename(self.path))[0]
        self.streams = []
        for si in item["streams"]:
            st = AwcStream(si["i"], si["id"], si["sps"], si["codec"])
            st.opus_channels = si["ch"]
            st.est_seconds = si["sec"]
            self.streams.append(st)
        self._awc = None

    def open(self):
        if self._awc is None:
            if self.item.get("kind") == "speech":
                import awc_speech  # noqa: PLC0415  (awc_speech builds on this module)
                self._awc = awc_speech.SpeechFile(self.path, self.base, self.item["length"], self.name)
            else:
                self._awc = AwcFile(self.path, self.base, self.item["length"], self.name)
        return self._awc

    def extract(self, jobs, progress=None, cancel=None, tags=None):
        return self.open().extract(jobs, progress, cancel, tags)
