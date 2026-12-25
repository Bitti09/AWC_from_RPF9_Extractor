# Multi-Game Plugin Architecture & lotus-lib Integration Plan

## Goal

Make the desktop audio suite game-agnostic so new games can be added as build-time plugins with minimal changes to shared code, make both `Awc.Tool.App` and `Awc.Radio.App` game-agnostic via capability-gated UI, and integrate [Bitti09/lotus-lib](https://github.com/Bitti09/lotus-lib) (Warframe / Soulframe `Cache.Windows` archives, MIT) as a second plugin without duplicating audio, container, or FFmpeg logic.

> Naming note: Warframe's internal audio format is also called "AWC", unrelated to the RAGE `ADAT` container parsed by `AwcHeader`.

## Locked Decisions

| Decision | Choice |
| --- | --- |
| Plugin loading model | Build-time `ProjectReference` + `GameRegistry.Register(...)` (composition roots `App.axaml.cs` and `Awc.Tests` only). |
| UI activation model | Keep rich tabs/panels in `Awc.Tool.App` and `Awc.Radio.App`; gate each surface by `GameCapabilities` `[Flags]` + optional capability interfaces (no separate `Plugins/Rage.UI` project). |
| Refactor scope | Decouple `Awc.Core`, `Awc.Audio`, `Awc.UI.Common`, `Awc.Radio.Engine`, `Awc.Tool.App`, and `Awc.Radio.App` in this wave, then add `Plugins/Lotus`. |
| Large archive I/O | Add progress callback and `CancellationToken` to `IGameDataArchive.EnumerateAudio(...)`, and use sliced/streaming reads in `OpenAudio(...)` instead of forcing a full `MemoryStream`. |
| ViewModel structure | Split `ToolMainViewModel` (~4,600 lines) into capability sub-ViewModels (`ScoreTabViewModel`, `MissionFlowViewModel`, `RawArchiveViewModel`); keep `RadioMainViewModel` lean. |
| Missing Oodle UX | Add `AwcCodecSupport.NeedsOodle` + Settings path picker stored under `AppPaths.ForPlugin("lotus")`; probe standard OS library names plus configured path. Never bundle Oodle. |
| LZ4 decoder | Add `K4os.Compression.LZ4` in `desktop/Directory.Packages.props` (MIT, managed, fast for large caches). |
| Branding & AppData | Rename UI titles to `Game Audio Tool` / `Game Audio Radio` and AppData root from `AWC-Tool-next` to `GameAudioSuite`, with an idempotent one-time migrator copying from `AWC-Tool-next` (and legacy Python `AWC-Tool`). Never delete source folders. Update `CrashLogger` log path to match. |
| Verification guards | Add an architecture guard test forbidding `Awc.Plugin.` references outside `App.axaml.cs` and `Awc.Tests`, plus a minimal `FakeGamePlugin` fixture proving a third game works with zero core/UI edits. |
| Commit granularity | 5 separate green phase commits (0 new warnings under `/opt/dotnet`). |

## Target Dependency Graph

Only composition roots (`Awc.Tool.App/App.axaml.cs`, `Awc.Radio.App/App.axaml.cs`) and `Awc.Tests` reference concrete plugin projects.

- **`Awc.Core`**: neutral contracts (`Games/`), `OggOpusWriter`, `AwcLoudness`, generic `AppPaths` + `AppPaths.ForPlugin(gameId)` + migrator, generic `I18n` + `I18n.Register(gameId, dict)`. Zero plugin refs.
- **`Awc.Audio`**: shared `WavFormat` (PCM16, Float32, MS-ADPCM, xWMA), `AwcCodecs` (incl. `NeedsOodle`), `AwcPcmExporter` / wrapped container helper, `FfmpegLocator`, `AwcOpusDataProvider`, `IGameAudioPlugin`. Zero plugin refs.
- **`Awc.Radio.Engine`**: drops `Awc.Plugin.Rage` ref. Uses neutral radio/pack models plus `IRadioContentProvider` / `IPackExportProvider`. Zero hardcoded GTA strings.
- **`Awc.UI.Common`**: drops `Awc.Plugin.Rage` ref. `LogoBitmapHelper` consumes neutral `DecodedImage`.
- **`Plugins/Rage`**: implements `IGamePlugin`, `IGameAudioPlugin`, and capability interfaces matching its `GameCapabilities` flags. Owns `RageSettings`, RPF9, `AwcFile`/`AwcBankFile`, score/mission/radio builders, TTPF logo extraction, OpenVI/credits import, and AWCPACK1 export.
- **`Plugins/Lotus`**: implements `IGamePlugin`, `IGameAudioPlugin`, and capability flags (`DirectorySource`, `ResurrectDeleted`). Owns `Toc`, `Compression`, `CachePairReader`, `Package`/`PackageCollection`, `LotusAudioHeader`, and `LotusOpusPacketSource`.
- **`Awc.Tool.App` & `Awc.Radio.App`**: base UI hosts all tabs/panels and binds visibility/availability to `ActivePlugin.Capabilities` and optional capability interfaces.

## Capability Flag Matrix

`[Flags] public enum GameCapabilities` in `desktop/src/Awc.Core/Games/GameCapabilities.cs`:

| Flag | Optional Interface | Base UI Surface Activated | Rage | Lotus |
| --- | --- | --- | --- | --- |
| `None` (always on) | `IGamePlugin` + `IGameDataArchive` + `IGameAudioPlugin` | Game picker, Open Files/Folder, Audio Browser, Player, Waveform, Info Drawer, Export | Yes | Yes |
| `DirectorySource` | `CanOpen(dirPath)` + `SourceKind`/`SourceLabel` | Folder-as-archive picker (e.g., `Cache.Windows`) | No | Yes |
| `InteractiveScore` | `IInteractiveScoreProvider` | Tool Tab: Interactive Score & Branches + `ScoreLiveWindow` | Yes | No |
| `MissionFlow` | `IMissionFlowProvider` | Tool Tab: Mission Mixes & Branch Builder + `MissionFlowGraphControl` | Yes | No |
| `RawArchiveBrowser` | `IRawArchiveBrowser` | Tool Tab: Raw Archive Contents (replaces hardcoded RPF9 tab) | Yes | No (optional later) |
| `LiveRadio` | `IRadioContentProvider` | Radio App: Live Stations, EPG, On-Demand, Podcasts, DJ mixing | Yes | No (future: Somachord) |
| `PackExport` | `IPackExportProvider` | Tool Score Packs button & Radio Tab: Android AWCPACK1 Export | Yes | No |
| `LogoExtraction` | `ILogoProvider` | Tool & Radio: Extract Logos button + art resolver | Yes | No |
| `NameImport` | `INameImportProvider` | Tool Names flyout (game config, credits, custom lists, template CSV) | Yes | No |
| `CustomSidecar` | `IExportMetadataProvider` | Extra export tags + JSON sidecar writer | Yes | No |
| `AuxResourceFile` | `AuxResourceLabel` + `AuxFileExtensions` | Optional secondary file picker in Radio Settings (replaces hardcoded `ttdb_ui.ttpf`) | Yes | No |
| `ResurrectDeleted` | Plugin option (`IncludeDeletedEntries`) | Settings checkbox for deleted/replaced cache entries | No | Yes |

## 5-Commit Execution Plan

### Commit 1 — Core Contracts, Neutral Models & `GameAudioSuite` Migrator

Projects touched: `Awc.Core`, `Plugins/Rage`, `Awc.Tests` (update callers to keep solution green if needed).

- Add `desktop/src/Awc.Core/Games/GameCapabilities.cs` with `GameCapabilities` enum, optional capability interfaces, and neutral DTOs (`DecodedImage`, `AudioInfoRow`, `AudioStreamFormat`, `ArchiveBrowseEntry`, `NameImportAction`, `PluginSettingsField`).
- Update `desktop/src/Awc.Core/Games/IGamePlugin.cs`:
  - Add `Capabilities`, `SourceKind` (`File`, `Directory`, `Both`), `SourceLabel`, `CreditsLines`.
  - Broaden `CanOpen(string path)` for both files and directories.
  - Add `GameRegistry.GetCombinedFileExtensions()` and `GameRegistry.FindAllForPath(string path)`.
- Update `desktop/src/Awc.Core/Games/AudioTypes.cs`:
  - Add `GroupPath`, `Title`, `Artist`, `Album`, and `StreamFormat` (`BitsPerSample`, `BlockAlign`, `SamplesPerBlock`, `AverageBytesPerSecond`) to `IAudioEntry`.
  - Update `IGameDataArchive.EnumerateAudio(Action<double, string>? progress = null, CancellationToken cancellationToken = default)`.
  - Add `GetInfoRows(IAudioEntryHandle handle)` and `GetMarkers(IAudioEntryHandle handle)` on `IGameDataArchive` (default empty lists).
- Move neutral domain models from `Plugins/Rage` into `Awc.Core/Games/` (preserving JSON property names so existing caches keep deserializing):
  - `RadioModels.cs` (add `AlbumName` to replace hardcoded `"Grand Theft Auto VI: The Album"`).
  - `ScoreModels.cs`, `MissionModels.cs`, `ArchiveModels.cs`.
- Update `desktop/src/Awc.Core/Storage/AppPaths.cs` and `LegacyDataMigrator.cs`:
  - Rename `NextRoot` to `<AppData>/GameAudioSuite`.
  - Add idempotent one-time migrator copying from `AWC-Tool-next` (preferred) and legacy Python `AWC-Tool`; never delete source folders.
  - Add `AppPaths.ForPlugin(string gameId)` returning `<NextRoot>/plugins/<gameId>/`.
  - Keep only generic settings fields in Core (`LastGameId`, `LastScanPaths`, `OutputFolder`, `AudioDevice`, `Language`, `Theme`, `VerboseLogging`).
  - Move RAGE settings and cache paths into `Plugins/Rage/RageSettings.cs`.
- Update `desktop/src/Awc.Core/Localization/I18n.cs`:
  - Neutralize default shell strings (`tab_streams` -> `"Audio Browser"`, `"Open Files…"`, `"Open Folder…"`, `"Game"`, `"Group by"`).
  - Add `I18n.Register(string gameId, IReadOnlyDictionary<string, string> entries)`.
- Update `RageArchive.OpenAudio` to use streaming/sliced reads instead of forcing a full `MemoryStream`.
- Gate: build with 0 new warnings + `PluginTests` + JSON round-trip test for moved radio models + migrator test.

### Commit 2 — Shared Audio Primitives (`Awc.Audio` & `Awc.Core/Audio`)

Projects touched: `Awc.Audio`, `Awc.Core`, `Plugins/Rage`, `Awc.Tests`.

- Extend `desktop/src/Awc.Audio/WavFormat.cs`:
  - `WriteMsAdpcmHeader(...)` (format tag `0x0002`, 50-byte `fmt `, `samplesPerBlock`, 7 standard MS-ADPCM coefficients).
  - `WriteXwmaHeader(...)` (`RIFF`/`XWMA`, format tag `0x0161`, 18-byte `fmt `, `cbSize = 0`).
  - Keep existing `WriteHeader(...)` for PCM16 (`0x0001`) and Float32 (`0x0003`) — avoids `lotus-lib`'s RIFF size bug (`self.size + 32` instead of `36 + dataBytes`).
- Extend `Awc.Audio/AwcCodecs.cs`:
  - Add `AwcCodecSupport.NeedsOodle`.
  - Add shared `WriteWrappedContainer(...)` / `RiffContainerWriter` reusing `WavFormat` for raw PCM, MS-ADPCM, and xWMA export.
- Update `desktop/src/Awc.Core/Audio/OggOpusWriter.cs`:
  - Add optional `string vendor = "AWCTool"` parameter (preserves RAGE 1:1 output).
- Add `desktop/src/Awc.Audio/IGameAudioPlugin.cs`:
  - `IAwcOpusPacketSource? OpenOpusPackets(IGameDataArchive archive, IAudioEntryHandle handle)`.
  - Optional `Stream? OpenDecodedStream(IGameDataArchive archive, IAudioEntryHandle handle)`.
  - Implement on `RagePlugin`.
- Gate: build with 0 new warnings + `WavFormatTests` + `OggOpusWriterTests`.

### Commit 3 — Decouple `Awc.UI.Common` & `Awc.Radio.Engine`

Projects touched: `Awc.UI.Common`, `Awc.Radio.Engine`, `Plugins/Rage`, `Awc.Tests`.

- `Awc.UI.Common`:
  - Remove `ProjectReference` to `Awc.Plugin.Rage`.
  - Update `LogoBitmapHelper` to accept `Awc.Core.Games.DecodedImage`.
  - Update `CrashLogger` log path to `<AppData>/GameAudioSuite/logs/<AppName>.log`.
- `Awc.Radio.Engine`:
  - Remove `ProjectReference` to `Awc.Plugin.Rage`.
  - Switch `RadioIndexLoader`, `RadioIndexBuilder`, `RadioSchedule`, `OnDemandCatalog`, `SoundtrackAlbum`, `PodcastCatalog`, `DjMetadataReader`, and `AndroidPackExporter` to neutral models + `IRadioContentProvider` / `IPackExportProvider`.
  - Move RAGE-specific builders (`GameConfigReader`, `GameDataCatalog`, `StationLogoCatalog`, `AwcScanner`, `NameStore`, `AwcFile`/`Joaat` DJ parsing, `MenuMusic` lookup, RAGE pack stream extraction) into `Plugins/Rage/RageRadioProvider.cs` and `Plugins/Rage/RagePackProvider.cs`.
  - Replace hardcoded `"Grand Theft Auto VI: The Album"` and `"Rusty Anchor Jukebox"` in `OnDemandCatalog` / `AndroidPackExporter` with `RadioIndexDocument.AlbumName` and provider-supplied dictionary keys.
- Gate: build with 0 new warnings + existing Radio/Pack tests passing.

### Commit 4 — Decouple `Awc.Tool.App` & `Awc.Radio.App` Base UI

Projects touched: `Awc.Tool.App`, `Awc.Radio.App`, `Awc.Tests`.

- `Awc.Tool.App`:
  - Remove all `using Awc.Plugin.Rage.*` outside `App.axaml.cs`.
  - Rename title/branding to `Game Audio Tool`.
  - Add Game picker `ComboBox` (`Auto` + registered `IGamePlugin`s) in top header; persist `LastGameId`.
  - Extract capability sub-ViewModels: `ScoreTabViewModel`, `MissionFlowViewModel`, `RawArchiveViewModel`.
  - Gate Tabs 2, 3, 4 on `HasInteractiveScore`, `HasMissionFlow`, `HasRawArchiveBrowser`.
  - Replace hardcoded `"RPF9:"` / `"Path hash"` labels with generic values from `IRawArchiveBrowser`.
  - Gate toolbar/flyout actions: logo extraction (`HasLogoExtraction`), name import actions (`INameImportProvider.GetActions()`), pack export (`HasPackExport`).
  - Browser tab: generic columns (`Group / Path`, `Title`, `Artist / Meta`, `ID`, `Codec`, `Ch`, `Length`, `Size`); `Group by` selector populated from plugin modes.
  - Info drawer: generic core metadata + dynamic `AudioInfoRow` rows from `archive.GetInfoRows(handle)`.
  - File/folder pickers driven by `GameRegistry.GetCombinedFileExtensions()` / `ActivePlugin.SourceLabel`.
  - Settings window: generic settings, plugin options (including Oodle library path picker for Lotus and `IncludeDeletedEntries`), and merged `CreditsLines`.
- `Awc.Radio.App`:
  - Remove all `using Awc.Plugin.Rage.*` outside `App.axaml.cs`.
  - Rename title/branding to `Game Audio Radio`.
  - Add Game selector filtering `GameRegistry.Plugins` by `GameCapabilities.LiveRadio`.
  - Replace hardcoded `"Select audio.rpf…"` and `"ttdb_ui.ttpf"` labels with `ActivePlugin.SourceLabel` and `IRadioContentProvider.AuxResourceLabel` (hide secondary picker when `AuxResourceFile` flag is absent).
  - Gate `Extract Missing Logos` on `HasLogoExtraction`, `Android Packs` tab on `HasPackExport`, and neutralize loudness normalization label.
- Tests:
  - Architecture guard test scanning `Awc.Core`, `Awc.Audio`, `Awc.Radio.Engine`, `Awc.UI.Common`, `Awc.Tool.App` (excluding `App.axaml.cs`), and `Awc.Radio.App` (excluding `App.axaml.cs`) to ensure no `Awc.Plugin.` references leak back in.
  - Minimal `FakeGamePlugin` fixture proving a third game works with zero core/audio/UI edits.
- Gate: build with 0 new warnings + all tests passing.

### Commit 5 — Port `lotus-lib` into `desktop/src/Plugins/Lotus/`

Projects touched: `desktop/Directory.Packages.props`, `desktop/AwcSuite.slnx`, `desktop/src/Plugins/Lotus/`, `Awc.Tool.App/App.axaml.cs`, `Awc.Tool.App/Awc.Tool.App.csproj`, `Awc.Tests`, `CREDITS.md`, `THIRD_PARTY_NOTICES.md`.

Add `K4os.Compression.LZ4` to `desktop/Directory.Packages.props`. Register `new LotusPlugin()` in `Awc.Tool.App/App.axaml.cs` and `Awc.Tests`.

#### Deduplication Mapping

| lotus-lib file | Action | Target / Reused Symbol | Notes |
| --- | --- | --- | --- |
| `src/toc/{toc,node,toc_entry,statistics}.rs` | Port (idiomatic C#) | `Plugins/Lotus/Toc/` | 96-byte `TocEntry` via `BinaryPrimitives`. Deleted entries (`timestamp == 0`) gated by option bool (no env/CLI sniffing). |
| `src/compression/pre_ensmallening.rs` | Port | `Plugins/Lotus/Compression/PreEnsmalleningDecompressor.cs` | Custom LZ dictionary copy over `Span<byte>`. |
| `src/compression/post_ensmallening.rs` | Port | `Plugins/Lotus/Compression/PostEnsmalleningDecompressor.cs` | 8-byte BE header (`0x80` / low nibble `0x1`), `0x8C` Oodle magic, raw copy, or LZ4. |
| `src/compression/lz.rs` | Port via package | `Plugins/Lotus/Compression/Lz4BlockDecompressor.cs` | Size-prepended LZ4 block decode using `K4os.Compression.LZ4`. |
| `src/compression/oodle.rs` | Port via P/Invoke | `Plugins/Lotus/Compression/OodleNative.cs` | `NativeLibrary.TryLoad` user-provided `liboo2corelinux64.so` / `oo2core_*_win64.dll` / `liboo2coremac64.dylib` + configured path. Return `NeedsOodle` when missing. Never bundle. |
| `src/cache_pair/*.rs` | Port | `Plugins/Lotus/CachePairReader.cs` | Thread-safe `RandomAccess.Read` over `SafeFileHandle` (no `thread_local` map). Auto-detect pre/post-ensmallening. |
| `src/package/*.rs` | Port | `Plugins/Lotus/Package/` | `PackageType` (H/F/B), `LotusPackage`, `LotusPackageCollection`, 14 localization suffixes. |
| `lotus-utils-audio/src/{raw_header,kind,compression_format}.rs` | Port | `Plugins/Lotus/Audio/LotusAudioHeader.cs` | `AudioKind` `0x87` (28B `unknown2`) / `0x8B` (24B). Tags `0x00`/`0x01` PCM, `0x05` ADPCM, `0x07` Opus; PCM with `block_align > 16` promotes to `xWMA`. |
| `lotus-utils-audio/src/header.rs` (`to_wav_pcm`) | SKIP — REUSE | `Awc.Audio.WavFormat` + `AwcPcmExporter` | Also avoids `lotus-lib`'s RIFF size bug (`+32` instead of `+36`). |
| `lotus-utils-audio/src/header.rs` (`to_wav_adpcm`, `to_wav_xwma`) | SKIP — REUSE | `Awc.Audio.WavFormat` (extended in Commit 2) | Shared MS-ADPCM (`0x0002`) and xWMA (`0x0161`) headers. |
| `lotus-utils-audio/src/{ogg,opus}.rs`, `to_opus` | SKIP — REUSE | `Awc.Core.Audio.OggOpusWriter` | Add `LotusOpusPacketSource : IAwcOpusPacketSource` over `block_align` chunks. |
| `lotus-utils-audio/src/utils.rs` (FFmpeg helpers) | SKIP — REUSE | `Awc.Audio.FfmpegLocator` | Single FFmpeg locator and runner. |
| `lotus-utils-audio/src/utils.rs` (manual Opus decode) | SKIP — REUSE | `Awc.Audio.AwcOpusDataProvider` | Existing native Opus decode path. |
| `lotus-utils-texture/*` | Defer (optional) | `Plugins/Lotus/Textures/Dds/` | Future phase; returns neutral `DecodedImage`. |

#### `LotusArchive` F/B Assembly Parity

- **PCM / ADPCM / xWMA**: read `B` then `F`, slice the **last** `header.Size` bytes.
- **Opus**: read `F` first; append `B` only if `F` is missing or length != `header.Size`; slice the **first** `header.Size` bytes.
- Strip `.deleted` suffix as fallback lookup for matching `F`/`B` nodes.
- Update `CREDITS.md` and `THIRD_PARTY_NOTICES.md` (Puxtril/LotusLib, ymelois/Bitti09 lotus-lib, MIT; `K4os.Compression.LZ4`, MIT; Oodle user-provided).

Gate: build with 0 new warnings + synthetic byte-built `LotusTocTests`, `LotusCompressionTests`, `LotusCachePairTests`, and `LotusAudioHeaderTests`.

## Environment & Guardrails

- Toolchain: `export DOTNET_ROOT=/opt/dotnet PATH=/opt/dotnet:$PATH DOTNET_CLI_TELEMETRY_OPTOUT=1` (.NET 11 SDK at `/opt/dotnet`).
- Do **not** touch existing uncommitted edits in `radio/android/java/org/awctool/radio/Library.kt`, `radio/android/java/org/awctool/radio/Music.kt`, or untracked `REDUCE.md`.
- Deferred to original machine (no game archives present here):
  - Real `audio.rpf` parity verification for RAGE extractor and Radio.
  - Real Warframe / Soulframe `Cache.Windows` archive test.
  - Confirming exact Warframe Opus `block_align` packet framing (single packet vs zero-padded/multi-packet) against `OggOpusWriter.OpusPacketSamples`.
