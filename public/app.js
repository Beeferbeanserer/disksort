const $ = (selector) => document.querySelector(selector);

const TOP_N = 5000;

const state = {
  drives: [],
  selected: null,
  scanning: false,
  controller: null,
  result: null,
  order: "desc",
  query: "",
  samples: [],
  lastSample: null,
  root: null,
  byId: new Map(),
  children: new Map(),
  files: new Map(),
  expanded: new Set(),
  openGroups: new Set(),
  searchResults: null,
  searchSummary: null,
  restored: false,
  view: "scan",
  admin: false,
  temp: null,
  searching: false,
  searchTimer: null,
  dupes: {
    groups: [],
    keep: new Map(),
    open: new Set(),
    type: "all",
    folder: "all",
    query: "",
    timer: null,
    liveAt: 0,
    liveCount: 0,
    polling: false,
    runId: 0,
    running: false,
    min: 1048576,
    meta: null,
    pending: null,
  },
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
    slug: "videos",
    label: "Videos",
    color: "#3b82f6",
    exts: ["mp4", "mkv", "avi", "mov", "wmv", "webm", "m4v", "mpg", "mpeg", "bik", "usm"],
  },
  { slug: "images", label: "Images", color: "#22d3ee", exts: ["png", "jpg", "jpeg", "gif", "bmp", "webp", "tif", "tiff", "psd", "dds", "ico"] },
  { slug: "compressed", label: "Compressed", color: "#a78bfa", exts: ["zip", "rar", "7z", "tar", "gz", "iso", "cab", "pak", "ucas", "utoc", "vpk", "bsa"] },
  { slug: "audio", label: "Audio", color: "#f472b6", exts: ["mp3", "wav", "flac", "ogg", "m4a", "aac", "wma", "bnk"] },
  { slug: "apps", label: "Apps", color: "#fb7185", exts: ["exe", "dll", "sys", "msi", "appx", "node", "so", "lib"] },
  { slug: "documents", label: "Documents", color: "#f59e0b", exts: ["pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "md", "csv", "epub"] },
  { slug: "code", label: "Code & data", color: "#34d399", exts: ["js", "ts", "json", "py", "cs", "cpp", "h", "java", "xml", "yml", "db", "sqlite", "dat", "bin", "log"] },
  { slug: "other", label: "Other", color: "#94a3b8", exts: [] },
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
    item.title = `Show the biggest ${row.label.toLowerCase()} files`;
    item.addEventListener("click", () => showType(row.slug));
    fragment.appendChild(item);
  }
  host.appendChild(fragment);
}

