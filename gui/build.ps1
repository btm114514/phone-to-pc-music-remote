# Build MusicRemote.exe: a single Windows GUI launcher with node.exe + server payload embedded.
# Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File gui\build.ps1 [-OutDir dist] [-KeepTemp]
param(
  [string]$OutDir = "",
  [switch]$KeepTemp
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
if (-not $OutDir) { $OutDir = Join-Path $root 'dist' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# ---- 1) locate node.exe ----
$cands = New-Object System.Collections.ArrayList
$cmd = Get-Command node.exe -ErrorAction SilentlyContinue
if ($cmd -and $cmd.Source) { [void]$cands.Add($cmd.Source) }
[void]$cands.Add((Join-Path $root 'server\runtime\node.exe'))
[void]$cands.Add((Join-Path $root 'server\bin\node.exe'))
[void]$cands.Add((Join-Path $root 'tools\node\node.exe'))
[void]$cands.Add((Join-Path $env:USERPROFILE '.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\node\bin\node.exe'))
[void]$cands.Add((Join-Path $env:ProgramFiles 'nodejs\node.exe'))
if (${env:ProgramFiles(x86)}) { [void]$cands.Add((Join-Path ${env:ProgramFiles(x86)} 'nodejs\node.exe')) }
$node = $null
foreach ($c in $cands) {
  if ($c -and (Test-Path -LiteralPath $c)) { $node = $c; break }
}
if (-not $node) { throw 'node.exe not found (install Node.js or put node.exe under server\runtime\node.exe)' }

# ---- 2) locate csc.exe (.NET Framework 4.x) ----
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path -LiteralPath $csc)) { throw 'csc.exe not found (.NET Framework 4.x required)' }

# ---- 3) stage payload ----
$work = Join-Path $env:TEMP ('mr_gui_work_' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$stage = Join-Path $work 'stage'
$app = Join-Path $stage 'server'
$rt = Join-Path $stage 'runtime'
$appTools = Join-Path $stage 'tools'
New-Item -ItemType Directory -Force -Path $app, $rt, (Join-Path $app 'public'), $appTools | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'server\server.js') (Join-Path $app 'server.js')
Copy-Item -LiteralPath (Join-Path $root 'server\netease.js') (Join-Path $app 'netease.js')
Copy-Item -LiteralPath (Join-Path $root 'server\agent.ps1') (Join-Path $app 'agent.ps1')
Copy-Item -Path (Join-Path $root 'server\public\*') -Destination (Join-Path $app 'public') -Recurse -Force
Copy-Item -LiteralPath (Join-Path $root 'tools\cdp.js') (Join-Path $appTools 'cdp.js')
Copy-Item -LiteralPath $node (Join-Path $rt 'node.exe')

$zip = Join-Path $work 'payload.zip'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

# ---- 4) build app.ico from docs\icon-512.png (PNG-compressed entries) ----
Add-Type -AssemblyName System.Drawing
$srcPath = Join-Path $root 'docs\icon-512.png'
if (-not (Test-Path -LiteralPath $srcPath)) { throw 'docs\icon-512.png missing' }
$src = [System.Drawing.Image]::FromFile($srcPath)
$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$pngData = New-Object System.Collections.ArrayList
foreach ($s in $sizes) {
  $bmp = New-Object System.Drawing.Bitmap ([int]$s), ([int]$s)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
  $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
  $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
  $ia = New-Object System.Drawing.Imaging.ImageAttributes
  $ia.SetWrapMode([System.Drawing.Drawing2D.WrapMode]::TileFlipXY)
  $dest = New-Object System.Drawing.Rectangle 0, 0, ([int]$s), ([int]$s)
  $g.DrawImage($src, $dest, 0, 0, $src.Width, $src.Height, [System.Drawing.GraphicsUnit]::Pixel, $ia)
  $g.Dispose()
  $ms = New-Object System.IO.MemoryStream
  $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
  [void]$pngData.Add($ms.ToArray())
  $ms.Dispose()
  $bmp.Dispose()
}
$src.Dispose()
$icoPath = Join-Path $work 'app.ico'
$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]$sizes.Count)
$offset = 6 + (16 * $sizes.Count)
for ($i = 0; $i -lt $sizes.Count; $i++) {
  $sz = $sizes[$i]
  if ($sz -ge 256) { $dim = 0 } else { $dim = $sz }
  $bw.Write([Byte]$dim)
  $bw.Write([Byte]$dim)
  $bw.Write([Byte]0)
  $bw.Write([Byte]0)
  $bw.Write([UInt16]1)
  $bw.Write([UInt16]32)
  $bw.Write([UInt32]$pngData[$i].Length)
  $bw.Write([UInt32]$offset)
  $offset += $pngData[$i].Length
}
for ($i = 0; $i -lt $sizes.Count; $i++) { $bw.Write($pngData[$i]) }
$bw.Flush()
$bw.Close()
$fs.Dispose()

# ---- 5) compile ----
$exeTmp = Join-Path $work 'MusicRemote.exe'
$cscArgs = @(
  '/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/codepage:65001', '/utf8output',
  ('/out:' + $exeTmp),
  ('/win32icon:' + $icoPath),
  ('/win32manifest:' + (Join-Path $here 'app.manifest')),
  ('/resource:' + $zip + ',payload.zip'),
  ('/resource:' + $srcPath + ',icon.png'),
  ('/resource:' + $icoPath + ',app.ico'),
  '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
  '/r:System.Web.Extensions.dll', '/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll',
  (Join-Path $here 'Program.cs'),
  (Join-Path $here 'MainForm.cs')
)
& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw ('csc failed with exit code ' + $LASTEXITCODE) }

$exe = Join-Path $OutDir 'MusicRemote.exe'
Copy-Item -LiteralPath $exeTmp -Destination $exe -Force
$exeInfo = Get-Item -LiteralPath $exe
$zipInfo = Get-Item -LiteralPath $zip
Write-Host ''
Write-Host ('Built: ' + $exeInfo.FullName)
Write-Host ('  exe  : ' + ('{0:N0}' -f $exeInfo.Length) + ' bytes')
Write-Host ('  zip  : ' + ('{0:N0}' -f $zipInfo.Length) + ' bytes')
Write-Host ('  node : ' + $node)

if (-not $KeepTemp) {
  try { Remove-Item -LiteralPath $work -Recurse -Force } catch { Write-Host ('temp cleanup skipped: ' + $work) }
} else {
  Write-Host ('  temp : ' + $work)
}
