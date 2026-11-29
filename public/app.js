const $ = (selector) => document.querySelector(selector);

const PAGE = 250;
const TOP_N = 5000;

const state = {
  drives: [],
  selected: null,
  scanning: false,
  controller: null,
  result: null,
  order: "desc",
  query: "",
  shown: PAGE,
  samples: [],
  lastSample: null,
};

/* ------------------------------------------------------------- formatting -- */

function fmtBytes(bytes) {
  if (!Number.isFinite(bytes) || bytes <= 0) return "0 B";
  const units = ["B", "KB", "MB", "GB", "TB", "PB"];
  const index = Math.min(Math.floor(Math.log(bytes) / Math.log(1024)), units.length - 1);
  const value = bytes / 1024 ** index;
  const digits = value >= 100 ? 0 : value >= 10 ? 1 : 2;
  return `${value.toFixed(digits)} ${units[index]}`;
}

function fmtCount(value) {
  return Number(value || 0).toLocaleString("en-US");
}

function fmtDuration(ms) {
  const seconds = ms / 1000;
  if (seconds < 1) return `${Math.max(1, Math.round(ms))} ms`;
  if (seconds < 60) return `${seconds.toFixed(seconds < 10 ? 1 : 0)}s`;
  const minutes = Math.floor(seconds / 60);
  return `${minutes}m ${Math.round(seconds % 60)}s`;
}

function fmtRate(value) {
  if (!Number.isFinite(value) || value <= 0) return "—";
  if (value >= 1000) return `${Math.round(value / 1000)}k/s`;
  return `${Math.round(value)}/s`;
}

function fmtDate(mtime) {
  if (!mtime) return "—";
  const date = new Date(mtime);
  if (Number.isNaN(date.getTime())) return "—";
  const sameYear = date.getFullYear() === new Date().getFullYear();
  return date.toLocaleDateString(undefined, {
    month: "short",
    day: "numeric",
    ...(sameYear ? {} : { year: "numeric" }),
  });
}

function escapeHtml(value) {
  return String(value)
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;");
}

function parentOf(fullPath, name) {
  const cut = fullPath.length - name.length;
  if (cut <= 1) return "";
  return fullPath.slice(0, cut).replace(/[\\/]$/, "");
}

function show(element) {
  element.hidden = false;
}

function hide(element) {
  element.hidden = true;
}

let toastTimer = null;
function toast(message) {
  const el = $("#toast");
  el.textContent = message;
  el.classList.add("show");
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => el.classList.remove("show"), 1800);
}

/* ------------------------------------------------------------------ types -- */

