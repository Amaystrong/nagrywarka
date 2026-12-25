#!/usr/bin/env bash
# Lekki FFmpeg dla Nagrywarki: Windows x64, układ jak dotąd (ffmpeg.exe, ffprobe.exe + DLL), tylko używane składniki.
# Uruchamiany w GitHub Actions na Ubuntu (kompilacja krzyżowa mingw-w64). Opis: ffmpeg-lekki/CZYTAJ.md.
#
#   TRYB=sumy   – tylko pobiera źródła i liczy sumy (do wpisania w zrodla.txt), nic nie buduje
#   TRYB=buduj  – (domyślnie) sprawdza sumy; gdy którejś brakuje albo się nie zgadza – kończy się błędem przed budową
set -euo pipefail

HERE=$(cd "$(dirname "$0")" && pwd)
TRYB=${TRYB:-buduj}
WORK=${WORK:-$PWD/budowa}
OUT=${OUT:-$PWD/wynik}
PREFIX=$WORK/prefix
SRC=$WORK/zrodla
DL=$WORK/pobrane
HOST=x86_64-w64-mingw32
JOBS=$(nproc)
SUMMARY=${GITHUB_STEP_SUMMARY:-/dev/null}
mkdir -p "$PREFIX/lib/pkgconfig" "$PREFIX/include" "$SRC" "$DL" "$OUT"

