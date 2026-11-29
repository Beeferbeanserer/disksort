import { dlopen, FFIType, ptr } from "bun:ffi";
import { createHash } from "node:crypto";
import { tmpdir } from "node:os";
import { basename, join } from "node:path";
import { readdir, stat, statfs, writeFile } from "node:fs/promises";
import htmlPage from "./public/index.html" with { type: "text" };
import appJs from "./public/app.js" with { type: "text" };
import styles from "./public/style.css" with { type: "text" };

const PORT = Number(process.env.DISKSORT_PORT ?? 4817);
const TOP_N = 5000;
const DIR_WORKERS = 24;
const STAT_BATCH = 32;

const APP_ID = "disksort";
const VERSION = "1.0.4";
const REPO = "Beeferbeanserer/disksort";
const RELEASES_URL = `https://github.com/${REPO}/releases`;
const UPDATE_MANIFEST =
  process.env.DISKSORT_UPDATE_URL?.trim() ||
  `https://github.com/${REPO}/releases/latest/download/update.json`;
const UPDATE_EVERY_MS = 6 * 60 * 60 * 1000;

export type Drive = { id: string; label: string; total: number; free: number };
export type FileRec = { name: string; path: string; size: number; mtime: number };
type Progress = { files: number; bytes: number; dirs: number; errors: number; ms: number };

export type ScanResult = {
  drive: Drive;
  files: FileRec[];
  totalFiles: number;
  totalBytes: number;
  directories: number;
  errors: number;
  symlinks: number;
  durationMs: number;
  finishedAt: number;
};

/* ---------------------------------------------------------------- drives -- */

let driveCache: { at: number; drives: Drive[] } | null = null;

function winRoot(id: string): string {
  return id.endsWith("\\") ? id : `${id}\\`;
}

async function probeWindowsDrive(letter: string): Promise<Drive | null> {
  try {
    const info = await statfs(winRoot(letter));
    const total = info.blocks * info.bsize;
    if (!total) return null;
    return {
      id: letter,
      label: "Local Disk",
      total,
      free: info.bavail * info.bsize,
    };
  } catch {
    return null;
  }
}

type WinApi = {
  symbols: {
    GetLogicalDrives: () => number;
    GetDriveTypeW: (root: unknown) => number;
    GetDiskFreeSpaceExW: (
      root: unknown,
      freeToCaller: unknown,
      total: unknown,
      totalFree: unknown,
    ) => number;
    GetVolumeInformationW: (
      root: unknown,
      name: unknown,
      nameSize: number,
      serial: unknown,
      maxComponent: unknown,
      flags: unknown,
      fsName: unknown,
      fsNameSize: number,
    ) => number;
  };
};

let winApi: WinApi | null | undefined;

/** kernel32 directly, so listing drives never opens a console window. */
function windowsApi(): WinApi | null {
  if (winApi !== undefined) return winApi;
  try {
    winApi = dlopen("kernel32.dll", {
      GetLogicalDrives: { returns: FFIType.u32, args: [] },
      GetDriveTypeW: { returns: FFIType.u32, args: [FFIType.ptr] },
      GetDiskFreeSpaceExW: {
        returns: FFIType.i32,
        args: [FFIType.ptr, FFIType.ptr, FFIType.ptr, FFIType.ptr],
      },
      GetVolumeInformationW: {
        returns: FFIType.i32,
        args: [
          FFIType.ptr,
          FFIType.ptr,
          FFIType.u32,
          FFIType.ptr,
          FFIType.ptr,
          FFIType.ptr,
          FFIType.ptr,
          FFIType.u32,
        ],
      },
    }) as unknown as WinApi;
  } catch {
    winApi = null;
  }
  return winApi;
}

function utf16Path(letter: string): Buffer {
  return Buffer.from(`${letter}:\\\0`, "utf16le");
}

