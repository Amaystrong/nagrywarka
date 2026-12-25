# Odchudzenie FFmpeg – składniki i plan (2.0.0)

Stan na 24.12.2026. Obecny FFmpeg: build N-129410 (20261130), styl BtbN „gpl-shared”, ponad 70 bibliotek zewnętrznych.
W tym kroku niczego nie pobierałem ani nie budowałem – to jest lista i plan.

## Obecny rozmiar (folder `ffmpeg`, 214 MB)

| plik | MB |
|---|---|
| avcodec-63.dll | 123,4 |
| avfilter-12.dll | 38,2 |
| deepfilter\deep-filter.exe (odszumianie, osobny program) | 26,9 |
| avformat-63.dll | 23,3 |
| avdevice-63.dll | 5,0 |
| avutil-61.dll | 3,1 |
| swscale-10.dll | 2,5 |
| swresample-7.dll | 0,8 |
| ffmpeg.exe / ffprobe.exe / gifsicle.exe | 0,6 / 0,3 / 0,3 |

Instalator 1.9.0: 112,3 MB (FFmpeg to większość).
Build ma 233 kodery, 550 dekoderów, 188 muxerów, 371 demuxerów i 576 filtrów. Program używa ułamka z nich.

## Czego program naprawdę używa (z kodu, bez testów)

**Kodery wideo**
- libx264, libx265, libsvtav1 (CPU – zapas, gdy brak karty)
- h264/hevc/av1 _nvenc, _amf, _qsv (karta)
- mpeg4 (próbka ruchu i podgląd), gif, libwebp_anim, rawvideo

**Kodery dźwięku**
- aac, libopus, libmp3lame, pcm_s16le

**Dekodery**
- wszystko, co da się otworzyć w programie: .mp4 .mov .m4v .mkv .webm .avi .wmv .flv .ts .mts .m2ts .3gp .mpg .mpeg .gif oraz wav/f32le z nagrań
- ograniczenie tej listy byłoby ryzykowne, więc zostają **wszystkie wbudowane dekodery FFmpeg** i libdav1d (AV1)

**Formaty i urządzenia**
- wyjście: mp4, webm, webp, gif, segment, null, matroska (obraz.mkv w nagraniu), wav, mp3
- wejście: lavfi, concat, rawvideo, f32le, gdigrab
- wszystkie demuxery zostają (z tego samego powodu co dekodery)

**Przechwytywanie**
- ddagrab, gfxcapture (D3D11), hwdownload, `-init_hw_device d3d11va`

**Filtry (~40)**
- obraz: scale, crop, pad, fps, framerate, format, overlay, split, perspective, sendcmd, gblur, noise, fade, setpts, select, rotate, palettegen, paletteuse, color, loop, metadata, null, concat
- dźwięk: afftdn, alimiter, amix, anull, apad, asetpts, asplit, atempo, atrim, dynaudnorm, highpass, volume

**Tylko w testach**
- filtry: testsrc2, sine, anoisesrc, anullsrc, ssim, signalstats, drawbox, drawtext, geq, trim, realtime, astats, volumedetect, silencedetect, bandpass, aresample, asetnsamples, ametadata
- kodery: ffv1

**Poza FFmpeg**
- gifsicle (GPL-2.0) – zostaje
- deep-filter.exe (DeepFilterNet, MIT/Apache-2.0) – zostaje

## Plan: własny build „tylko to, czego używamy”

Konfiguracja: `--disable-everything`, a potem włączone:
- **dekodery:** wszystkie wbudowane
- **demuxery:** wszystkie, parsery wszystkie, protokół `file`
- **kodery i muxery:** tylko te z listy wyżej
- **filtry:** tylko te z listy wyżej (z filtrami testowymi – razem kilkadziesiąt kB)
- **sprzęt:** `--enable-d3d11va --enable-ffnvcodec --enable-nvenc --enable-amf --enable-libvpl`
- **biblioteki zewnętrzne (tylko te):**