const TYPE_GROUPS = [
  {
    label: "Videos",
    color: "#3b82f6",
    exts: ["mp4", "mkv", "avi", "mov", "wmv", "webm", "m4v", "mpg", "mpeg", "bik", "usm"],
  },
  { label: "Images", color: "#22d3ee", exts: ["png", "jpg", "jpeg", "gif", "bmp", "webp", "tif", "tiff", "psd", "dds", "ico"] },
  { label: "Compressed", color: "#a78bfa", exts: ["zip", "rar", "7z", "tar", "gz", "iso", "cab", "pak", "ucas", "utoc", "vpk", "bsa"] },
  { label: "Audio", color: "#f472b6", exts: ["mp3", "wav", "flac", "ogg", "m4a", "aac", "wma", "bnk"] },
  { label: "Apps", color: "#fb7185", exts: ["exe", "dll", "sys", "msi", "appx", "node", "so", "lib"] },
  { label: "Documents", color: "#f59e0b", exts: ["pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "md", "csv", "epub"] },
  { label: "Code & data", color: "#34d399", exts: ["js", "ts", "json", "py", "cs", "cpp", "h", "java", "xml", "yml", "db", "sqlite", "dat", "bin", "log"] },
  { label: "Other", color: "#94a3b8", exts: [] },
];

function typeOf(name) {
  const dot = name.lastIndexOf(".");
  const ext = dot > 0 ? name.slice(dot + 1).toLowerCase() : "";
  if (ext) {
    for (const group of TYPE_GROUPS) {
      if (group.exts.includes(ext)) return group;
    }
  }
  return TYPE_GROUPS[TYPE_GROUPS.length - 1];
}

function renderTypes(files) {
  const host = $("#typeList");
  host.innerHTML = "";
  if (!files.length) {
    host.innerHTML = '<p class="type-empty">No files scanned yet.</p>';
    return;
  }

  const totals = new Map();
  let grand = 0;
  for (const file of files) {
    const group = typeOf(file.name);
    totals.set(group.label, (totals.get(group.label) || 0) + file.size);
    grand += file.size;
  }

  const rows = TYPE_GROUPS.filter((group) => totals.has(group.label))
    .map((group) => ({ ...group, size: totals.get(group.label) }))
    .sort((a, b) => b.size - a.size)
    .slice(0, 5);

  const fragment = document.createDocumentFragment();
  for (const row of rows) {
    const item = document.createElement("div");
    item.className = "type-row";
    item.innerHTML = `
      <span class="type-dot" style="background:${row.color}"></span>
      <span class="type-name"></span>
      <span class="type-size">${fmtBytes(row.size)}</span>
      <span class="type-pct">${grand ? ((row.size / grand) * 100).toFixed(1) : "0.0"}%</span>`;
    item.querySelector(".type-name").textContent = row.label;
    fragment.appendChild(item);
  }
  host.appendChild(fragment);
}

/* ------------------------------------------------------------------ drive -- */

function selectedDrive() {
  return state.drives.find((drive) => drive.id === state.selected) ?? state.result?.drive ?? null;
}

function paintDrive() {
  const drive = selectedDrive();

  if (!drive) {
    $("#sideDrive").textContent = "—";
    $("#sideDriveLabel").textContent = "No drive";
    $("#sideDriveFree").textContent = "—";
    $("#sideDriveTotal").textContent = "—";
    $("#sideDriveBar").style.width = "0%";
    return;
  }

  const used = Math.max(0, drive.total - drive.free);
  const usedPct = drive.total ? Math.min(100, (used / drive.total) * 100) : 0;
  const circumference = 2 * Math.PI * 48;

  $("#sideDrive").textContent = drive.id;
  $("#sideDriveLabel").textContent = drive.label;
  $("#sideDriveFree").textContent = `${fmtBytes(drive.free)} free`;
  $("#sideDriveTotal").textContent = `${fmtBytes(drive.total)} total`;
  $("#sideDriveBar").style.width = `${usedPct.toFixed(1)}%`;

  $("#donutPct").textContent = `${usedPct.toFixed(1)}%`;
  $("#donutArc").style.strokeDasharray = `${((usedPct / 100) * circumference).toFixed(1)} ${circumference.toFixed(1)}`;
  $("#usedValue").textContent = fmtBytes(used);
  $("#freeValue").textContent = fmtBytes(drive.free);
  $("#totalValue").textContent = fmtBytes(drive.total);
}

/* ----------------------------------------------------------------- drives -- */

function renderDriveOptions() {
  const select = $("#driveSelect");
  select.innerHTML = "";

  if (!state.drives.length) {
    const option = document.createElement("option");
    option.textContent = "No drives found";
    select.appendChild(option);
    select.disabled = true;
    return;
  }

  select.disabled = false;
  for (const drive of state.drives) {
    const option = document.createElement("option");
    option.value = drive.id;
    option.textContent = `${drive.id}  ${drive.label} · ${fmtBytes(drive.free)} free`;
    select.appendChild(option);
  }
  select.value = state.selected ?? state.drives[0].id;
}

function updateScanButton() {
  const button = $("#scan");
  const label = $("#scanLabel");
  const drive = selectedDrive();

  button.disabled = state.scanning || !drive;
  if (state.scanning) label.textContent = "Scanning…";
  else if (state.result) label.textContent = "Scan Again";
  else label.textContent = drive ? `Scan ${drive.id}` : "Scan drive";
}

async function loadDrives() {
  const response = await fetch("/api/drives", { cache: "no-store" });
  if (!response.ok) throw new Error(`Could not list drives (${response.status})`);
  const data = await response.json();
  state.drives = Array.isArray(data.drives) ? data.drives : [];
  if (!state.drives.some((drive) => drive.id === state.selected)) {
    state.selected = state.drives[0]?.id ?? null;
  }
  renderDriveOptions();
  paintDrive();
  updateScanButton();
}

/* ------------------------------------------------------------------- scan -- */

let elapsedTimer = null;

function beginProgress(driveId) {
  $("#scanDrive").textContent = driveId;
  $("#pFiles").textContent = "0";
  $("#pBytes").textContent = "0 B";
  $("#pElapsed").textContent = "0s";
  $("#pNote").textContent = "Reading folders…";
  $("#stop").disabled = false;
  state.samples = [];
  state.lastSample = null;
  drawActivity();

  hide($("#results"));
  hide($("#emptyState"));
  hide($("#errorPanel"));
  show($("#progressPanel"));

  const started = performance.now();
  clearInterval(elapsedTimer);
  elapsedTimer = setInterval(() => {
    $("#pElapsed").textContent = fmtDuration(performance.now() - started);
  }, 250);
}

function updateProgress(progress) {
  $("#pFiles").textContent = fmtCount(progress.files);
  $("#pBytes").textContent = fmtBytes(progress.bytes);
  $("#pElapsed").textContent = fmtDuration(progress.ms);
  $("#pNote").textContent = `${fmtCount(progress.dirs)} folders read${
    progress.errors ? ` · ${fmtCount(progress.errors)} unreadable` : ""
  }`;

  if (state.lastSample) {
    const dt = progress.ms - state.lastSample.ms;
    const df = progress.files - state.lastSample.files;
    if (dt > 0 && df >= 0) {
      state.samples.push((df / dt) * 1000);
      if (state.samples.length > 90) state.samples.shift();
      drawActivity();
    }
  }
  state.lastSample = progress;
}

function drawActivity() {
  const line = $("#activityLine");
  const area = $("#activityArea");
  const samples = state.samples;

  if (samples.length < 2) {
    line.setAttribute("d", "");
    area.setAttribute("d", "");
    $("#peakRate").textContent = "Peak —";
    $("#currentRate").textContent = "Current —";
    return;
  }

  const width = 300;
  const height = 92;
  const max = Math.max(...samples, 1);
  const step = width / (samples.length - 1);
  const points = samples.map((value, index) => {
    const x = index * step;
    const y = height - 6 - (value / max) * (height - 18);
    return [x, y];
  });

  const path = points
    .map((point, index) => `${index === 0 ? "M" : "L"}${point[0].toFixed(1)} ${point[1].toFixed(1)}`)
    .join(" ");
  line.setAttribute("d", path);
  area.setAttribute("d", `${path} L${width} ${height} L0 ${height} Z`);

  $("#peakRate").textContent = `Peak ${fmtRate(max)}`;
  $("#currentRate").textContent = `Current ${fmtRate(samples[samples.length - 1])}`;
}

async function startScan() {
  const drive = selectedDrive();
  if (!drive || state.scanning) return;

  state.scanning = true;
  state.result = null;
  state.query = "";
  state.order = "desc";
  state.shown = PAGE;
  $("#search").value = "";
  $("#sort").value = "desc";
  state.controller = new AbortController();
  updateScanButton();
  beginProgress(drive.id);

  try {
    const response = await fetch(`/api/scan?drive=${encodeURIComponent(drive.id)}`, {
      signal: state.controller.signal,
      cache: "no-store",
    });
    if (!response.ok || !response.body) {
      const message = await response.text().catch(() => "");
      throw new Error(message || `Scan failed (${response.status})`);
    }

    const reader = response.body.getReader();
    const decoder = new TextDecoder();
    let buffer = "";

    for (;;) {
      const { value, done } = await reader.read();
      if (done) break;
      buffer += decoder.decode(value, { stream: true });

      let newline;
      while ((newline = buffer.indexOf("\n")) !== -1) {
        const line = buffer.slice(0, newline).trim();
        buffer = buffer.slice(newline + 1);
        if (!line) continue;

        const message = JSON.parse(line);
        if (message.type === "progress") {
          updateProgress(message);
        } else if (message.type === "done") {
          finishScan(message.result);
          return;
        } else if (message.type === "error") {
          throw new Error(message.message || "Scan failed");
        }
      }
    }

    throw new Error("The scan stopped before it finished.");
  } catch (error) {
    if (error.name === "AbortError") {
      toast("Scan stopped");
    } else {
      $("#errorText").textContent = error.message;
      show($("#errorPanel"));
    }
  } finally {
    clearInterval(elapsedTimer);
    state.scanning = false;
    state.controller = null;
    updateScanButton();
    if (state.result) hide($("#progressPanel"));
    else show($("#emptyState"));
  }
}

function finishScan(result) {
  state.result = result;
  state.shown = PAGE;
  state.selected = result.drive.id;
  hide($("#progressPanel"));
  hide($("#emptyState"));
  show($("#results"));

  $("#resultsTitle").textContent = `Largest files on ${result.drive.id}`;
  $("#resultsSub").textContent = `${fmtCount(result.totalFiles)} files · ${fmtBytes(
    result.totalBytes,
  )} · ${fmtDuration(result.durationMs)}`;

  const notes = [];
  notes.push(`Read-only scan finished at ${new Date(result.finishedAt).toLocaleTimeString()}.`);
  if (result.errors) notes.push(`${fmtCount(result.errors)} folders were unreadable.`);
  if (result.symlinks) notes.push(`${fmtCount(result.symlinks)} symbolic links skipped.`);
  notes.push("Click a row to copy its full path.");
  $("#footnote").textContent = notes.join(" ");

  paintDrive();
  renderRows();
  renderTypes(result.files);
}

/* ----------------------------------------------------------------- table -- */

function visibleFiles() {
  if (!state.result) return [];
  const query = state.query.trim().toLowerCase();
  let files = state.result.files;
  if (query) {
    files = files.filter(
      (file) => file.name.toLowerCase().includes(query) || file.path.toLowerCase().includes(query),
    );
  }
  return state.order === "asc" ? files.slice().reverse() : files;
}

async function copyPath(path) {
  try {
    await navigator.clipboard.writeText(path);
    toast("Path copied");
  } catch {
    toast("Could not copy the path");
  }
}

function fileGlyph(color) {
  return `<span class="file-glyph" style="color:${color};background:${color}1f">
    <svg viewBox="0 0 24 24" fill="none" aria-hidden="true">
      <path d="M7 3.5h6.5L19 9v11.5H7z" stroke="currentColor" stroke-width="1.6" stroke-linejoin="round" />
      <path d="M13.5 3.5V9H19" stroke="currentColor" stroke-width="1.6" stroke-linejoin="round" />
    </svg>
  </span>`;
}

function renderRows() {
  const rowsHost = $("#rows");
  const files = visibleFiles();
  const visible = files.slice(0, state.shown);
  const drive = selectedDrive();
  const driveTotal = drive?.total || 1;

  rowsHost.innerHTML = "";
  const fragment = document.createDocumentFragment();

  visible.forEach((file) => {
    const share = Math.min(100, (file.size / driveTotal) * 100);
    const group = typeOf(file.name);

    const row = document.createElement("div");
    row.className = "row";
    row.title = "Copy full path";
    row.innerHTML = `
      <span class="row-name">
        ${fileGlyph(group.color)}
        <span class="file-text">
          <span class="file-name"></span>
          <span class="file-path"></span>
        </span>
      </span>
      <span class="row-size">${fmtBytes(file.size)}</span>
      <span class="row-pct">
        <span class="mini-bar"><span style="width:${Math.max(0.6, (file.size / (state.result.files[0]?.size || 1)) * 100).toFixed(2)}%"></span></span>
        <span class="pct-text">${share >= 0.1 ? share.toFixed(1) : share > 0 ? "<0.1" : "0"}%</span>
      </span>
      <span class="row-date">${fmtDate(file.mtime)}</span>`;

    row.querySelector(".file-name").textContent = file.name;
    row.querySelector(".file-path").textContent = parentOf(file.path, file.name);
    row.addEventListener("click", () => copyPath(file.path));
    fragment.appendChild(row);
  });

  rowsHost.appendChild(fragment);

  const more = $("#more");
  more.hidden = visible.length >= files.length;
  if (!more.hidden) {
    $("#showMore").textContent = `Show more (${fmtCount(files.length - visible.length)} left)`;
  }

  if (!files.length) {
    rowsHost.innerHTML = '<p class="hint" style="padding:18px">No files match that filter.</p>';
    more.hidden = true;
  }
}

/* ---------------------------------------------------------------- theme -- */

const THEME_KEY = "disksort.theme";
const darkMedia = window.matchMedia("(prefers-color-scheme: dark)");

function themePreference() {
  try {
    const stored = localStorage.getItem(THEME_KEY);
    if (stored === "light" || stored === "dark") return stored;
  } catch {
    // Storage can be unavailable; fall back to the system preference.
  }
  return "system";
}

function applyTheme(preference) {
  const resolved = preference === "system" ? (darkMedia.matches ? "dark" : "light") : preference;
  document.documentElement.dataset.theme = resolved;
  for (const button of document.querySelectorAll("[data-theme-option]")) {
    button.setAttribute("aria-checked", String(button.dataset.themeOption === preference));
  }
}

function setTheme(preference) {
  try {
    if (preference === "system") localStorage.removeItem(THEME_KEY);
    else localStorage.setItem(THEME_KEY, preference);
  } catch {
    // Persisting is best-effort; the theme still applies for this session.
  }
  applyTheme(preference);
}

darkMedia.addEventListener("change", () => {
  if (themePreference() === "system") applyTheme("system");
});

for (const button of document.querySelectorAll("[data-theme-option]")) {
  button.addEventListener("click", () => setTheme(button.dataset.themeOption));
}

/* --------------------------------------------------------------- settings -- */

const settingsModal = $("#settingsModal");
const settingsNav = $("#navSettings");

function setSettingsOpen(open) {
  settingsModal.hidden = !open;
  settingsNav.setAttribute("aria-expanded", String(open));
  if (open) $("#closeSettings").focus();
}

settingsNav.addEventListener("click", () => setSettingsOpen(settingsModal.hidden));
$("#closeSettings").addEventListener("click", () => setSettingsOpen(false));
settingsModal.querySelector("[data-close-settings]").addEventListener("click", () => setSettingsOpen(false));

document.addEventListener("keydown", (event) => {
  if (event.key !== "Escape" || settingsModal.hidden) return;
  setSettingsOpen(false);
  settingsNav.focus();
});

/* ---------------------------------------------------------------- updates -- */

const updateUI = { version: "—", packaged: false };

function paintUpdateStatus(text) {
  $("#updateStatus").textContent = text;
}

function markUpdateReady(latest) {
  paintUpdateStatus(`Version ${updateUI.version} · ${latest} is ready`);
  const install = $("#installUpdate");
  // The update button takes the Check button's place until it is clicked.
  install.hidden = !updateUI.packaged;
  install.textContent = "Update";
  install.title = `Install ${latest}`;
  $("#checkUpdate").hidden = updateUI.packaged;
  $("#settingsDot").hidden = false;
}

async function loadAppVersion() {
  try {
    const res = await fetch("/api/version", { cache: "no-store" });
    if (!res.ok) throw new Error("unavailable");
    const info = await res.json();
    updateUI.version = info.version;
    updateUI.packaged = Boolean(info.packaged);
    if (info.update?.available && info.update.latest) markUpdateReady(info.update.latest);
    else paintUpdateStatus(`Version ${info.version}`);
  } catch {
    paintUpdateStatus("Version unavailable");
  }
}

async function checkForUpdates({ manual = false } = {}) {
  const button = $("#checkUpdate");
  button.disabled = true;
  if (manual) paintUpdateStatus("Checking…");
  try {
    const res = await fetch("/api/update/check", { cache: "no-store" });
    const data = await res.json();
    if (!res.ok) throw new Error(data.error || "Update check failed");
    if (data.available && data.latest) {
      markUpdateReady(data.latest);
      toast(`Update ${data.latest} is available`);
    } else {
      paintUpdateStatus(`Version ${updateUI.version} · up to date`);
      $("#installUpdate").hidden = true;
      $("#checkUpdate").hidden = false;
      $("#settingsDot").hidden = true;
      if (manual) toast(data.error ? `Check failed: ${data.error}` : "You’re on the latest version");
    }
  } catch (error) {
    paintUpdateStatus(`Version ${updateUI.version} · ${error.message}`);
    if (manual) toast(error.message);
  } finally {
    button.disabled = false;
  }
}

$("#checkUpdate").addEventListener("click", () => checkForUpdates({ manual: true }));

$("#installUpdate").addEventListener("click", async (event) => {
  const button = event.currentTarget;
  button.disabled = true;
  paintUpdateStatus("Downloading update…");
  try {
    const res = await fetch("/api/update/install", { method: "POST" });
    const data = await res.json();
    if (!res.ok) throw new Error(data.error || "Update failed");
    paintUpdateStatus(`Installing ${data.version} · restarting`);
    toast("Installing update — the window will reload");
    setTimeout(() => location.reload(), 7000);
  } catch (error) {
    paintUpdateStatus(`Update failed · ${error.message}`);
    toast(error.message);
    button.disabled = false;
  }
});

/* ------------------------------------------------------------------ init -- */

applyTheme(themePreference());

$("#scan").addEventListener("click", startScan);

$("#stop").addEventListener("click", () => {
  state.controller?.abort();
});

$("#driveSelect").addEventListener("change", (event) => {
  if (state.scanning) {
    event.target.value = state.selected ?? "";
    return;
  }
  state.selected = event.target.value;
  paintDrive();
  updateScanButton();
});

$("#refreshDrives").addEventListener("click", async () => {
  if (state.scanning) return;
  try {
    await loadDrives();
    toast("Drives refreshed");
  } catch (error) {
    toast(error.message);
  }
});

$("#search").addEventListener("input", (event) => {
  state.query = event.target.value;
  state.shown = PAGE;
  renderRows();
});

$("#sort").addEventListener("change", (event) => {
  state.order = event.target.value === "asc" ? "asc" : "desc";
  state.shown = PAGE;
  renderRows();
});

$("#showMore").addEventListener("click", () => {
  state.shown += PAGE;
  renderRows();
});

loadDrives()
  .then(() => {
    if (state.result) return;
    renderTypes([]);
  })
  .catch((error) => {
    $("#errorText").textContent = error.message;
    show($("#errorPanel"));
  });

loadAppVersion().then(() => checkForUpdates());
setInterval(() => checkForUpdates(), 6 * 60 * 60 * 1000);
