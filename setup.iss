#define MyAppName "System Monitor"
#define MyAppVersion "1.2.7"
#define MyAppExeName "System Monitor.exe"
#define MyAppUrl "https://github.com/ThanhNguyenVN93/System-Monitor"

[Setup]
AppId={{200BF3D1-E544-48FA-A03E-CA26E3CE0B50}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher=ThanhNguyenVN93
AppPublisherURL={#MyAppUrl}
AppSupportURL={#MyAppUrl}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
LicenseFile=LICENSE
OutputDir=D:\programs
OutputBaseFilename=SystemMonitor_Setup
SetupIconFile=app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "autostart"; Description: "Start with Windows (Khởi động cùng Windows)"; GroupDescription: "Additional options:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "bin\Release\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; If "Start with Windows" is checked, register the elevated Scheduled Task
Filename: "{sys}\schtasks.exe"; Parameters: "/create /tn ""FrmSysMonitor"" /tr ""\""{app}\{#MyAppExeName}\"""" /sc onlogon /rl highest /f"; Flags: runhidden; Tasks: autostart
; If unchecked, remove any existing Scheduled Task
Filename: "{sys}\schtasks.exe"; Parameters: "/delete /tn ""FrmSysMonitor"" /f"; Flags: runhidden; Tasks: not autostart
; Launch after install
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/f /im ""{#MyAppExeName}"""; Flags: runhidden; RunOnceId: "KillApp"
Filename: "{sys}\schtasks.exe"; Parameters: "/delete /tn ""FrmSysMonitor"" /f"; Flags: runhidden; RunOnceId: "DelTask"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  // Ensure any running instance releases the exe before overwriting
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/f /im "{#MyAppExeName}"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  CfgDir, CfgPath, Content: String;
  Lines: TArrayOfString;
  I: Integer;
  Found: Boolean;
begin
  if CurStep = ssPostInstall then
  begin
    // Record AutoStartConfigured=1 so the app respects the installer's choice on first run
    CfgDir := ExpandConstant('{localappdata}\SystemMonitor');
    CfgPath := CfgDir + '\settings.cfg';
    ForceDirectories(CfgDir);
    if FileExists(CfgPath) then
    begin
      if LoadStringsFromFile(CfgPath, Lines) then
      begin
        Found := False;
        for I := 0 to GetArrayLength(Lines) - 1 do
        begin
          if Pos('AutoStartConfigured=', Lines[I]) = 1 then
          begin
            Lines[I] := 'AutoStartConfigured=1';
            Found := True;
            Break;
          end;
        end;
        if not Found then
        begin
          SetArrayLength(Lines, GetArrayLength(Lines) + 1);
          Lines[GetArrayLength(Lines) - 1] := 'AutoStartConfigured=1';
        end;
        SaveStringsToFile(CfgPath, Lines, False);
      end;
    end
    else
    begin
      Content := 'AutoStartConfigured=1' + #13#10;
      SaveStringToFile(CfgPath, Content, False);
    end;
  end;
end;