function showType(slug) {
  const input = $("#search");
  input.value = `type:${slug}`;
  state.query = input.value;
  runSearch(state.query);
  input.focus();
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
  setView("scan");

  state.scanning = true;
  state.result = null;
  state.query = "";
  state.order = "desc";
  state.root = null;
  state.byId = new Map();
  state.children = new Map();
  state.files = new Map();
  state.expanded = new Set();
  state.openGroups = new Set();
  state.searchResults = null;
  state.searchSummary = null;
  state.restored = false;
  state.searching = false;
  $("#search").value = "";
  $("#sort").value = "desc";
  resetDupes();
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
          await finishScan(message.result);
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

async function restoreSaved(drive) {
  if (!drive || state.scanning) return false;

  try {
    const response = await fetch(`/api/restore?drive=${encodeURIComponent(drive.id)}`, { cache: "no-store" });
    if (!response.ok) return false;

    const data = await response.json();
    if (!data || !data.result) return false;

    state.restored = true;
    await finishScan(data.result);
    return true;
  } catch {
    return false;
  }
}

async function finishScan(result) {
  state.result = result;
  state.selected = result.drive.id;
  state.root = null;
  state.byId = new Map();
  state.children = new Map();
  state.files = new Map();
  state.expanded = new Set();
  state.openGroups = new Set();
  state.query = "";
  state.searchResults = null;
  state.searching = false;
  $("#search").value = "";

  hide($("#progressPanel"));
  hide($("#emptyState"));
  show($("#results"));

  const root = {
    id: result.root.id,
    name: result.root.name,
    size: result.root.size,
    directSize: result.root.directSize,
    directCount: result.root.directCount,
    childCount: result.root.childCount,
    parentId: null,
  };
  state.root = root;
  state.byId.set(root.id, root);
  state.expanded.add(root.id);

  $("#resultsTitle").textContent = `Folders on ${result.drive.id}`;
  $("#resultsSub").textContent = `${fmtCount(result.totalFiles)} files · ${fmtBytes(
    result.totalBytes,
  )} · ${fmtDuration(result.durationMs)}`;

  const notes = [];
  notes.push(
    state.restored
      ? `Showing the scan saved at ${new Date(result.finishedAt).toLocaleTimeString()} — press Scan Again to refresh it.`
      : `Read-only scan finished at ${new Date(result.finishedAt).toLocaleTimeString()}.`,
  );
  if (result.errors) notes.push(`${fmtCount(result.errors)} folders were unreadable.`);
  if (result.symlinks) notes.push(`${fmtCount(result.symlinks)} symbolic links skipped.`);
  notes.push("Arrow opens a folder's subfolders, the + on a [N Files in …] row lists them, click a name to copy its path, right-click for Explorer or delete.");
  notes.push("Search covers files too: try *.pak, type:videos or size:>1GB.");
  if (result.mode === "mft") notes.push("Read straight from the drive's file index (admin mode).");
  $("#footnote").textContent = notes.join(" ");

  paintDrive();
  renderRows();
  renderTypes(result.files);

  try {
    await loadChildren(root.id);
  } catch (error) {
    toast(error.message);
  }
  updateScanButton();
  renderRows();
}

/* ----------------------------------------------------------------- table -- */

function nodePath(node) {
  const parts = [];
  let current = node;
  while (current) {
    parts.push(current.name);
    current = current.parentId === null || current.parentId === undefined ? null : state.byId.get(current.parentId);
  }
  parts.reverse();

  let path = parts.shift() ?? "";
  for (const part of parts) {
    if (!path.endsWith("\\")) path += "\\";
    path += part;
  }
  return path;
}

async function loadChildren(id) {
  const response = await fetch(`/api/tree?parent=${encodeURIComponent(id)}`, { cache: "no-store" });
  const data = await response.json();
  if (!response.ok) throw new Error(data.error || `Could not open that folder (${response.status})`);

  const children = (data.children || []).map((child) => ({ ...child, parentId: id }));
  state.children.set(id, children);
  for (const child of children) state.byId.set(child.id, child);

  const files = (data.files || []).map((file) => ({
    ...file,
    id: `file:${id}:${file.name}`,
    parentId: id,
    isFile: true,
  }));
  state.files.set(id, files);

  return children;
}

function toggleGroup(folderId) {
  if (state.openGroups.has(folderId)) state.openGroups.delete(folderId);
  else state.openGroups.add(folderId);
  renderRows();
}

async function toggleNode(node) {
  if (state.expanded.has(node.id)) {
    state.expanded.delete(node.id);
    renderRows();
    return;
  }

  state.expanded.add(node.id);
  renderRows();
  if (state.children.has(node.id)) return;

  try {
    await loadChildren(node.id);
  } catch (error) {
    state.expanded.delete(node.id);
    toast(error.message);
  }
  renderRows();
}

function treeRows() {
  const rows = [];
  const root = state.root ? state.byId.get(state.root.id) : null;
  if (!root) return rows;
  rows.push({ node: root, parentSize: root.size || 1, depth: 0 });

  const direction = state.order === "asc" ? 1 : -1;

  const walk = (node, depth) => {
    if (!state.expanded.has(node.id)) return;

    const children = state.children.get(node.id);
    if (!children) {
      rows.push({ loading: true, depth });
      return;
    }

    const files = state.files.get(node.id) || [];
    const items = children.map((child) => ({ node: child, depth, parentSize: node.size || 1 }));

    if (node.directCount > 0) {
      const basePath = nodePath(node);
      items.push({
        depth,
        parentSize: node.size || 1,
        node: {
          id: `files:${node.id}`,
          name: `[${fmtCount(node.directCount)} Files in ${basePath.endsWith("\\") ? basePath : `${basePath}\\`}]`,
          size: node.directSize || 0,
          parentId: node.id,
          childCount: 0,
          directCount: 0,
          isGroup: true,
        },
      });
    }

    if (node.childCount > children.length) {
      items.push({
        depth,
        parentSize: node.size || 1,
        node: {
          id: `more:${node.id}`,
          name: `… ${fmtCount(node.childCount - children.length)} smaller folders not listed`,
          size: 0,
          parentId: node.id,
          childCount: 0,
          directCount: 0,
          isNote: true,
        },
      });
    }

    items.sort((a, b) => (a.node.size - b.node.size) * direction);

    const groupOpen = state.openGroups.has(node.id);
    for (const item of items) {
      rows.push(item);

      if (item.node.isGroup) {
        if (!groupOpen) continue;
        for (const file of files) {
          rows.push({ node: file, depth: depth + 1, parentSize: node.directSize || 1 });
        }
        if (files.length < node.directCount) {
          rows.push({
            depth: depth + 1,
            parentSize: node.directSize || 1,
            node: {
              id: `morefiles:${node.id}`,
              name: `… ${fmtCount(node.directCount - files.length)} smaller files not listed`,
              size: 0,
              parentId: node.id,
              childCount: 0,
              directCount: 0,
              isNote: true,
            },
          });
        }
        continue;
      }

      if (!item.node.isFile && !item.node.isNote) walk(item.node, depth + 1);
    }
  };

  walk(root, 1);
  return rows;
}

let searchToken = 0;

async function runSearch(query) {
  const token = ++searchToken;
  if (!query) {
    state.searchResults = null;
    state.searchSummary = null;
    state.searching = false;
    renderRows();
    return;
  }

  state.searching = true;
  renderRows();

  try {
    const response = await fetch(`/api/find?q=${encodeURIComponent(query)}&limit=200`, { cache: "no-store" });
    const data = await response.json();
    if (token !== searchToken) return;
    state.searchResults = Array.isArray(data.matches) ? data.matches : [];
    state.searchSummary = { count: Number(data.count) || 0, total: Number(data.total) || 0 };
  } catch (error) {
    if (token !== searchToken) return;
    state.searchResults = [];
    state.searchSummary = null;
    toast(error.message);
  }

  state.searching = false;
  renderRows();
}

async function copyPath(path) {
  try {
    await navigator.clipboard.writeText(path);
    toast("Path copied");
  } catch {
    toast("Could not copy the path");
  }
}

const CARET_SVG = `<svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M9 6l6 6-6 6" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" /></svg>`;

const FOLDER_SVG = `<svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M3 7.6A2.6 2.6 0 0 1 5.6 5h3.1l1.9 2.1h7.8A2.6 2.6 0 0 1 21 9.7v7.7A2.6 2.6 0 0 1 18.4 20H5.6A2.6 2.6 0 0 1 3 17.4V7.6Z" fill="currentColor" /></svg>`;

const FILE_SVG = `<svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M7 3.5h6.4L19 9.1v11.4H7z" stroke="currentColor" stroke-width="1.7" stroke-linejoin="round" /><path d="M13.4 3.5V9H19" stroke="currentColor" stroke-width="1.7" stroke-linejoin="round" /></svg>`;

const GROUP_SVG = `<svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M5 5.5h8.6L18 9.9v8.6H5z" stroke="currentColor" stroke-width="1.5" stroke-linejoin="round" /><path d="M9 2.8h8.4L21.5 6.9v8.4" stroke="currentColor" stroke-width="1.4" stroke-linejoin="round" opacity=".55" /></svg>`;

const WARN_SVG = `<svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M12 3.6 21 19.5H3L12 3.6Z" stroke="currentColor" stroke-width="1.6" stroke-linejoin="round" /><path d="M12 9.4v4.3" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" /><circle cx="12" cy="16.4" r="1" fill="currentColor" /></svg>`;

const TRASH_SVG = `<svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M4.5 7h15" stroke="currentColor" stroke-width="1.7" stroke-linecap="round"/><path d="M9.5 7V5.2A1.2 1.2 0 0 1 10.7 4h2.6a1.2 1.2 0 0 1 1.2 1.2V7" stroke="currentColor" stroke-width="1.7" stroke-linejoin="round"/><path d="M6.5 7l.8 11.3A1.7 1.7 0 0 0 9 20h6a1.7 1.7 0 0 0 1.7-1.7L17.5 7" stroke="currentColor" stroke-width="1.7" stroke-linejoin="round"/></svg>`;

function percentText(share) {
  if (!Number.isFinite(share) || share <= 0) return "0.0%";
  return share >= 0.1 ? `${share.toFixed(1)}%` : "<0.1%";
}

function makeRow(node, depth, parentSize, matchPath) {
  const file = Boolean(node.isFile);
  const note = Boolean(node.isNote);
  const group = Boolean(node.isGroup);
  const groupOpen = group && state.openGroups.has(node.parentId);
  const canExpand = !matchPath && !file && !note && !group && node.childCount > 0;
  const open = canExpand && state.expanded.has(node.id);
  const dot = file ? node.name.lastIndexOf(".") : -1;
  const baseName = dot > 0 ? node.name.slice(0, dot) : node.name;
  const extension = dot > 0 ? node.name.slice(dot) : "";

  const row = document.createElement("div");
  row.className = group ? "row is-group" : file ? "row is-file" : note ? "row is-note" : "row";
  row.dataset.id = String(node.id);
  row.title = group
    ? groupOpen
      ? "Hide these files"
      : "Show these files"
    : matchPath
      ? "Copy full path"
      : "Click to copy the path, right-click to delete";

  const indent = Math.max(0, depth) * 16;
  row.innerHTML = `
    <span class="row-name">
      <span class="tree-indent" style="width:${indent}px" aria-hidden="true"></span>
      ${
        group
          ? `<button class="files-toggle${groupOpen ? " is-open" : ""}" type="button" aria-label="${
              groupOpen ? "Hide" : "Show"
            } these files">${groupOpen ? "–" : "+"}</button>`
          : canExpand
            ? `<button class="caret${open ? " is-open" : ""}" type="button" aria-label="${
                open ? "Collapse" : "Expand"
              }">${CARET_SVG}</button>`
            : '<span class="caret-spacer" aria-hidden="true"></span>'
      }
      ${
        note
          ? '<span class="node-glyph" aria-hidden="true"></span>'
          : `<span class="node-glyph${file ? " is-files" : ""}${group ? " is-group" : ""}">${file ? FILE_SVG : group ? GROUP_SVG : FOLDER_SVG}</span>`
      }
      <span class="node-text">
        <span class="node-line">
          <span class="node-name"></span>
          ${extension ? '<span class="node-ext"></span>' : ""}
        </span>
        ${matchPath ? '<span class="node-path"></span>' : ""}
      </span>
    </span>
    <span class="row-pct">${matchPath || note ? "" : '<span class="mini-bar"><span></span></span><span class="pct-text"></span>'}</span>
    <span class="row-size"></span>`;

  row.querySelector(".node-name").textContent = baseName;
  if (extension) row.querySelector(".node-ext").textContent = extension;
  if (matchPath) row.querySelector(".node-path").textContent = matchPath;
  row.querySelector(".row-size").textContent = note ? "" : fmtBytes(node.size);

  if (!matchPath && !note) {
    const share = parentSize ? Math.min(100, (node.size / parentSize) * 100) : 0;
    row.querySelector(".mini-bar span").style.width = `${share > 0 ? Math.max(1.5, share).toFixed(2) : 0}%`;
    row.querySelector(".pct-text").textContent = percentText(share);
  }

  return row;
}

function renderRows() {
  const host = $("#rows");
  host.innerHTML = "";
  if (!state.result) return;

  const query = state.query.trim();
  if (query) {
    if (state.searching) {
      host.innerHTML = '<p class="hint pad">Searching…</p>';
      return;
    }
    const matches = state.searchResults || [];
    if (!matches.length) {
      host.innerHTML = '<p class="hint pad">Nothing matches that search.</p>';
      return;
    }
    const fragment = document.createDocumentFragment();
    const summary = state.searchSummary;
    if (summary && summary.count > 0) {
      const line = document.createElement("p");
      line.className = "search-summary";
      const noun = summary.count === 1 ? "match" : "matches";
      const rest = summary.count > matches.length ? ` · showing the ${matches.length} biggest` : "";
      line.textContent = `${fmtCount(summary.count)} ${noun} · ${fmtBytes(summary.total)}${rest}`;
      fragment.appendChild(line);
    }
    for (const match of matches) {
      const row = makeRow(match, 0, 0, match.path);
      rowData.set(row, { node: match, parentSize: 0, matchPath: match.path });
      fragment.appendChild(row);
    }
    host.appendChild(fragment);
    return;
  }

  const fragment = document.createDocumentFragment();
  for (const item of treeRows()) {
    if (item.loading) {
      const row = document.createElement("div");
      row.className = "row is-loading";
      row.innerHTML = `<span class="row-name"><span class="tree-indent" style="width:${
        item.depth * 16
      }px" aria-hidden="true"></span><span class="node-name">Loading…</span></span>`;
      fragment.appendChild(row);
      continue;
    }
    const row = makeRow(item.node, item.depth, item.parentSize);
    rowData.set(row, item);
    fragment.appendChild(row);
  }
  host.appendChild(fragment);
}

