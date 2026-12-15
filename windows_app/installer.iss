#ifndef AppVersion
  #define AppVersion "4.1.1"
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
Name: "sendmenu"; Description: "Add 'Send to Phone' to Windows Send-To and Right-Click menus"; GroupDescription: "Windows Integration:"
Name: "autostart"; Description: "Start PC Controller automatically when Windows starts (minimized to Tray)"; GroupDescription: "Startup & Network:"
Name: "firewall"; Description: "Allow PC Controller ports (TCP 5050 / UDP 5051) in Windows Firewall"; GroupDescription: "Startup & Network:"

[Files]
Source: "PCController.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\PC Controller"; Filename: "{app}\PCController.exe"
Name: "{group}\Uninstall PC Controller"; Filename: "{uninstallexe}"
Name: "{autodesktop}\PC Controller"; Filename: "{app}\PCController.exe"; Tasks: desktopicon
Name: "{usersendto}\Send to Phone (PC Controller)"; Filename: "{app}\PCController.exe"; Parameters: "--send"; IconFilename: "{app}\PCController.exe"; Comment: "Send directly to your phone via PC Controller"; Tasks: sendmenu

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "PCController"; ValueData: """{app}\PCController.exe"" --minimized"; Tasks: autostart; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\*\shell\PCControllerSend"; ValueType: string; ValueName: ""; ValueData: "Send to Phone (PC Controller)"; Tasks: sendmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\PCControllerSend"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\PCController.exe"",0"; Tasks: sendmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\PCControllerSend\command"; ValueType: string; ValueName: ""; ValueData: """{app}\PCController.exe"" --send ""%1"""; Tasks: sendmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\PCControllerSend"; ValueType: string; ValueName: ""; ValueData: "Send Folder to Phone (PC Controller)"; Tasks: sendmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\PCControllerSend"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\PCController.exe"",0"; Tasks: sendmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\PCControllerSend\command"; ValueType: string; ValueName: ""; ValueData: """{app}\PCController.exe"" --send ""%1"""; Tasks: sendmenu; Flags: uninsdeletekey

[Run]
Filename: "{app}\PCController.exe"; Description: "{cm:LaunchProgram,PC Controller}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
var
  ErrorCode: Integer;
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('firewall') and (not WizardSilent()) then
  begin
    ShellExec(
      'runas',
      ExpandConstant('{cmd}'),
      '/c netsh advfirewall firewall delete rule name="PC Controller TCP" >nul 2>&1 & netsh advfirewall firewall add rule name="PC Controller TCP" dir=in action=allow protocol=TCP localport=5050 profile=any >nul 2>&1 & netsh advfirewall firewall delete rule name="PC Controller UDP" >nul 2>&1 & netsh advfirewall firewall add rule name="PC Controller UDP" dir=in action=allow protocol=UDP localport=5051 profile=any >nul 2>&1 & netsh advfirewall firewall delete rule name="PC Controller App" >nul 2>&1 & netsh advfirewall firewall add rule name="PC Controller App" dir=in action=allow program="' + ExpandConstant('{app}\PCController.exe') + '" enable=yes profile=any >nul 2>&1',
      '',
      SW_HIDE,
      ewWaitUntilTerminated,
      ErrorCode
    );
  end;
end;
