# Exports the Windows build and packs it, with its data folder, into one portable exe: export\Crossbeat.exe
#   powershell -ExecutionPolicy Bypass -File tools\export-windows.ps1             export, then pack
#   powershell -ExecutionPolicy Bypass -File tools\export-windows.ps1 -PackOnly   pack an export made from the editor
# Godot is taken from %GODOT%, or from the Godot folder next to this project.
param([switch]$PackOnly, [string]$Godot = $env:GODOT)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$dir = Join-Path $root 'export\windows'
$exe = Join-Path $root 'export\Crossbeat.exe'

if (-not $PackOnly) {
  if (-not $Godot) { $Godot = Join-Path $root '..\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64_console.exe' }
  if (-not (Test-Path $Godot)) { throw "Godot not found at $Godot. Set GODOT to its executable." }
  Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
  New-Item -ItemType Directory $dir | Out-Null
  $p = Start-Process $Godot -ArgumentList '--headless', '--path', "`"$root`"", '--export-release', 'Windows', "`"$dir\Crossbeat.exe`"" -Wait -PassThru -NoNewWindow
  if ($p.ExitCode -ne 0 -or -not (Test-Path "$dir\Crossbeat.exe")) { throw 'Godot export failed. Are the export templates installed?' }
}
if (-not (Test-Path "$dir\Crossbeat.exe")) { throw "No export found in $dir." }

# packing tools, downloaded once into .tools\ (git-ignored)
$tools = Join-Path $root '.tools'
New-Item -ItemType Directory -Force $tools | Out-Null
$warp = Join-Path $tools 'warp-packer.exe'
$rcedit = Join-Path $tools 'rcedit.exe'
if (-not (Test-Path $warp)) { Invoke-WebRequest 'https://github.com/dgiagio/warp/releases/download/v0.3.0/windows-x64.warp-packer.exe' -OutFile $warp -UseBasicParsing }
if (-not (Test-Path $rcedit)) { Invoke-WebRequest 'https://github.com/electron/rcedit/releases/download/v2.0.0/rcedit-x64.exe' -OutFile $rcedit -UseBasicParsing }

& $warp --arch windows-x64 --input_dir $dir --exec Crossbeat.exe --output $exe | Out-Null
if ($LASTEXITCODE) { throw 'warp-packer failed.' }

# The packed exe is warp's launcher with the game appended after its PE image. Split them, make the launcher
# a windowed app (no console flash) with the game's icon and name, then append the game again.
$bytes = [IO.File]::ReadAllBytes($exe)
$pe = [BitConverter]::ToInt32($bytes, 0x3C)
$sections = [BitConverter]::ToUInt16($bytes, $pe + 6)
$table = $pe + 24 + [BitConverter]::ToUInt16($bytes, $pe + 20)
$end = 0
for ($i = 0; $i -lt $sections; $i++) {
  $s = $table + 40 * $i
  $end = [Math]::Max($end, [BitConverter]::ToUInt32($bytes, $s + 20) + [BitConverter]::ToUInt32($bytes, $s + 16))
}
$bytes[$pe + 92] = 2; $bytes[$pe + 93] = 0                        # optional header Subsystem = Windows GUI
$f = [IO.File]::Create($exe); $f.Write($bytes, 0, $end); $f.Close()
$version = [regex]::Match((Get-Content (Join-Path $root 'project.godot') -Raw), 'config/version="([^"]+)"').Groups[1].Value
& $rcedit $exe --set-icon (Join-Path $root 'icons\crossbeat.ico') --set-version-string FileDescription Crossbeat --set-version-string ProductName Crossbeat --set-file-version $version --set-product-version $version
if ($LASTEXITCODE) { throw 'rcedit failed.' }
$f = [IO.File]::Open($exe, 'Append'); $f.Write($bytes, $end, $bytes.Length - $end); $f.Close()

Write-Output ("Portable exe: {0} ({1:N1} MB)" -f $exe, ((Get-Item $exe).Length / 1MB))
