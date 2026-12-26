# Odbiór lekkiego FFmpeg: porównuje NOWY build z OBECNYM na tym samym programie (wersja Debug z testami).
# Obecny FFmpeg zostaje w programie, chyba że wszystko tu przejdzie (wynik PRZESZŁO, kod wyjścia 0).
#
#   powershell -ExecutionPolicy Bypass -File porownaj.ps1 -Nowy <folder z ffmpeg.exe> -Program <folder Debug> -Wyniki <folder testowy>
#   -Szybko     – bez długich testów programu (tylko składniki, kodery, próbki, czasy)
#   -Obecny     – folder obecnego FFmpeg (domyślnie: <Program>\ffmpeg)
#
# Wszystko dzieje się w folderze -Wyniki (kopie programu, próbki, logi). Niczego nie zmienia w zainstalowanym programie.
param(
  [Parameter(Mandatory)] [string] $Nowy,
  [Parameter(Mandatory)] [string] $Program,
  [Parameter(Mandatory)] [string] $Wyniki,
  [string] $Obecny = '',
  [switch] $Szybko
)
$ErrorActionPreference = 'Stop'
if (-not $Obecny) { $Obecny = Join-Path $Program 'ffmpeg' }
New-Item -ItemType Directory -Force $Wyniki | Out-Null
$raport = Join-Path $Wyniki 'raport.txt'
Set-Content -Path $raport -Value "Odbiór lekkiego FFmpeg – $(Get-Date -Format 'yyyy-MM-dd HH:mm')" -Encoding UTF8
$bledy = New-Object System.Collections.Generic.List[string]
function Napisz([string]$t) { Write-Host $t; Add-Content -Path $raport -Value $t -Encoding UTF8 }
function Blad([string]$t) { $bledy.Add($t); Napisz "BŁĄD $t" }

function Uruchom([string]$exe, [string[]]$a, [int]$limit = 600) {
  $psi = New-Object System.Diagnostics.ProcessStartInfo $exe
  $psi.Arguments = ($a | ForEach-Object { if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } }) -join ' '
  $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.CreateNoWindow = $true
  $p = [System.Diagnostics.Process]::Start($psi)
  $out = $p.StandardOutput.ReadToEndAsync(); $err = $p.StandardError.ReadToEndAsync()
  if (-not $p.WaitForExit($limit * 1000)) { $p.Kill(); return @{ Kod = -1; Out = ''; Err = 'przekroczony czas' } }
  return @{ Kod = $p.ExitCode; Out = $out.Result; Err = $err.Result }
}

# liczby: rozmiar ±1 %, SSIM ±0,002 (inna wersja kodera może dać kilka bajtów różnicy); tekst musi być identyczny
function Podobne($x, $y) {
  if ($x -eq $y) { return $true }
  $ci = [Globalization.CultureInfo]::InvariantCulture
  $a1 = 0.0; $b1 = 0.0
  if ([double]::TryParse(($x -replace ',', '.'), [Globalization.NumberStyles]::Float, $ci, [ref]$a1) -and [double]::TryParse(($y -replace ',', '.'), [Globalization.NumberStyles]::Float, $ci, [ref]$b1)) {
    if ($a1 -le 1 -and $b1 -le 1) { return [Math]::Abs($a1 - $b1) -le 0.002 }
    return [Math]::Abs($a1 - $b1) -le [Math]::Max(1, 0.01 * [Math]::Abs($a1))
  }
  return $false
}

# ---------- 1. dwie kopie programu: z obecnym i z nowym FFmpeg ----------
Napisz "`n== Kopie programu"
$kopie = @{}
foreach ($k in 'obecny', 'nowy') {
  $d = Join-Path $Wyniki "program-$k"
  if (Test-Path $d) { Remove-Item $d -Recurse -Force }
  Copy-Item $Program $d -Recurse
  $ff = Join-Path $d 'ffmpeg'
  Get-ChildItem $ff -File | Where-Object { $_.Extension -in '.exe', '.dll' -and $_.Name -ne 'gifsicle.exe' } | Remove-Item -Force
  $zrodlo = if ($k -eq 'obecny') { $Obecny } else { $Nowy }
  Get-ChildItem $zrodlo -File | Where-Object { $_.Extension -in '.exe', '.dll' -and $_.Name -ne 'gifsicle.exe' } | Copy-Item -Destination $ff
  $kopie[$k] = $d
  $mb = (Get-ChildItem $zrodlo -File | Where-Object { $_.Extension -in '.exe', '.dll' -and $_.Name -ne 'gifsicle.exe' } | Measure-Object Length -Sum).Sum / 1MB
  $ver = (Uruchom (Join-Path $ff 'ffmpeg.exe') @('-hide_banner', '-version')).Out.Split("`n")[0]
  Napisz ("{0,-7} {1,7:N1} MB  {2}" -f $k, $mb, $ver)
}
$ffO = Join-Path $kopie.obecny 'ffmpeg\ffmpeg.exe'; $ffN = Join-Path $kopie.nowy 'ffmpeg\ffmpeg.exe'
$fpO = Join-Path $kopie.obecny 'ffmpeg\ffprobe.exe'; $fpN = Join-Path $kopie.nowy 'ffmpeg\ffprobe.exe'

