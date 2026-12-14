# Things to consider

Follow-up ideas and open questions from the `merge/best-of-both` work (merge plan sections 3–6).
Nothing here blocks the current build; each item either needs real `audio.rpf` data (plan 7.3/7b
on the original machine) or is an optimization rather than a correctness fix.

## 1. Lazy, seek-table-driven packet index for music sub-streams (implemented)

- `MusicOpusPacketSource` now performs a header-and-seek-table pass (`24*n + 4*sum(counts)` bytes per block) plus block 0 on construction, then parses only this sub-stream's `subBlockCount * 2048` slice lazily per block as `HasPacket` / `GetPacketInfo` / `FindPacketIndexForFrame` advances (falling back to eager if any seek table is non-monotonic or `HeaderSamples == 0`).
- `IAwcOpusPacketSource.HasPacket(int)` + `AwcOpusDataProvider` allow sequential playback and seeking without forcing `PacketCount` to parse trailing blocks.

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
