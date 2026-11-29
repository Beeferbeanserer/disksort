import { join } from "node:path";
import { mkdir } from "node:fs/promises";
import { existsSync } from "node:fs";

const root = join(import.meta.dir, "..");
process.chdir(root);

const csc = "C:\\Windows\\Microsoft.NET\\Framework64\\v4.0.30319\\csc.exe";
if (!existsSync(csc)) {
  throw new Error(`Missing ${csc} - DiskSort builds with the .NET Framework compiler that ships with Windows.`);
}

await mkdir("dist", { recursive: true });

const args = [
  csc,
  "/nologo",
  "/target:winexe",
  "/optimize+",
  "/platform:anycpu",
  "/win32icon:icon.ico",
  "/out:dist\\DiskSort.exe",
  "/resource:public\\index.html,index.html",
  "/resource:public\\app.js,app.js",
  "/resource:public\\style.css,style.css",
  "src\\Program.cs",
];

const build = Bun.spawn(args, { cwd: root, stdout: "pipe", stderr: "pipe" });
const [out, err, code] = await Promise.all([
  new Response(build.stdout).text(),
  new Response(build.stderr).text(),
  build.exited,
]);
if (out.trim()) console.log(out.trim());
if (err.trim()) console.error(err.trim());
if (code !== 0) throw new Error(`csc failed with exit code ${code}`);

const stat = await Bun.file("dist/DiskSort.exe").stat();
console.log(`Built dist/DiskSort.exe (${(stat.size / 1024).toFixed(0)} KB)`);