# ---------- źródła: pobranie i sprawdzenie sum ----------
declare -A KIND URL VER SUM LIC LICFILE
NAMES=()
while IFS='|' read -r n k u v s l lf; do
  [[ -z "$n" || "$n" == \#* ]] && continue
  NAMES+=("$n"); KIND[$n]=$k; URL[$n]=$u; VER[$n]=$v; SUM[$n]=$s; LIC[$n]=$l; LICFILE[$n]=$lf
done < "$HERE/zrodla.txt"

brak=0
{
  echo "## Źródła"
  echo
  echo "| nazwa | wersja | suma oczekiwana | suma pobrana | stan |"
  echo "|---|---|---|---|---|"
} >> "$SUMMARY"
: > "$OUT/sumy-pobrane.txt"
for n in "${NAMES[@]}"; do
  d=$SRC/$n
  rm -rf "$d"; mkdir -p "$d"
  got=""; err=""
  if [[ ${KIND[$n]} == git ]]; then
    if git -c advice.detachedHead=false clone --quiet --filter=blob:none "${URL[$n]}" "$d" && git -C "$d" checkout --quiet "${VER[$n]}"; then
      got=$(git -C "$d" rev-parse HEAD)
      git -C "$d" archive --format=tar.gz --prefix="$n/" -o "$DL/$n-$got.tar.gz" HEAD   # do artefaktu ze źródłami
    else err="nie udało się pobrać repozytorium"; fi
  else
    f=$DL/$n-${VER[$n]}.${URL[$n]##*.}
    if curl -fsSL --retry 4 --retry-delay 5 -o "$f" "${URL[$n]}"; then
      got=$(sha256sum "$f" | cut -d' ' -f1)
      tar -xf "$f" -C "$d" --strip-components=1 || err="to nie jest archiwum ($(file -b "$f" | cut -c1-60))"
    else err="nie udało się pobrać"; fi
  fi
  want=${SUM[$n]}
  if [[ -n "$err" ]]; then state="BŁĄD: $err"; brak=1
  elif [[ -z "$want" ]]; then state="BRAK – do zatwierdzenia"; brak=1
  elif [[ "$want" == "$got" ]]; then state="zgodna"
  else state="NIEZGODNA"; brak=1; fi
  echo "| $n | ${VER[$n]} | ${want:-–} | $got | $state |" >> "$SUMMARY"
  echo "$n|${KIND[$n]}|${URL[$n]}|${VER[$n]}|$got|${LIC[$n]}|${LICFILE[$n]}" >> "$OUT/sumy-pobrane.txt"
  echo "$n: $state ($got)"
done

if [[ $TRYB == sumy ]]; then
  echo "Tryb „sumy”: źródła pobrane, sumy w podsumowaniu i w sumy-pobrane.txt. Nic nie zbudowano."
  exit 0
fi
if [[ $brak == 1 ]]; then
  echo "::error::Brak albo niezgodność sum w ffmpeg-lekki/zrodla.txt – budowa wstrzymana (sumy pobrane są w podsumowaniu)."
  exit 1
fi

# ---------- narzędzia krzyżowe ----------
export PKG_CONFIG_LIBDIR=$PREFIX/lib/pkgconfig
export PKG_CONFIG_PATH=$PREFIX/lib/pkgconfig
export CFLAGS="-O2 -D_FORTIFY_SOURCE=0 -I$PREFIX/include"
export CXXFLAGS="$CFLAGS"
export LDFLAGS="-L$PREFIX/lib"

cat > "$WORK/mingw.cmake" <<EOF
set(CMAKE_SYSTEM_NAME Windows)
set(CMAKE_SYSTEM_PROCESSOR AMD64)
set(CMAKE_C_COMPILER $HOST-gcc)
set(CMAKE_CXX_COMPILER $HOST-g++)
set(CMAKE_RC_COMPILER $HOST-windres)
set(CMAKE_ASM_NASM_COMPILER nasm)
set(CMAKE_FIND_ROOT_PATH /usr/$HOST $PREFIX)
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)
EOF
cat > "$WORK/mingw.meson" <<EOF
[binaries]
c = '$HOST-gcc'
cpp = '$HOST-g++'
ar = '$HOST-ar'
strip = '$HOST-strip'
windres = '$HOST-windres'
pkg-config = 'pkg-config'
[host_machine]
system = 'windows'
cpu_family = 'x86_64'
cpu = 'x86_64'
endian = 'little'
EOF
CM=(-G Ninja -DCMAKE_TOOLCHAIN_FILE=$WORK/mingw.cmake -DCMAKE_INSTALL_PREFIX=$PREFIX -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=OFF)
krok() { echo "::group::$1"; }
koniec() { echo "::endgroup::"; }

# ---------- biblioteki (wszystkie statycznie, wchodzą do DLL FFmpeg) ----------
krok "nagłówki mingw-w64 (WinRT – potrzebne do gfxcapture; msvcrt jak reszta toolchainu Ubuntu, inaczej AMF się wysypywał)"
( cd "$SRC/mingw-w64-headers/mingw-w64-headers" && ./configure --host=$HOST --prefix="$PREFIX/mingw" --enable-sdk=all --with-default-msvcrt=msvcrt >/dev/null && make install >/dev/null )
koniec

krok zlib
( cd "$SRC/zlib" && make -f win32/Makefile.gcc PREFIX=$HOST- -j"$JOBS" libz.a \
  && make -f win32/Makefile.gcc install PREFIX=$HOST- SHARED_MODE=0 BINARY_PATH="$PREFIX/bin" INCLUDE_PATH="$PREFIX/include" LIBRARY_PATH="$PREFIX/lib" )
koniec

krok x264
( cd "$SRC/x264" && ./configure --host=$HOST --cross-prefix=$HOST- --prefix="$PREFIX" --enable-static --disable-cli --enable-pic --disable-opencl \
  && make -j"$JOBS" && make install )
koniec

krok "x265 (8 bit – program koduje tylko yuv420p)"
( cmake -S "$SRC/x265/source" -B "$WORK/b-x265" "${CM[@]}" -DENABLE_SHARED=OFF -DENABLE_CLI=OFF -DENABLE_ASSEMBLY=ON \
  && ninja -C "$WORK/b-x265" install )
sed -i 's/-lgcc_s//g' "$PREFIX/lib/pkgconfig/x265.pc"
koniec

krok SVT-AV1
( cmake -S "$SRC/svtav1" -B "$WORK/b-svt" "${CM[@]}" -DBUILD_APPS=OFF -DBUILD_TESTING=OFF && ninja -C "$WORK/b-svt" install )
koniec

krok dav1d
( meson setup "$WORK/b-dav1d" "$SRC/dav1d" --cross-file "$WORK/mingw.meson" --prefix="$PREFIX" --libdir=lib --buildtype=release \
    --default-library=static -Denable_tools=false -Denable_tests=false && ninja -C "$WORK/b-dav1d" install )
koniec

krok LAME
( cd "$SRC/lame" && sed -i '/lame_init_old/d' include/libmp3lame.sym \
  && ./configure --host=$HOST --prefix="$PREFIX" --enable-static --disable-shared --disable-frontend --disable-gtktest --disable-decoder --enable-nasm \
  && make -j"$JOBS" && make install )
koniec

krok Opus
( cd "$SRC/opus" && ./configure --host=$HOST --prefix="$PREFIX" --enable-static --disable-shared --disable-doc --disable-extra-programs --disable-stack-protector \
  && make -j"$JOBS" && make install )
koniec

krok libwebp
( cmake -S "$SRC/libwebp" -B "$WORK/b-webp" "${CM[@]}" -DWEBP_BUILD_ANIM_UTILS=OFF -DWEBP_BUILD_CWEBP=OFF -DWEBP_BUILD_DWEBP=OFF \
    -DWEBP_BUILD_GIF2WEBP=OFF -DWEBP_BUILD_IMG2WEBP=OFF -DWEBP_BUILD_VWEBP=OFF -DWEBP_BUILD_WEBPINFO=OFF -DWEBP_BUILD_WEBPMUX=OFF \
    -DWEBP_BUILD_EXTRAS=OFF -DWEBP_BUILD_LIBWEBPMUX=ON && ninja -C "$WORK/b-webp" install )
koniec

krok "FreeType (drawtext – używany w testach)"
( cd "$SRC/freetype" && ./configure --host=$HOST --prefix="$PREFIX" --enable-static --disable-shared \
    --without-harfbuzz --without-png --without-bzip2 --without-brotli --without-zlib && make -j"$JOBS" && make install )
koniec

krok "HarfBuzz (drawtext wymaga go od FFmpeg 6.1)"
( meson setup "$WORK/b-hb" "$SRC/harfbuzz" --cross-file "$WORK/mingw.meson" --prefix="$PREFIX" --libdir=lib --buildtype=release \
    --default-library=static -Dfreetype=enabled -Dglib=disabled -Dgobject=disabled -Dcairo=disabled -Dchafa=disabled -Dicu=disabled \
    -Dgraphite2=disabled -Dtests=disabled -Ddocs=disabled -Dutilities=disabled -Dintrospection=disabled && ninja -C "$WORK/b-hb" install )
koniec

krok "nagłówki NVENC / AMF"
( cd "$SRC/nv-codec-headers" && make PREFIX="$PREFIX" install )
amf=$(dirname "$(find "$SRC/amf-headers" -path '*/core/Factory.h' | head -1)")
mkdir -p "$PREFIX/include/AMF" && cp -r "$(dirname "$amf")"/. "$PREFIX/include/AMF/"
test -f "$PREFIX/include/AMF/core/Factory.h"
find "$PREFIX/include/AMF" -maxdepth 2 | head -20
grep -h "define AMF_VERSION_" "$PREFIX/include/AMF/core/Version.h" || true
koniec

krok "libvpl (Intel QSV)"
( cmake -S "$SRC/libvpl" -B "$WORK/b-vpl" "${CM[@]}" -DBUILD_TOOLS=OFF -DBUILD_EXAMPLES=OFF -DBUILD_TESTS=OFF -DINSTALL_EXAMPLES=OFF \
  && ninja -C "$WORK/b-vpl" install )
koniec

# ---------- FFmpeg ----------
# kodery: tylko te, których używa program i testy
ENC=libx264,libx265,libsvtav1,h264_nvenc,hevc_nvenc,av1_nvenc,h264_amf,hevc_amf,av1_amf,h264_qsv,hevc_qsv,av1_qsv
ENC=$ENC,mpeg4,gif,libwebp_anim,libwebp,rawvideo,png,mjpeg,ffv1,aac,libopus,libmp3lame,pcm_s16le,pcm_f32le,flac
# muxery: wszystkie formaty zapisu programu i testów (rozszerzenia + -f)
MUX=mp4,mov,ipod,matroska,webm,webp,gif,segment,stream_segment,mpegts,avi,nut,null,wav,mp3,ogg,opus,adts,flac
MUX=$MUX,image2,image2pipe,rawvideo,pcm_f32le,pcm_s16le,framemd5,framecrc,md5,crc
# filtry: z kodu programu i testów + wstawiane automatycznie (obrót z telefonu, formaty)
FIL=abuffer,abuffersink,acopy,afftdn,aformat,alimiter,aloop,amerge,ametadata,amix,anoisesrc,anull,anullsink,anullsrc,apad,aresample
FIL=$FIL,arnndn,asetnsamples,asetpts,asplit,astats,atempo,atrim,bandpass,buffer,buffersink,channelsplit,color,concat,copy,crop,ddagrab
FIL=$FIL,drawbox,drawtext,dynaudnorm,fade,format,fps,framerate,gblur,geq,gfxcapture,hflip,highpass,hwdownload,hwmap,hwupload,join
FIL=$FIL,loop,metadata,mix,noise,normalize,null,nullsink,overlay,pad,palettegen,paletteuse,pan,perspective,qp,realtime,rotate,scale
FIL=$FIL,segment,select,sendcmd,setdar,setparams,setpts,setsar,showinfo,signalstats,silencedetect,sine,split,ssim,testsrc2,tpad
FIL=$FIL,transpose,trim,vflip,volume,volumedetect

krok "FFmpeg: poprawka napisów szerokich (AMF)"
# FFmpeg na mingw kompiluje z __USE_MINGW_ANSI_STDIO=1, a toolchain Ubuntu jest na msvcrt – wtedy swprintf działa
# po ISO: %s w L"..." oznacza char*, nie wchar_t*. amfenc.c ma swprintf(L"%s%lld", L"PtsProp", ...) i program padał
# przy starcie kodera AMD (napis szeroki czytany jak wąski). %ls znaczy wchar_t* w obu trybach – wynik bez zmian.
( cd "$SRC/ffmpeg"
  grep -rlE 'L"[^"]*%s' libavcodec libavutil libavfilter libavformat libavdevice > "$WORK/szerokie.txt" || true
  while read -r f; do
    perl -pi -e 's/(L"(?:[^"\\]|\\.)*")/my $x=$1; $x=~s{%s}{%ls}g; $x/ge' "$f"
    echo "poprawiony: $f"
  done < "$WORK/szerokie.txt"
  if grep -rnE 'L"[^"]*%s' libavcodec libavutil libavfilter libavformat libavdevice; then echo "::error::zostały napisy L z %s"; exit 1; fi
  grep -n '%ls%lld' libavcodec/amfenc.c | head -3 )
koniec

krok "FFmpeg: configure"
# nowsze nagłówki mingw-w64 (WinRT dla gfxcapture) + libstdc++ z Ubuntu: std::this_thread::sleep_for wymaga ::nanosleep,
# którego te nagłówki nie deklarują – deklaracja z winpthreads (funkcja jest w statycznym libwinpthread)
cat > "$PREFIX/include/nanosleep-fix.h" <<'EOT'
#include <time.h>
#ifdef __cplusplus
extern "C" {
#endif
int __cdecl nanosleep(const struct timespec *request, struct timespec *remain);
#ifdef __cplusplus
}
#endif
EOT
cd "$SRC/ffmpeg"
CONF=(--prefix="$PREFIX/ff" --arch=x86_64 --target-os=mingw32 --cross-prefix=$HOST- --pkg-config=pkg-config --pkg-config-flags=--static
  --enable-gpl --disable-debug --enable-shared --disable-static --disable-doc --disable-ffplay --disable-autodetect
  --disable-everything
  --enable-decoders --enable-demuxers --enable-parsers --enable-bsfs
  --enable-protocol=file,pipe,concat,data
  --enable-indev=gdigrab,lavfi
  --enable-encoder=$ENC --enable-muxer=$MUX --enable-filter=$FIL
  --enable-zlib --enable-libx264 --enable-libx265 --enable-libsvtav1 --enable-libdav1d --enable-libmp3lame --enable-libopus
  --enable-libwebp --enable-libfreetype --enable-libharfbuzz
  --enable-ffnvcodec --enable-nvenc --enable-amf --enable-libvpl --enable-d3d11va --enable-d3d12va --enable-dxva2 --disable-w32threads --enable-pthreads
  --extra-cflags="-I$PREFIX/include -I$PREFIX/mingw/include" --extra-cxxflags="-I$PREFIX/include -I$PREFIX/mingw/include -include $PREFIX/include/nanosleep-fix.h"
  --extra-ldflags="-L$PREFIX/lib -static-libgcc -static-libstdc++"
  --extra-libs="-Wl,-Bstatic -lstdc++ -lwinpthread -Wl,-Bdynamic"
  --extra-version=nagrywarka-lekki)
grep -n "amf" configure | grep -iE "check_|require" || true
./configure "${CONF[@]}" || { grep -n -B2 -A12 -iE "Version.h|AMF/" ffbuild/config.log | tail -60; tail -40 ffbuild/config.log; exit 1; }
koniec

# Każdy wymagany składnik musi być włączony – inaczej błąd od razu (np. gfxcapture wymaga nowych nagłówków WinRT).
krok "FFmpeg: sprawdzenie składników"
miss=0
# nowsze FFmpeg trzyma składniki w config_components.h
chk() { cat config.h config_components.h 2>/dev/null | grep -q "^#define CONFIG_$1 1" || { echo "::error::wyłączony: $1"; miss=1; }; }
for e in ${ENC//,/ }; do chk "$(echo "${e}_ENCODER" | tr a-z A-Z)"; done
for m in ${MUX//,/ }; do chk "$(echo "${m}_MUXER" | tr a-z A-Z)"; done
for f in ${FIL//,/ }; do case $f in buffer|abuffer|buffersink|abuffersink) ;; *) chk "$(echo "${f}_FILTER" | tr a-z A-Z)" ;; esac; done  # bufory są zawsze wbudowane
chk D3D12VA; chk AMF; grep -q "^#define HAVE_PTHREADS 1" config.h || { echo "::error::brak pthreads"; miss=1; }; chk GDIGRAB_INDEV; chk LAVFI_INDEV; chk LIBDAV1D_DECODER; chk FILE_PROTOCOL; chk CONCAT_DEMUXER
[[ $miss == 0 ]] || exit 1
koniec

krok "FFmpeg: make"
make -j"$JOBS" && make install
koniec

# ---------- wynik ----------
krok "wynik + zależności DLL"
mkdir -p "$OUT/ffmpeg/LICENCJE"
cp "$PREFIX/ff/bin/"{ffmpeg.exe,ffprobe.exe} "$OUT/ffmpeg/"
cp "$PREFIX/ff/bin/"*.dll "$OUT/ffmpeg/"
# kopia z nazwami funkcji (do szukania przyczyny awarii) – osobny artefakt, nie trafia do programu
mkdir -p "$OUT/symbole" && cp "$OUT/ffmpeg/"*.dll "$OUT/symbole/"
$HOST-strip "$OUT/ffmpeg/"*.exe "$OUT/ffmpeg/"*.dll
# wolno zależeć tylko od bibliotek systemu Windows i od siebie nawzajem (bez libstdc++/libwinpthread/libgcc obok)
bad=0
for f in "$OUT/ffmpeg/"*.{exe,dll}; do
  for dep in $($HOST-objdump -p "$f" | awk '/DLL Name:/ {print $3}'); do
    case "${dep,,}" in
      av*.dll|sw*.dll|postproc*.dll) ;;
      kernel32.dll|user32.dll|gdi32.dll|advapi32.dll|shell32.dll|ole32.dll|oleaut32.dll|ws2_32.dll|bcrypt.dll|secur32.dll|crypt32.dll) ;;
      msvcrt.dll|ucrtbase.dll|api-ms-win-*|d3d11.dll|dxgi.dll|d3d9.dll|dxva2.dll|mfplat.dll|psapi.dll|shlwapi.dll|winmm.dll) ;;
      combase.dll|runtimeobject.dll|windowsapp.dll|dwmapi.dll|d3dcompiler_47.dll|version.dll|setupapi.dll|cfgmgr32.dll|ntdll.dll) ;;
      lib*.dll|zlib*.dll|*pthread*|*stdc++*|*gcc*) echo "::error::$(basename "$f") zależy od $dep (nie ma go w Windows)"; bad=1 ;;
      *) echo "::warning::$(basename "$f") zależy od $dep – sprawdzić, czy jest w każdym Windows 10/11" ;;
    esac
  done
