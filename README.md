# DiskSort

Finds every file on a drive you pick and ranks them from biggest to smallest, like WizTree —
but it opens as its own window and stays out of the way.

## Install

Download `DiskSort.exe` from the [latest release](../../releases/latest) and run it. One file,
no installer, no admin rights, nothing to download first. The window opens
automatically; the scan is read-only, so nothing on your disk is changed.

## Updates

The app checks the newest release here on startup and every six hours. When there is something
newer the settings button gets a small orange dot and **Update to x.y.z** appears in
Settings → Updates. Nothing is installed unless you click it, and the download is only used if
it matches the SHA-256 published in `update.json`.

## Development

```bash
bun install      # no dependencies, but keeps bun.lock in sync
bun run dev      # http://127.0.0.1:4817 with reload on file changes
bun run build    # compiles dist/DiskSort.exe
```

The server also takes `DISKSORT_PORT` if 4817 is busy.

## Releasing

```bash
bun scripts/release.ts patch "What changed"
```

That bumps the version, rebuilds the exe, publishes a GitHub release with `update.json`,
commits and pushes the source, and updates the locally installed copy. The installed app picks
the new build up through its own updater.

`bun scripts/install.ps1` installs `dist/DiskSort.exe` into `%LOCALAPPDATA%\DiskSort` and puts a
shortcut on the desktop.

## Layout

- `server.ts` — the whole backend: drive list, streaming scan, static assets, update checking
- `public/` — the UI (no build step)
- `scripts/build.ts` — single-file compile
- `scripts/release.ts` — version, build, publish, update the local install
