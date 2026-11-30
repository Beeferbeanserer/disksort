# DiskSort

Maps every folder on a drive you pick, biggest first, and lets you drill into each one — like
WizTree's tree, but it opens as its own window and stays out of the way. The arrow beside a folder
opens its subfolders; inside one, the `[N Files in …]` row lists the files sitting directly in that
folder — press its **+** to see each name, extension and size.

![DiskSort](docs/ui-files.png)

## Install

Download `DiskSort.exe` from the [latest release](../../releases/latest) and run it. One ~170 KB
file, no installer, no admin rights, no runtime to download (it uses the .NET Framework that
ships with Windows). The window opens automatically; the scan is read-only, so nothing on your
disk is changed.

## Finding things

The search box covers files as well as folders:

- plain text — `marvel` matches file and folder names
- `*.pak`, `.iso` or `ext:pak,ucas` — by extension
- `type:videos` — a whole file-type group (videos, images, compressed, audio, apps, documents, code)
- `size:>1GB`, `size:<50MB` — by size

They combine, so `type:compressed *.pak size:>5GB` narrows down to the big game archives. The biggest
matches come first with their full path under the name, and the count and total size sit above them.
Clicking a row in **Top File Types** runs the matching `type:` search for you.

![Searching the compressed files](docs/ui-types.png)

## Opening and deleting

Right-click any folder or file for **Open in Explorer** — a file opens in Explorer already selected —
**Copy path**, and **Delete**. Delete sends it to the Recycle Bin unless you turn that off in
Settings → *Delete to the Recycle Bin*; either way you have to empty the Bin to get the space back.
Before it removes anything the app warns you when the
item looks important: Windows system folders and files (`Windows`, `Program Files`, `pagefile.sys`, …)
get a red warning, and game data (`.pak`, `.pkg`, `.ucas`, `.utoc`, `.vpk`, … or anything inside a
Steam/Epic/Riot/Xbox library) gets an amber one. The warning appears in the right-click menu, next to
the Delete button, and again in the confirmation — the file list itself stays clean.

![Right-clicking a game file](docs/ui-delete.png)

## Temp files

The **Temp** tab on the left measures `%TEMP%` and `C:\Windows\Temp` — how many files and how much
space each holds — and **Clean all** empties them behind a confirmation. Files Windows or an app is
currently using are skipped instead of forced, so it is safe to run with programs open, and the
total is refreshed afterwards. Only those two folders are touched, never a folder that merely has
"temp" in its name.

![Temp folders](docs/ui-temp.png)

## Updates

The app checks the newest release here on startup and every six hours. When there is something
newer the settings button gets a small orange dot and **Update** replaces **Check** in
Settings → Updates. Nothing is installed unless you click it, and the download is only used if
it matches the SHA-256 published in `update.json`.

## Reopening is instant

A finished scan is saved to `%LOCALAPPDATA%\DiskSort\scan-<drive>.bin` (about 80 MB for 1.5 million
files). The next launch loads that file instead of walking the drive — under a second instead of ten —
and the footer says which scan is on screen. **Scan Again** re-walks the drive and replaces it.
Deleting a folder or file updates the loaded tree, so the sizes stay right until you rescan.

## Why it is quick

A scan asks Windows for each folder's entries with `FindFirstFileEx` (basic info, large fetch),
which returns every name *and* size in one pass and in far fewer round trips than one entry at a
time. Eight walkers share the drive (more stop helping: a C: scan already burns ~57 seconds of CPU
in NTFS directory queries), so a drive with 1.5 million files takes about 10 seconds here. Names are
kept in a compact in-memory index while scanning, so searching the whole drive for `*.pak` answers
in about 0.2 seconds without reading the disk again. Because the HTTP server is plain sockets, the
scan streams progress to the page as it goes.

## Admin mode: the same scan in about 5 seconds

Started as administrator, DiskSort scans in admin mode automatically. Windows only lets
Administrators read the NTFS master file table — the index where every file name, parent folder and size already lives — so
with it DiskSort skips the folder-by-folder walk entirely: it reads the table straight off the
volume, rebuilds the tree from the parent references, and is done. For 1.5 million files on this PC
that takes **about 5 seconds** (4–9 s, depending on how busy the disk is) against **10 seconds** for
a quiet walk and **25–30 s** while Windows Defender is hammering the drive — which is when the gap
is widest. It is still read-only.

Everything is parsed in parallel across several lanes and the biggest-file list is kept with a
small heap instead of a full sort, which is where most of the seconds went before. Without admin
rights the app still works, it just walks the folders instead.

Both paths produce the same tree. If the table cannot be read or looks wrong — a small sanity check
compares the totals with the volume's used space — the app falls back to the normal walk and says so
in the log. Records whose name or data is split across MFT extension records are merged back before
the tree is built, and a file's size always comes from its unnamed `$DATA` stream, so heavily
fragmented files (`pagefile.sys`, partial downloads) and files with alternate data streams are
counted at their real size. Sparse system files such as `$BadClus` are left out, as every other
disk tool does.

## Duplicates

The **Duplicates** tab compares file contents, not names, and works from the scan already in
memory — the drive is only walked again if it has not been scanned yet. It is read-only until you
delete something.

Files are grouped by size first, so a file with no same-size twin is never opened. Every candidate is
sampled at its start, middle and end (64 KB each), and only files whose samples all match get a full
SHA-256 read, so a group is never reported on a sample alone. 0-byte files are ignored, and unreadable,
vanished and reparse-point files are skipped instead of breaking the run. Hashing runs on background
threads with live progress and a Cancel button, groups appear as soon as they are confirmed, and
cancelling leaves everything untouched. Hashing pauses while a folder scan is running so the scan keeps
its speed.

The minimum size is 1 MB by default (100 KB, 1 MB, 10 MB, 100 MB or all), with file-type, folder and
path filters on the results. Groups are ordered by reclaimable space — `size × (copies − 1)` — and
the first copy in each group is kept. Deleting one copy, or every copy but the kept one, uses the same
Recycle Bin setting and the same Windows/game warnings as the rest of the app; files in use are
skipped and the group and totals update in place, without a rescan.

## Development

```bash
bun run build    # compiles dist/DiskSort.exe with the in-box .NET Framework compiler
bun run start    # build and launch it
```

`src/Program.cs` is the whole server; `public/` is the UI, embedded into the exe at build time
(and served from disk while you develop). The app logs its startup and updates to
`%LOCALAPPDATA%\DiskSort\app.log`.

## Releasing

```bash
bun scripts/release.ts patch "What changed"
```

That bumps the version, rebuilds the exe, publishes a GitHub release with `update.json`, and
commits and pushes the source. The installed app only shows the update button — it installs when
clicked.

`bun scripts/install.ps1` installs `dist/DiskSort.exe` into `%LOCALAPPDATA%\DiskSort` and puts a
shortcut on the desktop.

## Layout

- `src/Program.cs` — the whole backend: sockets, drive list, scan, static assets, update checking
- `public/` — the UI (no build step)
- `scripts/build.ts` — compiles the single file with `csc.exe`
- `scripts/release.ts` — version, build, publish
