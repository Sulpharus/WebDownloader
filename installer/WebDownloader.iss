; WebDownloader installer — Inno Setup 6.3+
; Build with build.ps1 (publishes the app to ..\publish first).

#define AppName "WebDownloader"
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppExe "WebDownloader.exe"
#define AppMutexName "WebDownloader-9B4E7C21-single-instance"
#define HostName "com.webdownloader.host"
#define PublishDir "..\publish"
#define RuntimeUrl "https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe"

[Setup]
AppId={{E3B7C0B2-5B7E-4F4B-9C1F-6A2D8E4B7A31}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Sulpharus
; Lets the user pick "only for me" (no admin, %LOCALAPPDATA%\Programs) or "all users" (Program Files).
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={autopf}\{#AppName}
DisableDirPage=no
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
AppMutex={#AppMutexName}
CloseApplications=yes
RestartApplications=no
OutputDir=..\dist
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
SetupIconFile=..\src\WebDownloader\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
WizardSizePercent=110

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked
Name: "autostart"; Description: "Start {#AppName} with &Windows (runs quietly in the notification area)"; GroupDescription: "Startup:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Browser extension (load unpacked in Brave/Chrome/Edge); the app is its native-messaging host.
Source: "..\extension\*"; DestDir: "{app}\extension"; Flags: ignoreversion recursesubdirs createallsubdirs

[Dirs]
; Only grant users write access to folders this installer creates (never re-ACL an existing folder like Downloads).
Name: "{code:GetDataDir}"; Flags: uninsneveruninstall; Permissions: users-modify; Check: ShouldGrantAccess(0)
Name: "{code:GetDataDir}"; Flags: uninsneveruninstall; Check: not ShouldGrantAccess(0)
Name: "{code:GetDownloadDir}"; Flags: uninsneveruninstall; Permissions: users-modify; Check: ShouldGrantAccess(1)
Name: "{code:GetDownloadDir}"; Flags: uninsneveruninstall; Check: not ShouldGrantAccess(1)

[INI]
Filename: "{app}\webdownloader.ini"; Section: "Paths"; Key: "DataDirectory"; String: "{code:GetDataDir}"
Filename: "{app}\webdownloader.ini"; Section: "Paths"; Key: "DownloadDirectory"; String: "{code:GetDownloadDir}"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; \
  ValueData: """{app}\{#AppExe}"" --minimized"; Tasks: autostart; Flags: uninsdeletevalue
; Native-messaging host for the extension. HKA = HKLM for an all-users install, HKCU otherwise; browsers read both.
; Brave reads the Google Chrome and Chromium keys (checked with Brave 1.88), not a key of its own.
Root: HKA; Subkey: "Software\Google\Chrome\NativeMessagingHosts\{#HostName}"; ValueType: string; ValueData: "{app}\{#HostName}.json"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Microsoft\Edge\NativeMessagingHosts\{#HostName}"; ValueType: string; ValueData: "{app}\{#HostName}.json"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Chromium\NativeMessagingHosts\{#HostName}"; ValueType: string; ValueData: "{app}\{#HostName}.json"; Flags: uninsdeletekey

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\extension"; Description: "Open the browser extension folder (to add it to Brave, Chrome or Edge)"; Flags: shellexec nowait postinstall skipifsilent unchecked

[UninstallDelete]
Type: files; Name: "{app}\webdownloader.ini"

[Code]
var
  PathsPage: TInputDirWizardPage;
  DownloadPage: TDownloadWizardPage;
  PreExisting: array[0..1] of Boolean;
  ExistenceChecked: Boolean;

function DefaultDataDir: String;
begin
  if IsAdminInstallMode then
    Result := ExpandConstant('{commonappdata}\{#AppName}')
  else
    Result := ExpandConstant('{localappdata}\{#AppName}');
end;

function DefaultDownloadDir: String;
begin
  Result := ExpandConstant('{%USERPROFILE}\Downloads');
end;

procedure InitializeWizard;
begin
  PathsPage := CreateInputDirPage(wpSelectDir,
    'Data and download locations',
    'Where should {#AppName} keep its data and save downloads?',
    'App data holds settings, the download list and logs (a few MB at most).' + #13#10 +
    'The downloads folder is the default save location; you can still choose a different folder for any download, ' +
    'and change the default later in Settings.',
    False, '');
  PathsPage.Add('App data folder:');
  PathsPage.Add('Default downloads folder:');
  // Command line (/DATADIR=… /DOWNLOADDIR=…) > previous install > defaults.
  PathsPage.Values[0] := ExpandConstant('{param:DATADIR|' + GetPreviousData('DataDir', DefaultDataDir) + '}');
  PathsPage.Values[1] := ExpandConstant('{param:DOWNLOADDIR|' + GetPreviousData('DownloadDir', DefaultDownloadDir) + '}');

  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), 'Downloading the .NET 8 Desktop Runtime…', nil);
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'DataDir', PathsPage.Values[0]);
  SetPreviousData(PreviousDataKey, 'DownloadDir', PathsPage.Values[1]);
end;

function GetDataDir(Param: String): String;
begin
  Result := PathsPage.Values[0];
end;

function GetDownloadDir(Param: String): String;
begin
  Result := PathsPage.Values[1];
end;

function ShouldGrantAccess(Index: Integer): Boolean;
begin
  if not ExistenceChecked then
  begin
    PreExisting[0] := DirExists(PathsPage.Values[0]);
    PreExisting[1] := DirExists(PathsPage.Values[1]);
    ExistenceChecked := True;
  end;
  Result := IsAdminInstallMode and not PreExisting[Index];
end;

function IsFullPath(const P: String): Boolean;
begin
  Result := (Length(P) >= 3) and (((P[2] = ':') and (P[3] = '\')) or (Copy(P, 1, 2) = '\\'));
end;

function IsDotNetDesktop8Installed: Boolean;
var
  FindRec: TFindRec;
begin
  Result := FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\8.*'), FindRec);
  if Result then FindClose(FindRec);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ResultCode: Integer;
begin
  Result := True;

  if CurPageID = PathsPage.ID then
  begin
    if not IsFullPath(PathsPage.Values[0]) or not IsFullPath(PathsPage.Values[1]) then
    begin
      MsgBox('Please enter full folder paths (for example D:\Downloads).', mbError, MB_OK);
      Result := False;
    end;
  end;

  if (CurPageID = wpReady) and not IsDotNetDesktop8Installed then
  begin
    if MsgBox('{#AppName} needs the Microsoft .NET 8 Desktop Runtime (about 55 MB), which is not installed.' + #13#10#13#10 +
              'Download and install it now from Microsoft?', mbConfirmation, MB_YESNO) = IDNO then
    begin
      Result := False;
      Exit;
    end;
    DownloadPage.Clear;
    DownloadPage.Add('{#RuntimeUrl}', 'windowsdesktop-runtime-8-win-x64.exe', '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
      except
        MsgBox('Download failed: ' + GetExceptionMessage + #13#10#13#10 +
               'Install the .NET 8 Desktop Runtime manually from https://dotnet.microsoft.com/download/dotnet/8.0 and run setup again.',
               mbError, MB_OK);
        Result := False;
        Exit;
      end;
    finally
      DownloadPage.Hide;
    end;
    // ShellExec (not Exec) so the runtime installer can raise its own UAC prompt from a non-admin setup.
    if not ShellExec('', ExpandConstant('{tmp}\windowsdesktop-runtime-8-win-x64.exe'), '/install /quiet /norestart',
                     '', SW_SHOW, ewWaitUntilTerminated, ResultCode) or ((ResultCode <> 0) and (ResultCode <> 3010)) then
    begin
      MsgBox('The .NET runtime installation did not complete (code ' + IntToStr(ResultCode) + ').', mbError, MB_OK);
      Result := False;
    end;
  end;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo,
  MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo + NewLine + NewLine +
            'App data folder:' + NewLine + Space + PathsPage.Values[0] + NewLine + NewLine +
            'Default downloads folder:' + NewLine + Space + PathsPage.Values[1];
  if MemoTasksInfo <> '' then Result := Result + NewLine + NewLine + MemoTasksInfo;
  if not IsDotNetDesktop8Installed then
    Result := Result + NewLine + NewLine + 'Will also install:' + NewLine + Space + 'Microsoft .NET 8 Desktop Runtime';
end;

// ---------------------------------------------------------------- uninstall

procedure DeleteDataFiles(const Dir: String);
begin
  // Delete only files the app creates; the folder may be one the user shares with other things.
  DeleteFile(Dir + '\settings.json');
  DeleteFile(Dir + '\settings.json.bak');
  DeleteFile(Dir + '\settings.json.tmp');
  DeleteFile(Dir + '\downloads.json');
  DeleteFile(Dir + '\downloads.json.bak');
  DeleteFile(Dir + '\downloads.json.tmp');
  DeleteFile(Dir + '\logs\webdownloader.log');
  DeleteFile(Dir + '\logs\webdownloader.log.old');
  RemoveDir(Dir + '\logs');
  RemoveDir(Dir); // only succeeds if now empty
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    // The app can enable autostart itself, so always clean it up.
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#AppName}');

    DataDir := GetIniString('Paths', 'DataDirectory', '', ExpandConstant('{app}\webdownloader.ini'));
    if (DataDir <> '') and DirExists(DataDir) and not UninstallSilent then
      if MsgBox('Also delete {#AppName}''s settings, download list and logs?' + #13#10 + DataDir + #13#10#13#10 +
                'Your downloaded files are never touched.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DeleteDataFiles(DataDir);
  end;
end;
