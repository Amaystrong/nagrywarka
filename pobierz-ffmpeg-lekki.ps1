# Lekki FFmpeg do instalatora: pliki z artefaktu przebiegu workflow „Lekki FFmpeg” (ffmpeg-lekki.yml), sprawdzane sumami
# SHA-256 z ffmpeg-lekki\wydanie.sha256 – inny plik nie trafi do instalatora. Kopiuje ffmpeg.exe, ffprobe.exe i .dll do .\ffmpeg,
# a komplet źródeł (GPL) do dist\zrodla-ffmpeg-lekki.tar (dołączany do wydania).
# Wymaga GitHub CLI (gh) z dostępem do repozytorium (w Actions: GH_TOKEN z uprawnieniem actions: read).
# Artefakty przebiegu wygasają po 30 dniach – potem: nowy przebieg ffmpeg-lekki.yml, nowe sumy i numer przebiegu tutaj.
param([string]$RunId = '51890677276', [string]$Repo = 'Amaystrong/nagrywarka')
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$pins = @{}
Get-Content (Join-Path $here 'ffmpeg-lekki\wydanie.sha256') | Where-Object { $_ -match '^[0-9a-f]{64}\s+\S' } |
    ForEach-Object { $h, $n = $_ -split '\s+', 2; $pins[$n.Trim()] = $h }
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('ffmpeg-lekki-' + [guid]::NewGuid().ToString('N'))
try
{
    gh run download $RunId -R $Repo -n ffmpeg-lekki -D (Join-Path $tmp 'bin')
    if ($LASTEXITCODE -ne 0) { throw "Nie udało się pobrać artefaktu ffmpeg-lekki z przebiegu $RunId" }
    gh run download $RunId -R $Repo -n zrodla-ffmpeg-lekki -D (Join-Path $tmp 'src')
    if ($LASTEXITCODE -ne 0) { throw "Nie udało się pobrać artefaktu zrodla-ffmpeg-lekki z przebiegu $RunId" }
    $files = Get-ChildItem $tmp -Recurse -File
    $dest = Join-Path $here 'ffmpeg'
    $dist = Join-Path $here 'dist'
    New-Item -ItemType Directory -Force -Path $dest, $dist | Out-Null
    foreach ($name in $pins.Keys)
    {
        $f = @($files | Where-Object Name -eq $name)
        if ($f.Count -ne 1) { throw "Brak (albo więcej niż jeden) $name w artefakcie" }
        $h = (Get-FileHash $f[0].FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($h -ne $pins[$name]) { throw "Zła suma SHA-256 $name ($h zamiast $($pins[$name]))" }
        $to = if ($name -like '*.tar') { $dist } else { $dest }
        Copy-Item $f[0].FullName (Join-Path $to $name) -Force
        Write-Host "OK  $name  $h"
    }
    $extra = $files | Where-Object { $_.Extension -in '.exe', '.dll' -and -not $pins.ContainsKey($_.Name) }
    if ($extra) { throw "Nieprzypięte pliki w artefakcie: $($extra.Name -join ', ')" }
}
finally { if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force } }
& (Join-Path $here 'ffmpeg\ffmpeg.exe') -hide_banner -version | Select-Object -First 1
