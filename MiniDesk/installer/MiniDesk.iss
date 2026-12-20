; Compile only with a locally available, appropriately licensed Inno Setup 6 compiler.
#ifndef SourceDir
  #error Supply /DSourceDir with the validated portable staging directory
#endif
#ifndef ReleaseDir
  #error Supply /DReleaseDir with the release directory
#endif
#ifndef AppVersion
  #define AppVersion "0.6.1"
#endif
#ifndef FileVersion
  #define FileVersion "0.6.1.0"
#endif
[Setup]
AppId={{EA5C7018-A5ED-421E-89EE-DC6CC82A4A4D}
AppName=MiniDesk
AppVersion={#AppVersion}
AppVerName=MiniDesk {#AppVersion}
VersionInfoVersion={#FileVersion}
DefaultDirName={localappdata}\Programs\MiniDesk
DefaultGroupName=MiniDesk
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.22000
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\MiniDesk.App.exe
OutputDir={#ReleaseDir}
OutputBaseFilename=MiniDesk-Setup-win-x64
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no
WizardStyle=modern
SetupIconFile={#SourceDir}\assets\icons\minidesk.ico
SetupLogging=yes

[Tasks]
Name: desktopicon; Description: "Create a desktop shortcut"; Flags: unchecked
Name: startup; Description: "Start MiniDesk when this user signs in"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; Only obsolete application-owned binaries from earlier installs, never user data.
Type: files; Name: "{app}\MiniDesk.Agent.exe"
Type: files; Name: "{app}\MiniDesk.Agent.dll"
Type: files; Name: "{app}\MiniDesk.Agent.deps.json"
Type: files; Name: "{app}\MiniDesk.Agent.runtimeconfig.json"
Type: files; Name: "{app}\MiniDesk.Agent.pdb"
Type: files; Name: "{app}\MiniDesk.Contracts.dll"
Type: files; Name: "{app}\MiniDesk.Contracts.pdb"

[Icons]
Name: "{group}\MiniDesk"; Filename: "{app}\MiniDesk.App.exe"
Name: "{userdesktop}\MiniDesk"; Filename: "{app}\MiniDesk.App.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "MiniDesk"; ValueData: """{app}\MiniDesk.App.exe"" --startup"; Tasks: startup; Flags: uninsdeletevalue

[Run]
Filename: "{app}\MiniDesk.App.exe"; Description: "Open MiniDesk"; Flags: nowait postinstall skipifsilent unchecked

; User settings, profiles and logs are deliberately preserved on upgrade/uninstall.
; No services, RDP registration, policies, firewall rules or machine Run entries.
