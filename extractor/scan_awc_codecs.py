"""Full scanner for RPF9/AWC archives: lists all AWC codec IDs (music 0x48 & sound banks 0x76)
and other known file format headers across the entire file.

Usage:
    python scan_awc_codecs.py "D:\\path\\to\\audio.rpf"
"""
import collections
import os
import struct
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import awc_core as core

CHUNK = 64 * 1024 * 1024
OTHER_MAGICS = (
    (b"9FPR", "RPF9 archive"),
    (b"RSC8", "RAGE Resource 8"),
    (b"KB2", "Bink 2"),
    (b"BIK", "Bink"),
    (b"OggS", "Ogg"),
    (b"RIFF", "RIFF/WAV"),
    (b"fLaC", "FLAC"),
    (b"BKHD", "Wwise Bank"),
    (b"FSB5", "FMOD Bank"),
    (b"RDS5", "Texture Pool"),
)


def scan(path):
    size = os.path.getsize(path)
    codecs = collections.Counter()
    magics = collections.Counter()
    music_count = 0
    bank_count = 0
    pos = 0
    last_adat = -1
    last_pct = -1
    is_tty = sys.stdout.isatty()
    t0 = time.monotonic()

    print("Scanning %s (%.2f GB)..." % (path, size / 1e9))
    with open(path, "rb") as f, open(path, "rb") as g:
        while pos < size:
            f.seek(pos)
            buf = f.read(CHUNK)
            if not buf:
                break

            for sig, _label in OTHER_MAGICS:
                c = buf.count(sig)
                if c:
                    magics[sig] += c

            idx = buf.find(b"ADAT")
            while idx >= 0:
                at = pos + idx
                if at > last_adat:
                    last_adat = at
                    if idx + 16 <= len(buf):
                        h = buf[idx:idx + 16]
                    else:
                        g.seek(at)
                        h = g.read(16)
                    if len(h) == 16:
                        ver, _flags, n, end = struct.unpack_from("<HHII", h, 4)
                        if ver == 1 and 1 <= n <= 20000 and 32 <= end <= 4 << 20:
                            if idx + end <= len(buf):
                                head = buf[idx:idx + end]
                            else:
                                g.seek(at + 16)
                                head = h + g.read(end - 16)
                            for o in range(16, len(head) - 7, 4):
                                v = struct.unpack_from("<Q", head, o)[0]
                                tag = v >> 56
                                off = v & 0xFFFFFFF
                                sz = (v >> 28) & 0xFFFFFFF
                                if tag == 0x48 and 16 <= sz <= 4096 and at + off + sz <= size:
                                    g.seek(at + off)
                                    d = g.read(sz)
                                    if len(d) >= 28:
                                        ch = struct.unpack_from("<I", d, 8)[0]
                                        if 1 <= ch <= 64 and 12 + ch * 16 <= len(d):
                                            music_count += 1
                                            for c_i in range(ch):
                                                codecs[("music (0x48)", d[12 + c_i * 16 + 12])] += 1
                                    break
                                if tag == 0x76 and 30 <= sz <= 256 and at + off + sz <= size:
                                    g.seek(at + off)
                                    d = g.read(30)
                                    if len(d) == 30:
                                        bank_count += 1
                                        codecs[("bank  (0x76)", d[28])] += 1
                                    break
                idx = buf.find(b"ADAT", idx + 4)

            pos += max(1, len(buf) - 3)
            pct = min(100.0, pos * 100.0 / size)
            dt = max(0.1, time.monotonic() - t0)
            mb_s = (pos / 1e6) / dt
            if is_tty:
                print("\r  %5.1f%%  (%.0f MB/s)  music=%d  banks=%d" % (pct, mb_s, music_count, bank_count),
                      end="", flush=True)
            elif int(pct) // 5 > last_pct or pct >= 100.0:
                last_pct = int(pct) // 5
                print("  %5.1f%%  (%.0f MB/s)  music=%d  banks=%d" % (pct, mb_s, music_count, bank_count),
                      flush=True)

    print("\n\nDone in %.1f s." % (time.monotonic() - t0))
    print("\n=== AWC Codecs (music=%d, banks=%d) ===" % (music_count, bank_count))
    for (kind, cid), cnt in sorted(codecs.items()):
        name = core.CODEC_NAMES.get(cid, "unknown")
        print("  %s  0x%02X (%-12s): %d" % (kind, cid, name, cnt))

    print("\n=== Other Magic Headers ===")
    for sig, label in OTHER_MAGICS:
        if magics[sig]:
            print("  %-6s (%-16s): %d" % (sig.decode("ascii", "replace"), label, magics[sig]))


if __name__ == "__main__":
    if len(sys.argv) < 2:
        print('Usage: python scan_awc_codecs.py "D:\\path\\to\\audio.rpf"')
        sys.exit(1)
    scan(sys.argv[1])
