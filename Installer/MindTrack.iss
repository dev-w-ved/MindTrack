; TYME Digital Wellbeing - Inno Setup 6 Installer Script
#define MyAppName "TYME"
#ifndef MyAppVersion
  #define MyAppVersion "0.1.0"
#endif
#ifndef MyAppFileVersion
  #define MyAppFileVersion "0.1.0.0"
#endif
#define MyAppPublisher "TYME Contributors"
#define MyAppURL "https://github.com/dev-w-ved/MindTrack"
#ifndef MyAppSetupSuffix
  #define MyAppSetupSuffix ""
#endif
#define MyAppExeName "MindTrack.exe"
#ifndef SourceDir
  #define SourceDir "Output\Portable\TYME"
#endif

[Setup]
; Preserve existing MindTrack AppId so upgrades install in-place and retain all user data
AppId={{8D62A4C7-5F31-49B6-9C18-7F9A3D610E22}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={localappdata}\Programs\{#MyAppName}
UsePreviousAppDir=yes
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
InfoBeforeFile=InstallerInfo.txt
OutputDir=Output
OutputBaseFilename=TYME-Setup-{#MyAppVersion}-x64{#MyAppSetupSuffix}
SetupIconFile=..\MindTrack.App\Assets\tyme-installer.ico
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
VersionInfoProductName=TYME
VersionInfoDescription=TYME Setup
VersionInfoCompany={#MyAppPublisher}
VersionInfoCopyright=Copyright (c) 2026 TYME Contributors
VersionInfoVersion={#MyAppFileVersion}
#ifdef MyUseSignTool
SignTool=standard
SignedUninstaller=yes
#endif
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no
AppMutex=Local\MindTrack_SingleInstance_Mutex

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "startup"; Description: "Launch TYME minimized to the system tray when Windows starts"; GroupDescription: "Background Tracking:"

[InstallDelete]
; Remove legacy MindTrack shortcuts when upgrading in-place to TYME
Type: files; Name: "{autoprograms}\MindTrack\MindTrack.lnk"
Type: dirifempty; Name: "{autoprograms}\MindTrack"
Type: files; Name: "{autodesktop}\MindTrack.lnk"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Preserve existing Run value name ("MindTrack") so upgrades replace the entry without duplicating startup registration
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "MindTrack"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Tasks: startup; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "MindTrack"; Flags: uninsdeletevalue dontcreatekey
Root: HKCU; Subkey: "Software\Google\Chrome\NativeMessagingHosts\com.mindtrack.bridge"; Flags: uninsdeletekey dontcreatekey
Root: HKCU; Subkey: "Software\Microsoft\Edge\NativeMessagingHosts\com.mindtrack.bridge"; Flags: uninsdeletekey dontcreatekey

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: files; Name: "{localappdata}\MindTrack\native_messaging\com.mindtrack.bridge.json"
Type: dirifempty; Name: "{localappdata}\MindTrack\native_messaging"
Type: files; Name: "{localappdata}\MindTrack\NativeMessaging\com.mindtrack.bridge.json"
Type: dirifempty; Name: "{localappdata}\MindTrack\NativeMessaging"

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/F /FI ""USERNAME eq {username}"" /IM MindTrack.exe"; Flags: runhidden; RunOnceId: "KillMindTrack"
Filename: "{sys}\taskkill.exe"; Parameters: "/F /FI ""USERNAME eq {username}"" /IM MindTrack.NativeHost.exe"; Flags: runhidden; RunOnceId: "KillMindTrackHost"
