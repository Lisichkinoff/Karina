#define ProjectRoot AddBackslash(SourcePath) + ".."
#ifndef InstallerOutput
  #define InstallerOutput ProjectRoot + "\dist"
#endif

[Setup]
#ifdef TestBuild
AppId=Karina.Installer.Test
OutputBaseFilename=Karina-{#MyAppVersion}-Setup-Test
CreateUninstallRegKey=no
AppMutex=Local\Karina.Installer.Test.App
SetupMutex=Local\Karina.Installer.Test.Setup
#else
AppId={{DF58DC88-4346-493F-BCCE-9BCA671D2387}
OutputBaseFilename=Karina-{#MyAppVersion}-Setup-win64
AppMutex=Local\Karina.Desktop,Local\Karina.iPhone,Local\Karina.SendFiles,Local\Morror.Desktop,Local\Morror.iPhone,Local\Morror.SendFiles
SetupMutex=Local\Karina.Setup,Local\Morror.Setup
#endif
AppName=Karina
AppVersion={#MyAppVersion}
AppVerName=Karina {#MyAppVersion}
AppPublisher=Karina
VersionInfoVersion={#MyAppVersion}.0
VersionInfoDescription=Установка Karina
DefaultDirName={localappdata}\Programs\Karina
DefaultGroupName=Karina
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#InstallerOutput}
SetupIconFile={#ProjectRoot}\assets\karina.ico
UninstallDisplayIcon={app}\Karina.exe
WizardImageFile={#ProjectRoot}\assets\wizard-large.bmp
WizardSmallImageFile={#ProjectRoot}\assets\wizard-small.bmp
WizardStyle=modern
DisableWelcomePage=no
DisableDirPage=no
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
Compression=lzma2/normal
SolidCompression=yes
CloseApplications=no
RestartApplications=no
Uninstallable=not IsPortableUpdate
UninstallDisplayName=Karina
SetupLogging=yes

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Ярлыки:";

[Files]
#include FileManifest

[InstallDelete]
#ifndef TestBuild
Type: files; Name: "{autoprograms}\Morror\Morror.lnk"; Check: not IsPortableUpdate
Type: dirifempty; Name: "{autoprograms}\Morror"; Check: not IsPortableUpdate
Type: files; Name: "{autodesktop}\Morror.lnk"; Check: not IsPortableUpdate
Type: files; Name: "{usersendto}\Morror — на телефон.lnk"; Check: not IsPortableUpdate
#endif

[Icons]
#ifdef TestBuild
Name: "{app}\TestStartMenu\Karina"; Filename: "{app}\Karina.exe"; WorkingDir: "{app}"; IconFilename: "{app}\karina.ico"; Check: not IsPortableUpdate
Name: "{app}\TestDesktop\Karina"; Filename: "{app}\Karina.exe"; WorkingDir: "{app}"; IconFilename: "{app}\karina.ico"; Tasks: desktopicon; Check: not IsPortableUpdate
Name: "{app}\TestSendTo\Karina — на телефон"; Filename: "{app}\Karina.exe"; Parameters: "--send-files"; WorkingDir: "{app}"; IconFilename: "{app}\karina.ico"; Check: not IsPortableUpdate
#else
Name: "{autoprograms}\Karina\Karina"; Filename: "{app}\Karina.exe"; WorkingDir: "{app}"; IconFilename: "{app}\karina.ico"; Comment: "Экран и звук Android на компьютере"; Check: not IsPortableUpdate
Name: "{autodesktop}\Karina"; Filename: "{app}\Karina.exe"; WorkingDir: "{app}"; IconFilename: "{app}\karina.ico"; Comment: "Экран и звук Android на компьютере"; Tasks: desktopicon; Check: not IsPortableUpdate
Name: "{usersendto}\Karina — на телефон"; Filename: "{app}\Karina.exe"; Parameters: "--send-files"; WorkingDir: "{app}"; IconFilename: "{app}\karina.ico"; Check: not IsPortableUpdate
#endif

[Run]
Filename: "{app}\Karina.exe"; Description: "Запустить Karina"; Flags: nowait postinstall skipifsilent

[Messages]
AppRunningError=Программа Karina уже запущена.%n%nЗакройте окно отправки файлов, если оно открыто. В меню значка Karina рядом с часами выберите «Выйти из Karina», затем повторите установку или удаление.

[Code]
function IsPortableUpdate(): Boolean;
var
  Index: Integer;
begin
  Result := False;
  for Index := 1 to ParamCount do
    if (CompareText(ParamStr(Index), '/KARINAPORTABLEUPDATE') = 0) or (CompareText(ParamStr(Index), '/MORRORPORTABLEUPDATE') = 0) then
      Result := True;
end;

function NeedsFile(RelativePath, ExpectedHash: String): Boolean;
var
  Destination: String;
begin
  Destination := ExpandConstant('{app}\') + RelativePath;
  Result := True;
  if FileExists(Destination) then
    try
      Result := CompareText(GetSHA256OfFile(Destination), ExpectedHash) <> 0;
    except
      Result := True;
    end;
end;

function InitializeSetup(): Boolean;
begin
  Result := IsDotNetInstalled(net48, 0);
  if not Result then
    SuppressibleMsgBox('Для Karina требуется .NET Framework 4.8 или новее. Установите его и повторите запуск установщика.', mbCriticalError, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Root: String;
  OldVersion: String;
begin
  if CurStep <> ssPostInstall then Exit;
  Root := ExpandConstant('{app}\');
  { Only retire known binaries in an upgraded application directory. }
  if FileExists(Root + 'Karina.exe') and FileExists(Root + 'runtime\MorrorMonitor.version')
     and FileExists(Root + 'runtime\MorrorMonitor.apk')
     and GetVersionNumbersString(Root + 'Morror.exe', OldVersion) then
  begin
    DeleteFile(Root + 'Morror.exe');
    DeleteFile(Root + 'morror.ico');
    DeleteFile(Root + 'runtime\iphone\Morror.iPhone.exe');
    DeleteFile(Root + 'runtime\MorrorMonitor.apk');
    DeleteFile(Root + 'runtime\MorrorMonitor.version');
  end;
end;
