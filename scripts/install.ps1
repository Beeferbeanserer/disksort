param(
  [string]$Exe = "",
  [string]$ShortcutName = "DiskSort"
)

$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
if (-not $Exe) { $Exe = Join-Path $root "dist\DiskSort.exe" }
if (-not (Test-Path -LiteralPath $Exe)) {
  Write-Error "No build found at $Exe. Run: bun scripts/build.ts"
  exit 1
}

$dir = Join-Path $env:LOCALAPPDATA "DiskSort"
New-Item -ItemType Directory -Force -Path $dir | Out-Null

$target = Join-Path $dir "DiskSort.exe"
try {
  Copy-Item -LiteralPath $Exe -Destination $target -Force
} catch {
  Write-Error "Could not replace $target - close DiskSort and run this again."
  exit 1
}

$desktop = [Environment]::GetFolderPath("Desktop")
$link = Join-Path $desktop "$ShortcutName.lnk"
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($link)
$shortcut.TargetPath = $target
$shortcut.WorkingDirectory = $dir
$shortcut.IconLocation = "$target,0"
$shortcut.Description = "DiskSort - the biggest files on a drive"
$shortcut.Save()

Write-Output "Installed $target"
Write-Output "Shortcut $link"
