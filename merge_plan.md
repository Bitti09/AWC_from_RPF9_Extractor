# Merge Plan: `origin/winui3-net11` + local `stash@{0}` (v2)

**Goals:** max metadata usage · max audio quality · best possible UI · **every field of the AWC/ADAT format** ([03-audio-awc.md](https://github.com/Ahmet-Dedeler/GTA6-Asset-Info/blob/main/structure/03-audio-awc.md))

## Your decisions

| # | Decision |
|---|---|
| 1 | Work on a new branch `merge/best-of-both`. `winui3-net11` is only updated **after you've tested it yourself**. |
| 2 | WAV export defaults to **32-bit float**. |
| 3 | `extract_movies.py` and `spatial_ring.html` are **left out**: never staged or committed, and they stay in the stash. |
| 4 | Read and use every documented AWC field (section 3). |

## 0. Git flow

```mermaid
flowchart LR
  A["origin/winui3-net11 26212ae"] --> B["branch merge/best-of-both"]
  B --> C["stash apply (stash kept)"]
  C --> D["Resolve 8 conflicts"]
  D --> E["AWC full-format work"]
  E --> F["Build and tests green"]
  F --> G["You test"]
  G --> H["Fast-forward winui3-net11"]
```

- The branch starts at the remote tip, so updating `winui3-net11` later is a **fast-forward** and doesn't need a force-push.
- Commits are split by area (merge resolution / AWC reader / audio quality / metadata / UI) so each one is easy to review or revert.
- Nothing is pushed unless you ask.

---

## 1. Conflict resolution (8 files)

| File | Base | Carried over |
|---|---|---|
| `GameDataModels.cs` | Remote | Local `RadioTrackEntry.Key` suffixes (`xN`/`cN`/`sN`) moved onto `Parts`/`Cut`/`Stems`. Local `TrackPart` and `CutStart/End` are dropped and their callers updated. |
| `I18n.cs` | Union | Remote `cue_track` + score names. Local 22 EN/DE keys. |
| `ScoreEngine.cs` | Union | Local `NormalizeGroup` + `ScorePart.Name`. Remote export-tag lines. |
| `RadioIndexLoader.cs` | Remote | (Local's duplicate parsing is dropped.) |
| `AwcPackStore.cs` | Remote | (Remote is a superset.) |
| `AndroidPackExporter.cs` | Remote | Local `InspectPacks` (new/changed/current), a selected-packs export parameter, and the album playlist pack. |
| `ToolMainViewModel.cs` | Local (UI) | Remote metadata/export pass (cues, `_gameTitles`, `CueLabel`, tags, cover, cue-split, chapters, score layout). The score scan switches to `ScoreCatalogBuilder`. |
| `GameDataCatalog.cs` (add/add) | Local superset | Adapters for the remote API used by `ScoreCatalogBuilder`. For functions both sides implement, keep the one that passes the parity tests. |

**Taken as-is:** all other files from section 2 of v1. Local `ScoreScanner.cs` is dropped in favour of `ScoreCatalogBuilder`.

---

## 2. AWC field coverage audit (current code vs spec)

✅ read and used · ⚠️ read but wrong or partial · ❌ not read

### Header & chunk table
| Field | Status | Gap |
|---|---|---|
| `ADAT` magic, stream count, header length | ✅ | — |
| flags `0xFF02/21/25/61 0001` | ⚠️ | Only the low byte is checked (`0x25` music, `0x02` speech). Other flag values are rejected or guessed. |
| Optional tables by flag `0x00400000` / `0x00010000` / `0x00200000` / `0x00040000` | ❌ | `AwcFile` *scans* for chunk tags heuristically (`GetChunkPlaces`) instead of parsing the tables. |
| Per-stream `id:29 \| chunk_count:3` | ⚠️ | Speech ✅. Music doesn't use it. |
| Chunk tag `type:8 \| size:28 \| offset:28` | ✅ | `IsBlockChunkTag` keeps only `48/55/A3/BD`, so all other chunks are thrown away. |

### Chunks
| Chunk | Status | Gap |
|---|---|---|
| `0x55` data, 2 KiB `u16 len + packet` blocks | ✅ | — |
| `0x76` format: samples, rate, headroom | ✅ | — |
| `0x76` loop point / loop begin / loop end / play begin / play end | ❌ | Never read. |
| `0x76` peak (24-byte form) | ❌ | — |
| `0x76` codec `0x1C` | ✅ | Speech only. |
| `0x76` **channels `0x1D`** | ❌ | Speech is hard-coded to mono. |
| `0x76` **20/24-byte forms** | ❌ | `SpeechFile` requires ≥ 29 bytes, so those streams are rejected. |
| `0x48` block count / size / entries | ✅ | — |
| `0x48` entry: id, samples (both channels), gain, rate, codec | ✅ | — |
| `0x48` entry **channels `0x0D`**, `0xFFFF` sentinel | ❌ | Channels are guessed from the Opus TOC stereo bit. |
| Music block header `start_entry` / `subblock_count` | ✅ | — |
| Music block header **`skip_samples` (+0x08) / `block_samples` (+0x0C)** | ❌ (playback) | `Feed` concatenates **every** packet, so packets overlapping between blocks get duplicated. The result is clicks or doubled audio at block boundaries and streams running longer than declared. Only used for length estimates. |
| Per-sub-stream seek table (u32 per 2 KiB block) | ❌ | Skipped over. Seeking is done by packet scanning instead. |
| `0xA3` seek_table | ❌ | Recognised, never parsed. |
| `0x36` peak | ❌ | Discarded. |
| `0xB2` metadata | ❌ | Discarded. |
| `0x5C` animation | ❌ | Discarded. |
| `0xBD` markers `trackid` | ✅ | — |
| `0xBD` `dj` windows | ✅ | `DjMetadataReader`. |
| `0xBD` **`beat`, `intro`, `outro`, region `start`/`end` pairs**, unknown hashes | ❌ / ⚠️ | `beat`, regions and unknown hashes are dropped. |

### Codecs
| Codec id | Status | Gap |
|---|---|---|
| 11 Opus | ✅ | — |
| 0 PCM16 LE | ❌ | Throws `Unsupported codec`. |
| 2 Float32 LE | ❌ | Throws (0.26 % of bytes, 227 streams). |
| 5 XMA2 (32 kHz mono) | ❌ | Throws (1,818 streams). |
| 1 ADPCM | n/a | Not present in this build. Still gets a graceful error. |

---

## 3. AWC full-format work (new, on top of the merge)

### 3a. Reader (`Awc.Core/Containers`)
1. **New `AwcHeader` parser:** flag-driven, reading the extra word, the first-chunk-index table, the `(n+1)` u32 table and the music framing flag. It reads the per-stream `id/chunk_count` and the **full chunk map for every tag**, and keeps the heuristic scan as a fallback (logged).
2. **New `AwcFormatInfo`** for `0x76`: all three size forms (20/24/32). Reads samples, loop point, rate, headroom, loop begin/end, play end, play begin, peak, codec (`0x1C`) and channels (`0x1D`), with the doc's rule that byte `0x13` is *not* the codec for the 32-byte form.
3. **`0x48` entries:** add `Channels` (`0x0D`) and validate the `0xFFFF` sentinel. `OpusChannels` comes from the header; the TOC bit becomes a cross-check only.
4. **Block reader with exact budget/overlap handling** (the spec's algorithm):
   - Apply the `block_samples / channels` frame budget and keep the packet that crosses it.
   - Drop the `skip_samples` prefix when it matches the previous block's tail byte-for-byte, accepting either the raw-frame or the sample interpretation.
   - Handle the shortfall correction.
   - Shared by `AwcFile.Feed`, `MusicOpusPacketSource`, `RawBankOpusPacketSource`, `ScoreCatalogBuilder` and the pack exporter.
5. **Seek tables:** parse the per-sub-stream table + `0xA3` and use them in `FindPacketIndexForFrame` for sample-exact seeking without scanning.
6. **Raw chunks kept:** `0x36` peak, `0xB2` metadata and `0x5C` animation are stored as typed or raw payloads on `AwcStream`. They're shown in the UI and kept for tags; nothing is guessed about the unknown parts.
7. **All markers:** `AwcMarker(NameHash, Name, Value, SampleOffset)` with known names (`trackid`, `beat`, `intro`, `outro`, `start`, `end`, `dj`), region pairing, and unknown hashes resolved through `NameStore`/config strings.

### 3b. Codecs
| Codec | Playback | Export |
|---|---|---|
| Opus | native (unchanged) | bit-exact Ogg passthrough |
| PCM16 | native `ISoundDataProvider` | native WAV/FLAC (lossless, no decode loss) |
| Float32 | native `ISoundDataProvider` | native **32-bit float WAV**, 24-bit FLAC |
| XMA2 | decoded through FFmpeg (RIFF XMA2 wrapper) and cached as float | WAV/FLAC from the decoded float |

When FFmpeg is missing, XMA2 streams show a clear "needs FFmpeg" badge instead of failing.

---

## 4. Max audio quality

- **Bit-exact Opus export:** packets are copied 1:1, headroom goes through OpusHead `output_gain`, pre-skip is correct, and the **final granule position is set to pre-skip + declared sample count** so players trim to the exact `0x48`/`0x76` length (spec: "decoded to the declared lengths after Ogg end trimming").
- **Clean block boundaries:** the budget/overlap reader (3a.4) removes duplicated packets in music, score stems and packs.
- **Float pipeline end to end:** decode, mix, apply headroom and loudness in float. The defaults:
  - **32-bit float WAV**
  - **24-bit FLAC** (FLAC has no float)
  - MP3 at 320k with `-q:a 0`
  - Mixed renders never pass through 16-bit.
- **Lossless sources stay lossless:** PCM16 and Float32 streams are written straight to WAV/FLAC.
- **Exact lengths everywhere:** local `Clip.Frames` truncate/pad, applied to playback, score export and packs alike. Play begin/end from `0x76` trims the output where it's present.
- **Loudness:** the `0x36` / `0x76` peak drives clip-safe gain. It's also written as tags (see 5).
- Keep local music-bed seek sync, DJ quiet-floor ducking and remote `ItemLength`.

## 5. Max metadata usage

| Source field | Where it goes |
|---|---|
| Names (NameStore → SoundtrackAlbum → Credits → game text → config names → `cue_track`) | TITLE / ARTIST / ALBUM / TRACKNUMBER in every format and in packs |
| `trackid` markers | Track numbers, cue-split export, chapters |
| `intro` / `outro` / regions / `dj` windows | Chapters (FLAC/Opus/MP3 via FFMETADATA), **WAV `cue ` + `LIST/adtl` labels**, pack DJ windows, UI timeline |
| `beat` markers | Computed **BPM** tag, beat grid on the UI waveform, Audacity label track in `.lof` exports |
| `0x76` loop begin/end/point | **WAV `smpl` loop chunk**, `LOOPSTART`/`LOOPLENGTH` tags (Opus/FLAC), gapless score/loop playback |
| `0x36` / `0x76` peak | `REPLAYGAIN_TRACK_PEAK` + headroom-based `REPLAYGAIN_TRACK_GAIN` |
| Headroom, codec, channels, sample rate, stream id, bank hash | `COMMENT` / custom `AWC_*` tags (e.g. `AWC_STREAM_ID`, `AWC_HEADROOM`, `AWC_CODEC`) so exports can be traced back to the source |
| `0xB2` metadata / `0x5C` animation | Shown raw (hex + decoded where known) in the info drawer, and kept in the per-stream JSON sidecar |
| Station logo | FLAC/MP3 attached picture, Opus `METADATA_BLOCK_PICTURE`, pack logo |
| Podcast `EpisodeName`, show name, resume position | ALBUM/TITLE, `podcast_memory` |

Plus an optional **`*.awc.json` sidecar** per export with every parsed field, for full traceability.

## 6. Best possible UI

- Local Radio and Tool UIs are the base (themes incl. System, drawer, repeat, prev/next, up-next, live badge, pack picker with new/changed/current, setup empty state).
- **Stream info drawer (Tool):** codec, channels, rate, samples/duration, headroom (dB), peak, loop points, play range, all markers in a table, raw `0xB2`/`0x5C` hex, and the chunk map.
- **Waveform/timeline:** markers drawn by type (trackid, beat grid, intro/outro, regions, DJ windows) plus a loop region. Clicking a marker seeks there.
- **Codec badges and filter** in the stream list: Opus / PCM16 / Float32 / XMA2, with "needs FFmpeg".
- **Export panel:**
  - format and bit depth (default 32f WAV / 24-bit FLAC)
  - split at markers
  - chapters
  - cover art
  - loop chunks
  - ReplayGain
  - JSON sidecar
  - FFmpeg status
- Everything localized in EN and DE.

---

## 7. Verification

1. `dotnet build desktop` with zero errors and zero new warnings.
2. `dotnet test`: `ScoreCatalogTests`, `ExportMetadataTests`, `ParityVerificationTests`, plus **new** tests:
   - `AwcHeader` flag tables (synthetic headers for all 4 flag values)
   - `0x76` 20/24/32-byte forms, including codec at `0x1C` vs `0x13`
   - Budget/overlap block reader: duplicate tail removed, shortfall correction, zero remainder
   - Marker parsing (all 7 names + region pairing)
   - PCM16/Float32 providers produce bit-exact samples
   - WAV `smpl`/`cue `/`LIST` and Ogg final-granule trimming
3. Real-data check on your `audio.rpf`: scan the stream codec counts (expect about 1,818 XMA2 / 227 Float32 / 19 PCM16), check decoded music stems against their declared `0x48` lengths, and compare Ogg durations to the declared sample counts.
4. Handover to you, with a test checklist (playback, seek, loops, every export format, packs twice). After your OK: `git branch -f winui3-net11 merge/best-of-both` (fast-forward).

### 7b. Unknown-field analysis (read-only, runs before the export pipeline is locked)
- **Headroom check:** decode a sample of streams and compare the measured peak with headroom and the `0x36`/`0x76` peak fields, to confirm the sign and scale (currently gain = −headroom/100 dB).
  - The headroom always stays reversible: in Opus `output_gain`, lossless in float WAV, attenuation-only for 24-bit FLAC.
  - The raw value is always written as the `AWC_HEADROOM` tag and in the sidecar.
  - New setting: "Apply AWC headroom" (default on).
- **Field survey:** correlate the `0x00400000` word, the `0xB2` payload and the `0x48` gain-like u16 with container size, data offset, stream count, sample-count sums, CRC and joaat. Anything that matches gets used; the rest is display-only.

> [!WARNING]
> XMA2 decoding depends on FFmpeg's `xma2` decoder. If a stream won't decode, it's marked in the UI and skipped in batch exports instead of failing the whole run.
