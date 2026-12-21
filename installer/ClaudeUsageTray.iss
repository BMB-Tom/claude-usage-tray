; Inno Setup script for Claude Usage Tray.
; Build with tools\build-installer.ps1, which publishes the app and passes these defines.
;
; Per-user install (no admin prompt) into %LOCALAPPDATA%\Programs\Claude Usage Tray.
; The app bundles .NET and the Windows App SDK, so nothing else needs installing
; (WebView2 ships with Windows 11 and current Windows 10).

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef AppArch
  #define AppArch "x64"
#endif
#ifndef SourceDir
  #define SourceDir "..\artifacts\installer\app-" + AppArch
#endif

#define AppName "Claude Usage Tray"
#define AppExe "ClaudeUsageTray.exe"

[Setup]
AppId={{9AC76D69-36BE-448D-B9C3-127AA0DFB4A7}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=BMB-Tom
AppComments=Claude plan usage in your system tray. Unofficial, not affiliated with Anthropic.
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup

PrivilegesRequired=lowest
DefaultDirName={autopf}\{#AppName}
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
UsePreviousTasks=yes
CloseApplications=no

#if AppArch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
MinVersion=10.0.19041

WizardStyle=modern dynamic windows11 hidebevels
SetupIconFile=..\src\ClaudeUsageTray\Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}

OutputDir=..\artifacts\installer
OutputBaseFilename=ClaudeUsageTray-Setup-{#AppVersion}-{#AppArch}
Compression=lzma2/ultra64
SolidCompression=yes
LZMANumBlockThreads=4

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
; Offered on first install only; afterwards the app's own "Start with Windows" switch owns this,
; so an update never turns it back on.
Name: "startup"; Description: "Start {#AppName} when I sign in to Windows"; Check: IsFreshInstall
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; Comment: "Claude plan usage and limits"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Same value the app's own "Start with Windows" switch writes, so the two stay in sync.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "ClaudeUsageTray"; \
  ValueData: """{app}\{#AppExe}"" --autostart"; Tasks: startup; Check: IsFreshInstall; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "Open {#AppName} now"; Flags: nowait postinstall skipifsilent
; In-app updates run setup silently with /RELAUNCH=1: start the new version straight away, in the tray.
Filename: "{app}\{#AppExe}"; Parameters: "--autostart"; Flags: nowait; Check: ShouldRelaunch

[UninstallRun]
; Remove the app's Windows notification registration (display name, icon, click handler).
Filename: "{app}\{#AppExe}"; Parameters: "--unregister-notifications"; Flags: runhidden waituntilterminated; RunOnceId: "UnregisterNotifications"

[Code]
const
  AppMutexName = 'Local\ClaudeUsageTray.SingleInstance';
  QuitEventName = 'Local\ClaudeUsageTray.Quit';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  RunValue = 'ClaudeUsageTray';
  WebView2Client = '{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  EVENT_MODIFY_STATE = $0002;

var
  RemoveUserData: Boolean;
  FreshInstall: Boolean;

const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{9AC76D69-36BE-448D-B9C3-127AA0DFB4A7}_is1';

function IsFreshInstall: Boolean;
begin
  Result := FreshInstall;
end;

function ShouldRelaunch: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

function OpenEvent(dwDesiredAccess: DWORD; bInheritHandle: BOOL; lpName: string): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(hEvent: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

function AppIsRunning: Boolean;
begin
  Result := CheckForMutexes(AppMutexName);
end;

function WaitForAppExit(Tenths: Integer): Boolean;
var
  I: Integer;
begin
  for I := 1 to Tenths do
  begin
    if not AppIsRunning then
    begin
      Result := True;
      Exit;
    end;
    Sleep(100);
  end;
  Result := not AppIsRunning;
end;

{ Ask a running copy to quit (it removes its tray icon cleanly); force it only as a fallback. }
procedure CloseRunningApp;
var
  H: THandle;
  Code: Integer;
begin
  if not AppIsRunning then Exit;
  H := OpenEvent(EVENT_MODIFY_STATE, False, QuitEventName);
  if H <> 0 then
  begin
    SetEvent(H);
    CloseHandle(H);
    if WaitForAppExit(50) then Exit;
  end;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, Code);
  WaitForAppExit(30);
end;

function HasWebView2: Boolean;
var
  V: string;
begin
  Result :=
    (RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\' + WebView2Client, 'pv', V) and (V <> '') and (V <> '0.0.0.0')) or
    (RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\' + WebView2Client, 'pv', V) and (V <> '') and (V <> '0.0.0.0')) or
    (RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\' + WebView2Client, 'pv', V) and (V <> '') and (V <> '0.0.0.0'));
end;

function InitializeSetup: Boolean;
begin
  { Decided once, before anything is written: is a previous version installed? }
  FreshInstall := not RegKeyExists(HKCU, UninstallKey);
  Result := True;
  if not HasWebView2 then
    Result := SuppressibleMsgBox(
      'Claude Usage Tray needs the Microsoft Edge WebView2 Runtime to sign in to claude.ai, and it was not found.' + #13#10#13#10 +
      'You can get it free from Microsoft (search "WebView2 Runtime"). Continue installing anyway?',
      mbConfirmation, MB_YESNO, IDYES) = IDYES;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  CloseRunningApp;
  Result := '';
end;

function InitializeUninstall: Boolean;
begin
  CloseRunningApp;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Value: string;
begin
  if CurUninstallStep = usUninstall then
  begin
    RemoveUserData := (not UninstallSilent) and (MsgBox(
      'Also remove your saved claude.ai sign-in, settings and log?' + #13#10#13#10 +
      'Choose No to keep them for a later reinstall.',
      mbConfirmation, MB_YESNO) = IDYES);
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    { The app's own "Start with Windows" switch may have written this; remove it only if it points here. }
    if RegQueryStringValue(HKCU, RunKey, RunValue, Value) and
       (Pos(Lowercase(ExpandConstant('{app}')), Lowercase(Value)) > 0) then
      RegDeleteValue(HKCU, RunKey, RunValue);
    if RemoveUserData then
      DelTree(ExpandConstant('{localappdata}\ClaudeUsageTray'), True, True, True);
  end;
end;
