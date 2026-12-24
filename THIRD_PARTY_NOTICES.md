# Third-party notices

## RPF9 format research

The RPF9 archive reader was written from public format notes and behavioral references: **vicerpf** (MIT,
https://github.com/0x000NULL/vicerpf), **forge9** (MIT, https://github.com/nineforge0/forge9), **OpenRage**
(https://github.com/ragetools/openrage) and **SparkIV** (GPL-3.0, https://github.com/reditec/SparkIV). SparkIV was used
only as a behavioral reference; its source code, data files and cipher material are not included here, and the reader
is distributed under this repository's MIT license.

## OpenVI-CE - GTA6-StringsDatabase

Optional stream names in AWC-Tool can come from the **GTA6-StringsDatabase** built and maintained by **OpenVI-CE**.

> GTA6-StringsDatabase
> Copyright (c) 2026 OpenVI-CE. All rights reserved.
>
> This database of Grand Theft Auto VI file names was built and is maintained by OpenVI-CE.
> Source: https://github.com/OpenVI-CE-Team/GTA6-StringsDatabase
>
> Any use, copy, mirror, derivative list, dataset or model output that draws on this data must credit
> "OpenVI-CE (GTA6-StringsDatabase)" and link to the source above. The OpenVI-CE header at the top of each data file
> must be kept.

**How this project uses it.** No part of the database is included in this repository, the installers or the release
archives. If you choose **Names → OpenVI-CE names…**, the tool reads the `GTA6/ArchiveItems/audio.txt` of a copy you
obtained yourself, hashes its names to the game's 32-bit sound ids, and stores that derived lookup in your own
`%APPDATA%\AWC-Tool-next\names\openvi-ce.json`. The source URL, the credit and this notice are stored with it, and the
status line and log name OpenVI-CE. Remove that file to delete the import.

OpenVI-CE is not affiliated with, endorsed by or sponsored by Rockstar Games or Take-Two Interactive. Grand Theft
Auto and Grand Theft Auto VI are trademarks of Take-Two Interactive Software, Inc.
