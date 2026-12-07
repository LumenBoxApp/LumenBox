; LumenBox installer (Inno Setup 6). Built by tools\Build-Installer.ps1, which first puts everything in {#Stage}.
#ifndef Stage
  #define Stage "..\out\stage"
#endif
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppName "LumenBox"
#define AppExe "LumenBox.exe"

[Setup]
AppId={{6C1F2A5E-8B7D-4E43-9B0A-4C5D2E7F1A93}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppName}
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
DefaultGroupName={#AppName}
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir=..\out
OutputBaseFilename=LumenBox-Setup-{#AppVersion}
SetupIconFile=..\assets\LumenBox.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern
WizardImageFile={#Stage}\wizard-large.bmp
WizardSmallImageFile={#Stage}\wizard-small.bmp
Compression=lzma2/ultra64
SolidCompression=yes
CloseApplications=force
RestartApplications=no
SetupLogging=yes
ShowLanguageDialog=yes
LanguageDetectionMethod=none

[Languages]
; English first: it is the default (no detection), and the dialog lets you pick another one.
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "pt"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
en.DataTitle=Data folder
en.DataSubtitle=Where the isolated users are stored
en.DataText=This holds the Windows base image (about 20 GB) and the users' disks (each one takes what it installs, games included). Pick a fast drive with plenty of free space.
en.TaskHyperV=Enable Hyper-V (required: the Windows virtualization LumenBox uses)
en.TaskStartup=Open LumenBox in the tray when I sign in (it tells you when actions finish)
en.TaskDesktop=Create a desktop shortcut
en.NoHome=LumenBox needs Hyper-V, which Windows Home does not have.%n%nIt needs Windows 11 Pro, Education or Enterprise.
en.HyperVFailed=Hyper-V could not be enabled. Enable it in "Turn Windows features on or off" and run the installer again.%n%nLog: %1
en.InstallFailed=LumenBox could not finish its setup.%n%nLog: %1
en.AskRemoveData=Also delete all isolated users and their data?%n%nTheir Windows, games and files are deleted for good (folder %1). The Windows ISO is kept.%n%nIf you choose "No", they stay on disk in case you install LumenBox again.
en.RunApp=Open LumenBox
es.DataTitle=Carpeta de datos
es.DataSubtitle=Dónde se guardan los usuarios aislados
es.DataText=Aquí van la imagen base de Windows (unos 20 GB) y los discos de los usuarios (cada uno ocupa lo que instale: juegos incluidos). Elige un disco rápido y con mucho espacio libre.
es.TaskHyperV=Activar Hyper-V (necesario: es la virtualización de Windows que usa LumenBox)
es.TaskStartup=Abrir LumenBox en la bandeja al iniciar sesión (avisa cuando terminan las acciones)
es.TaskDesktop=Crear un acceso directo en el escritorio
es.NoHome=LumenBox necesita Hyper-V, que no existe en Windows Home.%n%nHace falta Windows 11 Pro, Education o Enterprise.
es.HyperVFailed=No se pudo activar Hyper-V. Actívalo a mano en «Activar o desactivar las características de Windows» y vuelve a ejecutar el instalador.%n%nRegistro: %1
es.InstallFailed=No se pudo terminar de configurar LumenBox.%n%nRegistro: %1
es.AskRemoveData=¿Borrar también todos los usuarios aislados y sus datos?%n%nSe borran para siempre sus Windows, sus juegos y sus archivos (carpeta %1). La ISO de Windows se conserva.%n%nSi eliges «No», se quedan en el disco por si vuelves a instalar LumenBox.
es.RunApp=Abrir LumenBox
pt.DataTitle=Pasta de dados
pt.DataSubtitle=Onde os usuários isolados são guardados
pt.DataText=Aqui ficam a imagem base do Windows (cerca de 20 GB) e os discos dos usuários (cada um ocupa o que instalar, jogos incluídos). Escolha um disco rápido e com bastante espaço livre.
pt.TaskHyperV=Ativar o Hyper-V (necessário: é a virtualização do Windows que o LumenBox usa)
pt.TaskStartup=Abrir o LumenBox na bandeja ao entrar no Windows (avisa quando as ações terminam)
pt.TaskDesktop=Criar um atalho na área de trabalho
pt.NoHome=O LumenBox precisa do Hyper-V, que não existe no Windows Home.%n%nÉ necessário o Windows 11 Pro, Education ou Enterprise.
pt.HyperVFailed=Não foi possível ativar o Hyper-V. Ative-o em "Ativar ou desativar recursos do Windows" e execute o instalador novamente.%n%nLog: %1
pt.InstallFailed=Não foi possível concluir a configuração do LumenBox.%n%nLog: %1
pt.AskRemoveData=Apagar também todos os usuários isolados e os seus dados?%n%nO Windows, os jogos e os arquivos deles serão apagados para sempre (pasta %1). A ISO do Windows é mantida.%n%nSe escolher "Não", eles ficam no disco caso instale o LumenBox novamente.
pt.RunApp=Abrir o LumenBox
fr.DataTitle=Dossier de données
fr.DataSubtitle=Où sont stockés les utilisateurs isolés
fr.DataText=Il contient l'image de base de Windows (environ 20 Go) et les disques des utilisateurs (chacun occupe ce qu'il installe, jeux compris). Choisissez un disque rapide avec beaucoup d'espace libre.
fr.TaskHyperV=Activer Hyper-V (nécessaire : c'est la virtualisation de Windows qu'utilise LumenBox)
fr.TaskStartup=Ouvrir LumenBox dans la zone de notification à l'ouverture de session (il prévient quand les actions se terminent)
fr.TaskDesktop=Créer un raccourci sur le bureau
fr.NoHome=LumenBox a besoin d'Hyper-V, qui n'existe pas dans Windows Famille.%n%nIl faut Windows 11 Professionnel, Éducation ou Entreprise.
fr.HyperVFailed=Impossible d'activer Hyper-V. Activez-le dans « Activer ou désactiver des fonctionnalités Windows » puis relancez l'installation.%n%nJournal : %1
fr.InstallFailed=LumenBox n'a pas pu terminer sa configuration.%n%nJournal : %1
fr.AskRemoveData=Supprimer aussi tous les utilisateurs isolés et leurs données ?%n%nLeur Windows, leurs jeux et leurs fichiers seront supprimés définitivement (dossier %1). L'ISO de Windows est conservée.%n%nSi vous choisissez « Non », ils restent sur le disque au cas où vous réinstalleriez LumenBox.
fr.RunApp=Ouvrir LumenBox
de.DataTitle=Datenordner
de.DataSubtitle=Wo die isolierten Benutzer gespeichert werden
de.DataText=Hier liegen das Windows-Basisabbild (etwa 20 GB) und die Datenträger der Benutzer (jeder belegt so viel, wie er installiert, Spiele eingeschlossen). Wähle ein schnelles Laufwerk mit viel freiem Speicher.
de.TaskHyperV=Hyper-V aktivieren (erforderlich: die Windows-Virtualisierung, die LumenBox nutzt)
de.TaskStartup=LumenBox bei der Anmeldung im Infobereich öffnen (meldet, wenn Aktionen fertig sind)
de.TaskDesktop=Desktop-Verknüpfung erstellen
de.NoHome=LumenBox braucht Hyper-V, das es in Windows Home nicht gibt.%n%nErforderlich ist Windows 11 Pro, Education oder Enterprise.
de.HyperVFailed=Hyper-V konnte nicht aktiviert werden. Aktiviere es unter „Windows-Features aktivieren oder deaktivieren" und starte das Setup erneut.%n%nProtokoll: %1
de.InstallFailed=LumenBox konnte die Einrichtung nicht abschließen.%n%nProtokoll: %1
de.AskRemoveData=Auch alle isolierten Benutzer und ihre Daten löschen?%n%nIhr Windows, ihre Spiele und Dateien werden endgültig gelöscht (Ordner %1). Die Windows-ISO bleibt erhalten.%n%nWenn du „Nein" wählst, bleiben sie auf dem Datenträger, falls du LumenBox wieder installierst.
de.RunApp=LumenBox öffnen
ru.DataTitle=Папка данных
ru.DataSubtitle=Где хранятся изолированные пользователи
ru.DataText=Здесь хранятся базовый образ Windows (около 20 ГБ) и диски пользователей (каждый занимает столько, сколько на него установлено, включая игры). Выберите быстрый диск с большим запасом свободного места.
ru.TaskHyperV=Включить Hyper-V (обязательно: это виртуализация Windows, которую использует LumenBox)
ru.TaskStartup=Открывать LumenBox в области уведомлений при входе (сообщает, когда действия завершены)
ru.TaskDesktop=Создать ярлык на рабочем столе
ru.NoHome=LumenBox нужен Hyper-V, которого нет в Windows Home.%n%nТребуется Windows 11 Pro, Education или Enterprise.
ru.HyperVFailed=Не удалось включить Hyper-V. Включите его в «Включение или отключение компонентов Windows» и запустите установщик снова.%n%nЖурнал: %1
ru.InstallFailed=LumenBox не удалось завершить настройку.%n%nЖурнал: %1
ru.AskRemoveData=Удалить также всех изолированных пользователей и их данные?%n%nИх Windows, игры и файлы будут удалены навсегда (папка %1). ISO Windows сохраняется.%n%nЕсли выбрать «Нет», они останутся на диске на случай повторной установки LumenBox.
ru.RunApp=Открыть LumenBox
[Tasks]
Name: "hyperv"; Description: "{cm:TaskHyperV}"; Check: HyperVMissing
Name: "startup"; Description: "{cm:TaskStartup}"
Name: "desktop"; Description: "{cm:TaskDesktop}"; Flags: unchecked

[Files]
Source: "{#Stage}\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#Stage}\Setup-LumenBox.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion
Source: "{#Stage}\THIRD-PARTY.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktop

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExe}"" --tray"; Tasks: startup; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:RunApp}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallDelete]
Type: filesandordirs; Name: "{app}\LumenBox\config.json"
Type: filesandordirs; Name: "{app}\setup"
Type: dirifempty; Name: "{app}"

[Code]
var
  DataPage: TInputDirWizardPage;
  HyperVChecked, HyperVIsMissing, NeedReboot: Boolean;

function SetupLog(): String;
begin
  Result := ExpandConstant('{tmp}\LumenBox-setup.log');
end;

function PsArgs(const ScriptPath, Rest: String): String;
begin
  Result := '-NoProfile -ExecutionPolicy Bypass -File "' + ScriptPath + '" ' + Rest;
end;

function RunPs(const ScriptPath, Rest: String; var Code: Integer): Boolean;
begin
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), PsArgs(ScriptPath, Rest), '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function IsHomeEdition(): Boolean;
var
  Edition: String;
begin
  Result := False;
  if RegQueryStringValue(HKLM64, 'SOFTWARE\Microsoft\Windows NT\CurrentVersion', 'EditionID', Edition) then
    Result := Pos('Core', Edition) = 1;   // Core, CoreN, CoreSingleLanguage, CoreCountrySpecific = Home
end;

function HyperVMissing(): Boolean;
var
  Code: Integer;
begin
  if not HyperVChecked then
  begin
    HyperVChecked := True;
    HyperVIsMissing := False;
    // 0 = enabled, 1 = not.
    if Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
            '-NoProfile -Command "if ((Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All).State -eq ''Enabled'') { exit 0 } else { exit 1 }"',
            '', SW_HIDE, ewWaitUntilTerminated, Code) then
      HyperVIsMissing := Code = 1;
  end;
  Result := HyperVIsMissing;
end;

function GetDriveType(lpRootPathName: String): Cardinal;
  external 'GetDriveTypeW@kernel32.dll stdcall';

function DefaultDataDir(): String;
var
  D: Integer;
  Best: String;
  BestFree, Free, Total: Cardinal;
begin
  // The fixed disk with the most free space.
  Best := ExpandConstant('{sd}');
  BestFree := 0;
  for D := Ord('C') to Ord('Z') do
    if GetSpaceOnDisk(Chr(D) + ':\', True, Free, Total) then
      if (GetDriveType(Chr(D) + ':\') = 3) and (Free > BestFree) then
      begin
        BestFree := Free;
        Best := Chr(D) + ':';
      end;
  Result := Best + '\LumenBox';
end;

// A JSON string's escapes: \\ and \" and, from Windows PowerShell's ConvertTo-Json, \uXXXX (it writes ' & < > that way).
function JsonUnescape(S: String): String;
var
  I: Integer;
  C: Char;
begin
  Result := '';
  I := 1;
  while I <= Length(S) do
  begin
    C := S[I];
    if (C = '\') and (I < Length(S)) then
    begin
      C := S[I + 1];
      if (C = 'u') and (I + 5 <= Length(S)) then
      begin
        Result := Result + Chr(StrToIntDef('$' + Copy(S, I + 2, 4), 63));
        I := I + 6;
        continue;
      end;
      if C = 'n' then C := #10 else if C = 't' then C := #9;
      Result := Result + C;
      I := I + 2;
      continue;
    end;
    Result := Result + C;
    I := I + 1;
  end;
end;

// Data folder of an installation: "StorageRoot" of the module's config.json (JSON with \\ in the paths).
function ReadStorageRoot(): String;
var
  Json: AnsiString;
  S: String;
  P: Integer;
begin
  Result := '';
  if not LoadStringFromFile(ExpandConstant('{app}\LumenBox\config.json'), Json) then exit;
  S := UTF8Decode(Json);   // config.json is UTF-8: a path with accents would come out garbled as ANSI
  P := Pos('"StorageRoot"', S);
  if P = 0 then exit;
  Delete(S, 1, P + 12);
  P := Pos('"', S);
  if P = 0 then exit;
  Delete(S, 1, P);
  P := Pos('"', S);
  if P = 0 then exit;
  S := Copy(S, 1, P - 1);
  Result := JsonUnescape(S);
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  if IsHomeEdition() then
  begin
    SuppressibleMsgBox(CustomMessage('NoHome'), mbCriticalError, MB_OK, IDOK);
    Result := False;
  end;
end;

procedure InitializeWizard();
begin
  DataPage := CreateInputDirPage(wpSelectDir, CustomMessage('DataTitle'), CustomMessage('DataSubtitle'), CustomMessage('DataText'), False, 'LumenBox');
  DataPage.Add('');
  DataPage.Values[0] := GetPreviousData('DataDir', DefaultDataDir());
  // Unattended install: LumenBox-Setup.exe /SILENT /DATADIR="D:\LumenBox"
  if ExpandConstant('{param:DATADIR|}') <> '' then DataPage.Values[0] := ExpandConstant('{param:DATADIR|}');
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'DataDir', DataPage.Values[0]);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  ExtractTemporaryFile('Setup-LumenBox.ps1');
  // Stops the service and closes the app of an earlier installation, so its files can be replaced.
  RunPs(ExpandConstant('{tmp}\Setup-LumenBox.ps1'), '-Action Stop -InstallDir "' + ExpandConstant('{app}') + '" -Log "' + SetupLog() + '"', Code);
  if WizardIsTaskSelected('hyperv') then
  begin
    RunPs(ExpandConstant('{tmp}\Setup-LumenBox.ps1'), '-Action Features -Log "' + SetupLog() + '"', Code);
    if Code = 3010 then NeedReboot := True
    else if Code <> 0 then Result := FmtMessage(CustomMessage('HyperVFailed'), [SetupLog()]);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    RunPs(ExpandConstant('{app}\setup\Setup-LumenBox.ps1'),
          '-Action Install -InstallDir "' + ExpandConstant('{app}') + '" -StorageRoot "' + DataPage.Values[0] + '" -Log "' + SetupLog() + '"', Code);
    FileCopy(SetupLog(), ExpandConstant('{app}\setup\install.log'), False);
    // The language picked here is also the app's, unless the user already chose one in the app.
    if (ActiveLanguage() <> 'en') and not FileExists(ExpandConstant('{userappdata}\LumenBox\language.txt')) then
    begin
      ForceDirectories(ExpandConstant('{userappdata}\LumenBox'));
      SaveStringToFile(ExpandConstant('{userappdata}\LumenBox\language.txt'), ActiveLanguage(), False);
    end;
    if Code <> 0 then
      SuppressibleMsgBox(FmtMessage(CustomMessage('InstallFailed'), [ExpandConstant('{app}\setup\install.log')]), mbError, MB_OK, IDOK);
  end;
end;

function NeedRestart(): Boolean;
begin
  Result := NeedReboot;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
  Data, Extra: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    Data := ReadStorageRoot();
    Extra := '';
    if (Data <> '') and DirExists(Data) then
      if SuppressibleMsgBox(FmtMessage(CustomMessage('AskRemoveData'), [Data]), mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
        Extra := ' -RemoveData';
    RunPs(ExpandConstant('{app}\setup\Setup-LumenBox.ps1'),
          '-Action Uninstall -InstallDir "' + ExpandConstant('{app}') + '"' + Extra + ' -Log "' + ExpandConstant('{tmp}\LumenBox-uninstall.log') + '"', Code);
  end;
end;
