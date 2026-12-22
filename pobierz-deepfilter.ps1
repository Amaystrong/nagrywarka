# Pobiera DeepFilterNet 0.5.6 (deep-filter.exe dla Windows x64, z wbudowanym modelem DeepFilterNet3) do .\ffmpeg\deepfilter.
# Źródło: https://github.com/Rikorose/DeepFilterNet/releases/tag/v0.5.6. Licencja: MIT lub Apache-2.0 (installer\DeepFilterNet-LICENSE.txt).
# Wersja i suma SHA-256 przypięte – inny plik nie zostanie użyty. Już pobrany plik z dobrą sumą zostaje (bez ponownego pobierania).
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest = Join-Path $here 'ffmpeg\deepfilter'
$exe = Join-Path $dest 'deep-filter.exe'
$url = 'https://github.com/Rikorose/DeepFilterNet/releases/download/v0.5.6/deep-filter-0.5.6-x86_64-pc-windows-msvc.exe'
$sha = '75e11fa16445f560cb6b021521ddb89e89270d13b83089705d98776f58fd7915'
function Get-Sha($f) { (Get-FileHash $f -Algorithm SHA256).Hash.ToLowerInvariant() }

if ((Test-Path $exe) -and ((Get-Sha $exe) -eq $sha)) { Write-Host "DeepFilterNet: $exe (SHA-256 zgodna)"; return }
New-Item -ItemType Directory -Force -Path $dest | Out-Null
$tmp = "$exe.pobieranie"
Write-Host "Pobieranie DeepFilterNet 0.5.6..."
Invoke-WebRequest -Uri $url -OutFile $tmp -UseBasicParsing
$h = Get-Sha $tmp
if ($h -ne $sha) { Remove-Item $tmp -Force; throw "Zła suma SHA-256 deep-filter.exe ($h)" }
Move-Item $tmp $exe -Force
Write-Host "Gotowe: $exe (SHA-256 zgodna)"
