# Buduje instalator dist\NagrywarkaSetup-X.Y.Z.exe (wszystko w środku: .NET + FFmpeg).
# Wymaga: .NET 8 SDK, Inno Setup 6 (winget install JRSoftware.InnoSetup).
param([string]$Version)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $here

if (-not $Version) {
    $Version = ([xml](Get-Content (Join-Path $here 'Nagrywarka.csproj'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Zła wersja: '$Version' (oczekiwano np. 1.2.0)" }
Write-Host "Wersja: $Version"

# FFmpeg w wersji shared (ffmpeg.exe + biblioteki .dll); stary statyczny zestaw bez .dll → pobierz od nowa
if (-not (Test-Path 'ffmpeg\ffmpeg.exe') -or -not (Test-Path 'ffmpeg\avcodec-*.dll')) { & (Join-Path $here 'pobierz-ffmpeg.ps1') }
if (-not (Test-Path 'ffmpeg\gifsicle.exe')) { & (Join-Path $here 'pobierz-gifsicle.ps1') }
# DeepFilterNet: suma SHA-256 sprawdzana przy każdym budowaniu (zły / brakujący plik → pobranie przypiętej wersji)
& (Join-Path $here 'pobierz-deepfilter.ps1')

$out = Join-Path $here 'publish-installer'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish Nagrywarka.csproj -c Release -r win-x64 --self-contained true -p:Version=$Version -o $out
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish nie powiódł się' }
Get-ChildItem $out -Filter *.pdb | Remove-Item

$iscc = @(
    (Get-Command iscc -ErrorAction SilentlyContinue).Source,
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw 'Brak Inno Setup 6 (ISCC.exe). Zainstaluj: winget install JRSoftware.InnoSetup' }

& $iscc "/DAppVersion=$Version" "/DSourceDir=$out" (Join-Path $here 'installer\Nagrywarka.iss')
if ($LASTEXITCODE -ne 0) { throw 'ISCC nie powiódł się' }
Get-ChildItem (Join-Path $here 'dist') -Filter "NagrywarkaSetup-$Version.exe" | ForEach-Object { "GOTOWE: $($_.FullName)  ($([math]::Round($_.Length/1MB,1)) MB)" }
