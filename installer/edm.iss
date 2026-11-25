; Compiled by tools/package.ps1, which passes AppVersion and StageDir.
#ifndef AppVersion
  #error AppVersion is required
#endif
#ifndef StageDir
  #error StageDir is required
#endif

[Setup]
AppId={{6F0B7C52-3E0A-4D5B-9C1F-0A1B2C3D4E5F}
AppName=Easy Download Manager
AppVersion={#AppVersion}
AppPublisher=Suhail Labs
DefaultDirName={autopf}\Easy Download Manager
DefaultGroupName=Easy Download Manager
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename=EasyDownloadManager-Setup-{#AppVersion}
SetupIconFile=..\src\EDM.App\app.ico
UninstallDisplayIcon={app}\EasyDownloadManager.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
; The app's single-instance mutex: setup and uninstall ask the user to close a running EDM first.
AppMutex=EDM-app
InfoAfterFile=after-install.txt

[Files]
Source: "{#StageDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{group}\Easy Download Manager"; Filename: "{app}\EasyDownloadManager.exe"
Name: "{group}\Uninstall Easy Download Manager"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\EasyDownloadManager.exe"; Description: "Launch Easy Download Manager"; Flags: nowait postinstall skipifsilent

[Code]
const
  RuntimeUrl = 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe';

function RegistryHas10(RootKey: Integer): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if RegGetValueNames(RootKey, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App', Names) then
    for I := 0 to GetArrayLength(Names) - 1 do
      if Pos('10.', Names[I]) = 1 then begin Result := True; Exit; end;
end;

function RuntimeFolderHas10: Boolean;
var
  Find: TFindRec;
begin
  Result := FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\10.*'), Find);
  if Result then FindClose(Find);
end;

// The runtime's own installer registers in the 32-bit registry view, so look in both views, and in the runtime folder.
function DesktopRuntime10Installed: Boolean;
begin
  Result := RegistryHas10(HKLM64) or RegistryHas10(HKLM32) or RuntimeFolderHas10;
end;

var
  Downloads: TDownloadWizardPage;

procedure InitializeWizard;
begin
  Downloads := CreateDownloadPage('Downloading .NET 10 Desktop Runtime', 'Easy Download Manager needs it to run.', nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ResultCode: Integer;
  Installer: String;
begin
  Result := True;
  if (CurPageID <> wpReady) or DesktopRuntime10Installed then Exit;

  Downloads.Clear;
  Downloads.Add(RuntimeUrl, 'windowsdesktop-runtime-win-x64.exe', '');
  Downloads.Show;
  try
    try
      Downloads.Download;
    except
      if MsgBox('Could not download the .NET 10 Desktop Runtime:' + #13#10 + GetExceptionMessage + #13#10#13#10 +
                'Install it from https://dotnet.microsoft.com/download/dotnet/10.0 and run this setup again.' + #13#10 +
                'Continue without it?', mbError, MB_YESNO) = IDNO then Result := False;
      Exit;
    end;
  finally
    Downloads.Hide;
  end;

  // The runtime installs machine-wide, so it asks for elevation even when this setup runs per-user.
  Installer := ExpandConstant('{tmp}\windowsdesktop-runtime-win-x64.exe');
  if not ShellExec('runas', Installer, '/install /quiet /norestart', '', SW_SHOW, ewWaitUntilTerminated, ResultCode)
     or ((ResultCode <> 0) and (ResultCode <> 3010)) or not DesktopRuntime10Installed then
    if MsgBox('The .NET 10 Desktop Runtime was not installed (exit code ' + IntToStr(ResultCode) + '). Continue anyway?',
              mbError, MB_YESNO) = IDNO then Result := False;
end;

// Uninstall touches only what belongs to this copy, so another EDM (for example a dev build) keeps running and stays registered.
procedure StopOwnProcesses;
var
  ResultCode: Integer;
begin
  Exec('powershell.exe', '-NoProfile -NonInteractive -Command "Get-Process EasyDownloadManager, edm -ErrorAction SilentlyContinue | ' +
       'Where-Object { $_.Path -like ''' + ExpandConstant('{app}') + '\*'' } | Stop-Process -Force"',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// The startup entry runs "<exe>" --background; remove it only when the exe is this copy's.
procedure RemoveOwnStartupEntry;
var
  Command: String;
begin
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'EasyDownloadManager', Command) and
     (Pos(Lowercase(ExpandConstant('{app}\EasyDownloadManager.exe')), Lowercase(Command)) > 0) then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'EasyDownloadManager');
end;

// Each browser key names a host manifest whose "path" (JSON, so backslashes doubled) is the edm.exe the browser starts.
procedure RemoveOwnBrowserHost(const SubKey: String);
var
  Manifest, OwnExe: String;
  Json: AnsiString;
begin
  if not RegQueryStringValue(HKCU, SubKey, '', Manifest) then Exit;
  OwnExe := ExpandConstant('{app}\edm.exe');
  StringChangeEx(OwnExe, '\', '\\', True);
  if LoadStringFromFile(Manifest, Json) and (Pos(Lowercase(OwnExe), Lowercase(String(Json))) > 0) then
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, SubKey);
    DeleteFile(Manifest);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep <> usUninstall then Exit;
  StopOwnProcesses;
  RemoveOwnStartupEntry;
  RemoveOwnBrowserHost('Software\Google\Chrome\NativeMessagingHosts\edm_host');
  RemoveOwnBrowserHost('Software\Microsoft\Edge\NativeMessagingHosts\edm_host');
  RemoveOwnBrowserHost('Software\Mozilla\NativeMessagingHosts\edm_host');
end;
