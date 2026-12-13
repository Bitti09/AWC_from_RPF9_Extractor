# Unused / missing metadata — Android app

The Android app never reads `audio.rpf`. It reads only **AWCPACK1** archives built by
`desktop/src/Awc.Radio.Engine/Packs/AndroidPackExporter.cs`. So "unused metadata" for Android
means two different things:

- **(A) Pack payload the exporter writes but `Library.kt` never reads** — wasted bytes in every pack.
- **(B) Metadata the exporter never puts into any pack** — either because the C# side never parsed it
  (see `METADATA_UNUSED.md` §A) or because the exporter has no pack kind for it.

The Android reader is `radio/android/java/org/awctool/radio/Library.kt` (`Library.parse`,
`parsePodcasts`, `parsePlaylists`, `parseScores`, `parseNews`, `rules`, `songs`, `tracks`).

---

## A. Written by the exporter, never read by the app

| # | Field | Written at | Read at | Note |
|---|-------|-----------|---------|------|
| A1 | `logo` on station / podcast / playlist entries | `AndroidPackExporter.cs:467,490,500,1278` | `Library.kt` reads it into `Station.logo`; `Logos.kt:29-31` reads the PNG out of the pack at that path | Used |
| A2 | `advert` title (`"t"` in `ads[]`) | `AndroidPackExporter.cs:506-512` | `tracks()` in `Library.kt` reads `t`, `a`, `b` — so titles on ads are read | Not dead |
| A3 | `mix` on score pieces | `AndroidPackExporter.cs:719` | `Library.parseScores` reads `mix` → `ScoreMix.parse` | Used |
| A4 | `bpm` on score pieces | `AndroidPackExporter.cs` (score entry) | `Library.parseScores` reads `bpm` → `group.bpms` | Used |
| A5 | `n` (internal name) on score pieces | `AndroidPackExporter.cs` | `Library.parseScores` reads `n` → `group.internalNames` | Used |
| A6 | `b` (needs music bed) on plain tracks | `AndroidPackExporter.cs:631` | `tracks()` reads `optInt("b")` | Used |
| A7 | `p` (parts) on score pieces | `AndroidPackExporter.cs` | `parseScores` reads `p` | Used |
| A8 | `m` (chapters) on songs | `AndroidPackExporter.cs:600` | `songs()` reads `optJSONArray("m")` | Used |
| A9 | `c` (cue-in) on songs | `AndroidPackExporter.cs:607` | `songs()` reads `optDouble("c")` → `song.cue` | Used |
| A10 | `headroom` / `ch` / `sps` per stream | **not written** into pack JSON | — | See B3 |

**Conclusion for A:** the pack schema and the Kotlin reader are in sync — every field the exporter
writes for stations, podcasts, playlists, news and scores is read back by `Library.kt`. The waste is
in category B, not here.

---

## B. Metadata the exporter never packs

| # | Metadata | Source | Why it's missing | Impact |
|---|----------|--------|------------------|--------|
| B1 | **Venues** (`VENUE_PLAYLISTS`, e.g. Thrillbilly Mud Club) | Python `parse_venues` / `build_venues` | `AndroidPackExporter.BuildJobs` (`AndroidPackExporter.cs:183-288`) only builds jobs for `index.Stations`, `index.Podcasts`, `index.Album`, `index.Jukeboxes`, `index.News`, `index.Scores`. There is no `Venues` member on `RadioIndexDocument` (`GameDataModels.cs:243`) and no `PackKind` for it. | Mud Club recordings never reach Android |
| B2 | **Clubs** (`CLUB_SETS`, resident DJ, per-track layers) | Python `parse_clubs` / `build_clubs` | Same as B1: no `Clubs` member, no `PackKind`. `ClubSets` / `ClubMainLayers` referenced nowhere in `desktop/src`. | Club sets exist on Android only as flat `"set"` tracks inside the catalog (via `ViewLists` in `BuildCatalog`), with the DJ name and layer structure lost |
| B3 | **Stream headroom** (`AwcStreamInfo.Headroom`) | `AwcScanner.cs:14` | Not serialized into pack JSON. `Grep` for `headroom` in `radio/android/` finds only the comment in `OpusDecode.kt:187` — the app assumes 0 and applies no gain. The desktop radio app applies `-Headroom/100 dB` (`RadioMainViewModel.cs:1019`). | Android plays radio at a different loudness than desktop for any track with non-zero headroom |
| B4 | **Codec / sample rate** (`AwcStreamInfo.Codec`, `.SampleRate`) | `AwcScanner.cs:9-14` | Not serialized. The Android `OpusDecode` assumes Opus. | Only matters for the "7.3 real-data check" codec mix (≈1,818 XMA2 / 227 Float32 / 19 PCM16) — non-Opus streams can't be decoded on device |
| B5 | **`MenuMusicEntry.Where`** (`"Main menu"` / `"Loading screens"`) | `GameDataCatalog.cs:19` | Only `Title` / `Artist` / `StreamIds` reach the score cache; `Where` is dropped in `ScoreCatalogBuilder.cs:1120`. | Loading-screen vs main-menu distinction never reaches Android score packs |
| B6 | **Weighted / conditional transitions** (`TYPE_WEIGHTED`, nested `T_RULES`) | Python `parse_rules.variants()` | `ParseRules` doesn't walk them (see `METADATA_UNUSED.md` §A3), so `RulesEntry` (`AndroidPackExporter.cs:649`) writes a thinner `mix` map. `Library.rules()` and `Schedule.mixing()` (`Schedule.kt:382`) read whatever is there. | Android crossfades follow a thinner transition table than the Python reference |
| B7 | **`AwcItem.Kind`** (from scanner) | `AwcScanner.cs:22` | Not serialized. The app classifies via `Schedule.kindOf` (`Schedule.kt:68`) from category + duration instead. | Probably fine — `Kind` is unused on desktop too |

---

## C. Cross-cutting note

The Android app **cannot** see any `audio.rpf`-only metadata. Everything it has arrives through a
pack. So every item in `METADATA_UNUSED.md` §A (venues, clubs, weighted transitions) is doubly
missing on Android: first because the C# never parses it, and second because even if it did there
is no `PackKind` and no Kotlin reader for it. Fixing §A in the exporter is not enough — it needs
`PackKind.Venue` / `PackKind.Club` and matching `Library.parse*` functions.

---

## Suggested order

1. **B3 (headroom)** — a real audible divergence between desktop and Android, small fix (add to pack JSON + `Music.Song`).
2. **B1 + B2 (venues / clubs)** — needs the `METADATA_UNUSED.md` §A1/A2 fix *first*, then a new `PackKind` and Kotlin parser.
3. **B6 (weighted transitions)** — inherits from `METADATA_UNUSED.md` §A3.
4. **B4, B5, B7, A1** — cleanup.
