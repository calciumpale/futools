#define AppName "futools"
#define AppVersion "1.5.4"

[Setup]
AppId={{049F42D1-5BD1-4A6B-ABEE-D75F788C1CF7}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=calciumpale
AppPublisherURL=https://github.com/calciumpale/futools
AppSupportURL=https://github.com/calciumpale/futools/issues
DefaultDirName={localappdata}\Programs\futools
DefaultGroupName=futools
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\futools.exe
PrivilegesRequired=lowest
MinVersion=10.0.22000
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
SetupIconFile=Futools\Futools.ico
OutputDir={#ArtifactDir}
OutputBaseFilename=futools-v{#AppVersion}-Windows-x64-Setup
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion={#AppVersion}

[Files]
Source: "{#PublishDir}\futools.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\Licenses\*.txt"; DestDir: "{app}\Licenses"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\futools"; Filename: "{app}\futools.exe"

[Run]
Filename: "{app}\futools.exe"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
