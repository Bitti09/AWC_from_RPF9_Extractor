# Third-Party Notices

This repository contains MIT-licensed source code and documentation only. No game files,
archives, proprietary keys, or proprietary decompression binaries are distributed.

## Lotus Cache Reader (`desktop/src/Plugins/Lotus/`)

- Based on [Bitti09/lotus-lib](https://github.com/Bitti09/lotus-lib) (fork of
  [ymelois/lotus-lib](https://github.com/ymelois/lotus-lib), MIT License), which in turn
  is based on [Puxtril/LotusLib](https://github.com/Puxtril/LotusLib) (C++ original).
- Uses [K4os.Compression.LZ4](https://github.com/MiloszKrajewski/K4os.Compression.LZ4)
  (`1.3.10`, MIT License) for size-prepended LZ4 block decompression.
- Post-ensmallening Oodle blocks require a **user-provided** Oodle dynamic library
  (`liboo2corelinux64.so`, `oo2core_*_win64.dll`, or `liboo2coremac64.dylib`) loaded at
  runtime via `NativeLibrary.TryLoad`. No Oodle binary is bundled, mirrored, or downloaded.

## OpenVI-CE — GTA6-StringsDatabase

- Copyright © 2026 OpenVI-CE, all rights reserved. Optional stream names may be imported
  from a user-provided local copy; no database content is bundled or redistributed.
