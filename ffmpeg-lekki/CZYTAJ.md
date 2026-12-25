# Lekki FFmpeg dla Nagrywarki

Przepis na okrojony FFmpeg: tylko składniki, których używa program i jego testy. To **nie jest wydanie** programu.
Ta gałąź nie zmienia instalatora ani programu.

- `zrodla.txt` – źródła przypięte do wersji i sum (SHA-256 archiwum albo pełny hash commita) oraz licencje.
- `zbuduj.sh` – budowa (Ubuntu, kompilacja krzyżowa mingw-w64), uruchamiana przez `.github/workflows/ffmpeg-lekki.yml`.
  - Zostają wszystkie wbudowane dekodery i formaty wejścia FFmpeg oraz dav1d, więc otworzy się każdy plik, który otwiera się dziś.
  - Wypadają biblioteki, których program nie używa.
  - Gdy brakuje sumy albo się nie zgadza, budowa się nie zaczyna.
  - Gdy brakuje któregoś wymaganego kodera, formatu lub filtra, budowa kończy się błędem.
- `porownaj.ps1` – odbiór na Windows: porównuje nowy FFmpeg z obecnym. Sprawdza:
  - składniki i działanie koderów sprzętowych (NVENC, AMF, QSV) oraz CPU,
  - 17 próbek wejściowych (VP9/VP8 WebM, AV1, HEVC 8/10 bit, H.264 MKV/TS, Xvid i MJPEG AVI, ProRes, WMV, FLV, MPEG-2, 3GP, 60 kl./s, GIF, nagranie z telefonu z obrotem): otwarcie, dekodowanie klatka po klatce, konwersję,
  - szybkość i rozmiar wyniku,
  - testy programu na obu wersjach.

  Obecny FFmpeg zostaje, dopóki wszystko nie przejdzie.

Licencja wyniku: GPL-2.0-or-later (libx264, libx265). Artefakt przebiegu zawiera teksty licencji, linię configure i komplet źródeł.