function itemPath(item) {
  const node = item.node;
  if (node.path) return node.path;
  if (!node.isFile) return nodePath(node);
  const parent = state.byId.get(node.parentId);
  const base = parent ? nodePath(parent) : "";
  if (!base) return node.name;
  return base.endsWith("\\") ? `${base}${node.name}` : `${base}\\${node.name}`;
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

/* ---------------------------------------------------------------- recycle -- */

const RECYCLE_KEY = "disksort.recycle";

function recycleEnabled() {
  try {
    const stored = localStorage.getItem(RECYCLE_KEY);
    return stored === null ? true : stored === "1";
  } catch {
    return true;
  }
}

function applyRecycleText() {
  const enabled = recycleEnabled();
  const toggle = $("#recycleToggle");
  if (toggle) toggle.checked = enabled;

  const note = $("#deleteNote");
  if (note) {
    note.textContent = enabled
      ? "It moves to the Recycle Bin — empty the Bin to actually free the space."
      : "This deletes it from disk straight away — it does not go to the Recycle Bin.";
  }

  const dupeNote = $("#dupeDeleteNote");
  if (dupeNote) {
    dupeNote.textContent = enabled
      ? "It moves to the Recycle Bin — empty the Bin to actually free the space."
      : "This deletes it from disk straight away — it does not go to the Recycle Bin.";
  }

  const confirm = $("#confirmDelete");
  if (confirm && !confirm.disabled) confirm.textContent = enabled ? "Move to Bin" : "Delete";

  const dupeConfirm = $("#confirmDupeDelete");
  if (dupeConfirm && !dupeConfirm.disabled) dupeConfirm.textContent = enabled ? "Move to Bin" : "Delete";
}

$("#recycleToggle").addEventListener("change", (event) => {
  try {
    localStorage.setItem(RECYCLE_KEY, event.target.checked ? "1" : "0");
  } catch {
    // Best effort: the choice still applies for this session.
  }
  applyRecycleText();
});

applyRecycleText();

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
    state.admin = Boolean(info.admin);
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

/* ----------------------------------------------------- menu and deleting -- */

const rowData = new WeakMap();
const menu = $("#menu");
let menuTarget = null;
let pendingDelete = null;

function closeMenu() {
  menu.hidden = true;
  menuTarget = null;
}

function openMenu(event, item) {
  const node = item.node;
  menuTarget = item;

  $("#menuWarn").hidden = !node.risk;
  $("#menuWarn").dataset.risk = node.risk || "";
  $("#menuWarnText").textContent = node.why || "";

  $("#menuDeleteLabel").textContent = node.isFile ? "Delete file" : "Delete folder";
  $("#menuOpenLabel").textContent = node.isFile ? "Show in Explorer" : "Open in Explorer";
  const badge = $("#menuDeleteRisk");
  badge.hidden = !node.risk;
  badge.dataset.risk = node.risk || "";
  badge.innerHTML = node.risk ? WARN_SVG : "";

  menu.hidden = false;
  const rect = menu.getBoundingClientRect();
  const left = Math.max(8, Math.min(event.clientX, window.innerWidth - rect.width - 8));
  const top = Math.max(8, Math.min(event.clientY, window.innerHeight - rect.height - 8));
  menu.style.left = `${left}px`;
  menu.style.top = `${top}px`;
}

function closeDelete() {
  $("#deleteModal").hidden = true;
  pendingDelete = null;
}

function openDelete(item) {
  const node = item.node;
  pendingDelete = item;

  $("#deleteTitle").textContent = node.isFile ? "Delete file" : "Delete folder";
  $("#deletePath").textContent = itemPath(item);

  const bits = [fmtBytes(node.size)];
  if (!node.isFile && node.childCount > 0) bits.push(`${fmtCount(node.childCount)} subfolders`);
  if (!node.isFile && node.directCount > 0) bits.push(`${fmtCount(node.directCount)} files inside`);
  $("#deleteMeta").textContent = bits.join(" · ");

  const warning = $("#deleteWarning");
  warning.hidden = !node.risk;
  warning.dataset.risk = node.risk || "";
  if (node.risk) {
    $("#deleteWarningTitle").textContent = node.risk === "system" ? "Windows may need this" : "This belongs to a game";
    $("#deleteWarningText").textContent =
      node.risk === "system"
        ? "Removing parts of Windows can stop updates, apps or Windows itself from starting. Only delete this if you are sure."
        : "Files like .pak, .pkg, .ucas and .utoc hold a game's content. Delete one and that game can break until you verify or reinstall it.";
  }

  $("#confirmDelete").disabled = false;
  applyRecycleText();
  $("#deleteModal").hidden = false;
  $("#confirmDelete").focus();
}

function afterDelete(item, freed) {
  const node = item.node;
  const parentId = node.parentId;

  if (state.searchResults) {
    state.searchResults = state.searchResults.filter((entry) => entry !== node);
    if (state.searchSummary) {
      state.searchSummary.count = Math.max(0, state.searchSummary.count - 1);
      state.searchSummary.total = Math.max(0, state.searchSummary.total - freed);
    }
  }

  if (node.isFile) {
    const parent = state.byId.get(parentId);
    if (parent) {
      parent.directCount = Math.max(0, (parent.directCount || 0) - 1);
      parent.directSize = Math.max(0, (parent.directSize || 0) - freed);
    }
    state.files.set(
      parentId,
      (state.files.get(parentId) || []).filter((file) => file.name !== node.name),
    );
  } else {
    const parent = state.byId.get(parentId);
    if (parent) parent.childCount = Math.max(0, (parent.childCount || 0) - 1);
    state.children.set(
      parentId,
      (state.children.get(parentId) || []).filter((child) => child.id !== node.id),
    );
    state.byId.delete(node.id);
    state.children.delete(node.id);
    state.files.delete(node.id);
    state.expanded.delete(node.id);
  }

  let cursor = state.byId.get(parentId);
  while (cursor) {
    cursor.size = Math.max(0, cursor.size - freed);
    const up = cursor.parentId;
    cursor = up === null || up === undefined ? null : state.byId.get(up);
  }

  renderRows();
}

$("#menuCopy").addEventListener("click", () => {
  if (menuTarget) copyPath(itemPath(menuTarget));
  closeMenu();
});

$("#menuOpen").addEventListener("click", async () => {
  const item = menuTarget;
  closeMenu();
  if (!item) return;

  const node = item.node;
  const query = node.isFile
    ? `kind=file&parent=${encodeURIComponent(node.parentId)}&name=${encodeURIComponent(node.name)}`
    : `kind=folder&id=${encodeURIComponent(node.id)}`;

  try {
    const response = await fetch(`/api/open?${query}`, { cache: "no-store" });
    if (!response.ok) {
      const data = await response.json().catch(() => ({}));
      throw new Error(data.error || "Explorer would not open that");
    }
  } catch (error) {
    toast(error.message);
  }
});

$("#menuDelete").addEventListener("click", () => {
  const item = menuTarget;
  closeMenu();
  if (item) openDelete(item);
});

$("#cancelDelete").addEventListener("click", closeDelete);
$("#deleteModal").querySelector("[data-close-delete]").addEventListener("click", closeDelete);

$("#confirmDelete").addEventListener("click", async () => {
  const item = pendingDelete;
  if (!item) return;

  const node = item.node;
  const button = $("#confirmDelete");
  button.disabled = true;
  button.textContent = "Deleting…";

  const recycle = recycleEnabled();
  const target = node.isFile
    ? `kind=file&parent=${encodeURIComponent(node.parentId)}&name=${encodeURIComponent(node.name)}`
    : `kind=folder&id=${encodeURIComponent(node.id)}`;
  const query = `${target}&recycle=${recycle ? "1" : "0"}`;

  try {
    const response = await fetch(`/api/delete?${query}`, { method: "POST", cache: "no-store" });
    const data = await response.json();
    if (!response.ok) throw new Error(data.error || "Could not delete that");

    const freed = Number(data.freed) || 0;
    closeDelete();
    afterDelete(item, freed);
    toast(
      recycle
        ? `Moved ${node.name} to the Recycle Bin · ${fmtBytes(freed)} (empty the Bin to free it)`
        : `Deleted ${node.name} · ${fmtBytes(freed)} freed`,
    );
  } catch (error) {
    button.disabled = false;
    applyRecycleText();
    toast(error.message);
  }
});

document.addEventListener("click", (event) => {
  if (!menu.hidden && !event.target.closest("#menu")) closeMenu();
});

document.addEventListener("scroll", closeMenu, true);

document.addEventListener("keydown", (event) => {
  if (event.key !== "Escape") return;
  if (!menu.hidden) closeMenu();
  if (!$("#deleteModal").hidden) closeDelete();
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
  restoreSaved(selectedDrive());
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
  clearTimeout(state.searchTimer);
  state.searchTimer = setTimeout(() => runSearch(state.query.trim()), 160);
});

$("#sort").addEventListener("change", (event) => {
  state.order = event.target.value === "asc" ? "asc" : "desc";
  renderRows();
});

$("#rows").addEventListener("click", (event) => {
  const row = event.target.closest(".row");
  if (!row || !row.dataset.id) return;

  const item = rowData.get(row);
  if (item?.node.isGroup) {
    toggleGroup(Number(item.node.parentId));
    return;
  }

  if (event.target.closest(".caret")) {
    const node = state.byId.get(Number(row.dataset.id));
    if (node) toggleNode(node);
    return;
  }

  if (row.classList.contains("is-note")) {
    toast("Only the largest items here are listed — search to find the rest");
    return;
  }

  if (item) {
    copyPath(itemPath(item));
    return;
  }

  const match = (state.searchResults || []).find((entry) => String(entry.id) === row.dataset.id);
  if (match?.path) copyPath(match.path);
});

$("#rows").addEventListener("contextmenu", (event) => {
  const row = event.target.closest(".row");
  const item = row ? rowData.get(row) : null;
  if (!item || item.node.isNote || item.node.isGroup) return;
  event.preventDefault();
  openMenu(event, item);
});

loadDrives()
  .then(async () => {
    if (state.result) return;
    renderTypes([]);
    await restoreSaved(selectedDrive());
  })
  .catch((error) => {
    $("#errorText").textContent = error.message;
    show($("#errorPanel"));
  });

loadAppVersion().then(() => checkForUpdates());
setInterval(() => checkForUpdates(), 6 * 60 * 60 * 1000);

/* ---------------------------------------------------------------- views -- */

function setView(view) {
  state.view = view;
  const scanView = view === "scan";
  const dupesView = view === "dupes";
  const tempView = view === "temp";

  for (const [selector, active] of [
    ["#navScan", scanView],
    ["#navDupes", dupesView],
    ["#navTemp", tempView],
  ]) {
    const button = $(selector);
    button.classList.toggle("is-active", active);
    if (active) button.setAttribute("aria-current", "page");
    else button.removeAttribute("aria-current");
  }

  $("#dupesSection").hidden = !dupesView;
  $("#tempSection").hidden = !tempView;
  $("#results").hidden = !scanView || !state.result;
  $("#emptyState").hidden = view !== "scan" || Boolean(state.result);

  if (tempView) loadTemp();
  if (dupesView) renderDupes();
}

$("#navScan").addEventListener("click", () => setView("scan"));
$("#navDupes").addEventListener("click", () => setView("dupes"));
$("#navTemp").addEventListener("click", () => setView("temp"));

/* ----------------------------------------------------------------- temp -- */

async function loadTemp() {
  const host = $("#tempRows");
  host.innerHTML = '<p class="hint pad">Measuring temp folders…</p>';

  try {
    const response = await fetch("/api/temp", { cache: "no-store" });
    const data = await response.json();
    if (!response.ok) throw new Error(data.error || "Could not read the temp folders");

    state.temp = data;
    $("#tempSub").textContent = `${fmtCount(data.files)} files · ${fmtBytes(data.total)}`;
    $("#cleanTemp").disabled = !data.total;

    host.innerHTML = "";
    for (const location of data.locations) {
      const row = document.createElement("div");
      row.className = "temp-row";
      row.innerHTML =
        '<div><strong></strong><span class="temp-path"></span></div><span class="right"></span><span class="right"></span>';
      row.querySelector("strong").textContent = location.label;
      row.querySelector(".temp-path").textContent = location.path;
      row.children[1].textContent = fmtCount(location.files);
      row.children[2].textContent = fmtBytes(location.size);
      host.appendChild(row);
    }
  } catch (error) {
    host.innerHTML = "";
    $("#tempSub").textContent = "Could not measure the temp folders";
    toast(error.message);
  }
}

$("#refreshTemp").addEventListener("click", loadTemp);

const cleanModal = $("#cleanModal");
function closeClean() {
  cleanModal.hidden = true;
}
$("#cancelClean").addEventListener("click", closeClean);
cleanModal.querySelector("[data-close-clean]").addEventListener("click", closeClean);

$("#cleanTemp").addEventListener("click", () => {
  const data = state.temp;
  if (!data) return;
  $("#cleanMeta").textContent = `${fmtBytes(data.total)} across ${fmtCount(data.files)} files`;
  cleanModal.hidden = false;
  $("#confirmClean").focus();
});

$("#confirmClean").addEventListener("click", async () => {
  const button = $("#confirmClean");
  button.disabled = true;
  button.textContent = "Cleaning…";

  try {
    const response = await fetch("/api/temp/clean", { method: "POST", cache: "no-store" });
    const data = await response.json();
    if (!response.ok) throw new Error(data.error || "Could not clean the temp folders");

    closeClean();
    toast(
      `Freed ${fmtBytes(data.freed)}${data.skipped ? ` · ${fmtCount(data.skipped)} items were in use` : ""}`,
    );
    await loadTemp();
  } catch (error) {
    toast(error.message);
  } finally {
    button.disabled = false;
    button.textContent = "Clean";
  }
});

/* ------------------------------------------------------------- duplicates -- */

const dupes = state.dupes;
const DUPE_LIST_LIMIT = 300;

function dupeName(path) {
  const cut = path.lastIndexOf("\\");
  return cut >= 0 ? path.slice(cut + 1) : path;
}

function dupeFolder(path) {
  const parts = path.split("\\");
  return parts.length > 1 ? `${parts[0]}\\${parts[1]}` : path;
}

function dupeReclaimable(group) {
  return group.size * Math.max(0, group.copies.length - 1);
}

function dupeMatches(group, query, type, folder) {
  return group.copies.some((copy) => {
    if (folder !== "all" && !copy.path.toLowerCase().startsWith(folder.toLowerCase())) return false;
    if (type !== "all" && typeOf(dupeName(copy.path)).slug !== type) return false;
    if (query && !copy.path.toLowerCase().includes(query)) return false;
    return true;
  });
}

function visibleDupeGroups() {
  const query = dupes.query.trim().toLowerCase();
  return dupes.groups.filter((group) => dupeMatches(group, query, dupes.type, dupes.folder));
}

function endDupesRun() {
  clearInterval(dupes.timer);
  dupes.timer = null;
  dupes.running = false;
  $("#dupesStart").disabled = false;
  $("#dupesStart").textContent = "Find duplicates";
  $("#dupesCancel").hidden = true;
  hide($("#dupesProgress"));
}

function resetDupes() {
  endDupesRun();
  dupes.groups = [];
  dupes.keep = new Map();
  dupes.open = new Set();
  dupes.meta = null;
  dupes.query = "";
  dupes.type = "all";
  dupes.folder = "all";
  if ($("#dupesQuery")) $("#dupesQuery").value = "";
  buildDupesFilters();
  renderDupes();
}

async function startDupes() {
  if (dupes.running) return;

  const drive = state.result?.drive.id || selectedDrive()?.id;
  if (!drive) {
    toast("Pick a drive first");
    return;
  }

  dupes.running = true;
  dupes.runId += 1;
  dupes.min = Number($("#dupesMin").value);
  dupes.liveAt = 0;
  dupes.liveCount = -1;
  $("#dupesStart").disabled = true;
  $("#dupesStart").textContent = "Checking…";
  $("#dupesCancel").hidden = false;
  $("#dpFiles").textContent = "0";
  $("#dpBytes").textContent = "0 B";
  $("#dpElapsed").textContent = "0s";
  $("#dpNote").textContent = state.result
    ? "Grouping files in the scan already in memory…"
    : "No scan yet — the drive is being read once before comparing…";
  show($("#dupesProgress"));

  try {
    const response = await fetch(
      `/api/dupes/start?drive=${encodeURIComponent(drive)}&min=${dupes.min}`,
      { method: "POST", cache: "no-store" },
    );
    const data = await response.json().catch(() => ({}));
    if (!response.ok) throw new Error(data.error || "Could not start the duplicate check");

    clearInterval(dupes.timer);
    dupes.timer = setInterval(pollDupes, 400);
    await pollDupes();
  } catch (error) {
    endDupesRun();
    toast(error.message);
  }
}

async function pollDupes() {
  if (dupes.polling) return;
  dupes.polling = true;

  try {
    const response = await fetch("/api/dupes/progress", { cache: "no-store" });
    const data = await response.json();
    if (!response.ok) throw new Error(data.error || "Lost track of the duplicate check");

    $("#dpFiles").textContent = fmtCount(data.checked);
    $("#dpBytes").textContent = fmtBytes(data.bytesRead);
    $("#dpElapsed").textContent = fmtDuration(data.elapsedMs);
    const note = [`${fmtCount(data.candidates)} files with a same-size twin`];
    if (data.skipped) note.push(`${fmtCount(data.skipped)} skipped`);
    if (data.paused) note.push("paused while the drive is scanned");
    $("#dpNote").textContent = note.join(" · ");

    if (data.state === "running") {
      if (data.groups > 0 && data.groups !== dupes.liveCount && Date.now() - dupes.liveAt > 1200) {
        await applyLiveDupes();
      }
      return;
    }

    endDupesRun();
    if (data.state === "done") await loadDupesResult();
    else if (data.state === "cancelled") {
      await syncDupesAfterCancel();
      toast("Cancelled — nothing was changed");
    } else toast(data.error || "The duplicate check failed");
  } catch (error) {
    endDupesRun();
    toast(error.message);
  } finally {
    dupes.polling = false;
  }
}

function adoptDupes(data, { reset = false } = {}) {
  dupes.meta = data;
  dupes.groups = (data.groups || []).map((group) => ({
    ...group,
    copies: (group.copies || []).map((copy) => ({ ...copy })),
  }));

  if (reset) {
    dupes.keep = new Map();
    dupes.open = new Set();
  }
  for (const group of dupes.groups) {
    const kept = dupes.keep.get(group.id);
    if (!kept || !group.copies.some((copy) => copy.path === kept)) {
      if (group.copies.length) dupes.keep.set(group.id, group.copies[0].path);
    }
  }

  dupes.liveCount = dupes.groups.length;
  buildDupesFilters();
  renderDupes();
}

async function applyLiveDupes() {
  dupes.liveAt = Date.now();
  const runId = dupes.runId;
  try {
    const response = await fetch("/api/dupes/result", { cache: "no-store" });
    if (!response.ok) return;
    const data = await response.json();
    if (!Array.isArray(data.groups) || !data.groups.length) return;
    // A late answer from an earlier poll must not overwrite the finished list.
    if (runId !== dupes.runId || !dupes.running || data.state !== "running") return;

    adoptDupes(data);
    $("#dupesSub").textContent = `${fmtCount(dupes.groups.length)} groups so far — still checking…`;
  } catch {
    // Keep the last view; the next poll tries again.
  }
}

async function syncDupesAfterCancel() {
  try {
    const response = await fetch("/api/dupes/result", { cache: "no-store" });
    if (!response.ok) return;
    adoptDupes(await response.json());
  } catch {
    // The previous list stays on screen.
  }
}

async function loadDupesResult() {
  const response = await fetch("/api/dupes/result", { cache: "no-store" });
  const data = await response.json();
  if (!response.ok) throw new Error(data.error || "Could not read the duplicate results");

  dupes.query = "";
  dupes.type = "all";
  dupes.folder = "all";
  $("#dupesQuery").value = "";
  adoptDupes(data, { reset: true });

  if (dupes.groups.length) {
    const space = dupes.groups.reduce((sum, group) => sum + dupeReclaimable(group), 0);
    toast(`Found ${fmtCount(dupes.groups.length)} groups · ${fmtBytes(space)} reclaimable`);
  } else {
    toast("No identical files above that size");
  }
}

function fillDupesSelect(select, options, value) {
  select.innerHTML = "";
  for (const option of options) {
    const element = document.createElement("option");
    element.value = option.value;
    element.textContent = option.label;
    select.appendChild(element);
  }
  const chosen = options.some((option) => option.value === value) ? value : options[0].value;
  select.value = chosen;
  return chosen;
}

function buildDupesFilters() {
  const types = new Set();
  const folders = new Set();
  for (const group of dupes.groups) {
    for (const copy of group.copies) {
      types.add(typeOf(dupeName(copy.path)).slug);
      folders.add(dupeFolder(copy.path));
    }
  }

  const typeOptions = [{ value: "all", label: "All types" }].concat(
    TYPE_GROUPS.filter((group) => types.has(group.slug)).map((group) => ({
      value: group.slug,
      label: group.label,
    })),
  );
  const folderOptions = [{ value: "all", label: "All folders" }].concat(
    [...folders].sort((a, b) => a.localeCompare(b)).map((folder) => ({ value: folder, label: folder })),
  );

  dupes.type = fillDupesSelect($("#dupesType"), typeOptions, dupes.type);
  dupes.folder = fillDupesSelect($("#dupesFolder"), folderOptions, dupes.folder);
  $("#dupesFilters").hidden = !dupes.groups.length;
}

function renderDupes() {
  const host = $("#dupesGroups");
  host.innerHTML = "";

  if (!dupes.groups.length) {
    hide($("#dupesSummary"));
    if (dupes.running) return;

    const empty = document.createElement("p");
    empty.className = "dupe-empty";
    empty.textContent = dupes.meta
      ? "No identical files above that size. Try a smaller minimum."
      : "Press “Find duplicates” to compare file contents on this drive. Read-only — nothing changes until you delete something.";
    host.appendChild(empty);
    $("#dupesSub").textContent = "Identical files, biggest waste first";
    return;
  }

  const visible = visibleDupeGroups();
  const reclaimable = dupes.groups.reduce((sum, group) => sum + dupeReclaimable(group), 0);
  const copies = dupes.groups.reduce((sum, group) => sum + group.copies.length, 0);

  const summary = $("#dupesSummary");
  summary.hidden = false;
  summary.textContent = "";
  const lead = document.createElement("strong");
  lead.textContent = `${fmtBytes(reclaimable)} reclaimable`;
  const rest = document.createElement("span");
  rest.textContent = ` · ${fmtCount(dupes.groups.length)} groups · ${fmtCount(copies)} copies${
    visible.length === dupes.groups.length ? "" : ` · showing ${fmtCount(visible.length)}`
  }`;
  summary.append(lead, rest);

  const drive = dupes.meta?.drive || state.result?.drive.id;
  $("#dupesSub").textContent = drive
    ? `Identical files on ${drive}, biggest waste first`
    : "Identical files, biggest waste first";

  if (!visible.length) {
    const empty = document.createElement("p");
    empty.className = "dupe-empty";
    empty.textContent = "No group matches those filters.";
    host.appendChild(empty);
    return;
  }

  // Big drives can produce thousands of groups; the filters narrow it down faster than scrolling.
  const shown = visible.slice(0, DUPE_LIST_LIMIT);
  const fragment = document.createDocumentFragment();
  for (const group of shown) fragment.appendChild(dupeGroupCard(group));
  host.appendChild(fragment);

  if (visible.length > shown.length) {
    const more = document.createElement("p");
    more.className = "dupe-empty";
    more.textContent = `Showing the ${fmtCount(shown.length)} biggest groups — use the type, folder or path filters to see the rest.`;
    host.appendChild(more);
  }
}

function dupeGroupCard(group) {
  const open = dupes.open.has(group.id);
  const card = document.createElement("div");
  card.className = "dupe-group";
  card.dataset.hash = group.id;

  const head = document.createElement("button");
  head.type = "button";
  head.className = "dupe-head";
  head.setAttribute("aria-expanded", String(open));
  head.innerHTML = `
    <span class="dupe-caret${open ? " is-open" : ""}" aria-hidden="true">${CARET_SVG}</span>
    <span class="dupe-head-main">
      <strong class="dupe-count"></strong>
      <span class="dupe-name"></span>
    </span>
    <span class="dupe-size"></span>
    <span class="dupe-take"><strong></strong><span>reclaimable</span></span>`;
  head.querySelector(".dupe-count").textContent = `${group.copies.length} copies`;
  head.querySelector(".dupe-name").textContent = dupeName(group.copies[0].path);
  head.querySelector(".dupe-size").textContent = `${fmtBytes(group.size)} each`;
  head.querySelector(".dupe-take strong").textContent = fmtBytes(dupeReclaimable(group));

  const body = document.createElement("div");
  body.className = "dupe-copies";
  body.hidden = !open;
  for (const copy of group.copies) body.appendChild(dupeCopyRow(group, copy));

  const actions = document.createElement("div");
  actions.className = "dupe-actions";
  const prune = document.createElement("button");
  prune.type = "button";
  prune.className = "ghost tiny";
  prune.dataset.act = "prune";
  prune.textContent = `Delete ${group.copies.length - 1} copies · ${fmtBytes(dupeReclaimable(group))}`;
  actions.appendChild(prune);
  body.appendChild(actions);

  card.append(head, body);
  return card;
}

function dupeCopyRow(group, copy) {
  const kept = dupes.keep.get(group.id) === copy.path;

  const row = document.createElement("div");
  row.className = "dupe-copy";
  row.dataset.path = copy.path;

  const tag = document.createElement("button");
  tag.type = "button";
  tag.className = `dupe-tag${kept ? " is-keep" : ""}`;
  tag.dataset.act = "keep";
  tag.setAttribute("aria-pressed", String(kept));
  tag.title = kept ? "This copy is kept" : "Keep this copy instead";
  tag.textContent = "Keep";

  const main = document.createElement("div");
  main.className = "dupe-copy-main";
  const path = document.createElement("span");
  path.className = "dupe-copy-path";
  path.textContent = copy.path;
  path.title = copy.path;
  const meta = document.createElement("span");
  meta.className = "dupe-copy-meta";
  meta.textContent = `${fmtDate(copy.mtime)} · ${fmtBytes(group.size)}`;
  main.append(path, meta);

  const actions = document.createElement("div");
  actions.className = "dupe-copy-actions";
  for (const action of [
    { act: "open", label: "Open" },
    { act: "copy", label: "Copy path" },
    { act: "delete", label: "Delete", danger: true },
  ]) {
    const button = document.createElement("button");
    button.type = "button";
    button.className = `link-btn${action.danger ? " is-danger" : ""}`;
    button.dataset.act = action.act;
    button.textContent = action.label;
    actions.appendChild(button);
  }

  row.append(tag, main, actions);
  return row;
}

function dupeTargets(pending) {
  if (pending.kind === "copy") return pending.group.copies.filter((copy) => copy.path === pending.copy.path);
  const keep = dupes.keep.get(pending.group.id);
  return pending.group.copies.filter((copy) => copy.path !== keep);
}

function closeDupeDelete() {
  $("#dupeDeleteModal").hidden = true;
  dupes.pending = null;
}

function askDupeDelete(pending) {
  const targets = dupeTargets(pending);
  if (!targets.length) {
    toast("There is only one copy left in this group");
    return;
  }

  dupes.pending = pending;
  $("#dupeDeleteTitle").textContent = targets.length === 1 ? "Delete this copy?" : `Delete ${targets.length} copies?`;
  $("#dupeDeletePath").textContent =
    pending.kind === "copy" ? pending.copy.path : `Keeping ${dupes.keep.get(pending.group.id) || "one copy"}`;
  $("#dupeDeleteMeta").textContent = `${fmtCount(targets.length)} ${
    targets.length === 1 ? "file" : "files"
  } · ${fmtBytes(pending.group.size * targets.length)}`;

  const risky = targets.find((copy) => copy.risk);
  const warning = $("#dupeDeleteWarning");
  warning.hidden = !risky;
  warning.dataset.risk = risky?.risk || "";
  if (risky) {
    $("#dupeDeleteWarningTitle").textContent =
      risky.risk === "system" ? "Windows may need this" : "This belongs to a game";
    $("#dupeDeleteWarningText").textContent = risky.why || "";
  }

  $("#confirmDupeDelete").disabled = false;
  applyRecycleText();
  $("#dupeDeleteModal").hidden = false;
  $("#confirmDupeDelete").focus();
}

function dropDupeCopies(deleted) {
  if (!deleted.size) return;

  const next = [];
  for (const group of dupes.groups) {
    const copies = group.copies.filter((copy) => !deleted.has(copy.path));
    if (copies.length < 2) continue;
    if (!copies.some((copy) => copy.path === dupes.keep.get(group.id))) {
      dupes.keep.set(group.id, copies[0].path);
    }
    next.push({ ...group, copies });
  }

  dupes.groups = next;
  buildDupesFilters();
  renderDupes();
}

async function openDupesPath(path) {
  try {
    const response = await fetch(`/api/open?kind=path&path=${encodeURIComponent(path)}`, { cache: "no-store" });
    if (!response.ok) {
      const data = await response.json().catch(() => ({}));
      throw new Error(data.error || "Explorer would not open that");
    }
  } catch (error) {
    toast(error.message);
  }
}

async function confirmDupeDelete() {
  const pending = dupes.pending;
  if (!pending) return;

  const targets = dupeTargets(pending);
  if (!targets.length) {
    closeDupeDelete();
    return;
  }

  const button = $("#confirmDupeDelete");
  button.disabled = true;
  button.textContent = "Deleting…";

  const recycle = recycleEnabled();
  const query = new URLSearchParams();
  if (pending.kind === "group") {
    query.set("group", pending.group.id);
    query.set("keep", dupes.keep.get(pending.group.id) || "");
  } else {
    query.set("path", pending.copy.path);
  }
  query.set("recycle", recycle ? "1" : "0");

  try {
    const response = await fetch(`/api/dupes/delete?${query.toString()}`, {
      method: "POST",
      cache: "no-store",
    });
    const data = await response.json();
    if (!response.ok) throw new Error(data.error || "Could not delete those files");

    const deleted = new Set(data.deleted || []);
    const skipped = Array.isArray(data.skipped) ? data.skipped.length : 0;
    dropDupeCopies(deleted);
    closeDupeDelete();

    const parts = [];
    if (deleted.size) {
      parts.push(
        recycle
          ? `Moved ${fmtCount(deleted.size)} to the Recycle Bin · ${fmtBytes(data.freed)} (empty the Bin to free it)`
          : `Deleted ${fmtCount(deleted.size)} · ${fmtBytes(data.freed)} freed`,
      );
    }
    if (skipped) parts.push(`${fmtCount(skipped)} skipped — in use or already gone`);
    toast(parts.join(" · ") || "Nothing was deleted");
  } catch (error) {
    button.disabled = false;
    applyRecycleText();
    toast(error.message);
  }
}

$("#dupesStart").addEventListener("click", startDupes);

$("#dupesCancel").addEventListener("click", async () => {
  try {
    await fetch("/api/dupes/cancel", { method: "POST", cache: "no-store" });
    toast("Cancelling…");
  } catch (error) {
    toast(error.message);
  }
});

$("#dupesType").addEventListener("change", (event) => {
  dupes.type = event.target.value;
  renderDupes();
});

$("#dupesFolder").addEventListener("change", (event) => {
  dupes.folder = event.target.value;
  renderDupes();
});

$("#dupesQuery").addEventListener("input", (event) => {
  dupes.query = event.target.value;
  renderDupes();
});

$("#dupesGroups").addEventListener("click", (event) => {
  const card = event.target.closest(".dupe-group");
  if (!card) return;
  const group = dupes.groups.find((entry) => entry.id === card.dataset.hash);
  if (!group) return;

  if (event.target.closest(".dupe-head")) {
    if (dupes.open.has(group.id)) dupes.open.delete(group.id);
    else dupes.open.add(group.id);
    renderDupes();
    return;
  }

  const action = event.target.closest("[data-act]");
  if (!action) return;
  if ((action.dataset.act === "delete" || action.dataset.act === "prune") && dupes.running) {
    toast("Wait for the check to finish");
    return;
  }
  const copyRow = event.target.closest(".dupe-copy");
  const copy = copyRow ? group.copies.find((entry) => entry.path === copyRow.dataset.path) : null;

  if (action.dataset.act === "keep" && copy) {
    dupes.keep.set(group.id, copy.path);
    renderDupes();
    return;
  }
  if (action.dataset.act === "open" && copy) {
    openDupesPath(copy.path);
    return;
  }
  if (action.dataset.act === "copy" && copy) {
    copyPath(copy.path);
    return;
  }
  if (action.dataset.act === "delete" && copy) {
    askDupeDelete({ kind: "copy", group, copy });
    return;
  }
  if (action.dataset.act === "prune") askDupeDelete({ kind: "group", group });
});

$("#cancelDupeDelete").addEventListener("click", closeDupeDelete);
$("#dupeDeleteModal").querySelector("[data-close-dupe]").addEventListener("click", closeDupeDelete);
$("#confirmDupeDelete").addEventListener("click", confirmDupeDelete);

document.addEventListener("keydown", (event) => {
  if (event.key === "Escape" && !$("#dupeDeleteModal").hidden) closeDupeDelete();
});

renderDupes();
buildDupesFilters();
