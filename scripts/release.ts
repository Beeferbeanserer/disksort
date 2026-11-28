import { $ } from "bun";
import { createHash } from "node:crypto";
import { join } from "node:path";

const REPO = "Beeferbeanserer/disksort";
const root = join(import.meta.dir, "..");
process.chdir(root);

const requested = (process.argv[2] ?? "").trim();
const notes = (process.argv[3] ?? "Maintenance update.").trim();

function nextVersion(current: string, request: string): string {
  if (/^\d+\.\d+\.\d+$/.test(request)) return request;
  const [major, minor, patch] = current.split(".").map((part) => Number.parseInt(part, 10) || 0);
  if (request === "major") return `${major + 1}.0.0`;
  if (request === "minor") return `${major}.${minor + 1}.0`;
  return `${major}.${minor}.${patch + 1}`;
}

const pkg = await Bun.file("package.json").json();
const version = nextVersion(String(pkg.version), requested);
const tag = `v${version}`;

// Keep the runtime version and package.json in step.
pkg.version = version;
await Bun.write("package.json", `${JSON.stringify(pkg, null, 2)}\n`);

const serverFile = Bun.file("server.ts");
const serverSource = await serverFile.text();
const updatedSource = serverSource.replace(
  /const VERSION = "[^"]*";/,
  `const VERSION = "${version}";`,
);
if (updatedSource === serverSource && !serverSource.includes(`const VERSION = "${version}";`)) {
  throw new Error("Could not find the VERSION constant in server.ts");
}
await Bun.write("server.ts", updatedSource);

console.log(`Building DiskSort ${version}…`);
await $`bun scripts/build.ts`;

const exePath = join(root, "dist", "DiskSort.exe");
const bytes = await Bun.file(exePath).arrayBuffer();
const sha256 = createHash("sha256").update(Buffer.from(bytes)).digest("hex");

const manifest = {
  version,
  notes,
  sha256,
  url: `https://github.com/${REPO}/releases/download/${tag}/DiskSort.exe`,
};
await Bun.write("dist/update.json", `${JSON.stringify(manifest, null, 2)}\n`);

console.log("Committing and pushing…");
await $`git add -A`.quiet();
try {
  await $`git commit -m ${`DiskSort ${version}`}`.quiet();
} catch {
  console.log("Nothing new to commit.");
}
await $`git push origin HEAD`.quiet();

console.log(`Publishing ${tag}…`);
const existing = await $`gh release view ${tag} --repo ${REPO}`.quiet().nothrow();
if (existing.exitCode === 0) {
  await $`gh release upload ${tag} dist/DiskSort.exe dist/update.json --repo ${REPO} --clobber`.quiet();
} else {
  await $`gh release create ${tag} dist/DiskSort.exe dist/update.json --repo ${REPO} --title ${`DiskSort ${version}`} --notes ${notes}`.quiet();
}

// Keep the local install on the same build.
let localNote = "Local install not updated (app is not installed).";
const installed = join(process.env.LOCALAPPDATA ?? "", "DiskSort", "DiskSort.exe");
const running = await fetch("http://127.0.0.1:4817/api/version", {
  signal: AbortSignal.timeout(1200),
})
  .then((res) => res.json())
  .then((data: { app?: string }) => data?.app === "disksort")
  .catch(() => false);

if (running) {
  const res = await fetch("http://127.0.0.1:4817/api/update/install", { method: "POST" });
  const data = (await res.json()) as { version?: string; error?: string };
  localNote = res.ok
    ? `Local app updating itself to ${data.version ?? version}.`
    : `Local app could not self-update: ${data.error ?? res.status}`;
} else if (await Bun.file(installed).exists()) {
  await $`powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/install.ps1`.quiet();
  localNote = "Local install replaced with the new build.";
}

console.log(`\nReleased ${tag} (${sha256.slice(0, 12)}…)\n${localNote}`);
