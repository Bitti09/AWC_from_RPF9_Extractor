# Things to consider

Follow-up ideas and open questions from the `merge/best-of-both` work (merge plan sections 3–6).
Nothing here blocks the current build; each item either needs real `audio.rpf` data (plan 7.3/7b
on the original machine) or is an optimization rather than a correctness fix.

## 1. Lazy, seek-table-driven packet index for music sub-streams

**Status quo.** Opening a music sub-stream for playback or export builds the full packet index
eagerly: `MusicOpusPacketSource` walks *every* block of the AWC and reads each complete block
(typically 512 KiB) to find its 2 KiB sub-blocks and parse every `u16 len + packet` record. I/O
scales with the whole container, per opened stream — an 8-stem piece opened from a large
`audio.rpf` reads the container's blocks eight times (I/O parity with the pre-merge
`AwcStreamOpusPacketSource`).

**What the seek tables make possible.** Each block carries only a small header on top of its
data: 24 bytes per sub-stream plus one u32 per 2 KiB sub-block (the per-sub-stream seek table, a
sample position per sub-block). For a 512 KiB block with a few sub-streams that is a few hundred
bytes — about 0.05 % of the block. A lazy source could index the container by reading *only the
block headers + seek tables* and touch packet bytes on demand, cutting construction I/O by three
orders of magnitude. That is the "sample-exact seeking without scanning" the format spec points
at.

**Why it was not done in the merge work.** Three reasons:

1. The shared budget/overlap rule needs the *previous* block's retained packet bytes for the
   byte-for-byte overlap match, and the budget cut needs the current block's actual packets
   (TOC durations). A lazy source must therefore parse a block on first touch, cache the trim
   decision, and keep one block of retained-tail state — which breaks the provider contract the
   decoders rely on (`PacketCount`, `GetPacketInfo(i)`, binary search over a complete, monotonic
   `SampleStart` index).
2. The emitted (trimmed) timeline the provider exposes is not derivable from the seek table
   alone: the table's positions live on the raw continuous timeline *including* the overlap
   packets that get dropped, and the raw→emitted mapping needs the per-block drop decisions —
   i.e. the packets.
3. Without real `audio.rpf` data, the seek-table semantics (are the u32 positions raw-timeline?)
   cannot be verified; the eager path is provable byte-exact with the synthetic fixtures.

**What exists today instead.** Seeking itself is already O(log n) and never touches packet data
at seek time: the seek tables are parsed and validated (monotonicity) per block, and the
equivalent emitted-position grid bounds `FindPacketIndexForFrame` to a single sub-block. The raw
table entries are exposed for the UI and the `*.awc.json` sidecar. The only residual cost is the
one-time full read at source construction.

**When it is worth doing.** If opening stems on huge archives ever feels slow. Build it together
with the 7.3 real-data check so the raw-vs-emitted position mapping can be validated against
actual files. Sketch: header-only first pass (24·n + 4·Σcnt bytes per block), per-block lazy
parse with a one-block cache, incremental raw→emitted correction, and a fallback to the eager
path when a block's seek table is missing or non-monotonic.

## 2. Venues and clubs on Android: playlist packs

**What was done.** `GameDataCatalog.ParseVenues` / `ParseClubs` (ports of `awc_gamedata.parse_venues` /
`parse_clubs`) run inside `BuildFullRadioIndex` and add the venues of `VENUE_PLAYLISTS` (Thrillbilly Mud Club)
and the sets of `CLUB_SETS` (Jack of Hearts, VYB, The Vault) to `RadioIndexDocument.Stations`, flagged
`IsClubOrMix`. `AndroidPackExporter` writes them as playlist packs of the same name (Python `pack_sources`
lets a name key only one pack, so the venue replaces its station pack), and `Catalog.kt` moves a
`playlistpak`'s station into the on-demand playlists (`Library.Station.fromPlaylistPack`), so the dial is
unchanged.

**Open.** `Python awc_radio.add_venues` also takes the DJ sets out of the "Clubmixes" collection. The desktop
radio index has no "Clubmixes" station (that comes from the Python mix detector in `awc_radio.build_mixes`), so
this port does not prune anything.

## Also verified on `audio.rpf` (7,160 AWC entries: 3,008 music, 4,152 bank)

- **7.3 real-data check**: verified in `69684d0` (7,160/7,160 containers open; 1,818 XMA2 / 227 Float32 / 19 PCM16; 40/40 Ogg final granules match).
- **7b unknown-field analysis**:
  - **Headroom (`0x48` / `0x76`)**: confirmed as signed centibels (`gain = -headroom / 100 dB`). Music streams sit around `-0.5` to `-5.8 dBFS` with headroom from `-190` (`+1.90 dB`) to `+2421` (`-24.21 dB`); 32-bit float WAV preserves positive-gain peaks losslessly.
  - **`0x36` / `0x76` peak**: `0x76` 24-byte `peak` has `0` occurrences in `audio.rpf`; `0x36` (`1,588,850` occurrences) is an even-length `u16` peak-envelope array rather than an IEEE `f32`, so `AwcLoudness.ReplayGainTrackPeak` safely ignores non-float values instead of emitting bogus tags.
  - **`0x00400000` (`ExtraWord`)**: present on `810` bank containers (`0` music), always 16-byte-aligned and smaller than container size (kept display-only).
- **`0xA3` seek-table chunk**: `0` occurrences across all 7,160 AWC entries in `audio.rpf`; `AwcFile` parses and exposes it if present in other archives.
- **Music sub-stream seek tables**: confirmed entries are 48 kHz frame offsets on 960-sample (20 ms Opus) boundaries.
- **XMA2 decode**: verified against FFmpeg 9 in `69684d0` after fixing `XMA2WAVEFORMAT` (`wNumStreams` u16 + `dwChannelMask` at `+2`).
- **Speech play-begin trim**: done in `3a847c4`. The `0x76` `play_begin` is extra Ogg pre-skip for speech too, and granules are scaled to 48 kHz when a stream declares another rate.
