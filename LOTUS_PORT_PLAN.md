# Multi-game plan: port lotus-lib into the AWC suite

**Goal:** make the AWC suite a multi-game audio tool. Second game family: Warframe /
Soulframe `Cache.Windows` archives, read via a 1:1 C# port of
[lotus-lib](https://github.com/Bitti09/lotus-lib) (Rust, MIT, port of Puxtril/LotusLib C++).
Decided route: **port to C# in the existing 3-part structure** (no second toolchain,
no Rust crate, no Python-first port).

> Naming: lotus-lib's "AWC" is Warframe's own audio container format. It is unrelated to
> the RAGE `ADAT` container this repo's `AwcHeader` parses. Name collision only.

## Architecture: game plugins

The suite is game-agnostic:

- `desktop/src/Awc.Core/Games/` holds the neutral contract only (`AudioCodec`, `IAudioEntry`,
  `IAudioEntryHandle`, `IGameDataArchive`, `IGamePlugin`, `GameRegistry`).
- `desktop/src/Awc.Audio/` and `desktop/src/Awc.Core/Audio/` hold shared audio code
  (Opus/Ogg, WAV headers, loudness, metadata primitives, FFmpeg locator, decoders).
- Each game lives in its own plugin project under `desktop/src/Plugins/<Game>/`.
- Plugins are referenced at build time by the apps/tests and registered once in the app
  composition root (`GameRegistry.Register(new RagePlugin())`). No runtime loader,
  manifest, assembly scanning or versioning.

Third game = new plugin project + app `ProjectReference` + one `GameRegistry.Register` line
+ rebuild; no Core or Audio logic edits.

## 3-part mapping

| lotus-lib module | awc home | Note |
|---|---|---|
| `src/toc` (`Toc`, `Node`, `TocEntry`) | `desktop/src/Plugins/Lotus/Toc/` | Directory-tree TOC of `Cache.Windows`. Parallel to `Plugins/Rage/Rpf/Rpf9TocParser.cs`. |
| `src/cache_pair` | `desktop/src/Plugins/Lotus/` | `.h`/`.f`/`.b` trio reader. Parallel to `Plugins/Rage/Containers/AwcBlockReader.cs`. |
| `src/package` (H/F/B, collection) | `desktop/src/Plugins/Lotus/Package/` | Package trio model + lookup. |
| `src/compression` (oodle, lz, pre/post ensmallening) | `desktop/src/Plugins/Lotus/Compression/` | Oodle via P/Invoke, `liboo2core` user-provided. Same stance as RPF9 cipher material. |
| `lotus-utils-audio` (raw/header) | `desktop/src/Plugins/Lotus/Audio/LotusAudioHeader.cs` | Raw header → neutral `IAudioEntry` implementation. Same job as `Plugins/Rage/Containers/AwcHeader.cs`. |
| `lotus-utils-audio` (`ogg.rs`, `opus.rs`) | `desktop/src/Awc.Core/Audio/OggOpusWriter.cs` | Shared Ogg page / OpusHead writer. One writer, two callers. |
| `lotus-utils-audio` (`to_wav_pcm/adpcm/xwma`, `to_opus`) | `desktop/src/Awc.Audio/` exporters | Map onto `WavWriter.cs` / `WavFormat.cs` + `ExportHelpers.cs`. |
| `lotus-utils-texture` (DDS) | `desktop/src/Plugins/Lotus/Textures/Dds/` | Optional, later. |

## Shared contract (the multi-game seam)

Both readers implement the neutral facade in `Awc.Core.Games`; UI and export code stay
format-agnostic.

```csharp
namespace Awc.Core.Games;

public interface IGameDataArchive : IDisposable
{
    string GameId { get; }                          // "rage" | "warframe"
    IEnumerable<IAudioEntryHandle> EnumerateAudio();
    Stream OpenAudio(IAudioEntryHandle handle);
}

public interface IAudioEntry
{
    string Name { get; }                            // RAGE stream id / Warframe node path
    uint Id { get; }
    AudioCodec Codec { get; }                       // neutral codec family
    string CodecName { get; }
    int SampleRate { get; }
    int Channels { get; }
    uint HeaderSamples { get; }
    short Headroom { get; }
    uint? Peak { get; }
    double EstimatedSeconds { get; }
    IReadOnlyList<AudioRawChunk> RawChunks { get; }
    AudioLoopInfo Loop { get; }
}

public interface IGamePlugin
{
    string GameId { get; }
    string DisplayName { get; }
    IReadOnlyList<string> FileExtensions { get; }
    bool CanOpen(string path);
    IGameDataArchive Open(string path);
}
```

- RAGE adapter: `desktop/src/Plugins/Rage/RagePlugin.cs` + `RageArchive.cs`; it wraps
  `AwcFile` / `AwcBankFile` + `GameDataCatalog`. Codec tags map through `RageCodecMap`.
- Lotus adapter: `desktop/src/Plugins/Lotus/LotusPlugin.cs` + `LotusArchive.cs`; it wraps
  `CachePairReader` + `PackageCollection` and maps Warframe tags onto `AudioCodec`.
- Station, score, RPF9 cipher and pack export code stays RAGE-only in the Rage plugin and
  never goes through the neutral facade.
- `AwcExportMetadata` / `AwcLoudness` consume only `IAudioEntry`; RAGE sidecar export lives
  in `Plugins/Rage/Audio/RageExportMetadata.cs`.

## Codec matrix becomes the shared surface

`Awc.Audio.AwcCodecs` is keyed by neutral `AudioCodec` values. RAGE codec bytes
(`0x00` PCM16, `0x02` F32, `0x0B` Opus, `0x05` XMA2) map in `RageCodecMap`; Warframe format
tags map in `LotusCodecMap`. Both funnel into one `AwcCodecs.Support` matrix and one
`ExportFormat`. xWMA and MS-ADPCM only get wrapped by lotus; decode stays behind the
FFmpeg locator, like codec `0x05` today.

## Port order (mirror lotus module order, parity tests per step)

1. Create `desktop/src/Plugins/Lotus/Awc.Plugin.Lotus.csproj` (refs Core + Audio) and add
   it to `AwcSuite.slnx`, app/test `ProjectReference`s and `GameRegistry.Register`.
2. `Lotus/Toc` — port `toc.rs`, `node.rs`, `toc_entry.rs`. Pure C#, no native deps.
3. `Lotus/Compression` — `OodleNative` P/Invoke + lz + pre/post ensmallening.
   `NativeLibrary.TryLoad` at runtime; clear `NeedsOodle` state in the shared codec matrix.
4. `Lotus/CachePairReader` + package trio.
5. `LotusAudioHeader` implementing `IAudioEntry` + export glue (reuse `WavFormat` /
   `OggOpusWriter` / `AwcLoudness`).
6. `LotusPlugin` / `LotusArchive` implementing the neutral facade + game picker in
   `Tool.MainWindow` (and later Radio).
7. Optional: Warframe playback in Radio, DDS textures, Python extractor parity.

## License / credits

Both MIT. Update `THIRD_PARTY_NOTICES.md` and `CREDITS.md`: Puxtril/LotusLib (C++ original),
ymelois/Bitti09 lotus-lib (Rust port). Oodle `liboo2core` stays user-provided, never bundled —
same legal stance as the RPF9 key material. No game data ships with the tool.
