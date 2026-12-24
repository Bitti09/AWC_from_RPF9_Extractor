# AWC Audio Extractor

**Find, play and extract music streams from RAGE-engine `.rpf` archives (RPF9) and `.awc` files – with a simple GUI.**

[← Project overview](../README.md) · 🇩🇪 [Deutsche Version](README.de.md) · 📄 [Technical format notes](docs/FORMAT.md) · ⬇️ [**Download (Releases)**](https://github.com/Albotterin/AWC_from_RPF9_Extractor/releases/latest) · 📻 [AWC Radio](../radio/README.md)

![Main window](docs/screenshots/01-main.png)

---

## Table of contents

1. [What does it do?](#what-does-it-do)
2. [Legal notice – please read](#legal-notice--please-read)
3. [Features](#features)
4. [Screenshots](#screenshots)
5. [Requirements & installation](#requirements--installation)
6. [Usage](#usage)
7. [Output formats and file naming](#output-formats-and-file-naming)
8. [How it works (short version)](#how-it-works-short-version)
9. [Grouping: which files belong together?](#grouping-which-files-belong-together)
10. [Using the code as a library](#using-the-code-as-a-library)
11. [Building a standalone `.exe`](#building-a-standalone-exe)
12. [Languages](#languages)
13. [Limitations](#limitations)
14. [Troubleshooting](#troubleshooting)
15. [Project layout](#project-layout)
16. [Credits](#credits)
17. [License](#license)

---

## What does it do?

Some games built on Rockstar's RAGE engine store their audio in big `audio.rpf` archives. The music is kept in
**AWC** containers (`ADAT` header) inside those archives. The newer **RPF9** archives can't be opened by the usual
RPF7 tools, and their table of contents is encrypted (the .NET desktop reader decrypts it); the Python scanner does
not read it, so the AWC files can't simply be looked up by name.

This tool takes a different route:

1. **It scans the raw archive for AWC headers** (`ADAT`) – no table of contents needed. A 28 GB archive takes
   about 6 minutes on a normal disk; the result is cached, so the next scan is instant.
2. **It recognises the music containers** (multichannel AWC with a *stream-format* chunk) and reads their
   stream IDs, codec, channel layout and duration.
3. **It decodes the container layout** (blocks → per-channel entries → Opus packets) and **rewrites the original
   Opus packets 1:1 into standard Ogg Opus files** – there is *no re-encoding*, so the audio is bit-identical to what
   the game plays.
4. Optionally it **converts to FLAC, WAV or MP3** with ffmpeg, and it can **play any stream directly** from the
   archive, with seek and volume control.
5. Because the archive's table of contents (and with it every file name) is unreadable, it **groups the AWCs by their
   position in the archive** – files of one folder are stored back to back, so a group is typically one radio station
   or one folder. You can **name the groups yourself** (right-click), and the names become export folder names.
6. It can also show an archive **by radio station**: the stations are read from the game's audio config, each with its
   logo and with its songs, **DJ intros and outros**, **adverts**, jingles and talk; the **podcasts** and the **score** follow in
   folders of their own.
7. And it reads the game's **score** – the interactive music that is not stored as finished tracks – and mixes it into
   pieces you can listen to and save (see [The score](#the-score)).
8. Its **archive window** lists what else lies in an RPF9 archive without encryption and saves it (see
   [Archive contents](#archive-contents)).

You can point it at a single `.awc`, a single `.rpf`, or a **whole folder** – it searches all subfolders for
every `.rpf` and `.awc` file and lists all music streams it finds.

> Example run on a 28.5 GB `audio.rpf`: 6,636 AWC headers found, 3,008 of them music containers with
> 3,116 streams (Opus, 48 kHz) ≈ 101 hours of audio ≈ 6 GB as `.opus` files.

## Legal notice – please read

**Please read the full [disclaimer](../DISCLAIMER.md).** In short:

* This repository contains **only source code and documentation**. It contains **no game files, no archives
  and no extracted audio**, and it never will.
* You need to supply your own files, from a game you legally own. What you do with extracted audio is your
  responsibility – the audio is subject to the copyright of its owners. Personal, non-commercial analysis and
  archiving is one thing; redistributing it is generally not allowed.
* This project is **not affiliated with, endorsed by or connected to** Rockstar Games, Take-Two or any other
  publisher. All trademarks belong to their respective owners.

## Features

| | |
|---|---|
| 🔍 **Archive scanning** | Header scan of `.rpf` files of any size (64 MiB read chunks, strict validation, skips over found AWCs). |
| 📂 **Folder mode** | Choose a folder – all subfolders are searched for `*.rpf` and `*.awc`. |
| 🌳 **Tree view** | Container → group → AWC → stream, with stream ID, codec, stereo/mono, duration and size. |
| 🗂 **Groups** | AWCs are clustered by their position in the archive (≈ one folder / radio station each). Right-click a group → **Rename group…**; the name is used for the export folder. |
| 📻 **View by radio station** | Station → category → stream, with the station logo: songs, DJ sets, DJ intros/outros and links, adverts, jingles, DJ talk, music beds, talk shows; plus a group with the podcasts. Extraction writes one folder per station and category. |
| 🎼 **Score** | The interactive music as pieces, grouped by open world, missions, compounds and activities, plus the music in places and of the menu and loading screens; search, listen, save as Opus, write app packs. |
| 🧾 **Archive contents** | zlib files, audio containers, Bink 2 videos and nested archives that lie in an RPF9 archive without encryption: list by archive and type, save. |
| ▶️ **Player** | Play any stream straight from the archive (play/pause/stop, seek bar, volume). Uses `ffplay`. |
| 💾 **Extraction** | Opus (lossless remux), FLAC, WAV (16-bit PCM) or MP3 (320 kbit/s). Select streams, whole AWCs or whole containers. |
| ⏱ **Duration filter** | "Only streams longer than N seconds" – skips the many short snippets. |
| 🛡 **Safety checks** | Estimates output size, warns when the disk is too small, asks before big jobs. |
| ⚡ **Fast** | Pure-Python Ogg muxer with a zlib-based CRC: ~100 MB of Opus in about a second. |
| 🧠 **Scan cache** | Scan results are cached in `%APPDATA%\AWC-Tool\cache` (can be disabled). |
| 🌍 **Multilingual UI** | English and Deutsch, switchable at runtime; easy to add more. |
| ❌ **Cancelable** | Scans and extractions can be cancelled; partial files are removed. |

## Screenshots

**By radio station.** The stations of the game with their logos; here the DJ intros of one station, named after the song
they announce.

![View by radio station](docs/screenshots/09-stations.png)

**Browsing the music containers of an archive.** Multi-stream AWCs (here: 3 stereo streams) expand into their
streams. The selection can be extracted or played.

![Main window](docs/screenshots/01-main.png)

**Groups.** Without a readable table of contents the tool clusters the AWCs by where they sit in the archive.
Each *Group NN* is typically one folder / radio station. Right-click a group to give it a name (here:
"My station name" – the name is stored on your PC and used for the export folder).

![Groups](docs/screenshots/05-groups.png)

**Playing a stream** directly from the archive – here at 44:38 of a two-hour stream, with the seek bar.

![Player](docs/screenshots/02-player.png)

**Extracting** a multi-stream AWC to FLAC, with progress bar, status line and a *Cancel* button.

![Extraction in progress](docs/screenshots/03-extracting.png)

**Language switch** – the same window in German; the whole UI (including tree rows and status line) changes
instantly.

![German UI](docs/screenshots/04-german.png)

**Named stations.** After *Songs from the credits page* every group is named after its radio station and gets its
logo (rows and player); titles, artists and stations are filled in for the streams the list recognises.

![Stations, titles and logos](docs/screenshots/08-main-stations.png)

*The screenshots show station logos and song titles from the game; they are only illustrations of what the tool
reads from your own game files. Nothing from the game is shipped with the tool.*

## Requirements & installation

* **Windows** (the GUI and the packaged `.exe` target Windows; the core modules are plain Python and portable).
* **Python 3 with tkinter** (included in the standard python.org installer; developed and tested with 3.14). No `pip` packages are needed, except **Pillow** (`pip install pillow`) for the optional station logos.
* **ffmpeg + ffplay** – only needed for *playback* and for *FLAC/WAV/MP3* export.
  Opus extraction works without them. Get ffmpeg from <https://ffmpeg.org/download.html> (for example the
  "full build" from gyan.dev) and either put `ffmpeg.exe` and `ffplay.exe` **next to the program** or into your `PATH`.

```bash
git clone https://github.com/Albotterin/AWC_from_RPF9_Extractor.git
cd AWC_from_RPF9_Extractor/extractor
python awc_tool.py
```

On Windows you can also double-click `Start AWC-Tool.bat` in this folder, or take `AWC-Tool.exe` from the
[release zip](https://github.com/Albotterin/AWC_from_RPF9_Extractor/releases/latest) (no Python needed).

## Usage

### GUI

1. Click **Scan folder…** and choose a folder containing `.rpf` / `.awc` files (subfolders are included), or use
   **Open files (AWC/RPF)…** for individual files. You can also pass paths on the command line:
   ```bash
   python awc_tool.py "D:\game\audio.rpf"
   python awc_tool.py "D:\game"            # whole folder
   python awc_tool.py --lang=de            # start in German
   ```
2. Wait for the scan. The progress bar shows how much of the archive has been read and how many music AWCs were
   found so far. Results are cached.
3. **Browse** the tree. Double-click a stream to **play** it (the first play of a stream takes a moment because the
   stream is extracted to a temporary cache first – about a second per 100 MB).
4. **Extract**: select streams, AWCs or a whole container (Ctrl/Shift for multiple), choose a **format** and an
   **output folder**, and click **Extract selected**. **Extract all streams** processes everything in the list.
   *Selected → FLAC* and *Selected → WAV* are one-click shortcuts.
5. Use **Only streams longer than (sec.)** to skip short snippets (e.g. `60` keeps only streams of a minute or more).
### View by radio station

**Group by radio station** is ticked by default. After the scan the tool reads the stations from the audio config at the
start of the archive and looks for the DJ speech between the music banks (some seconds more). Untick it to get the view
by position back.

* Each station has folders for **Songs**, **DJ set**, **DJ intros, outros and links**, **Adverts**, **Station idents and
  jingles**, **DJ talk**, **Show intros and outros**, **Music beds**, **Talk and news** and **Other** (only those it has).
* The **DJ intros and outros** are mono speech lines; they are only listed in this view. A line gets the name of its song
  where the stream ID matches the game's naming pattern; the others are numbered.
* **Adverts** are shared between stations and numbered once for the whole archive (`Advert 001`, …). The config holds no
  product names. Right-click → **Set title / artist…** names one, or list names in
  `%APPDATA%\AWC-Tool\advert_names.json` as `{"<stream ID, hex>": "<name>"}`.
* The **podcasts** stand in a group of their own, **Podcasts**, each with its cover and episodes; extraction writes
  the folders `Podcasts/<name>/`.
* The **score** has a folder of its own, **Score**, built by itself: **Open world**, **Missions**, **Compounds**,
  **Activities**, **Music in places** and **Menu and loading screens**, their sub groups and the pieces (see [The score](#the-score)). The first time it takes a few minutes
  after the stations are there. Double-click listens, **Extract selected** writes
  `Score/<group>/<sub group>/<title>` – for a piece, a sub group or a whole group. A piece is mixed when you play or
  extract it (needs FFmpeg); **Extract all streams** leaves the score out.
* Whatever the config assigns to no station is listed by position under **Not assigned to a station**.

![The score in the view by station](docs/screenshots/11-score-folder.png)

### The score

Besides the folder in the view by station, the button **Score…** opens a window of its own for the game's score, with a
search and the app packs. The game does not store it as finished songs: its
audio config describes **sections** (tempo, instrument layers, which recording each layer plays, looping or once) and how
they follow each other; the recordings lie in sound banks. The tool reads that, finds the banks (a pass over the archive,
a few minutes the first time) and offers **pieces**: a section the game starts by an event, together with those that
follow it by themselves, mixed from their layers with FFmpeg. In the sample archive that is 2,543 pieces, about 33 hours;
974 are at least 30 seconds long.

**Music in places** holds what is no interactive music and no radio either: 113 finished recordings (4.8 hours) of lifts,
hotel lobbies, a minigolf course and other places. They are taken over as they are.

**Menu and loading screens** (in the source after v2.16.0) holds Overmono's *Welcome to Leonida* of the main menu, added
up from its eight layers (needs FFmpeg), and the four tracks of the loading screens: 5 recordings, 16 minutes.

* Groups: **Open world**, **Missions**, **Compounds**, **Activities**, **Music in places**, **Menu and loading screens**, each with sub groups. The names are the developers'
  working names (`CG_RAID_CAUGHT_SHOOTOUT_A`) – there are no official titles, and they may give away the story.
* Double-click listens; **Save** writes `Score/<group>/<sub group>/<title>.opus`; **App packs** writes one `.scorepak`
  per group for [AWC Radio on Android](../radio/README.md#awc-radio-for-android).
* A piece is a **reconstruction**: in the game, layers also come and go with what the player does.

`--score` on the command line opens the window right away. How the data is laid out: [FORMAT.md](docs/FORMAT.md#9-the-score-interactive-music).

### Archive contents

The button **Archive…** lists what lies in an RPF9 archive **in the clear**. Choose the archive and click **Read**; a
large one takes a few minutes the first time, the list is then kept until the archive changes.

* Found: **zlib files**, audio containers (**AWC**), **Bink 2** videos and **nested archives**. They are shown by
  archive and type; the type is guessed from the first bytes (`awc`, `bk2`, `xml`, `txt`, a known tag, else `bin`).
* Select files or whole rows and click **Extract selected**, or **Save all shown**. They are written to
  `<output folder>/RPF/<archive>/…`, zlib files unpacked.
* The archive's **table of contents is encrypted and stays unread, and nothing is decrypted.** So there are no file
  names or folders (a file is named by its position), encrypted files are missing, and a file stored in pieces can
  show up as several. The numbers of declared and found files therefore differ.
* Without the window: `python awc_rpf.py <archive.rpf> [--list] [--fresh]`.

### Names, logos and mixes

6. **Name the groups** (optional): right-click a *Group NN* row → **Rename group…** (e.g. after listening to a few
   tracks). Names are stored in `%APPDATA%\AWC-Tool\group_names.json` and become part of the export folder name.
7. **Names** (optional) – the AWC files only contain 32-bit hash IDs, no names:
   * **Read names from game files** hashes the internal names in the game's own audio config (the zlib part at the
     start of `audio.rpf`) and fills in titles for the streams it recognises (roughly a third of the music streams
     in the sample archive; internal titles only for these, no artists). It also remembers the station names found there and
     offers them in **Rename group…**. With the game's `data.rpf` next to the archive, songs, podcast episodes and the
     parts of the mixes get **title and artist** from the game's own title table (the view by station and the markers show
     them without this button, too).
   * **Songs from the credits page** downloads the soundtrack list of the publisher's public credits page
     (`rockstargames.com/VI/credits`: every station with its songs and artists), hashes the titles the same way the
     game does and sets **title, artist and station** for every stream it recognises (about 660 of the music streams
     in the sample archive; most of the stations are matched almost completely). The station is stored per track
     and used for tags, playlists and as the suggestion in **Rename group…**. If the download fails you can pick
     the page saved from your browser instead. The list is not shipped with the tool and stays on your PC.
     The groups are then **named after their station** automatically (the stations lie in the archive one after the
     other; a group that spans two stations is called `A + B`). Names you set yourself are never overwritten, and
     tracks without a title inherit the station of their neighbours for tags and playlists.
   * **Import names…** reads a CSV/TXT/JSON list (by stream ID or by internal name), **Export name list…** writes
     a template to fill in, and right-click → **Set title / artist…** names a single stream.
   * Named streams get `Artist - Title` file names and Opus/FLAC/MP3 tags on export, plus optional `.m3u8`
     playlists. Names stay on your PC (`%APPDATA%\AWC-Tool\track_names.json`); nothing is shipped with the tool.
8. **Station logos** (optional): while a track plays, the logo of its radio station is shown. The logos are cut out of
   the game's UI texture pool (`data\ttdb\ui\ttdb_ui.ttpf`, next to `audio.rpf`) into `%APPDATA%\AWC-Tool\icons\`; the
   small reader `awc_logos.py` handles exactly these textures (BC1 / BC7 in zlib chunks, nothing is decrypted), so nothing
   has to be downloaded. This happens after a scan; the button **Station logos…** repeats the step. The logos are saved at
   the game's full size (256 × 256). 32 logos and podcast covers are known; the station comes from the credits list (see step 7). Group
   rows get a small logo, and FLAC/MP3 exports carry the logo as cover picture. Nothing from the game is shipped with the
   tool.
9. **Station mixes** (optional): a few very long streams (40-120 min) are whole radio mixes. The game stores a
   `trackid` marker for every track it plays; the tool shows them as chapters under the stream (double-click to play
   from there) and names them when the matching standalone track has a title. Tick **Split station mixes at track
   markers** to also write every chapter as its own file in a `... (tracks)` folder (needs ffmpeg; the cut is a
   stream copy, accurate to the marker). The marker meaning is inferred, see `docs/FORMAT.md`.

### Player controls

| Control | Action |
|---|---|
| ▶ Play / ❚❚ Pause | Start / pause (pausing remembers the position). |
| ■ Stop | Stop and rewind. |
| Seek bar | Drag and release to jump. |
| Volume | Applied when you release the slider. |

### Command line options

```
python awc_tool.py [--lang=en|de] [--score] [folder | file.awc | file.rpf ...]
python awc_tool.py --selftest <report.txt> <file.awc>     # diagnostics (used for the built exe)
```

## Output formats and file naming

| Format | Size (stereo, per hour) | Notes |
|---|---|---|
| **Opus** | ≈ 58 MB | Original packets in an Ogg container – **bit-identical audio, no re-encode**. Plays in VLC, foobar2000, ffmpeg, … |
| FLAC | ≈ 600 MB | Lossless *copy of the decoded* audio (the source is lossy Opus). |
| WAV | ≈ 700 MB | 16-bit PCM, 48 kHz. Very large. |
| MP3 | ≈ 140 MB | 320 kbit/s, re-encoded from the decoded audio. |

> The source audio is lossy (Opus, 128 kbit/s stereo). FLAC/WAV don't add quality – they are for compatibility
> with tools that can't read Opus.

Files are written to `<output folder>/<container name>/<group folder>/<awc name>_stream<N>_<STREAMID>.<ext>`,
for example:

```
AWC-Export/audio/group_04/audio_956_at_000000015034A000_stream0_1D7CA6CC.opus
AWC-Export/audio/group_04_My station name/audio_956_at_000000015034A000_stream0_1D7CA6CC.opus   (after naming the group)
```

* `audio` – name of the `.rpf` the AWC was found in (standalone `.awc` files are written directly into the output folder),
* `group_04` – the group (see [Grouping](#grouping-which-files-belong-together)), plus your own name if you gave one,
* `956` – running number of the AWC header in the archive,
* `000000015034A000` – byte offset of the AWC inside the archive,
* `stream0` / `1D7CA6CC` – stream index and the stream's 32-bit ID (a hash; real names are not stored in the AWC).

In the **view by radio station** the folders are `<output folder>/<container name>/<station>/<category>/`, and the files
are named after what the view shows (`Artist - Title`, `DJ intro - Song (1)`, `Advert 001`). An advert that several of
the chosen stations play is written into each of their folders.

## How it works (short version)

```
audio.rpf (28 GB)
  └─ scan for "ADAT" ──► candidate offsets ──► strict header check ──► AWC at offset X, length L
        └─ read chunk table: 0x48 stream format · 0x55 data · 0xA3 seek table · 0xBD events
              └─ data chunk = blocks of 512 KiB
                    └─ block: channel table · seek tables · 0x800-byte units of [u16 length | Opus packet]*
                          └─ Opus packets ──► Ogg pages (OpusHead/OpusTags + CRC) ──► .opus
                                                  └─ ffmpeg ──► FLAC / WAV / MP3
```

The full byte-level description is in **[docs/FORMAT.md](docs/FORMAT.md)**.
The DJ speech lies in AWCs of another layout (many short lines per file); `awc_speech.py` reads those for the view by
station ([FORMAT.md, section 8](docs/FORMAT.md#8-speech-containers-dj-lines)).

## Grouping: which files belong together?

The RPF9 table of contents can't be read, so the archive doesn't tell us which AWC belongs to which radio station or
folder. The tool uses a **heuristic based on the physical layout**:

* Files of one folder are stored **back to back**; between two folders there is usually a larger gap (and a
  non-music AWC). A new group starts where the gap to the previous music AWC is **≥ 64 KiB** or where the running AWC
  number jumps (= a non-music AWC sits in between).
* In the sample archive this gave **47 groups**.
* Typical group contents: songs (3–5 min), many short voice/jingle snippets, and sometimes a 1–2 hour continuous
  stream. Groups that contain only very short snippets are probably not radio at all.

**What it can't do:** it can't tell you which station a group is (the tool only suggests station names found in
the game config). A group is *probably* one folder, but that is an inference, not a fact. Listen to a few tracks, then name the groups in the tool.
Handy: `Only streams longer than (sec.)` with `90` keeps just the real tracks.

In code: `awc_core.add_groups(items)` sets `item["g"]` (1-based) on the items returned by the scanner.

Where the game's radio config can be read, the [view by radio station](#view-by-radio-station) needs no guessing.

## Using the code as a library

`awc_core.py` has no GUI dependency:

```python
import awc_core as core

# 1) find all music AWCs in an archive (cached on disk)
items, total_awc, from_cache = core.scan_container_cached(r"D:\game\audio.rpf")
print(len(items), "music AWCs of", total_awc, "AWC headers")

# 2) extract every stream of one AWC to .opus files
ref = core.AwcRef(items[0])
jobs = {s.index: f"out_{s.index}_{s.id:08X}.opus" for s in ref.streams if s.supported}
seconds = ref.extract(jobs, progress=lambda f: print(f"{f:.0%}"))   # -> {stream_index: seconds}
```

## Building a standalone `.exe`

```bat
build_exe.bat
```

Run it in this folder. It installs PyInstaller (if needed) and creates `dist\AWC-Tool.exe`. Copy `ffmpeg.exe` and `ffplay.exe` next to
it for playback and conversion. (The `.exe` and ffmpeg are intentionally **not** part of this repository.)

> Antivirus tools sometimes flag PyInstaller one-file executables as false positives. If that bothers you, run
> from source instead.

## Languages

The UI language can be switched with the **Language** box (top right) at any time; the choice is stored in
`%APPDATA%\AWC-Tool\settings.json`. Currently: **English** (default) and **Deutsch**.

To add a language, edit `awc_i18n.py`: add an entry to `LANGUAGES` and a table with the same keys to `STRINGS`
(missing keys fall back to English). Pull requests with translations are welcome.

## Limitations

* **Only Opus (`0x0B`)** is supported: the music containers, in the view by station the DJ speech containers of the
  radio, and for the score the recordings of its sound banks. Other AWC kinds (sound effects, other speech,
  Vorbis/ADPCM/XMA banks, …) are skipped.
* **Adverts have no product names** and some DJ lines no recognised name: the AWCs and the radio config don't hold them.
* The view by station depends on the game's radio config; it was developed with one archive.
* The Python tool does **not parse the RPF9 table of contents** (the .NET desktop reader decrypts it), and RPF9
  stores no plain names either, only path hashes. So the Python tool has **no real file names** – only offsets and
  stream IDs. It relies on the fact that the AWC payloads inside the archive are stored uncompressed and unencrypted.
* **Groups are a layout heuristic** (see above), not real folders; names have to be given by you.
* Developed and tested against the AWC files of **one** RPF9 archive. Other games/versions may use different
  codecs or layouts.
* Durations in the list (marked with `~`) come from the sample count in the stream header. In the sample archive they
  matched the lengths in the game's own audio config within 1 % for 2236 of 2240 streams; the exact length is still
  confirmed after extraction/playback.
* Seeking while playing restarts `ffplay` at the new position (a short gap is normal).
* Playback and FLAC/WAV/MP3 need ffmpeg/ffplay.

## Troubleshooting

| Problem | Fix |
|---|---|
| "ffmpeg missing" warning at start | Put `ffmpeg.exe` and `ffplay.exe` next to the program or into `PATH`. Opus extraction still works. |
| Scanning a big archive is slow | It is disk-bound (≈ 80 MB/s on a hard disk, much faster on an SSD). The result is cached – the second run is instant. |
| I want to rescan | Untick **Use scan cache** (or delete `%APPDATA%\AWC-Tool\cache`). |
| A file says "Not a multichannel music container" | It is an AWC of another kind (SFX/speech) – not supported. |
| Playback has no sound | Check your default audio device; test `ffplay` on its own. |
| Not enough disk space warning | WAV/FLAC are big – use Opus, or filter by duration. |

## Project layout

```
extractor/
  awc_tool.py         GUI (tkinter): tree, player, extraction, language switch
  awc_core.py         AWC parser, RPF scanner, Ogg Opus writer (no GUI dependencies)
  awc_i18n.py         Translations (English, Deutsch) + settings
  awc_names.py        Track/station name store, import/export, tags, playlists
  awc_config.py       Reads internal names from the game's audio config
  awc_credits.py      Parses the public credits page and matches its songs to stream IDs
  awc_icons.py        Optional: cuts the station logos out of the game
  awc_logos.py        Small reader for the logo textures of the game's UI texture pool
  awc_gamedata.py     Reads the radio stations, their playlists and categories from the game's audio config
  awc_speech.py       Reads the DJ speech containers (view by radio station)
  awc_score.py        Reads the score: sections, sound banks, pieces, mixing
  awc_score_ui.py     The score window
  awc_rpf.py          Index of what lies in an RPF9 archive in the clear
  awc_rpf_ui.py       The archive window
  logos/              Pictures drawn for stations the programs invent themselves (make_station_logos.py)
  Start AWC-Tool.bat  Launcher
  build_exe.bat       Builds dist\AWC-Tool.exe with PyInstaller
  docs/FORMAT.md      Technical notes on the AWC/RPF9 layout
  docs/screenshots/   Images used in this README
```

These modules are also the base of [AWC Radio](../radio/README.md), which imports them from this folder.

## Credits

The block layout of AWC music streams was worked out by reading the open-source
[**vgmstream**](https://github.com/vgmstream/vgmstream) code (`awc.c`, `awc_streamfile.h`) and by analysing sample
files; general AWC/RPF knowledge comes from the community, notably
[**CodeWalker**](https://github.com/dexyfex/CodeWalker). Opus is by Xiph.Org / IETF (RFC 6716), Ogg by Xiph.Org
(RFC 3533, RFC 7845). Playback and conversion use [FFmpeg](https://ffmpeg.org/).

The layout of the game's audio config (the name list, the 29-bit stream IDs as `joaat` hashes) follows the notes of
**Leonida** (ItsNotRexed; `docs/audio_config.md`, `docs/audio.md`). The `0xBD` marker
findings in `docs/FORMAT.md` were reported back there.

## License

[MIT](../LICENSE) – applies to the source code in this repository only, not to any game data.