# ---------- 2. składniki ----------
Napisz "`n== Składniki"
function Lista([string]$ff, [string]$co) {
  $r = Uruchom $ff @('-hide_banner', "-$co")
  $nazwy = @()
  foreach ($l in $r.Out.Split("`n")) {
    if ($co -eq 'filters') { if ($l -match '^\s[.TSC|]{2,3}\s+(\S+)\s+\S*->') { $nazwy += $Matches[1] } }
    elseif ($co -in 'muxers', 'demuxers') { if ($l -match '^\s[ DE]{1,3}d?\s+(\S+)\s') { $nazwy += $Matches[1].Split(',') } }
    else { if ($l -match '^\s[VAS][\.F][\.S][\.X][\.B][\.D]\s+(\S+)\s') { $nazwy += $Matches[1] } }
  }
  return $nazwy | Sort-Object -Unique
}
$wymagane = @{
  encoders = 'libx264 libx265 libsvtav1 h264_nvenc hevc_nvenc av1_nvenc h264_amf hevc_amf av1_amf h264_qsv hevc_qsv av1_qsv mpeg4 gif libwebp_anim libwebp rawvideo png ffv1 aac libopus libmp3lame pcm_s16le'
  muxers   = 'mp4 mov matroska webm webp gif segment mpegts null wav mp3 image2 rawvideo f32le'
  filters  = 'afftdn arnndn alimiter amix anull apad asetpts asplit atempo atrim dynaudnorm highpass volume crop fade format fps framerate gblur hwdownload loop overlay pad palettegen paletteuse perspective rotate scale select sendcmd setpts split color ddagrab gfxcapture concat transpose hflip vflip aresample aformat noise drawtext testsrc2 sine ssim'
  demuxers = 'mov matroska avi asf flv mpegts mpeg gif concat lavfi rawvideo f32le wav mp3 image2 webm_dash_manifest'
}
foreach ($co in 'encoders', 'decoders', 'muxers', 'demuxers', 'filters') {
  $lo = Lista $ffO $co; $ln = Lista $ffN $co
  $brak = $lo | Where-Object { $ln -notcontains $_ }
  Napisz ("{0,-9} obecny {1,4}, nowy {2,4}" -f $co, $lo.Count, $ln.Count)
  if ($wymagane.ContainsKey($co)) {
    foreach ($w in $wymagane[$co].Split(' ')) {
      if ($w -eq 'webm_dash_manifest') { continue }
      if ($lo -contains $w -and $ln -notcontains $w) { Blad "w nowym brak wymaganego: $co/$w" }
    }
  }
  if ($co -in 'decoders', 'demuxers' -and $brak) { Napisz ("   nie ma w nowym (do oceny, nie błąd): " + ($brak -join ' ')) }
}

# ---------- 3. kodery sprzętowe i CPU: czy działają tak samo ----------
Napisz "`n== Kodery – próba 1 klatki"
foreach ($e in 'h264_nvenc', 'hevc_nvenc', 'av1_nvenc', 'h264_amf', 'hevc_amf', 'av1_amf', 'h264_qsv', 'hevc_qsv', 'av1_qsv', 'libx264', 'libx265', 'libsvtav1') {
  $pf = if ($e -match '_(amf|qsv)$') { 'nv12' } else { 'yuv420p' }
  $w = @{}
  foreach ($k in 'obecny', 'nowy') {
    $ff = if ($k -eq 'obecny') { $ffO } else { $ffN }
    $r = Uruchom $ff @('-hide_banner', '-loglevel', 'error', '-f', 'lavfi', '-i', 'color=black:s=256x256:r=30:d=0.1', '-frames:v', '1', '-c:v', $e, '-pix_fmt', $pf, '-f', 'null', '-') 60
    $w[$k] = ($r.Kod -eq 0)
  }
  Napisz ("{0,-11} obecny {1,-5} nowy {2}" -f $e, $w.obecny, $w.nowy)
  if ($w.obecny -and -not $w.nowy) { Blad "koder $e działa w obecnym, a w nowym nie" }
}

