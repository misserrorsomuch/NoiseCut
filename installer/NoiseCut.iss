; NoiseCut installer (Inno Setup 6).
; Build with installer\build.ps1, which publishes the app first and passes AppVersion / PublishDir.

#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\installer"
#endif

#define AppName "NoiseCut"
#define AppExe "NoiseCut.exe"
#define DotNetMajor "10"

[Setup]
; Keep AppId fixed forever: upgrades and the uninstaller find the existing install by it.
AppId={{6C1E5A0B-3F4D-4E8A-9B7C-2D5F1A8E4C31}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppName}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Per-user install by default (no UAC prompt); the user can choose "all users" in a dialog.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
; The app holds this mutex while running; setup asks the user to quit it first.
AppMutex=NoiseCut.SingleInstance
CloseApplications=yes
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
OutputDir={#OutputDir}
OutputBaseFilename=NoiseCut-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "Start NoiseCut in the tray when I sign in to Windows"; GroupDescription: "Startup:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,*.lib"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; HKA = HKCU for per-user installs, HKLM for all-users installs.
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExe}"" --minimized"; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent; Check: DotNetDesktopInstalled
Filename: "https://vb-audio.com/Cable/"; Description: "Open the VB-Audio Virtual Cable download page (required for routing)"; Flags: shellexec postinstall skipifsilent unchecked

[Code]
const
  DotNetDownloadUrl = 'https://dotnet.microsoft.com/download/dotnet/{#DotNetMajor}.0';

{ True if a .NET {#DotNetMajor}.x Windows Desktop runtime (x64) is installed. }
function DotNetDesktopInstalled: Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\{#DotNetMajor}.*'), FindRec) then
  begin
    try
      repeat
        if FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0 then
        begin
          Result := True;
          Exit;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function InitializeSetup: Boolean;
var
  ErrorCode: Integer;
begin
  Result := True;
  if DotNetDesktopInstalled then Exit;

  case SuppressibleMsgBox(
    'NoiseCut needs the .NET {#DotNetMajor} Desktop Runtime (x64), which is not installed.' + #13#10#13#10 +
    'Yes: open the download page and continue setup.' + #13#10 +
    'No: continue setup without it (NoiseCut will not start until it is installed).' + #13#10 +
    'Cancel: quit setup.',
    mbConfirmation, MB_YESNOCANCEL, IDNO) of
    IDYES: ShellExec('open', DotNetDownloadUrl, '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
    IDCANCEL: Result := False;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  SettingsDir: String;
begin
  if CurUninstallStep <> usPostUninstall then Exit;
  SettingsDir := ExpandConstant('{userappdata}\NoiseCut');
  if DirExists(SettingsDir) and
     (SuppressibleMsgBox('Also delete your NoiseCut settings (' + SettingsDir + ')?',
       mbConfirmation, MB_YESNO, IDNO) = IDYES) then
    DelTree(SettingsDir, True, True, True);
end;
