# Fails (exit 1) when a release folder, .zip or .7z contains anything that must not be distributed: hair NIFs or any NIF outside
# the BodySlide collider set (12 female collision shapes used with ousnius's permission and 4 HIMBO male ones), test fixtures, reports, debug output,
# build output (bin/obj) or KS-named hair folders. Usage: check-release.ps1 <folder-or-.zip-or-.7z> [-Source]
# A .7z needs 7-Zip (7z.exe on PATH or in Program Files).
param([Parameter(Mandatory)][string]$Path, [switch]$Source)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
if ($Path.EndsWith('.zip')) { $z = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $Path).Path); $entries = $z.Entries | ForEach-Object FullName; $z.Dispose() }
elseif ($Path.EndsWith('.7z')) {
  $sz = (Get-Command 7z.exe -ErrorAction SilentlyContinue).Source
  if (-not $sz) { $sz = @("$env:ProgramFiles\7-Zip\7z.exe", "${env:ProgramFiles(x86)}\7-Zip\7z.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1 }
  if (-not $sz) { throw '7z.exe not found (needed to check a .7z)' }
  $full = (Resolve-Path $Path).Path
  $lines = & $sz l -slt $full
  if ($LASTEXITCODE -ne 0) { throw '7z could not read the archive' }
  $entries = @(); $cur = $null; $isDir = $false
  foreach ($l in @($lines) + '') {
    if ($l -like 'Path = *') { $cur = $l.Substring(7) }
    elseif ($l -like 'Folder = *') { $isDir = ($l -eq 'Folder = +') }
    elseif ($l -like 'Attributes = D*') { $isDir = $true }
    elseif ($l -eq '' -and $cur) { if (-not $isDir -and $cur -ne $full) { $entries += $cur }; $cur = $null; $isDir = $false }
  }
}
else { $root = (Resolve-Path $Path).Path; $entries = Get-ChildItem $root -Recurse -File -Force | ForEach-Object { $_.FullName.Substring($root.Length + 1) } }
$entries = $entries | ForEach-Object { $_ -replace '/', '\' } | Where-Object { $_ -notmatch '\\$' }
$bad = @()
$allowedNif = '(^|\\)BodySlide\\ShapeData\\SMP Hair Auto\\((CBBE|BHUNP|TBD)\\VirtualHairCollision_|HIMBO\\VirtualHairCollisionMale_)[1-4]\.nif$'
foreach ($e in $entries) {
  if ($e -match '\.nif$' -and $e -notmatch $allowedNif) { $bad += "NIF outside the collider set: $e" }
  if ($e -match '(^|\\)(test-fixtures|reports|debug|bsa-cache|output|scratch)(\\|$)') { $bad += "forbidden folder: $e" }
  if ($e -match '(^|\\)(bin|obj)\\') { $bad += "build output: $e" }
  if ($e -match "KS Hairdo's|KSHairdos|\\meshes\\") { $bad += "hair asset path: $e" }
  if ($e -match '\.(esp|esm|esl|bsa|dds|tri|hkx)$') { $bad += "game asset: $e" }
}
$nifs = @($entries | Where-Object { $_ -match $allowedNif }).Count
if ($nifs -gt 16) { $bad += "more than 16 collider NIFs ($nifs)" }
if (-not ($entries | Where-Object { $_ -match '(^|\\)LICENSE(\.txt)?$' })) { $bad += 'LICENSE missing' }
if (-not ($entries | Where-Object { $_ -match '(^|\\)NOTICE(\.txt|\.md)?$' })) { $bad += 'NOTICE missing' }
if ($Source -and ($entries | Where-Object { $_ -match '\.(exe|dll|pdb)$' })) { $bad += 'binaries in the source tree' }
if ($bad.Count) { $bad | ForEach-Object { Write-Host "FAIL  $_" }; exit 1 }
Write-Host "OK  $($entries.Count) files checked, $nifs collider NIFs (BodySlide set), no hair assets, fixtures, reports or build output."
exit 0