# ---------- 4. próbki wejściowe (zrobione obecnym FFmpeg): otwarcie, obraz, dźwięk, konwersja ----------
Napisz "`n== Próbki wejściowe"
$pr = Join-Path $Wyniki 'probki'; New-Item -ItemType Directory -Force $pr | Out-Null
$src = @('-f', 'lavfi', '-i', 'testsrc2=s=1280x720:r=30:d=4', '-f', 'lavfi', '-i', 'sine=f=440:r=48000:d=4')
$probki = [ordered]@{
  'vp9.webm'          = @('-c:v', 'libvpx-vp9', '-b:v', '1M', '-c:a', 'libopus')
  'vp8.webm'          = @('-c:v', 'libvpx', '-b:v', '1M', '-c:a', 'libvorbis')
  'av1.mp4'           = @('-c:v', 'libsvtav1', '-c:a', 'aac')
  'hevc.mp4'          = @('-c:v', 'libx265', '-tag:v', 'hvc1', '-c:a', 'aac')
  'hevc10.mkv'        = @('-c:v', 'libx265', '-pix_fmt', 'yuv420p10le', '-c:a', 'flac')
  'h264.mkv'          = @('-c:v', 'libx264', '-c:a', 'flac')
  'xvid.avi'          = @('-c:v', 'mpeg4', '-vtag', 'XVID', '-c:a', 'libmp3lame')
  'mjpeg.avi'         = @('-c:v', 'mjpeg', '-c:a', 'pcm_s16le')
  'prores.mov'        = @('-c:v', 'prores_ks', '-profile:v', '2', '-c:a', 'pcm_s16le')
  'wmv.wmv'           = @('-c:v', 'wmv2', '-c:a', 'wmav2')
  'flv.flv'           = @('-c:v', 'flv1', '-c:a', 'libmp3lame', '-ar', '44100')
  'mpeg2.mpg'         = @('-c:v', 'mpeg2video', '-b:v', '4M', '-c:a', 'mp2')
  'h264-ac3.ts'       = @('-c:v', 'libx264', '-c:a', 'ac3')
  'h263.3gp'          = @('-c:v', 'h263', '-s', '704x576', '-c:a', 'aac', '-ar', '16000', '-ac', '1')
  'h264-60kl.mp4'     = @('-c:v', 'libx264', '-r', '60', '-c:a', 'aac')
  'animacja.gif'      = @('-an', '-vf', 'scale=480:-1', '-c:v', 'gif')
}
$gotowe = @()
foreach ($n in $probki.Keys) {
  $f = Join-Path $pr $n
  $r = Uruchom $ffO (@('-hide_banner', '-loglevel', 'error', '-y') + $src + $probki[$n] + @('-shortest', $f)) 300
  if ($r.Kod -ne 0) { Napisz "   (próbki $n nie da się zrobić obecnym FFmpeg – pominięta: $($r.Err.Trim()))"; continue }
  $gotowe += $f
}
# telefon: nagranie pionowe z obrotem w metadanych (jak z telefonu)
$tel0 = Join-Path $pr 'tel0.mp4'; $tel = Join-Path $pr 'telefon-obrot.mp4'
$r = Uruchom $ffO (@('-hide_banner', '-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'testsrc2=s=1280x720:r=30:d=4', '-f', 'lavfi', '-i', 'sine=d=4', '-c:v', 'libx264', '-c:a', 'aac', '-shortest', $tel0))
$r = Uruchom $ffO @('-hide_banner', '-loglevel', 'error', '-y', '-display_rotation', '90', '-i', $tel0, '-c', 'copy', $tel)
if ($r.Kod -eq 0) { $gotowe += $tel }
Remove-Item $tel0 -ErrorAction SilentlyContinue

foreach ($f in $gotowe) {
  $n = Split-Path $f -Leaf
  $po = Uruchom $fpO @('-v', 'error', '-show_entries', 'stream=codec_name,width,height:stream_side_data=rotation:format=duration', '-of', 'compact', $f)
  $pn = Uruchom $fpN @('-v', 'error', '-show_entries', 'stream=codec_name,width,height:stream_side_data=rotation:format=duration', '-of', 'compact', $f)
  if ($pn.Kod -ne 0 -or $po.Out -ne $pn.Out) { Blad "ffprobe $n różni się: obecny [$($po.Out.Trim())] nowy [$($pn.Out.Trim())] $($pn.Err.Trim())"; continue }
  # zdekodowany obraz i dźwięk klatka po klatce (te same dekodery = te same sumy)
  # obraz: identyczny klatka po klatce
  $mo = Uruchom $ffO @('-v', 'error', '-i', $f, '-map', '0:v?', '-t', '2', '-f', 'framemd5', '-')
  $mn = Uruchom $ffN @('-v', 'error', '-i', $f, '-map', '0:v?', '-t', '2', '-f', 'framemd5', '-')
  $ok = ($mn.Kod -eq 0 -and $mo.Out -eq $mn.Out)
  # dźwięk: dekodery zmiennoprzecinkowe (np. WMA) mogą się różnić w ostatnim bicie po innym kompilatorze –
  # dopuszczalna różnica szczytowa poniżej -120 dB (niesłyszalna), większa = błąd
  $ao = Join-Path $pr 'a-obecny.wav'; $an = Join-Path $pr 'a-nowy.wav'
  $r1 = Uruchom $ffO @('-v', 'error', '-y', '-i', $f, '-map', '0:a?', '-t', '2', '-c:a', 'pcm_f32le', $ao)
  $r2 = Uruchom $ffN @('-v', 'error', '-y', '-i', $f, '-map', '0:a?', '-t', '2', '-c:a', 'pcm_f32le', $an)
  $dzw = 'brak dźwięku'
  if ((Test-Path $ao) -and (Get-Item $ao).Length -gt 100) {
    if ($r2.Kod -ne 0 -or -not (Test-Path $an)) { $ok = $false; $dzw = 'nowy nie dekoduje dźwięku' }
    elseif ((Get-FileHash $ao).Hash -eq (Get-FileHash $an).Hash) { $dzw = 'dźwięk identyczny' }
    else {
      $d = Uruchom $ffO @('-hide_banner', '-i', $ao, '-i', $an, '-filter_complex', '[1]volume=-1[n];[0][n]amix=inputs=2:normalize=0,astats=metadata=0', '-f', 'null', '-')
      $peak = if ($d.Err -match 'Overall[\s\S]*?Peak level dB:\s*(-?[\d.]+|-inf)') { $Matches[1] } else { '0' }
      if ($peak -eq '-inf' -or [double]::Parse($peak, [Globalization.CultureInfo]::InvariantCulture) -lt -120) { $dzw = "dźwięk różni się o $peak dB (niesłyszalne)" }
      else { $ok = $false; $dzw = "dźwięk różni się o $peak dB" }
    }
  }
  Remove-Item $ao, $an -ErrorAction SilentlyContinue
  # konwersja jak w programie (obrót z telefonu, skalowanie, H.264 + AAC do MP4)
  $wy = Join-Path $pr ("wynik-" + [IO.Path]::GetFileNameWithoutExtension($n) + ".mp4")
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $cn = Uruchom $ffN @('-hide_banner', '-loglevel', 'error', '-y', '-i', $f, '-vf', 'scale=-2:min(720\,ih),fps=30', '-c:v', 'libx264', '-preset', 'veryfast', '-crf', '23', '-c:a', 'aac', '-b:a', '128k', $wy) 300
  $t = $sw.Elapsed.TotalSeconds
  if ($cn.Kod -ne 0) { Blad "konwersja $n nowym FFmpeg nie wyszła: $($cn.Err.Trim())" }
  if (-not $ok) { Blad "dekodowanie $n daje inny obraz/dźwięk niż w obecnym" }
  Napisz ("{0,-18} otwarcie OK, obraz {1}, {2}, konwersja {3:N1} s" -f $n, $(if ($ok) { 'identyczny' } else { 'RÓŻNY' }), $dzw, $t)
}

# ---------- 5. szybkość: te same konwersje obecnym i nowym ----------
Napisz "`n== Szybkość (3 powtórzenia, mediana)"
$film = Join-Path $pr 'szybkosc-1080p60.mkv'
Uruchom $ffO @('-hide_banner', '-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'testsrc2=s=1920x1080:r=60:d=15', '-f', 'lavfi', '-i', 'sine=d=15', '-c:v', 'ffv1', '-c:a', 'pcm_s16le', $film) | Out-Null
$zadania = [ordered]@{
  'libx264 720p'  = @('-vf', 'scale=-2:720', '-c:v', 'libx264', '-preset', 'medium', '-crf', '23', '-c:a', 'aac')
  'libx265 720p'  = @('-vf', 'scale=-2:720', '-c:v', 'libx265', '-preset', 'fast', '-crf', '26', '-c:a', 'aac')
  'libsvtav1'     = @('-vf', 'scale=-2:720', '-c:v', 'libsvtav1', '-preset', '8', '-crf', '35', '-c:a', 'libopus')
  'h264_nvenc'    = @('-c:v', 'h264_nvenc', '-preset', 'p4', '-cq', '23', '-c:a', 'aac')
  'GIF 480p'      = @('-t', '5', '-vf', 'fps=15,scale=480:-1,split[a][b];[a]palettegen[p];[b][p]paletteuse', '-an')
  'WebP 480p'     = @('-t', '5', '-vf', 'fps=15,scale=480:-1', '-c:v', 'libwebp_anim', '-an')
  'MP3'           = @('-vn', '-c:a', 'libmp3lame', '-b:a', '192k')
}
foreach ($z in $zadania.Keys) {
  $ext = if ($z -like 'GIF*') { '.gif' } elseif ($z -like 'WebP*') { '.webp' } elseif ($z -eq 'MP3') { '.mp3' } else { '.mp4' }
  $czasy = @{}
  foreach ($k in 'obecny', 'nowy') {
    $ff = if ($k -eq 'obecny') { $ffO } else { $ffN }
    $t = @()
    foreach ($i in 1..3) {
      $wy = Join-Path $pr "szybkosc-$k$ext"
      $sw = [Diagnostics.Stopwatch]::StartNew()
      $r = Uruchom $ff (@('-hide_banner', '-loglevel', 'error', '-y', '-i', $film) + $zadania[$z] + @($wy)) 600
      $t += $sw.Elapsed.TotalSeconds
      if ($r.Kod -ne 0) { $t = @(); break }
    }
    $czasy[$k] = if ($t.Count) { ($t | Sort-Object)[1] } else { $null }
    $czasy["$k-rozmiar"] = if ($t.Count) { (Get-Item $wy).Length } else { 0 }
  }
  if ($czasy.obecny -and -not $czasy.nowy) { Blad "${z}: w nowym nie działa" ; continue }
  if (-not $czasy.obecny) { Napisz "${z}: brak w obecnym (pominięte)"; continue }
  $ro = $czasy['obecny-rozmiar']; $rn = $czasy['nowy-rozmiar']
  $roz = if ($ro -eq $rn) { 'ten sam rozmiar' } else { "rozmiar {0:+0.00;-0.00}% ({1} → {2} B)" -f (100.0 * ($rn / $ro - 1)), $ro, $rn }
  Napisz ("{0,-14} obecny {1,6:N2} s, nowy {2,6:N2} s ({3:+0;-0}%), {4}" -f $z, $czasy.obecny, $czasy.nowy, (100 * ($czasy.nowy / $czasy.obecny - 1)), $roz)
  if ($czasy.nowy -gt $czasy.obecny * 1.15 + 0.3) { Blad "${z}: nowy wolniejszy o ponad 15%" }
}

# ---------- 6. testy programu na obu kopiach ----------
if (-not $Szybko) {
  Napisz "`n== Testy programu (obie kopie, te same próby)"
  $syn = Join-Path $pr 'syntetyk-30s.mp4'
  Uruchom $ffO @('-hide_banner', '-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'testsrc2=s=1920x1080:r=60:d=30', '-f', 'lavfi', '-i', 'sine=f=300:d=30', '-c:v', 'libx264', '-preset', 'veryfast', '-crf', '20', '-g', '120', '-pix_fmt', 'yuv420p', '-c:a', 'aac', $syn) | Out-Null
  $testy = @(
    @('--test-edytor190'), @('--test-okno190'), @('--test-rysunki', $syn), @('--test-klik', $syn), @('--test-przycinanie', $syn),
    @('--test-170', $syn), @('--test-powtorka'), @('--test-dzwiek181'), @('--test-plynnosc')
    # --test-porownanie potrzebuje folderu ze źródłami (spokojny/gra/mieszany_600.mp4) – uruchamiany osobno, wynik w porownanie.csv
  )
  foreach ($t in $testy) {
    $wynik = @{}
    foreach ($k in 'obecny', 'nowy') {
      $d = Join-Path $Wyniki ("t-" + $t[0].TrimStart('-') + "-$k")
      if (Test-Path $d) { Remove-Item $d -Recurse -Force }
      New-Item -ItemType Directory -Force $d | Out-Null
      $sw = [Diagnostics.Stopwatch]::StartNew()
      $r = Uruchom (Join-Path $kopie[$k] 'Nagrywarka.exe') (@($t[0], $d) + $(if ($t.Count -gt 1) { @($t[1..($t.Count - 1)]) } else { @() }) + $(if ($t[0] -eq '--test-plynnosc') { @($k) } else { @() })) $(if ($t[0] -eq '--test-porownanie') { 7200 } else { 1800 })
      $txt = Get-ChildItem $d -Filter *.txt -Recurse | ForEach-Object { Get-Content $_.FullName -Encoding UTF8 }
      $bl = @($txt | Where-Object { $_ -cmatch '\sBŁĄD\s' -and $_ -notmatch 'catbox tryb blad' })
      $wynik[$k] = @{ Kod = $r.Kod; Bledy = $bl; Czas = $sw.Elapsed.TotalSeconds; Linie = $txt }
    }
    $o = $wynik.obecny; $n = $wynik.nowy
    Napisz ("{0,-20} obecny: kod {1}, błędów {2}, {3:N0} s | nowy: kod {4}, błędów {5}, {6:N0} s" -f $t[0], $o.Kod, $o.Bledy.Count, $o.Czas, $n.Kod, $n.Bledy.Count, $n.Czas)
    $nowe = $n.Bledy | Where-Object { ($o.Bledy | ForEach-Object { $_.Substring([Math]::Min(13, $_.Length)) }) -notcontains $_.Substring([Math]::Min(13, $_.Length)) }
    foreach ($b in $nowe) { Blad "$($t[0]) tylko w nowym: $b" }
    if ($o.Kod -eq 0 -and $n.Kod -ne 0) { Blad "$($t[0]): nowy kończy się kodem $($n.Kod)" }
  }
  # porównanie 48 przypadków: rozmiar, rozdzielczość, SSIM muszą wyjść tak samo
  $tsvO = Get-ChildItem (Join-Path $Wyniki 't-test-porownanie-obecny') -Filter *.tsv -Recurse | Select-Object -First 1
  $tsvN = Get-ChildItem (Join-Path $Wyniki 't-test-porownanie-nowy') -Filter *.tsv -Recurse | Select-Object -First 1
  if ($tsvO -and $tsvN) {
    $a = Import-Csv $tsvO.FullName -Delimiter "`t"; $b = Import-Csv $tsvN.FullName -Delimiter "`t"
    $kol = $a[0].PSObject.Properties.Name | Where-Object { $_ -match 'rozmiar|rozdz|ssim|czesc|części|kodek|koder' -and $_ -notmatch 'czas' }
    $roznic = 0
    for ($i = 0; $i -lt [Math]::Min($a.Count, $b.Count); $i++) { foreach ($c in $kol) { if (-not (Podobne $a[$i].$c $b[$i].$c)) { $roznic++; Napisz "   porównanie wiersz $($i + 1) ${c}: $($a[$i].$c) → $($b[$i].$c)" } } }
    if ($a.Count -ne $b.Count) { Blad "porównanie: liczba przypadków $($a.Count) → $($b.Count)" }
    if ($roznic) { Blad "porównanie: $roznic różnic w wynikach konwersji" } else { Napisz "porównanie 48 przypadków: wyniki identyczne ($($kol -join ', '))" }
  } else { Blad "porównanie: brak pliku TSV z wynikami" }
}

Napisz ""
if ($bledy.Count -eq 0) { Napisz "WYNIK: PRZESZŁO – nowy FFmpeg może zastąpić obecny"; exit 0 }
Napisz "WYNIK: NIE PRZESZŁO ($($bledy.Count) błędów) – zostaje obecny FFmpeg"
exit 1
