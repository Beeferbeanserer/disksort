# DiskSort

Maps every folder on a drive you pick, biggest first, and lets you drill into each one — like
WizTree's tree, but it opens as its own window and stays out of the way. The arrow beside a folder
opens its subfolders; inside one, the `[N Files in …]` row lists the files sitting directly in that
folder — press its **+** to see each name, extension and size.

![DiskSort](docs/ui-files.png)

## Install

Download `DiskSort.exe` from the [latest release](../../releases/latest) and run it. One ~105 KB
file, no installer, no admin rights, no runtime to download (it uses the .NET Framework that
ships with Windows). The window opens automatically; the scan is read-only, so nothing on your
disk is changed.

## Deleting

Right-click any folder or file for **Delete**. Before it removes anything the app warns you when the
item looks important: Windows system folders and files (`Windows`, `Program Files`, `pagefile.sys`, …)
get a red warning, and game data (`.pak`, `.pkg`, `.ucas`, `.utoc`, `.vpk`, … or anything inside a
Steam/Epic/Riot/Xbox library) gets an amber one. The warning appears in the right-click menu, next to
the Delete button, and again in the confirmation — the file list itself stays clean. Deletes are
permanent — they skip the Recycle Bin.

![Right-clicking a game file](docs/ui-delete.png)

## Updates

The app checks the newest release here on startup and every six hours. When there is something
newer the settings button gets a small orange dot and **Update** replaces **Check** in
Settings → Updates. Nothing is installed unless you click it, and the download is only used if
it matches the SHA-256 published in `update.json`.

## Why it is quick

A scan asks Windows for each folder's entries with `FindFirstFileW`, which returns every name
*and* size in one pass. The usual approach reads a directory and then `stat()`s every file —
1.5 million extra calls on a typical C: drive. And because the HTTP server is plain sockets, the
scan streams progress to the page as it goes.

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
