const $ = (selector) => document.querySelector(selector);

const PAGE = 250;

const state = {
  drives: [],
  selected: null,
  scanning: false,
  controller: null,
  result: null,
  order: "desc",
  query: "",
  shown: PAGE,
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

/* ----------------------------------------------------------------- drives -- */

function renderDrives() {
  const host = $("#drives");
  host.innerHTML = "";

  if (!state.drives.length) {
    host.innerHTML = '<p class="hint">No drives found.</p>';
    return;
  }

  for (const drive of state.drives) {
    const card = document.createElement("button");
    const selected = drive.id === state.selected;
    const used = Math.max(0, drive.total - drive.free);
    const usedPct = drive.total ? Math.min(100, (used / drive.total) * 100) : 0;

    card.type = "button";
    card.className = `drive${selected ? " is-selected" : ""}`;
    card.setAttribute("aria-pressed", selected ? "true" : "false");
    card.innerHTML = `
      <span class="drive-top">
        <span class="drive-id">${escapeHtml(drive.id)}</span>
        <span class="drive-label">${escapeHtml(drive.label)}</span>
      </span>
      <span class="drive-bar"><span style="width:${usedPct.toFixed(1)}%"></span></span>
      <span class="drive-meta">${fmtBytes(drive.free)} free of ${fmtBytes(drive.total)}</span>`;

    card.addEventListener("click", () => {
      if (state.scanning) return;
      state.selected = drive.id;
      renderDrives();
      updateScanButton();
    });

    host.appendChild(card);
  }
}

function selectedDrive() {
  return state.drives.find((drive) => drive.id === state.selected) ?? null;
}

function updateScanButton() {
  const button = $("#scan");
  const drive = selectedDrive();
  button.disabled = state.scanning || !drive;
  button.textContent = state.scanning
    ? "Scanning…"
    : drive
      ? `Scan ${drive.id}`
      : "Scan drive";
}

async function loadDrives() {
  const response = await fetch("/api/drives", { cache: "no-store" });
  if (!response.ok) throw new Error(`Could not list drives (${response.status})`);
  const data = await response.json();
  state.drives = Array.isArray(data.drives) ? data.drives : [];
  if (!state.drives.some((drive) => drive.id === state.selected)) {
    state.selected = state.drives[0]?.id ?? null;
  }
  renderDrives();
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
  hide($("#results"));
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
      $("#errorPanel").scrollIntoView({ behavior: "smooth", block: "nearest" });
    }
  } finally {
    clearInterval(elapsedTimer);
    state.scanning = false;
    state.controller = null;
    updateScanButton();
    if (state.result) hide($("#progressPanel"));
  }
}

function finishScan(result) {
  state.result = result;
  state.shown = PAGE;
  hide($("#progressPanel"));
  show($("#results"));

  $("#statFiles").textContent = fmtCount(result.totalFiles);
  $("#statSize").textContent = fmtBytes(result.totalBytes);
  $("#statLargest").textContent = result.files.length ? fmtBytes(result.files[0].size) : "—";
  $("#statTime").textContent = fmtDuration(result.durationMs);

  $("#resultsTitle").textContent = `Largest files on ${result.drive.id}`;
  $("#resultsSub").textContent = `${fmtCount(result.totalFiles)} files scanned · keeping the ${fmtCount(
    result.files.length,
  )} largest`;

  const notes = [];
  notes.push(`Read-only scan finished at ${new Date(result.finishedAt).toLocaleTimeString()}.`);
  if (result.errors) notes.push(`${fmtCount(result.errors)} folders were unreadable.`);
  if (result.symlinks) notes.push(`${fmtCount(result.symlinks)} symbolic links skipped.`);
  notes.push("Click a row to copy its full path.");
  $("#footnote").textContent = notes.join(" ");

  renderRows();
  $("#results").scrollIntoView({ behavior: "smooth", block: "start" });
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

function renderRows() {
  const rowsHost = $("#rows");
  const files = visibleFiles();
  const visible = files.slice(0, state.shown);
  const largest = state.result?.files[0]?.size || 1;

  rowsHost.innerHTML = "";
  const fragment = document.createDocumentFragment();

  visible.forEach((file, index) => {
    const row = document.createElement("div");
    row.className = "row";
    row.title = "Copy full path";
    row.innerHTML = `
      <span class="rank">${index + 1}</span>
      <span class="file">
        <span class="file-name"></span>
        <span class="file-path"></span>
      </span>
      <span class="bar"><span></span></span>
      <span class="size">${fmtBytes(file.size)}</span>`;

    row.querySelector(".file-name").textContent = file.name;
    row.querySelector(".file-path").textContent = parentOf(file.path, file.name);
    row.querySelector(".bar span").style.width = `${Math.max(0.7, (file.size / largest) * 100).toFixed(2)}%`;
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
    rowsHost.innerHTML = '<p class="hint" style="padding:18px 8px">No files match that filter.</p>';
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

const settingsButton = $("#settingsBtn");
const settingsMenu = $("#settingsMenu");

function setSettingsOpen(open) {
  settingsMenu.hidden = !open;
  settingsButton.setAttribute("aria-expanded", String(open));
}

settingsButton.addEventListener("click", () => setSettingsOpen(settingsMenu.hidden));

document.addEventListener("click", (event) => {
  if (settingsMenu.hidden) return;
  if (settingsMenu.contains(event.target) || settingsButton.contains(event.target)) return;
  setSettingsOpen(false);
});

document.addEventListener("keydown", (event) => {
  if (event.key !== "Escape" || settingsMenu.hidden) return;
  setSettingsOpen(false);
  settingsButton.focus();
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

loadDrives().catch((error) => {
  $("#errorText").textContent = error.message;
  show($("#errorPanel"));
});

loadAppVersion().then(() => checkForUpdates());
setInterval(() => checkForUpdates(), 6 * 60 * 60 * 1000);
