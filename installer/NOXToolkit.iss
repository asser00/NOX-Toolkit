; NOX Toolkit — Single-File Windows Installer (Inno Setup 6)
; Produces: NOXToolkit-Setup-win-x64.exe

#ifndef AppVersion
  #define AppVersion "2.7.2"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\NOXToolkit-Windows-Flagship-win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
AppId={{8D4F6A2B-9C1E-4A77-B3A9-4E81C6F2A901}
AppName=NOX Toolkit
AppVersion={#AppVersion}
AppVerName=NOX Toolkit v{#AppVersion}
AppPublisher=NOXROV (asser00)
AppPublisherURL=https://github.com/asser00/NOX-Toolkit
AppSupportURL=https://github.com/asser00/NOX-Toolkit/issues
AppUpdatesURL=https://github.com/asser00/NOX-Toolkit/releases
DefaultDirName={autopf}\NOX Toolkit
DefaultGroupName=NOX Toolkit
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
LicenseFile=..\LICENSE
SetupIconFile=..\src\NOXtuner.App\Assets\NOXtuner.ico
UninstallDisplayIcon={app}\NOXToolkit.exe
OutputDir={#OutputDir}
OutputBaseFilename=NOXToolkit-Setup-win-x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\NOX Toolkit"; Filename: "{app}\NOXToolkit.exe"
Name: "{group}\{cm:UninstallProgram,NOX Toolkit}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\NOX Toolkit"; Filename: "{app}\NOXToolkit.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\NOXToolkit.exe"; Description: "{cm:LaunchProgram,NOX Toolkit}"; Flags: nowait postinstall skipifsilent runascurrentuser
