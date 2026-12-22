# Pobiera aktualny FFmpeg (build BtbN, GPL, wersja „shared”: NVENC, AV1, Opus, ddagrab) do folderu .\ffmpeg
# Wersja shared = małe ffmpeg.exe i ffprobe.exe + wspólne biblioteki .dll (zamiast dwóch plików po ~165 MB).
# Archiwum jest sprawdzane sumą SHA-256 z pliku checksums.sha256 publikowanego obok każdego buildu.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest = Join-Path $here 'ffmpeg'
$base = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest'
$name = 'ffmpeg-master-latest-win64-gpl-shared.zip'
$zip  = Join-Path $env:TEMP 'ffmpeg-nagrywarka.zip'
$tmp  = Join-Path $env:TEMP 'ffmpeg-nagrywarka'

Write-Host "Pobieranie FFmpeg ($name)..."
Invoke-WebRequest -Uri "$base/$name" -OutFile $zip -UseBasicParsing
$sums = (Invoke-WebRequest -Uri "$base/checksums.sha256" -UseBasicParsing).Content
if ($sums -is [byte[]]) { $sums = [Text.Encoding]::UTF8.GetString($sums) }
$line = ($sums -split "`n") | Where-Object { $_ -match "\s\*?$([regex]::Escape($name))\s*$" } | Select-Object -First 1
if (-not $line) { Remove-Item $zip -Force; throw "Brak sumy kontrolnej dla $name w checksums.sha256" }
$expected = ($line -split '\s+')[0].Trim().ToLowerInvariant()
$actual = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $expected) { Remove-Item $zip -Force; throw "Zła suma SHA-256 archiwum FFmpeg ($actual zamiast $expected)" }
Write-Host "Suma SHA-256 zgodna."

if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
Expand-Archive -Path $zip -DestinationPath $tmp -Force
New-Item -ItemType Directory -Force -Path $dest | Out-Null
# stare pliki (np. statyczne ffmpeg.exe po ~165 MB) – zastępujemy całym zestawem z bin\
Get-ChildItem -Path $dest -Include '*.exe','*.dll' -Recurse | Where-Object Name -ne 'gifsicle.exe' | Remove-Item -Force
$bin = Get-ChildItem -Path $tmp -Recurse -Directory -Filter 'bin' | Select-Object -First 1
Get-ChildItem -Path $bin.FullName -File | Where-Object { $_.Name -ne 'ffplay.exe' } | Copy-Item -Destination $dest -Force
Remove-Item $zip -Force
Remove-Item $tmp -Recurse -Force
Write-Host "Gotowe: $dest"
& (Join-Path $dest 'ffmpeg.exe') -hide_banner -version | Select-Object -First 1
