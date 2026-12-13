# Unused / missing metadata in `audio.rpf`

Comparison of the Python reference (`extractor/awc_gamedata.py`) against the C# side
(`desktop/`), after the `merge/best-of-both` merge. Three categories: parsers that are
missing, parsed fields nobody reads, and structural asymmetries.

---

## A. Parsers missing in C#

| # | Python | C# status | Impact | Fix size |
|---|--------|-----------|--------|----------|
| A1 | `parse_venues` — `VENUE_PLAYLISTS` → `{name: {songs, jingles}}` | Not ported. `VenuePlaylists` only used to *exclude* objects in `ParsePlaces` (`GameDataCatalog.cs:534`) | Thrillbilly Mud Club playlist never reaches the radio index | ~1 parser + `RadioIndexDocument.Venues` |
| A2 | `parse_clubs` — `CLUB_SETS` → `{name: (DJ, [[layer…] per track])}` | Not ported. `ClubSets` and `ClubMainLayers` referenced **nowhere** in `desktop/src` | Club sets appear only as flat `"set"` tracks in `BuildCatalog` via `ViewLists`; resident DJ name + layer structure lost | ~1 parser + `RadioIndexDocument.Clubs` |
| A3 | `variants()` / `mixes()` in `parse_rules` — walks `TYPE_WEIGHTED` (3), `TYPE_MIX` (22), `TYPE_MIX_BY_NEXT` (23), nested `T_RULES` (31) rows, `F_VARIABLE` (197) conditions | `TypeWeighted` / `TypeRules` declared (`GameDataCatalog.cs:34-37`) but not used in `ParseRules`; only direct `TypeMix` handled | Stations with weighted / condition-gated transitions get an empty or thin `Transitions` table → wrong crossfades in `RadioSchedule.cs:712`, wrong transitions in `AndroidPackExporter.cs:645` | ~1 recursive helper; needs real data to confirm |

---

## B. Parsed fields with no consumer

| # | Field | Parsed at | Read at | Note |
|---|-------|-----------|---------|------|
| B1 | `RadioTrackEntry.CueInSeconds` | `SoundtrackAlbum.cs:229` | UI only (`RadioMainViewModel` drawer) | `RadioSchedule.cs:719` subtracts it in the start calculation — looks like a cue-in point, not the Python's cue-in. Worth verifying against Python. |
| B2 | `RadioTrackEntry.EpisodeName` | `RadioIndexLoader` | nowhere | Dead field |
| B3 | `MenuMusicEntry.Where` (`"Main menu"` / `"Loading screens"`) | `GameDataCatalog.cs:19` (hard-coded) | never | Only `Title` / `Artist` / `StreamIds` consumed (`SoundtrackAlbum.cs:94`, `ScoreCatalogBuilder.cs:1120`) |
| B4 | `AwcItem.Cues`, `.Kind`, `.TrackId` | `AwcScanner.cs:22-27` | `Cues`, `TrackId` yes; `Kind` no | `Kind` never read |
| B5 | `AwcStreamInfo.Codec`, `.SampleRate`, `.Blocks` | `AwcScanner.cs:9-14` | never | Codec counts (≈1,818 XMA2 / 227 Float32 / 19 PCM16) are a "7.3 real-data check" item in `THINGS_TO_CONSIDER.md` |

---

## C. Structural asymmetry (not a regression, kept from Python)

| # | Issue | Detail |
|---|-------|--------|
| C1 | Curve file invisible to every parser except `ParseRules` | The curve meta file has no reference table, so `MetaFile`'s constructor rejects it. `ParseRules` works around this with `ReadIndexObjectsOnly` (`GameDataCatalog.cs:914`). Every other parser (`GetGameFile`, `ParseStations`, …) can never see it. Python has the same shape (`MetaFile` also requires refs), so this is inherited, not new. |
| C2 | `MetaFile` constructor requires a valid ref table | Same root cause as C1. Any future parser that needs index-only files must reimplement the scan. |

---

## Suggested order

1. **A1 + A2** — small, produces user-visible content (Mud Club, club DJ names). Needs a `RadioIndexDocument` model addition.
2. **A3** — changes playback behaviour; confirm against real `audio.rpf` first (relates to `THINGS_TO_CONSIDER.md` §7.3).
3. **B1** — check whether the cue-in handling matches Python; fix only if it diverges.
4. **B2–B5, C1–C2** — cleanup; no user-visible impact.
