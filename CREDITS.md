# Credits & Acknowledgments

**AWC-Tool & AWC-Radio (.NET Cross-Platform Desktop Suite — v1.0.0)**

This project is a cross-platform C# / .NET 11 + Avalonia UI + SoundFlow desktop suite built as a fork and continuation of the upstream Python project.

---

## Upstream Project

- **[Albotterin/AWC_from_RPF9_Extractor](https://github.com/Albotterin/AWC_from_RPF9_Extractor)**
  Original AWC-Tool and AWC-Radio implementation, RPF9/AWC binary container analysis, Ogg Opus remuxing, game audio config & score parsing, deterministic UTC radio programme engine, and `AWCPACK1` pack format.

## Format & Research Acknowledgments

- **RPF9 format research** — [vicerpf](https://github.com/0x000NULL/vicerpf) (MIT), [forge9](https://github.com/nineforge0/forge9)
  (MIT), [OpenRage](https://github.com/ragetools/openrage) and **SparkIV** ([reditec/SparkIV](https://github.com/reditec/SparkIV),
  GPL-3.0) were consulted as public format documentation and behavioral references for the table of contents, member
  metadata and payload layout. The RPF9 reader in this repository is an independent implementation; no SparkIV source
  code, data files or key material is bundled, so this repository remains MIT-licensed.
- **OpenVI-CE — GTA6-StringsDatabase** ([github.com/OpenVI-CE-Team/GTA6-StringsDatabase](https://github.com/OpenVI-CE-Team/GTA6-StringsDatabase)) —
  copyright © 2026 OpenVI-CE, all rights reserved. Optional stream names can be imported from a copy of the database
  that **you** provide; no data from it is bundled, mirrored or redistributed by this repository. The tool credits
  and links OpenVI-CE wherever those names appear. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
- **Leonida Project (ItsNotRexed)** — Audio config layout notes and `ttdb_ui.ttpf` UI texture pool documentation.
- **SixFM (jaylikesbunda)** — Inspiration and insight into the game's radio programme and transition rule tables.
- **LotusLib / lotus-lib** — [Puxtril/LotusLib](https://github.com/Puxtril/LotusLib) (C++ original) and [ymelois/lotus-lib](https://github.com/ymelois/lotus-lib) / [Bitti09/lotus-lib](https://github.com/Bitti09/lotus-lib) (Rust port, MIT). The `Awc.Plugin.Lotus` plugin is a C# port of the TOC, cache pair, package trio, compression framing, and raw audio header readers. No game data or Oodle binary is bundled.

## Open-Source Libraries & Technologies (.NET Cross-Platform Suite)

| Component | License | Role |
| :--- | :--- | :--- |
| **[.NET 11](https://dotnet.microsoft.com/)** | MIT | Cross-platform runtime (Windows, macOS, Linux) |
| **[Avalonia UI](https://avaloniaui.net/)** (`12.2.1`) | MIT | Cross-platform desktop UI framework, Fluent Theme, Inter Font, DataGrid |
| **[SoundFlow](https://github.com/LSXPrime/SoundFlow)** (`1.4.2`) & **miniaudio** | MIT | Native in-process audio engine (WASAPI, CoreAudio, PipeWire/PulseAudio/ALSA) |
| **[Concentus](https://github.com/lostromb/concentus)** (`2.2.3`) | BSD-3 | Pure managed in-process Opus decoder |
| **[BCnEncoder.Net](https://github.com/Nominom/BCnEncoder.NET)** (`2.3.0`) | MIT | BC1/BC7 station logo texture decoding |
| **[K4os.Compression.LZ4](https://github.com/MiloszKrajewski/K4os.Compression.LZ4)** (`1.3.10`) | MIT | LZ4 block decompression for Lotus cache pairs |
| **[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet)** (`8.4.2`) | MIT | MVVM source generators |
| **[xUnit.net](https://xunit.net/)** (`2.9.3`) | Apache-2.0 | Unit testing framework |
| **[FFmpeg](https://ffmpeg.org/)** *(optional external)* | LGPL / GPL | Optional FLAC/MP3 conversion & cover-art muxing |
| **Oodle (`liboo2core` / `oo2core_*_win64.dll`)** *(optional user-provided)* | Proprietary | Optional runtime decompression for post-ensmallening Lotus blocks; never bundled |

## License & Legal Notice

- The source code in this repository is licensed under the **MIT License** (see [LICENSE](LICENSE)).
- This repository contains **only source code and documentation** — no game files, archives, logos, or audio are included or distributed.
- Not affiliated with, endorsed by, or connected to Rockstar Games, Take-Two Interactive, or any other publisher.