| biblioteka | po co | licencja | źródło |
|---|---|---|---|
| libx264 | H.264 na CPU | GPL-2.0+ | code.videolan.org/videolan/x264 |
| libx265 | HEVC na CPU | GPL-2.0+ | bitbucket.org/multicoreware/x265_git |
| SVT-AV1 | AV1 na CPU | BSD-3-Clause-Clear | gitlab.com/AOMediaCodec/SVT-AV1 |
| dav1d | odczyt AV1 | BSD-2-Clause | code.videolan.org/videolan/dav1d |
| LAME | MP3 | LGPL-2.0+ | lame.sourceforge.io |
| Opus | Opus (Discord/WebM) | BSD-3-Clause | opus-codec.org |
| libwebp | animowany WebP | BSD-3-Clause | chromium.googlesource.com/webm/libwebp |
| zlib | PNG/zip w kontenerach | zlib | zlib.net |
| nv-codec-headers | NVENC | MIT | git.videolan.org/ffmpeg/nv-codec-headers |
| AMF headers | AMD | MIT | github.com/GPUOpen-LibrariesAndSDKs/AMF |
| libvpl | Intel QSV | MIT | github.com/intel/libvpl |
| freetype (opcjonalnie) | drawtext – tylko w testach | FTL/GPL-2.0 | freetype.org |

**Wypada ~60 bibliotek, z których kod nie korzysta:**
- kodery: libaom, rav1e, vvenc, kvazaar, xavs2, openh264, xvid, theora, vorbis, twolame, opencore-amr
- dekodery: davs2, uavs3d, lcevc, oapv, libjxl, openjpeg, librsvg
- napisy i tekst: libass, aribb24/aribcaption, harfbuzz/fribidi/fontconfig
- obróbka obrazu i dźwięku: libplacebo/vulkan, opencl, vmaf, zimg, vidstab, rubberband, frei0r, lv2, soxr, lcms2
- sieć: curl, ssh, srt, rist, zmq
- płyty i formaty muzyczne: bluray, dvdread/dvdnav, gme, openmpt
- pozostałe: chromaprint, sdl2, openal, avisynth, vapoursynth, libxml2, snappy, gmp, lzma

Bez libvpx kodowanie VP8/VP9 znika, ale program go nie używa. VP8/VP9 nadal się odczyta przez wbudowane dekodery FFmpeg.

**Licencja całości:** GPL-2.0+ – tak jak dziś, przez x264/x265. `--enable-version3` przestaje być potrzebne, bo wypada opencore-amr. Do instalatora trzeba dołączyć teksty licencji i link do źródeł oraz skryptu budowania.

**Szacowany rozmiar** – to szacunek, nie pomiar, zweryfikuję go dopiero po zbudowaniu:
- avcodec: ~45–55 MB (większość to x265 w 3 głębiach bitowych i SVT-AV1)
- avfilter: ~2–4 MB
- avformat: ~6–8 MB
- reszta: ~5 MB
- **razem: ~60–70 MB zamiast 193 MB**, plus 27 MB DeepFilter bez zmian
- instalator: z ~112 MB do ok. 55–65 MB

Ewentualny dalszy krok: jeden statyczny ffmpeg.exe zamiast DLL. Mniej plików i trochę szybszy start procesu (FFmpeg jest uruchamiany wiele razy na konwersję), ale ffprobe byłby wtedy drugą kopią bibliotek – więc wybór zrobię dopiero po zmierzeniu.

## Jak zbudować (do decyzji – wymaga pobrania)

- **(a) lokalnie:** WSL2 lub Docker ze skryptami BtbN/FFmpeg-Builds (MIT) we własnym, okrojonym wariancie, albo MSYS2 + mingw-w64
  - trzeba pobrać kompilator i źródła (kilka GB, jednorazowo) – bez Twojej zgody tego nie robię
  - czas budowy na tym PC: szacunkowo 30–60 min
- **(b) GitHub Actions:** wykluczone w tym etapie

## Sprawdzenie, że nic nie przestanie działać (zanim nowy FFmpeg trafi do instalatora)

1. Przed buildem: ten sam zestaw pobranych na wejście plików (każde rozszerzenie z listy; kodeki H.264, HEVC, AV1, VP8, VP9, MPEG-2, MPEG-4, WMV, FLV, ProRes, MJPEG, GIF; dźwięk AAC, MP3, Opus, Vorbis, AC3, PCM, FLAC) generuję starym FFmpeg i zapisuję wynik każdego otwarcia.
2. Po buildzie: wszystkie testy programu na nowym FFmpeg:
   - konwersja, porównanie 48 przypadków (rozmiar, rozdzielczość, SSIM)
   - GIF/WebP, dźwięk, powtórka, nagrywanie (ddagrab, gfxcapture), edytor (przybliżenie, rozmycie)
   - odszumianie, części, MP3
3. Wynik musi być taki sam jak na starym FFmpeg, a każdy plik z punktu 1 musi się otworzyć i skonwertować. Jeśli choć jeden się nie otworzy, wraca jego dekoder lub biblioteka.
