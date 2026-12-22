# Pobiera gifsicle 1.97 (Windows x64, port Jernej Simončič – https://eternallybored.org/misc/gifsicle/,
# link z oficjalnej strony https://www.lcdf.org/gifsicle/) do folderu .\ffmpeg. Licencja: GNU GPL v2 (installer\gifsicle-LICENSE.txt).
# Wersja i suma SHA-256 przypięte – inny plik nie zostanie użyty.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest = Join-Path $here 'ffmpeg'
$url = 'https://eternallybored.org/misc/gifsicle/releases/gifsicle-1.97-win64.zip'
$zipSha = 'bb3ad4e1521a3953152f406eaafabda153fb5986938405860a7e7f12a3d13227'
$exeSha = '061d368541f422f8169291f36145630590a36236bdd28d3eb184e34b0d0f423a'
$zip = Join-Path $env:TEMP 'gifsicle-nagrywarka.zip'
$tmp = Join-Path $env:TEMP 'gifsicle-nagrywarka'

Write-Host "Pobieranie gifsicle 1.97..."
Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
$h = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($h -ne $zipSha) { Remove-Item $zip -Force; throw "Zła suma SHA-256 archiwum gifsicle ($h)" }
if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
Expand-Archive -Path $zip -DestinationPath $tmp -Force
$exe = Get-ChildItem $tmp -Recurse -Filter 'gifsicle.exe' | Select-Object -First 1
$h2 = (Get-FileHash $exe.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
if ($h2 -ne $exeSha) { throw "Zła suma SHA-256 gifsicle.exe ($h2)" }
New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item $exe.FullName -Destination $dest -Force
Remove-Item $zip -Force
Remove-Item $tmp -Recurse -Force
Write-Host "Gotowe: $dest\gifsicle.exe (SHA-256 zgodna)"