function windowsDrivesFromApi(): Drive[] {
  const api = windowsApi();
  if (!api) return [];

  let mask = 0;
  try {
    mask = api.symbols.GetLogicalDrives();
  } catch {
    return [];
  }

  const nameBuffer = new Uint16Array(261);
  const serial = new Uint32Array(1);
  const maxComponent = new Uint32Array(1);
  const flags = new Uint32Array(1);
  const fileSystem = new Uint16Array(32);
  const freeToCaller = new BigInt64Array(1);
  const total = new BigInt64Array(1);
  const totalFree = new BigInt64Array(1);
  const drives: Drive[] = [];

  for (let index = 0; index < 26; index++) {
    if (!(mask & (1 << index))) continue;
    const letter = String.fromCharCode(65 + index);
    const root = utf16Path(letter);

    let probe = 0;
    try {
      probe = api.symbols.GetDiskFreeSpaceExW(
        ptr(root),
        ptr(freeToCaller),
        ptr(total),
        ptr(totalFree),
      );
    } catch {
      continue;
    }
    if (!probe || !total[0]) continue;

    let label = "";
    try {
      const named = api.symbols.GetVolumeInformationW(
        ptr(root),
        ptr(nameBuffer),
        nameBuffer.length,
        ptr(serial),
        ptr(maxComponent),
        ptr(flags),
        ptr(fileSystem),
        fileSystem.length,
      );
      if (named) {
        for (const code of nameBuffer) {
          if (!code) break;
          label += String.fromCharCode(code);
        }
      }
    } catch {
      label = "";
    }

    drives.push({
      id: `${letter}:`,
      label: label || "Local Disk",
      total: Number(total[0]),
      free: Number(totalFree[0]),
    });
  }

  return drives;
}

async function windowsDrives(): Promise<Drive[]> {
  const listed = windowsDrivesFromApi();
  if (listed.length) return listed.sort((a, b) => a.id.localeCompare(b.id));

  const probed: Drive[] = [];
  for (const letter of "CDEFGHIJKLMNOPQRSTUVWXYZAB") {
    const drive = await probeWindowsDrive(letter);
    if (drive) probed.push(drive);
  }
  return probed.sort((a, b) => a.id.localeCompare(b.id));
}

async function posixDrives(): Promise<Drive[]> {
  const roots = ["/"];
  try {
    for (const entry of await readdir("/Volumes")) roots.push(join("/Volumes", entry));
  } catch {
    // Not macOS, or no volumes to list.
  }
  const drives: Drive[] = [];
  for (const root of roots) {
    try {
      const info = await statfs(root);
      const total = info.blocks * info.bsize;
      if (!total) continue;
      drives.push({ id: root, label: root, total, free: info.bavail * info.bsize });
    } catch {
      // Skip unreadable mount points.
    }
  }
  return drives;
}

async function getDrives(): Promise<Drive[]> {
  if (driveCache && Date.now() - driveCache.at < 30_000) return driveCache.drives;
  const drives = process.platform === "win32" ? await windowsDrives() : await posixDrives();
  driveCache = { at: Date.now(), drives };
  return drives;
}

/* ------------------------------------------------------------- top-N heap -- */

function siftDown(heap: FileRec[], index: number): void {
  const n = heap.length;
  let i = index;
  for (;;) {
    let smallest = i;
    const left = i * 2 + 1;
    const right = left + 1;
    if (left < n && heap[left].size < heap[smallest].size) smallest = left;
    if (right < n && heap[right].size < heap[smallest].size) smallest = right;
    if (smallest === i) return;
    [heap[i], heap[smallest]] = [heap[smallest], heap[i]];
    i = smallest;
  }
}

function offer(heap: FileRec[], rec: FileRec): void {
  if (heap.length < TOP_N) {
    heap.push(rec);
    let i = heap.length - 1;
    while (i > 0) {
      const parent = (i - 1) >> 1;
      if (heap[parent].size <= heap[i].size) break;
      [heap[parent], heap[i]] = [heap[i], heap[parent]];
      i = parent;
    }
    return;
  }
  if (rec.size > heap[0].size) {
    heap[0] = rec;
    siftDown(heap, 0);
  }
}

/* ------------------------------------------------------------------ scan -- */

