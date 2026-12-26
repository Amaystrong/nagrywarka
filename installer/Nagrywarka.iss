; Instalator Nagrywarki (Inno Setup 6).
; Budowanie: zbuduj-instalator.ps1 (lokalnie) albo GitHub Actions (.github/workflows/release.yml).
;   ISCC.exe /DAppVersion=1.1.0 /DSourceDir=..\publish-installer installer\Nagrywarka.iss

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish-installer"
#endif

[Setup]
AppId={{6F1C2B7E-5A41-4C2B-9D3E-4E61A7B0C915}
AppName=Nagrywarka
AppVersion={#AppVersion}
AppVerName=Nagrywarka {#AppVersion}
AppPublisher=Marcin
AppPublisherURL=https://github.com/Amaystrong/nagrywarka
AppUpdatesURL=https://github.com/Amaystrong/nagrywarka/releases
; Instalacja tylko dla bieżącego użytkownika – bez pytania o uprawnienia administratora.
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\Nagrywarka
DisableProgramGroupPage=yes
DisableDirPage=auto
UsePreviousTasks=yes
UninstallDisplayName=Nagrywarka
UninstallDisplayIcon={app}\Nagrywarka.exe
SetupIconFile=..\Assets\nagrywarka.ico
WizardSmallImageFile=..\Assets\icon256.png
OutputDir=..\dist
OutputBaseFilename=NagrywarkaSetup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
CloseApplications=force
RestartApplications=no
VersionInfoVersion={#AppVersion}
LicenseFile=FFmpeg-LICENSE.txt

[Languages]
Name: "pl"; MessagesFile: "compiler:Languages\Polish.isl"

[Tasks]
Name: "autostart"; Description: "Uruchamiaj z Windows w tle (skrót Ctrl+Shift+R działa zawsze)"; GroupDescription: "Dodatkowo:"
Name: "desktopicon"; Description: "Skrót na pulpicie"; GroupDescription: "Dodatkowo:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "FFmpeg-LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\ffmpeg\ZRODLA-I-LICENCJE.txt"; DestDir: "{app}\ffmpeg"; Flags: ignoreversion
Source: "..\ffmpeg\LICENCJE\*"; DestDir: "{app}\ffmpeg\LICENCJE"; Flags: ignoreversion
Source: "gifsicle-LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "DeepFilterNet-LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Nagrywarka"; Filename: "{app}\Nagrywarka.exe"
Name: "{autodesktop}\Nagrywarka"; Filename: "{app}\Nagrywarka.exe"; Tasks: desktopicon

[Registry]
; Wybór z instalatora przejmuje program przy pierwszym uruchomieniu (App.ApplyInstallerChoices).
; Przy cichej aktualizacji (/SILENT) nie ruszamy – liczy się to, co użytkownik ustawił w programie.
Root: HKCU; Subkey: "Software\Nagrywarka"; ValueType: dword; ValueName: "AutostartFromInstaller"; ValueData: 1; Tasks: autostart; Check: not WizardSilent; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Nagrywarka"; ValueType: dword; ValueName: "AutostartFromInstaller"; ValueData: 0; Tasks: not autostart; Check: not WizardSilent; Flags: uninsdeletekey

[Run]
; Bez "skipifsilent" – po automatycznej aktualizacji program sam się uruchamia ponownie.
Filename: "{app}\Nagrywarka.exe"; Description: "Uruchom Nagrywarkę"; Flags: nowait postinstall

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/IM Nagrywarka.exe /F /T"; Flags: runhidden; RunOnceId: "ZamknijNagrywarke"
; 2.1.0: odinstalowanie w trakcie nagrania (program zamknięty siłą) – przywróć powiadomienia Windows, zanim zniknie program
; 2.2.0: ten sam przełącznik przywraca też głośność aplikacji ściszonej przez „bez odsłuchu”
Filename: "{app}\Nagrywarka.exe"; Parameters: "--przywroc-powiadomienia"; Flags: runhidden waituntilterminated; RunOnceId: "PrzywrocPowiadomienia"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  // Program działa w tle (ikona przy zegarze) – zamykamy go przed podmianą plików.
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM Nagrywarka.exe /F /T', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(500);
  // 2.1.0: aktualizacja w trakcie nagrania – stara kopia (2.1.0+) przywraca powiadomienia Windows, zanim zostanie podmieniona.
  // Znacznik zapisuje tylko 2.1.0 i nowsze, więc starsza wersja nie dostanie nieznanego przełącznika.
  // 2.2.0: to samo dla głośności aplikacji po „bez odsłuchu” (znacznik glosnosc-przywroc.json, tylko 2.2.0+)
  if (FileExists(ExpandConstant('{userappdata}\Nagrywarka\powiadomienia-przywroc.json')) or FileExists(ExpandConstant('{userappdata}\Nagrywarka\glosnosc-przywroc.json')))
     and FileExists(ExpandConstant('{app}\Nagrywarka.exe')) then
    Exec(ExpandConstant('{app}\Nagrywarka.exe'), '--przywroc-powiadomienia', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Nagrywarka');
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\RunOnce', 'NagrywarkaGlosnosc');
end;
