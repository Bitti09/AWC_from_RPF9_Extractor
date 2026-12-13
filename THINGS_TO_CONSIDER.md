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

## Also open from the same work

- **7.3 real-data check** (original machine): codec counts (≈ 1,818 XMA2 / 227 Float32 /
  19 PCM16), decoded stems vs declared `0x48` lengths, Ogg durations vs declared counts.
- **7b unknown-field analysis**: the headroom sign/scale and the peak-field scale (the
  `REPLAYGAIN_TRACK_PEAK` reading uses float bits with a 0–8 sanity check).
- **XMA2 decode**: the RIFF XMA2 wrapper is per-spec but the FFmpeg decode path is unverified
  end-to-end (no FFmpeg, no real XMA2 stream on the dev machine); it degrades to the
  "needs FFmpeg" badge by design.
- **0xA3 seek-table chunk** is parsed and exposed but not used for seeking — its entry semantics
  are unconfirmed without real data.
- **Speech play-begin trim**: the 0x76 `play_begin` (u8) is applied in the PCM provider path and
  as Ogg pre-skip for music; speech Ogg export trims to the declared sample count / `play_end`
  but not sample-exactly at `play_begin`.
