[Setup]
AppId={{E68A551D-EB6C-42B7-AF63-E759FBBAFD58}
AppName=VicePort
AppVersion={#VicePortVersion}
AppPublisher=VicePort
AppPublisherURL=https://github.com/delysidemanYT1/viceport
AppSupportURL=https://github.com/delysidemanYT1/viceport/issues
AppUpdatesURL=https://github.com/delysidemanYT1/viceport/releases/latest
DefaultDirName={localappdata}\Programs\VicePort
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\VicePort.exe
SetupIconFile=..\desktop\src-tauri\icons\icon.ico
VersionInfoVersion={#VicePortVersion}
VersionInfoProductVersion={#VicePortVersion}
VersionInfoDescription=Installation de VicePort
OutputBaseFilename=VicePort-{#VicePortVersion}-Setup-x64
Compression=lzma2
SolidCompression=yes
CloseApplications=no
RestartApplications=no
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PackageDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Registry]
Root: HKCU; Subkey: "Software\VicePort"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletevalue uninsdeletekeyifempty

[Icons]
Name: "{autoprograms}\VicePort"; Filename: "{app}\VicePort.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\VicePort"; Filename: "{app}\VicePort.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\VicePort.exe"; Description: "{cm:LaunchProgram,VicePort}"; Flags: nowait postinstall skipifsilent
