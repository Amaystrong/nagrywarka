@echo off
rem Buduje Nagrywarke do folderu "publish". Wymaga .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0
cd /d "%~dp0"
if not exist "ffmpeg\avcodec-*.dll" (
    echo Brak ffmpeg - pobieram...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0pobierz-ffmpeg.ps1" || goto ERR
)
dotnet publish Nagrywarka.csproj -c Release -r win-x64 --self-contained false -o publish || goto ERR
echo.
echo GOTOWE: publish\Nagrywarka.exe
start "" "%~dp0publish"
pause
exit /b 0
:ERR
echo.
echo BLAD budowania - sprawdz komunikaty powyzej.
pause
exit /b 1
