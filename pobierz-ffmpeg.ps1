# Pobiera aktualny FFmpeg (build BtbN, GPL: NVENC, AV1, Opus, ddagrab) do folderu .\ffmpeg
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest = Join-Path $here 'ffmpeg'
$url  = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip'
$zip  = Join-Path $env:TEMP 'ffmpeg-nagrywarka.zip'
$tmp  = Join-Path $env:TEMP 'ffmpeg-nagrywarka'

Write-Host "Pobieranie FFmpeg..."
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
Expand-Archive -Path $zip -DestinationPath $tmp -Force
New-Item -ItemType Directory -Force -Path $dest | Out-Null
Get-ChildItem -Path $tmp -Recurse -Include 'ffmpeg.exe','ffprobe.exe' | Copy-Item -Destination $dest -Force
Remove-Item $zip -Force
Remove-Item $tmp -Recurse -Force
Write-Host "Gotowe: $dest"
& (Join-Path $dest 'ffmpeg.exe') -hide_banner -version | Select-Object -First 1