export async function scanDrive(
  drive: Drive,
  isCancelled: () => boolean,
  onProgress: (progress: Progress) => void,
): Promise<ScanResult> {
  const root = process.platform === "win32" ? winRoot(drive.id) : drive.id;
  const heap: FileRec[] = [];
  const queue: string[] = [root];
  const seen = new Set<string>();
  let active = 0;
  let totalFiles = 0;
  let totalBytes = 0;
  let directories = 0;
  let errors = 0;
  let symlinks = 0;
  let lastEmit = 0;
  const started = performance.now();

  const emit = (force = false): void => {
    const now = performance.now();
    if (!force && now - lastEmit < 120) return;
    lastEmit = now;
    onProgress({
      files: totalFiles,
      bytes: totalBytes,
      dirs: directories,
      errors,
      ms: Math.round(now - started),
    });
  };

  const statFile = async (full: string): Promise<void> => {
    try {
      const info = await stat(full);
      totalFiles++;
      totalBytes += info.size;
      offer(heap, {
        name: basename(full),
        path: full,
        size: info.size,
        mtime: Math.round(info.mtimeMs),
      });
    } catch {
      errors++;
    }
  };

  const processDir = async (dir: string): Promise<void> => {
    const key = process.platform === "win32" ? dir.toLowerCase() : dir;
    if (seen.has(key)) return;
    seen.add(key);

    let entries;
    try {
      entries = await readdir(dir, { withFileTypes: true });
    } catch {
      errors++;
      return;
    }
    directories++;

    const files: string[] = [];
    for (const entry of entries) {
      if (entry.isSymbolicLink()) {
        symlinks++;
        continue;
      }
      if (entry.isDirectory()) queue.push(join(dir, entry.name));
      else if (entry.isFile()) files.push(join(dir, entry.name));
    }

    for (let i = 0; i < files.length; i += STAT_BATCH) {
      if (isCancelled()) return;
      await Promise.all(files.slice(i, i + STAT_BATCH).map(statFile));
      emit();
    }
  };

  const worker = async (): Promise<void> => {
    while (!isCancelled()) {
      const dir = queue.pop();
      if (dir === undefined) {
        if (active === 0) return;
        await Bun.sleep(1);
        continue;
      }
      active++;
      await processDir(dir);
      active--;
      emit();
    }
  };

  await Promise.all(Array.from({ length: DIR_WORKERS }, () => worker()));
  emit(true);
  heap.sort((a, b) => b.size - a.size);

  return {
    drive,
    files: heap,
    totalFiles,
    totalBytes,
    directories,
    errors,
    symlinks,
    durationMs: Math.round(performance.now() - started),
    finishedAt: Date.now(),
  };
}

/* -------------------------------------------------------------- streaming -- */

function scanResponse(drive: Drive, signal: AbortSignal): Response {
  const encoder = new TextEncoder();
  let cancelled = false;
  const stop = (): void => {
    cancelled = true;
  };
  signal.addEventListener("abort", stop);

  const stream = new ReadableStream<Uint8Array>({
    async start(controller) {
      const send = (payload: unknown): void => {
        if (cancelled) return;
        try {
          controller.enqueue(encoder.encode(`${JSON.stringify(payload)}\n`));
        } catch {
          cancelled = true;
        }
      };

      try {
        const result = await scanDrive(drive, () => cancelled, (progress) =>
          send({ type: "progress", ...progress }),
        );
        if (!cancelled) send({ type: "done", result });
      } catch (error) {
        send({ type: "error", message: error instanceof Error ? error.message : String(error) });
      } finally {
        signal.removeEventListener("abort", stop);
        try {
          controller.close();
        } catch {
          // The client already disconnected.
        }
      }
    },
    cancel() {
      cancelled = true;
    },
  });

  return new Response(stream, {
    headers: {
      "content-type": "application/x-ndjson; charset=utf-8",
      "cache-control": "no-store",
      "x-content-type-options": "nosniff",
    },
  });
}

/* ----------------------------------------------------------------- static -- */

const PUBLIC_DIR = join(import.meta.dir, "public");

const EMBEDDED = new Map<string, { body: string; type: string }>([
  ["/", { body: htmlPage, type: "text/html; charset=utf-8" }],
  ["/index.html", { body: htmlPage, type: "text/html; charset=utf-8" }],
  ["/app.js", { body: appJs, type: "text/javascript; charset=utf-8" }],
  ["/style.css", { body: styles, type: "text/css; charset=utf-8" }],
]);

function embeddedResponse(pathname: string): Response | null {
  const asset = EMBEDDED.get(pathname);
  if (!asset) return null;
  return new Response(asset.body, {
    headers: {
      "content-type": asset.type,
      "cache-control": "no-store",
      "x-content-type-options": "nosniff",
    },
  });
}

async function staticResponse(pathname: string): Promise<Response> {
  let rel = pathname;
  try {
    rel = decodeURIComponent(pathname);
  } catch {
    return new Response("Bad request", { status: 400 });
  }
  if (rel === "/" || rel === "") rel = "/index.html";
  const built = embeddedResponse(rel);
  if (built) return built;
  const filePath = join(PUBLIC_DIR, rel);
  if (!filePath.startsWith(PUBLIC_DIR)) return new Response("Not found", { status: 404 });
  const file = Bun.file(filePath);
  if (!(await file.exists())) return new Response("Not found", { status: 404 });
  return new Response(file, { headers: { "cache-control": "no-store" } });
}

/* ---------------------------------------------------------------- updates -- */

type UpdateManifest = { version?: string; notes?: string; sha256?: string; url?: string };
type PendingUpdate = { version: string; notes: string; sha256: string; url: string };

let pendingUpdate: PendingUpdate | null = null;
let updateCheckedAt = 0;
let updateError = "";

