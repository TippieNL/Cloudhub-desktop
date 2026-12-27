; Made with Inno Setup 6. Built by build/package.ps1, which gives the version and the folders.
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#define AppName "CloudHub Desktop"
#define Exe "CloudHubDesktop.exe"

[Setup]
; Never change this: it is how an update finds the version that is installed.
AppId={{6B1C5F1E-6A0B-4C58-9B1D-3F0C6B8E27A4}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=TippieNL
AppPublisherURL=https://github.com/TippieNL/Cloudhub-desktop
AppSupportURL=https://github.com/TippieNL/Cloudhub-desktop/issues
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
; For the person who installs it, without administrator rights. "Install for all users" remains a choice.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows 10 version 1809, the oldest the Windows App SDK runs on.
MinVersion=10.0.17763
WizardStyle=modern
SetupIconFile=..\src\CloudHub.Desktop\Assets\CloudHub.ico
UninstallDisplayIcon={app}\{#Exe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes
OutputDir=..\artifacts\release
OutputBaseFilename=CloudHubDesktop-{#AppVersion}-x64-setup
; The app is asked to stop below, in a way that keeps its transfers.
CloseApplications=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "nl"; MessagesFile: "compiler:Languages\Dutch.isl"

[CustomMessages]
en.ForgetQuestion=Also remove your settings, saved servers and passwords from this PC?%n%nThe files on your server and in your download folder stay where they are.
nl.ForgetQuestion=Ook uw instellingen, bewaarde servers en wachtwoorden van deze pc verwijderen?%n%nDe bestanden op uw server en in uw downloadmap blijven staan.
en.StillRunning=CloudHub Desktop is still running. Exit it from its icon beside the clock, and try again.
nl.StillRunning=CloudHub Desktop is nog actief. Sluit het af via het pictogram naast de klok en probeer het opnieuw.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\artifacts\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#Exe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#Exe}"; Tasks: desktopicon

[Registry]
; Made by the app itself, when "Start with Windows" is on and when it shows its first notification.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#AppName}"; Flags: uninsdeletevalue dontcreatekey
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\TippieNL.CloudHubDesktop"; ValueType: none; Flags: uninsdeletekey dontcreatekey

[Run]
Filename: "{app}\{#Exe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
; An update that ran by itself starts the app again if it was running.
Filename: "{app}\{#Exe}"; Parameters: "--background"; Flags: nowait; Check: StartAgain

[Code]
var
  WasRunning: Boolean;

function StopApp(Folder: String): Boolean;
var
  Code: Integer;
begin
  Result := True;
  if FileExists(Folder + '\{#Exe}') then
    Result := Exec(Folder + '\{#Exe}', '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

function IsRunning: Boolean;
var
  Locator, Service, Found: Variant;
begin
  Result := False;
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Found := Service.ExecQuery('SELECT ProcessId FROM Win32_Process WHERE Name = "{#Exe}"');
    Result := Found.Count > 0;
  except
    { Without an answer the app is just not started again. }
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  WasRunning := IsRunning;
  if not StopApp(ExpandConstant('{app}')) then
    Result := CustomMessage('StillRunning');
end;

function StartAgain: Boolean;
begin
  Result := WizardSilent and WasRunning;
end;

function InitializeUninstall: Boolean;
begin
  Result := StopApp(ExpandConstant('{app}'));
  if not Result then
    SuppressibleMsgBox(CustomMessage('StillRunning'), mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Code: Integer;
begin
  if Step = usUninstall then
    if SuppressibleMsgBox(CustomMessage('ForgetQuestion'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      Exec(ExpandConstant('{app}\{#Exe}'), '--forget-everything', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;
