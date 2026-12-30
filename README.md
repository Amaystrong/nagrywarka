# Nagrywarka

<img src="Assets/icon256.png" width="96" align="right" alt="ikona">

Nagrywanie fragmentu ekranu jak w Narzędziu Wycinanie + przycinanie + automatyczna konwersja
pod limit Discorda / Messengera (albo własny limit) + plik od razu w schowku (Ctrl+V w czacie).

**Co potrafi (2.2.1):** nagrywanie obszaru, całego monitora albo jednego okna · dźwięk komputera, jednej aplikacji
i mikrofonu (osobne ścieżki, odszumianie) · nagrywanie bez odsłuchu wybranej aplikacji i wskaźnik dźwięku na pasku ·
nagrywanie samego dźwięku i powtórka ostatnich sekund · edytor: przycinanie, wycinanie ze środka, rysunki i tekst,
rozmycie, przybliżenie · konwersja pod limit, GIF/WebP · ukrywanie powiadomień Windows na czas nagrania (domyślnie wyłączone).

| Edytor | Okno główne |
|---|---|
| ![Edytor](screens/edytor.png) | ![Okno główne](screens/okno-glowne.png) |

## Instalacja (dla znajomych)

1. Pobierz **`NagrywarkaSetup-X.Y.Z.exe`** z zakładki [Releases](https://github.com/Amaystrong/nagrywarka/releases)
   (albo z linku, który dostałeś).
2. Uruchom i przeklikaj **Dalej → Zainstaluj → Zakończ**. Nie trzeba uprawnień administratora ani niczego doinstalowywać –
   .NET i FFmpeg są w środku.
   - Windows może pokazać „System Windows ochronił ten komputer” (program nie ma płatnego podpisu cyfrowego):
     kliknij **Więcej informacji → Uruchom mimo to**.
3. Program startuje w tle (ikona obok zegara). **Ctrl+Shift+R** = nowe nagranie (skrót zmienisz w oknie głównym).
4. Aktualizacje przychodzą same: program co jakiś czas sprawdza GitHuba i pyta „Jest nowa wersja – zaktualizować?”.
   Ręcznie: przycisk **Sprawdź aktualizacje** w oknie albo w menu ikony.
5. Odinstalowanie: Ustawienia Windows → Aplikacje → Nagrywarka.

## Jak używać

1. **Nowe nagranie** albo **Ctrl+Shift+R** – skrót działa zawsze, także przy zamkniętym oknie: program siedzi
   w tle jako ikona obok zegara i domyślnie uruchamia się razem z Windows (do wyłączenia w ustawieniach).
   X tylko chowa okno; całkiem zamykasz program z menu ikony (prawy klik → **Zakończ**).
2. Przeciągnij prostokąt (kliknięcie bez przeciągania = cały monitor, Esc = anuluj). Zaznaczenie można poprawiać
   jak w Narzędziu Wycinanie: 8 uchwytów na rogach i bokach, przeciąganie w środku przesuwa, kliknięcie obok = nowe zaznaczenie.
3. **● Nagraj** na pasku u góry ekranu (albo Enter / dwuklik w środku) → odliczanie 2-1 – duża cyfra na środku obszaru, niewidoczna na nagraniu; fokus wraca do gry / programu, więc Esc
   zamknie np. menu gry (odliczanie anuluje tylko ✕ na pasku) → nagrywa.
   Pasek z czasem / Stop / koszem pojawia się w tym samym miejscu – u góry, na środku monitora.
   Na pasku „Nagraj” są też przełączniki dźwięku systemowego i mikrofonu (klawisze S / M) oraz efektów do poradników:
   podświetlenie kursora, efekt kliknięć i pokazywanie klawiszy (widoczne na nagraniu; kolor, rozmiar i widoczność w oknie głównym).
   **Ukrywanie powiadomień Windows** (2.1.0, okno główne, domyślnie wyłączone): na czas nagrania obrazu albo dźwięku
   (nie powtórki w tle) wyłącza wyskakujące powiadomienia, a potem przywraca dokładnie Twoje ustawienie – także po awarii,
   braku prądu, wylogowaniu, aktualizacji albo odinstalowaniu w trakcie. Zmienisz je sam w trakcie – zostaje Twój wybór.
   Powiadomienia z tego czasu mogą przepaść. Trybu „Nie przeszkadzać” program nie zmienia. Nagrywanie okna (W) i tak ich nie łapie.
   Przełączniki na pasku działają tylko dla tego jednego nagrania – domyślne wartości ustawiasz w oknie głównym.
   Podświetlenie kursora widać tylko w ruchu (w bezruchu po ~0,6 s znika) i nie pokazuje się, gdy gra ukrywa kursor.
   Klawisze: domyślnie tylko skróty z Ctrl / Alt / Win i klawisze specjalne – zwykłe litery (np. hasła) nie są pokazywane,
   chyba że włączysz „Pokazuj wszystkie klawisze”. Nic nie jest zapisywane na dysku.
   Czerwona ramka i pasek z czasem nie trafiają do nagrania.
   **Jedno okno** (1.9.0): przycisk **Okno** u góry zaznaczania (albo klawisz W) – najechanie podświetla okno, kliknięcie
   je wybiera; **Lista okien ▾** wybiera z listy (także zminimalizowane). Nagrywane jest samo okno – także gdy je przesuwasz;
   okna, które je zasłaniają, nie trafiają do nagrania. Zmiana rozmiaru: obraz zmniejszony w stałym kadrze; zminimalizowane:
   ostatnia klatka; zamknięte: nagranie kończy się i zostaje zapisane. Efekty kursora / kliknięć / klawiszy są dodawane po
   zatrzymaniu („Dodaję efekty…”). Nie da się nagrać okien chronionych (np. filmy z DRM) i części gier w trybie pełnoekranowym
   wyłącznym – wtedy program mówi, co zrobić (tryb okna bez ramki albo zaznaczenie obszaru). Tryb jest zapamiętywany.
   2.1.1: dźwięk domyślnie tylko z aplikacji nagrywanego okna (S na pasku: aplikacja → cały komputer → wył.). Kursor jest
   dorysowywany po zatrzymaniu tylko tam, gdzie był nad widoczną częścią okna („Dodaję kursor…”), a klawisze – tylko wpisywane
   w tym oknie. Przeglądarki (np. Firefox, Chrome) i część programów mogą przestać się rysować, gdy ich okno jest całkiem zasłonięte –
   obraz wtedy stoi; pasek nagrywania o tym mówi („zostaw na wierzchu choć skrawek okna”).
   2.2.0: na pasku nagrywania (także samego dźwięku) przy każdym źródle mały wskaźnik poziomu: gra / szara „cisza” (zwykła cisza,
   bez alarmu) / czerwone „nie nagrywa” (aplikacja zamknięta, urządzenie odłączone, błąd) / przekreślony głośnik (dźwięk wyłączony).
   Przycisk ze słuchawkami – „Nagrywaj bez odsłuchu”: gdy dźwięk to jedna aplikacja (nagrywanie okna albo aplikacja wybrana
   w „Skąd”), jej głośność w Windows spada do 0,01 % (−80 dB, praktycznie niesłyszalne), a nagranie jest wzmacniane z powrotem –
   bez straty jakości. Po wyłączeniu / Stop głośność wraca dokładnie do poprzedniej; po awarii albo braku prądu przywraca ją
   start programu (albo chwilę po tym, jak aplikacja znowu zagra). Gdy sam zmienisz głośność lub wyciszenie tej aplikacji,
   zostaje Twój wybór i odsłuch wraca. Przy „Cały komputer” niedostępne (ściszyłoby też grę). Powtórka w tym czasie
   tej aplikacji nie słyszy. Przełączenie daje w nagraniu krótką przerwę (ok. 0,3 s przy włączeniu, 0,05 s przy wyłączeniu).
   2.2.1: aplikacja zamknięta w trakcie „bez odsłuchu” nie zostaje cicha przy następnym uruchomieniu (głośność wraca, gdy znowu
   zagra); w edytorze przesuwanie uchwytu przycinania przy rysunku na całą długość nie pokazuje już błędu „cannot be greater than”
   (to samo zabezpieczenie we wszystkich miejscach liczących zakres: ścieżki rysunków i zbliżeń, kadrowanie, zaznaczanie obszaru).
   2.2.2: po wybraniu okna zmaksymalizowanego (albo blisko góry ekranu) pasek „Obszar | Okno | Lista okien” nie zakrywa już
   przycisku „Nagraj” – „Nagraj” stoi pod nim (w 2.2.1 wystarczy Enter). Pasek nagrywania i pasek nagrywania samego dźwięku
   nie nachodzą na siebie, gdy działają naraz.
4. **Stop** (albo znowu Ctrl+Shift+R). 🗑 odrzuca nagranie.
5. W edytorze przesuń żółte uchwyty (początek / koniec), Spacja = odtwórz, I / O = początek / koniec w miejscu odtwarzania.
   Nad osią widać **długość po przycięciu** (i po przyspieszeniu) oraz ile kb/s wypadnie na obraz przy wybranym limicie.
   **Wycinanie ze środka** (2.1.0): **✂** (albo X) w miejscu odtwarzania zaznacza początek, drugi raz – koniec (Esc anuluje).
   Wycięty fragment to czerwony pasek na osi; ↺ (albo prawy klik → „Przywróć ten fragment”) go przywraca, Ctrl+Z cofa.
   Wycięć może być wiele, podgląd je przeskakuje, a długość, szacunek i części liczą tylko to, co zostaje. Rysunki, rozmycia,
   przybliżenie, przyspieszenie, osobne ścieżki dźwięku i GIF / WebP zostają w swoim czasie; cięcie co do klatki,
   sklejenia dźwięku z krótkim (6 ms) wyciszeniem bez trzasków.
6. **Strzałki, ramki i tekst** (pasek „Rysuj” nad podglądem; skróty V / A / R / T): wybierz narzędzie, kolor i grubość,
   przeciągnij na podglądzie (tekst: kliknij i pisz – Enter gotowe, Shift+Enter nowa linia, Esc anuluj; czcionki
   Montserrat ExtraBold – licencja OFL w `Assets/Fonts` – albo Segoe UI Semibold, 3 wielkości, opcjonalne ciemne tło).
   Najechanie na linię / krawędź rysunku pozwala go przesunąć przy każdym narzędziu.
   Każdy rysunek jest widoczny 3 s od miejsca odtwarzania – jego czas zmienisz, przeciągając końce kolorowego paska pod osią.
   Kliknięcie rysunku (narzędzie strzałki-kursora) zaznacza go: przesuwanie, uchwyty do zmiany rozmiaru, Delete usuwa, Ctrl+Z cofa.
   Przy konwersji rysunki są wtapiane w film (uwzględnia przycięcie, prędkość i zmianę rozdzielczości).
   **Rozmyj** (B, 1.9.0): przeciągnij prostokąt na dane, hasło, twarz… – pikseloza dużymi blokami + rozmycie (każda konwersja
   z innym losowym szumem), tekstu nie da się odczytać ani odtworzyć. Przesuwanie, rozmiar i czas jak przy ramce; podgląd
   wygląda jak wynik.
   2.1.1: w niskich prostokątach (poniżej 32 px) nie ma już zielonych kresek (błąd rozmycia w FFmpeg), a cienkie paski mają bloki
   liczone od dłuższego boku – tekstu pod nimi nie da się odczytać.
   2.1.2: podgląd rozmycia w edytorze zakrywa prostokąt do samej krawędzi także przy brzegu filmu (wcześniej brzeg był
   półprzezroczysty i prześwitywał tekst; plik po konwersji był zakryty poprawnie).
   2.1.3: przewijanie podglądu przy pauzie (strzałki, kliknięcie w oś, przeciąganie) jest ciche – bez krótkiego „strzału” z głośników;
   dźwięk włącza się dopiero przy odtwarzaniu.
   **Przybliżenie** (1.9.0, przełącznik obok czasu, domyślnie wyłączony): kamera płynnie najeżdża tam, gdzie klikałeś w trakcie
   nagrywania (kliknięcia blisko siebie = jeden najazd z płynnym przejazdem), a potem odjeżdża. Bloki pod osią czasu:
   przeciąganie środka / końców, Delete usuwa, **+** (albo Z) dodaje przybliżenie w miejscu odtwarzania – też dla starych
   nagrań i plików z dysku. Zaznaczony blok: na podglądzie ramka – przeciągnij ją, kółko myszy zmienia siłę (1,25–4×).
   Rysunki i rozmycia jadą razem z obrazem.
   Podgląd (2.0.0): znacznik, czas, rysunki, rozmycia i przybliżenie przesuwają się z każdą klatką ekranu, a nie skokami co 40 ms.
7. **Enter / „Konwertuj i kopiuj”** → po chwili plik jest w schowku (w prawym dolnym rogu pojawi się komunikat „Gotowe”)
   → Ctrl+V w Discordzie lub Messengerze.
   „Zapisz jako…” zapisuje go na dysku; w oknie głównym można włączyć automatyczne zapisywanie kopii.
8. **Nagraj dźwięk** (okno główne albo menu ikony) – sam dźwięk, bez zaznaczania obszaru i odliczania. Źródła jak przy
   nagrywaniu: dźwięk komputera (cały albo wybranej aplikacji) i mikrofon, gdy włączony. Mały pasek u góry ekranu ma czas,
   **Stop** i 🗑. Wynik: MP3 192 kb/s stereo w schowku (Ctrl+V w Discordzie / Messengerze) i w „Ostatnich nagraniach”.
9. **Powtórka dźwięku** (domyślnie wyłączona): w pamięci ostatnie 30 s / 1 / 2 / 5 min dźwięku komputera (bez mikrofonu,
   wg wyboru „cały komputer / aplikacja”). **Ctrl+Win+A** (zmienisz w oknie; zajęty → Ctrl+Win+Z), menu ikony albo „Zapisz teraz”
   zapisuje je do MP3 w schowku. Świeżo włączona zapisuje tyle, ile już jest. Działa niezależnie od powtórki obrazu, a gdy
   działają obie, korzystają z jednego przechwytywania dźwięku. Nic nie trafia na dysk przed zapisem; wyłączenie albo
   zamknięcie programu czyści pamięć.
   Długie nagrania dźwięku pod limit celu (Discord / Messenger / własny): najpierw niższy bitrate (do 96 kb/s), dopiero
   dłuższe – na części (np. Discord: do ~14 min 192 kb/s, do ~28 min 96–160 kb/s, dłużej części).

## Limity rozmiaru (sprawdzone plikami testowymi, 12.2026)

| Cel | Co przeszło / nie przeszło | Zakres po konwersji | Cel |
|---|---|---|---|
| Discord (darmowe konto) | 20 900 000 B ✔, 20 971 520 B (20 MiB) ✖ | 20,60 – 20,88 MB | 20,78 MB |
| Messenger | 25 000 000 B ✔, 25 000 001 B ✖ | 24,70 – 24,98 MB | 24,88 MB |
| Własny limit (np. Nitro Basic 50) | – | 97 – 99% wpisanej wartości (1 MB = 1 000 000 B) | 98,25% |

Discord mówi w dokumentacji o „20 MiB”, ale w praktyce plik o dokładnie 20 MiB został odrzucony – dlatego trzymamy się
poniżej sprawdzonych 20,90 MB. Gdyby limity się zmieniły: `AppSettings.Window()`.

## Konwersja (port `Discord_video_converter_v54.bat`)

Domyślnie bez pytań: **AV1, z dźwiękiem (Opus 48 kb/s), oryginalna rozdzielczość, 30 FPS, prędkość 1x**.
Kodek, dźwięk, FPS (z opcją Auto), rozdzielczość i prędkość zmieniasz w edytorze, pod kartami celu; cel i własny limit także w oknie głównym.

Enkoder – pierwszy, który działa (sprawdzane próbnym kodowaniem; gdy któryś padnie w trakcie, program przechodzi na następny):
1. **NVIDIA NVENC** (`av1_nvenc` / `hevc_nvenc` / `h264_nvenc`) – preset p5, `-rc vbr -cq` + `-multipass 2`, jak w .bat,
2. **AMD AMF** (`av1_amf` / `hevc_amf` / `h264_amf`) – `vbr_peak`,
3. **Intel Quick Sync** (`av1_qsv` / `hevc_qsv` / `h264_qsv`),
4. **procesor**: AV1 przez **SVT-AV1** (preset 8, CRF z limitem bitrate – wielokrotnie szybszy od dawnego libaom), `libx265`, `libx264`.

Pętla jak w .bat: bitrate startowy z czasu filmu, potem do 12 prób – za duży → mniejszy bitrate (na minimum CQ +2),
za mały → większy bitrate. Przycięcie w tym samym przebiegu FFmpeg.

Różnice względem .bat:
- gdy plik wychodzi mniejszy niż zakres, a enkoder wykorzystał mniej niż 80% dozwolonego bitrate (typowe statyczne
  nagranie ekranu), nie podnosimy w kółko bitrate jak .bat – jedna próba w CQ 16 i koniec (zwykle 2 próby zamiast 12),
- gdy po 12 próbach plik jest mniejszy niż zakres, ale mieści się w limicie, liczy się jako sukces zamiast błędu.

## Jak zbudować

Program (do `publish\`): **`zbuduj.bat`** (wymaga .NET 8 SDK; FFmpeg pobierze się sam przez `pobierz-ffmpeg.ps1`).

Instalator (do `dist\NagrywarkaSetup-X.Y.Z.exe`): `powershell -ExecutionPolicy Bypass -File zbuduj-instalator.ps1`
(wymaga też Inno Setup 6: `winget install JRSoftware.InnoSetup`). Skrypt instalatora: `installer\Nagrywarka.iss`.

### Wydanie nowej wersji (automatycznie przez GitHub Actions)

1. Podbij `<Version>` w `Nagrywarka.csproj` (np. `1.2.0`), commit i push.
2. `git tag v1.2.0` i `git push origin v1.2.0`.
3. Workflow `.github/workflows/release.yml` zbuduje instalator i doda go do nowego wydania na GitHubie.
   Programy znajomych same zaproponują aktualizację (repozytorium musi być **publiczne** – inaczej GitHub nie wpuści
   sprawdzania wersji ani pobierania bez logowania).

## Jak to działa w środku

- **Obraz**: FFmpeg `ddagrab` (Desktop Duplication, przechwytywanie na GPU) → `h264_nvenc`, plik pośredni wysokiej jakości.
  Gdy się nie da, kolejno: pobranie klatek do RAM + NVENC, AMD AMF, Intel Quick Sync, `libx264`, a na końcu `gdigrab`.
- **Dźwięk**: WASAPI (NAudio) – loopback systemu i mikrofon do osobnych WAV, potem zmiksowane i zsynchronizowane z obrazem.
- **Schowek**: plik jako CF_HDROP (jak Ctrl+C w Eksploratorze). Pliki tymczasowe w `%TEMP%\Nagrywarka`
  są sprzątane same (gotowe pliki po 6 h, sesje po zamknięciu edytora).
- **Aktualizacje**: `Updater.cs` – GitHub API `releases/latest`, pobranie `NagrywarkaSetup-*.exe`, uruchomienie z `/SILENT`.
- Ustawienia: `%APPDATA%\Nagrywarka\settings.json`.

## Wymagania

Windows 10 (1809+) lub 11, 64-bit. AV1 sprzętowo: NVIDIA RTX 40xx+, AMD RX 7000+ albo Intel Arc / Core Ultra;
na starszym sprzęcie AV1 koduje procesor (SVT-AV1) – wtedy szybciej będzie z H.264.

FFmpeg (2.0.1): własny lżejszy build (GPL-2.0-or-later, 50 MB zamiast 188 MB) – przepis w `ffmpeg-lekki\`, budowany w GitHub Actions
(`.github/workflows/ffmpeg-lekki.yml`), sprawdzany `ffmpeg-lekki\porownaj.ps1`; szczegóły w `installer\FFmpeg-LICENSE.txt`.
