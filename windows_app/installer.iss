#ifndef AppVersion
  #define AppVersion "4.10.0"
#endif

[Setup]
AppId={{7B2E94F1-4D83-48A6-A91E-8C2F4E914B32}
AppName=PC Controller
AppVersion={#AppVersion}
AppVerName=PC Controller v{#AppVersion}
AppPublisher=Ayoubvvch
AppPublisherURL=https://github.com/Ayoubvvch/pc-controller
AppSupportURL=https://github.com/Ayoubvvch/pc-controller/issues
AppUpdatesURL=https://github.com/Ayoubvvch/pc-controller/releases
DefaultDirName={localappdata}\Programs\PCController
DefaultGroupName=PC Controller
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
SetupIconFile=app.ico
UninstallDisplayIcon={app}\PCController.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
AppMutex=Local\PCController_SingleInstance_v4
CloseApplications=force
CloseApplicationsFilter=PCController.exe
RestartApplications=no
OutputDir=dist
OutputBaseFilename=PCControllerSetup

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "win11share"; Description: "Register 'PC Controller' in Windows 11 native Share menu (MSIX)"; GroupDescription: "Windows Integration:"
Name: "sendmenu"; Description: "Add 'Send to Phone' to Windows Send-To and Right-Click menus"; GroupDescription: "Windows Integration:"
Name: "autostart"; Description: "Start PC Controller automatically when Windows starts (minimized to Tray)"; GroupDescription: "Startup & Network:"
Name: "firewall"; Description: "Allow PC Controller ports (TCP 5050 / UDP 5051) in Windows Firewall"; GroupDescription: "Startup & Network:"

[Files]
Source: "PCController.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "win11_share\*"; DestDir: "{app}\win11_share"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\PC Controller"; Filename: "{app}\PCController.exe"
Name: "{group}\Uninstall PC Controller"; Filename: "{uninstallexe}"
Name: "{autodesktop}\PC Controller"; Filename: "{app}\PCController.exe"; Tasks: desktopicon
Name: "{usersendto}\Send to Phone (PC Controller)"; Filename: "{app}\PCController.exe"; Parameters: "--send"; IconFilename: "{app}\PCController.exe"; Comment: "Send directly to your phone via PC Controller"; Tasks: sendmenu

[Registry]
Root: HKCU; Subkey: "Software\PCController"; ValueType: string; ValueName: "ExePath"; ValueData: "{app}\PCController.exe"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "PCControllerApp"; ValueData: """{app}\PCController.exe"" --minimized"; Tasks: autostart; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\*\shell\PCControllerSend"; ValueType: string; ValueName: ""; ValueData: "Send to Phone (PC Controller)"; Tasks: sendmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\PCControllerSend"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\PCController.exe"",0"; Tasks: sendmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\PCControllerSend\command"; ValueType: string; ValueName: ""; ValueData: """{app}\PCController.exe"" --send ""%1"""; Tasks: sendmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\PCControllerSend"; ValueType: string; ValueName: ""; ValueData: "Send Folder to Phone (PC Controller)"; Tasks: sendmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\PCControllerSend"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\PCController.exe"",0"; Tasks: sendmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\PCControllerSend\command"; ValueType: string; ValueName: ""; ValueData: """{app}\PCController.exe"" --send ""%1"""; Tasks: sendmenu; Flags: uninsdeletekey

[Run]
Filename: "{app}\PCController.exe"; Description: "{cm:LaunchProgram,PC Controller}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; IMPORTANT: Uninstall intentionally NEVER deletes the user's Phone Photos Vault folder,
; the independent HKCU\...\Run\PhonePhotosVaultDrive entry, Explorer\DriveIcons, or HKLM DOS Devices.
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Get-AppxPackage -Name 'Ayoubvvch.PCControllerShare' | Remove-AppxPackage -ErrorAction SilentlyContinue"""; Flags: runhidden; RunOnceId: "RemoveWin11SharePackage"

[Code]
function PsQuote(S: String): String;
begin
  StringChangeEx(S, '''', '''''', True);
  Result := '''' + S + '''';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  WantFw, WantShare: Boolean;
  AdminScript, UserScript, AdminPsPath, UserPsPath: String;
  AppExe, CerPath, MsixPath: String;
  ErrorCode: Integer;
begin
  if (CurStep = ssPostInstall) and (not WizardSilent()) then
  begin
    WantFw := WizardIsTaskSelected('firewall');
    WantShare := WizardIsTaskSelected('win11share');

    AppExe := ExpandConstant('{app}\PCController.exe');
    CerPath := ExpandConstant('{app}\win11_share\PCControllerShare.cer');
    MsixPath := ExpandConstant('{app}\win11_share\PCControllerShare.msix');

    if WantFw or WantShare then
    begin
      AdminScript := '$ErrorActionPreference = "Continue"' + #13#10;
      if WantFw then
      begin
        AdminScript := AdminScript +
          'netsh advfirewall firewall delete rule name="PC Controller TCP" | Out-Null' + #13#10 +
          'netsh advfirewall firewall add rule name="PC Controller TCP" dir=in action=allow protocol=TCP localport=5050 profile=any | Out-Null' + #13#10 +
          'netsh advfirewall firewall delete rule name="PC Controller UDP" | Out-Null' + #13#10 +
          'netsh advfirewall firewall add rule name="PC Controller UDP" dir=in action=allow protocol=UDP localport=5051 profile=any | Out-Null' + #13#10 +
          'netsh advfirewall firewall delete rule name="PC Controller App" | Out-Null' + #13#10 +
          'netsh advfirewall firewall add rule name="PC Controller App" dir=in action=allow program=' + PsQuote(AppExe) + ' enable=yes profile=any | Out-Null' + #13#10;
      end;
      if WantShare then
      begin
        AdminScript := AdminScript +
          'if (Test-Path -LiteralPath ' + PsQuote(CerPath) + ') {' + #13#10 +
          '  Import-Certificate -FilePath ' + PsQuote(CerPath) + ' -CertStoreLocation "Cert:\LocalMachine\TrustedPeople" | Out-Null' + #13#10 +
          '}' + #13#10;
      end;

      AdminPsPath := ExpandConstant('{tmp}\pcc_setup_admin.ps1');
      if SaveStringToFile(AdminPsPath, AdminScript, False) then
      begin
        ShellExec('runas', 'powershell.exe', '-NoProfile -ExecutionPolicy Bypass -File "' + AdminPsPath + '"', '', SW_HIDE, ewWaitUntilTerminated, ErrorCode);
      end;
    end;

    if WantShare then
    begin
      UserScript :=
        '$ErrorActionPreference = "SilentlyContinue"' + #13#10 +
        'Get-AppxPackage -Name "Ayoubvvch.PCControllerShare" | Remove-AppxPackage -ErrorAction SilentlyContinue' + #13#10 +
        'if (Test-Path -LiteralPath ' + PsQuote(MsixPath) + ') {' + #13#10 +
        '  Add-AppxPackage -Path ' + PsQuote(MsixPath) + ' -ForceApplicationShutdown' + #13#10 +
        '}' + #13#10;

      UserPsPath := ExpandConstant('{tmp}\pcc_setup_user.ps1');
      if SaveStringToFile(UserPsPath, UserScript, False) then
      begin
        ShellExec('', 'powershell.exe', '-NoProfile -ExecutionPolicy Bypass -File "' + UserPsPath + '"', '', SW_HIDE, ewWaitUntilTerminated, ErrorCode);
      end;
    end;
  end;
end;
