; MindTrack Digital Wellbeing - Inno Setup 6 Installer Script
#define MyAppName "MindTrack"
#ifndef MyAppVersion
  #define MyAppVersion "0.1.0"
#endif
#define MyAppPublisher "MindTrack Contributors"
#define MyAppURL "https://github.com/mindtrack/mindtrack"
#define MyAppExeName "MindTrack.exe"
#ifndef SourceDir
  #define SourceDir "Output\Portable\MindTrack"
#endif

[Setup]
AppId={{8D62A4C7-5F31-49B6-9C18-7F9A3D610E22}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
InfoBeforeFile=InstallerInfo.txt
OutputDir=Output
OutputBaseFilename=MindTrack-v{#MyAppVersion}-win-x64-Setup
SetupIconFile=..\MindTrack.App\Assets\mindtrack.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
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
Name: "startup"; Description: "Launch MindTrack minimized to the system tray when Windows starts"; GroupDescription: "Background Tracking:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "MindTrack"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Tasks: startup; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "MindTrack"; Flags: uninsdeletevalue dontcreatekey
Root: HKCU; Subkey: "Software\Google\Chrome\NativeMessagingHosts\com.mindtrack.bridge"; Flags: uninsdeletekey dontcreatekey
Root: HKCU; Subkey: "Software\Microsoft\Edge\NativeMessagingHosts\com.mindtrack.bridge"; Flags: uninsdeletekey dontcreatekey

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM MindTrack.exe"; Flags: runhidden; RunOnceId: "KillMindTrack"
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM MindTrack.NativeHost.exe"; Flags: runhidden; RunOnceId: "KillMindTrackHost"
