import { join } from "node:path";
import { mkdir } from "node:fs/promises";

const root = join(import.meta.dir, "..");
process.chdir(root);

await mkdir("dist", { recursive: true });

const args = [
  process.execPath,
  "build",
  "--compile",
  "--minify",
  "--target=bun-windows-x64",
  // Without this the exe opens a console window that prints the server line
  // and takes the app down when it is closed.
  "--windows-hide-console",
  "--outfile",
  "dist/DiskSort.exe",
];

if (await Bun.file("icon.ico").exists()) args.push("--windows-icon=icon.ico");
args.push("server.ts");

const proc = Bun.spawn(args, { cwd: root, stdout: "inherit", stderr: "inherit" });
const code = await proc.exited;
if (code !== 0) throw new Error(`bun build failed with exit code ${code}`);

const size = (await Bun.file("dist/DiskSort.exe").stat()).size;
console.log(`Built dist/DiskSort.exe (${(size / 1024 / 1024).toFixed(1)} MB)`);
