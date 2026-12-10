#ifndef AppVersion
  #error AppVersion must be supplied by build.ps1.
#endif
#ifndef AppFileVersion
  #error AppFileVersion must be supplied by build.ps1.
#endif
#ifndef PublishDir
  #error PublishDir must be supplied by build.ps1.
#endif
#ifndef OutputDir
  #error OutputDir must be supplied by build.ps1.
#endif

[Setup]
AppId=Axes
AppName=Axes
AppVersion={#AppVersion}
VersionInfoVersion={#AppFileVersion}
VersionInfoTextVersion={#AppVersion}
VersionInfoProductVersion={#AppFileVersion}
VersionInfoProductTextVersion={#AppVersion}
AppPublisher=Axes contributors
AppPublisherURL=https://github.com/weaveworld/Axes
DefaultDirName={localappdata}\Programs\Axes
UsePreviousAppDir=yes
UsePreviousTasks=yes
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
LicenseFile={#PublishDir}\LICENSE
SetupIconFile=..\src\Axes.Desktop\Assets\axes.ico
UninstallDisplayIcon={app}\Axes.exe
OutputDir={#OutputDir}
OutputBaseFilename=Axes-Setup-{#AppVersion}-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
RestartApplications=no

[Tasks]
Name: startup; Description: "Start Axes when I sign in"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\Axes"; Filename: "{app}\Axes.exe"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "Axes"; Flags: deletevalue; Check: not WizardIsTaskSelected('startup')
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Axes"; ValueData: """{app}\Axes.exe"" --background"; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\Axes.exe"; Description: "Launch Axes"; Flags: nowait postinstall skipifsilent

[Messages]
ConfirmUninstall=Uninstall Axes?%n%nDownloaded files, settings, saved credentials and recovery data will be kept.%nOnline-only items will disappear locally and return when you reinstall and reconnect.

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExitCode: Integer;
begin
  Result := '';
  if FileExists(ExpandConstant('{app}\Axes.exe')) then begin
    ExitCode := -1;
    if not Exec(ExpandConstant('{app}\Axes.exe'), '--shutdown', '', SW_HIDE, ewWaitUntilTerminated, ExitCode)
      or (ExitCode <> 0) then
      Result := 'Axes could not exit safely. Exit it from its tray menu, then retry.';
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ExitCode: Integer;
begin
  if CurUninstallStep = usUninstall then begin
    ExitCode := -1;
    if not Exec(ExpandConstant('{app}\Axes.exe'), '--uninstall', '', SW_HIDE, ewWaitUntilTerminated, ExitCode)
      or (ExitCode <> 0) then begin
      Log('Axes could not stop synchronization or remove its Explorer registrations. Uninstall aborted.');
      SuppressibleMsgBox('Axes could not prepare for removal. Exit it from its tray menu and retry.',
        mbError, MB_OK, IDOK);
      Abort;
    end;
  end;
end;