/** True when running from the compiled single-file build rather than `bun server.ts`. */
function isPackaged(): boolean {
  // Bun mounts compiled code under a virtual `~BUN` root and runs it from the exe
  // itself, while `bun server.ts` runs from the bun binary and the real folder.
  return import.meta.dir.includes("~BUN") || !/(^|[\\/])bun(\.exe)?$/i.test(process.execPath);
}

function versionParts(value: string): number[] {
  return value
    .replace(/^v/i, "")
    .split(/[.+-]/)
    .map((piece) => Number.parseInt(piece, 10) || 0);
}

function isNewer(candidate: string, current: string): boolean {
  const a = versionParts(candidate);
  const b = versionParts(current);
  for (let i = 0; i < Math.max(a.length, b.length); i++) {
    const left = a[i] ?? 0;
    const right = b[i] ?? 0;
    if (left !== right) return left > right;
  }
  return false;
}

async function checkForUpdate(): Promise<{
  available: boolean;
  current: string;
  latest: string | null;
  notes: string;
  error: string;
}> {
  updateCheckedAt = Date.now();
  try {
    const res = await fetch(`${UPDATE_MANIFEST}?t=${updateCheckedAt}`, {
      headers: { "user-agent": `DiskSort/${VERSION}` },
      signal: AbortSignal.timeout(12_000),
    });
    if (res.status === 404) {
      pendingUpdate = null;
      updateError = "";
      return { available: false, current: VERSION, latest: null, notes: "", error: "" };
    }
    if (!res.ok) throw new Error(`GitHub answered ${res.status}`);
    const manifest = (await res.json()) as UpdateManifest;
    const version = String(manifest.version ?? "").trim();
    const sha256 = String(manifest.sha256 ?? "").trim();
    const url = String(manifest.url ?? "").trim();
    if (!version || !sha256 || !url) throw new Error("The update manifest is incomplete");

    if (isNewer(version, VERSION)) {
      pendingUpdate = { version, notes: String(manifest.notes ?? ""), sha256, url };
      updateError = "";
      return {
        available: true,
        current: VERSION,
        latest: version,
        notes: pendingUpdate.notes,
        error: "",
      };
    }
    pendingUpdate = null;
    updateError = "";
    return { available: false, current: VERSION, latest: version, notes: "", error: "" };
  } catch (error) {
    updateError = error instanceof Error ? error.message : String(error);
    return {
      available: pendingUpdate !== null,
      current: VERSION,
      latest: pendingUpdate?.version ?? null,
      notes: pendingUpdate?.notes ?? "",
      error: updateError,
    };
  }
}

function updateScript(staged: string, target: string): string {
  const lines = [
    "@echo off",
    "setlocal",
    "set /a tries=0",
    "ping 127.0.0.1 -n 3 >nul",
    ":retry",
    `move /y "${staged}" "${target}" >nul 2>&1`,
    "if not errorlevel 1 goto launch",
    "set /a tries+=1",
    "if %tries% geq 40 goto giveup",
    "ping 127.0.0.1 -n 2 >nul",
    "goto retry",
    ":launch",
    "set DISKSORT_SILENT=1",
    `start "" "${target}"`,
    'del "%~f0"',
    "exit /b 0",
    ":giveup",
    'del "%~f0"',
    "exit /b 1",
    "",
  ];
  return lines.join("\r\n");
}

async function installUpdate(): Promise<{ version: string }> {
  if (!isPackaged()) {
    throw new Error("Updates install from the packaged DiskSort app, not the dev server.");
  }
  if (!pendingUpdate) {
    const check = await checkForUpdate();
    if (!check.available || !pendingUpdate) throw new Error("DiskSort is already up to date.");
  }
  const update = pendingUpdate as PendingUpdate;

  const res = await fetch(update.url, {
    headers: { "user-agent": `DiskSort/${VERSION}` },
    redirect: "follow",
    signal: AbortSignal.timeout(180_000),
  });
  if (!res.ok) throw new Error(`Download failed (${res.status})`);

  const bytes = new Uint8Array(await res.arrayBuffer());
  const digest = createHash("sha256").update(bytes).digest("hex");
  if (digest.toLowerCase() !== update.sha256.toLowerCase()) {
    throw new Error("The download failed its checksum check");
  }

  const target = process.execPath;
  const staged = join(tmpdir(), `DiskSort-${update.version}.exe`);
  await writeFile(staged, bytes);

  const script = join(tmpdir(), `disksort-update-${Date.now()}.bat`);
  await writeFile(script, updateScript(staged, target), "utf8");

  // The replacer has to outlive this process, so it must be detached: Bun ends
  // non-detached children when the parent exits.
  const child = Bun.spawn(["cmd.exe", "/c", script], {
    cwd: tmpdir(),
    stdio: ["ignore", "ignore", "ignore"],
    windowsHide: true,
    detached: true,
  });
  child.unref();

  return { version: update.version };
}