done
[[ $bad == 0 ]] || exit 1

# licencje i źródła (GPL: dołączone teksty + dokładne źródła i przepis budowy)
for n in "${NAMES[@]}"; do
  [[ $n == mingw-w64-headers ]] && continue
  lf=$(find "$SRC/$n" -maxdepth 2 -name "${LICFILE[$n]}" | head -1)
  [[ -n "$lf" ]] && cp "$lf" "$OUT/ffmpeg/LICENCJE/$n-$(basename "$lf")" || echo "::warning::brak pliku licencji $n (${LICFILE[$n]})"
done
{
  echo "Lekki FFmpeg dla Nagrywarki – licencja całości: GPL-2.0-or-later (libx264, libx265)."
  echo "Źródła (adres | wersja | SHA-256 archiwum albo hash commita | licencja):"
  for n in "${NAMES[@]}"; do echo "  $n | ${URL[$n]} | ${VER[$n]} | ${SUM[$n]} | ${LIC[$n]}"; done
  echo
  echo "Przepis budowy: ffmpeg-lekki/zbuduj.sh i ffmpeg-lekki/zrodla.txt w repozytorium Nagrywarki (ten sam commit co ten build)."
  echo "Komplet źródeł jest też w artefakcie „zrodla-ffmpeg-lekki” tego samego przebiegu."
  echo
  echo "configure:"
  sed -n 's/^#define FFMPEG_CONFIGURATION "\(.*\)"/\1/p' config.h
} > "$OUT/ffmpeg/ZRODLA-I-LICENCJE.txt"
cp "$HERE/zbuduj.sh" "$HERE/zrodla.txt" "$OUT/ffmpeg/LICENCJE/"
du -b "$OUT/ffmpeg/"*.{exe,dll} | sort -n | awk '{printf "%8.1f MB  %s\n", $1/1048576, $2}' | tee "$OUT/rozmiary.txt"
{ echo; echo "## Rozmiary"; echo '```'; cat "$OUT/rozmiary.txt"; echo '```'; } >> "$SUMMARY"
koniec

# komplet źródeł do artefaktu (GPL)
tar -C "$WORK" -cf "$OUT/zrodla-ffmpeg-lekki.tar" pobrane
echo "Gotowe: $OUT/ffmpeg"
