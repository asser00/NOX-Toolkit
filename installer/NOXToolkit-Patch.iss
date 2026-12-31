; NOX Toolkit — Tiny Fast Patch Updater (Inno Setup 6)
; Produces: NOXToolkit-Patch-v<AppVersion>-win-x64.exe (~1 MB)
; Updates an existing NOX Toolkit installation without re-downloading the .NET 10 runtime.

#ifndef AppVersion
  #define AppVersion "4.4.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\NOXToolkit-Setup-Source-win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
AppId={{8D4F6A2B-9C1E-4A77-B3A9-4E81C6F2A901}
AppName=NOX Toolkit
AppVersion={#AppVersion}
AppVerName=NOX Toolkit Patch v{#AppVersion}
AppPublisher=NOXROV (asser00)
AppPublisherURL=https://github.com/asser00/NOX-Toolkit
DefaultDirName={autopf}\NOX Toolkit
UsePreviousAppDir=yes
DisableDirPage=no
DisableProgramGroupPage=yes
CreateUninstallRegKey=no
Uninstallable=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
SetupIconFile=..\src\NOXtuner.App\Assets\NOXtuner.ico
OutputDir={#OutputDir}
OutputBaseFilename=NOXToolkit-Patch-v{#AppVersion}-win-x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel1=Welcome to NOX Toolkit Patch v{#AppVersion}
WelcomeLabel2=This lightweight patch (~1 MB) will update your existing NOX Toolkit installation to v{#AppVersion} while keeping all your profiles, OSD layouts, and network history intact.

[Files]
Source: "{#SourceDir}\NOXToolkit.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\NOXToolkit.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\NOXtuner.Core.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\NOXToolkit.deps.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\NOXToolkit.runtimeconfig.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\NOXAgent.exe"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#SourceDir}\NOXToolkitRust.exe"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Run]
Filename: "{app}\NOXToolkit.exe"; Description: "Launch NOX Toolkit v{#AppVersion}"; Flags: nowait postinstall skipifsilent runascurrentuser

[Code]
function NextButtonClick(CurPageID: Integer): Boolean;
var
  TargetDir: String;
begin
  Result := True;
  if CurPageID = wpSelectDir then
  begin
    TargetDir := WizardDirValue;
    if not FileExists(TargetDir + '\NOXToolkit.exe') then
    begin
      MsgBox('NOX Toolkit is not installed in:' + #13#10 + TargetDir + #13#10#13#10 +
             'Please select your existing NOX Toolkit folder, or download the full NOXToolkit-Setup-win-x64.exe installer for a first-time install.',
             mbError, MB_OK);
      Result := False;
      Exit;
    end;
    if not FileExists(TargetDir + '\coreclr.dll') then
    begin
      MsgBox('Your existing NOX Toolkit install uses the older single-file layout (v2.8.1 or earlier).' + #13#10#13#10 +
             'Please install the full NOXToolkit-Setup-win-x64.exe once to upgrade to the modular layout — every update after that will use tiny ~1 MB patches!',
             mbInformation, MB_OK);
      Result := False;
      Exit;
    end;
  end;
end;