/* ----------------------------------------------------------------- window -- */

async function openAppWindow(url: string): Promise<void> {
  if (process.platform !== "win32") return;
  const candidates = [
    "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe",
    "C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe",
    "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe",
    "C:\\Program Files (x86)\\Google\\Chrome\\Application\\chrome.exe",
  ];
  for (const exe of candidates) {
    if (!(await Bun.file(exe).exists())) continue;
    const proc = Bun.spawn([exe, `--app=${url}`, "--window-size=1440,940"], {
      stdio: ["ignore", "ignore", "ignore"],
      detached: true,
    });
    proc.unref();
    return;
  }
  const proc = Bun.spawn(["cmd.exe", "/c", "start", "", url], {
    stdio: ["ignore", "ignore", "ignore"],
    windowsHide: true,
    detached: true,
  });
  proc.unref();
}

async function existingInstance(): Promise<boolean> {
  try {
    const res = await fetch(`http://127.0.0.1:${PORT}/api/version`, {
      signal: AbortSignal.timeout(900),
    });
    if (!res.ok) return false;
    const data = (await res.json()) as { app?: string };
    return data.app === APP_ID;
  } catch {
    return false;
  }
}

function sameOrigin(request: Request): boolean {
  const origin = request.headers.get("origin");
  if (!origin) return true;
  try {
    const host = new URL(origin).hostname;
    return host === "127.0.0.1" || host === "localhost";
  } catch {
    return false;
  }
}

/* ----------------------------------------------------------------- serve -- */

if (import.meta.main) {
  const packaged = isPackaged();
  const silent = process.env.DISKSORT_SILENT === "1";
  const url = `http://127.0.0.1:${PORT}`;

  if (packaged && (await existingInstance())) {
    if (!silent) await openAppWindow(url);
    process.exit(0);
  }

  let server: ReturnType<typeof Bun.serve>;
  try {
    server = Bun.serve({
      port: PORT,
      hostname: "127.0.0.1",
      idleTimeout: 0,
      async fetch(request) {
        const requestUrl = new URL(request.url);
        const path = requestUrl.pathname;

        if (path === "/api/version") {
          return Response.json({
            app: APP_ID,
            version: VERSION,
            packaged,
            repo: REPO,
            releases: RELEASES_URL,
            update: {
              available: pendingUpdate !== null,
              latest: pendingUpdate?.version ?? null,
              checkedAt: updateCheckedAt,
              error: updateError,
            },
          });
        }

        if (path === "/api/update/check") {
          const result = await checkForUpdate();
          return Response.json({ ...result, packaged });
        }

        if (path === "/api/update/install" && request.method === "POST") {
          if (!sameOrigin(request)) {
            return Response.json({ error: "Cross-origin update request refused" }, { status: 403 });
          }
          try {
            const result = await installUpdate();
            setTimeout(() => process.exit(0), 400);
            return Response.json({ ...result, restarting: true });
          } catch (error) {
            return Response.json(
              { error: error instanceof Error ? error.message : "Update failed" },
              { status: 400 },
            );
          }
        }

        if (path === "/api/drives") {
          try {
            const drives = await getDrives();
            return Response.json({ drives });
          } catch (error) {
            return Response.json(
              { error: error instanceof Error ? error.message : "Could not list drives" },
              { status: 500 },
            );
          }
        }

        if (path === "/api/scan") {
          const id = requestUrl.searchParams.get("drive") ?? "";
          const drives = await getDrives();
          const drive = drives.find((candidate) => candidate.id === id);
          if (!drive) return Response.json({ error: "Unknown drive" }, { status: 400 });
          return scanResponse(drive, request.signal);
        }

        if (path.startsWith("/api/")) {
          return Response.json({ error: "Not found" }, { status: 404 });
        }

        return staticResponse(path);
      },
    });
  } catch (error) {
    // Another copy of the app already owns the port: just show its window.
    if (packaged) {
      if (!silent) await openAppWindow(url);
      process.exit(0);
    }
    throw error;
  }

  console.log(`DiskSort ${VERSION} running at http://127.0.0.1:${server.port}`);

  if (packaged && !silent) await openAppWindow(`http://127.0.0.1:${server.port}`);

  setTimeout(() => {
    void checkForUpdate();
  }, 5000);
  setInterval(() => {
    void checkForUpdate();
  }, UPDATE_EVERY_MS);
}
