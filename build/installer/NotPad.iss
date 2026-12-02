; Inno Setup script for NotPad.
;
; Compiled by build/build-windows.ps1, which supplies AppVersion, SourceDir and OutputDir on the
; command line. The three #ifndef blocks below only exist so the script can also be opened in the
; Inno Setup IDE without those definitions.
;
; THE UNINSTALLER MUST NOT DELETE %APPDATA%\NotPad. That folder holds the user's notes,
; screenshots and recordings, and the product's central promise is that they survive until the
; user deletes them from the application. There is deliberately no [UninstallDelete] section.

#define AppName "NotPad"
#define AppExe  "NotPad.exe"

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#ifndef SourceDir
  #define SourceDir "..\..\artifacts\win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\..\artifacts"
#endif

[Setup]
AppId={{7C4E0A2E-6B41-4C2E-9C1B-2B7A6D4E8F31}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=NotPad
DefaultDirName={autopf}\NotPad
DefaultGroupName={#AppName}
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
OutputDir={#OutputDir}
OutputBaseFilename=NotPad-{#AppVersion}-setup
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
WizardStyle=modern
LicenseFile=LICENSE.txt
DisableProgramGroupPage=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}";        Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}";  Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"
Name: "associate";   Description: "Open .nxrec recordings with NotPad"; GroupDescription: "File associations:"

[InstallDelete]
; The executable was renamed; the old one must not linger beside the new one.
Type: files; Name: "{app}\NotpadExtra.exe"
; The MCP server is no longer shipped; an upgrade over a build that had it must not leave it runnable.
Type: filesandordirs; Name: "{app}\mcp"

[Registry]
; The file association's ProgId was renamed; the old key is removed so .nxrec does not point at a ghost.
Root: HKA; Subkey: "Software\Classes\NotpadExtra.Recording"; Flags: deletekey dontcreatekey; Tasks: associate
Root: HKA; Subkey: "Software\Classes\.nxrec";                                  ValueType: string; ValueName: ""; ValueData: "NotPad.Recording"; Flags: uninsdeletevalue; Tasks: associate
Root: HKA; Subkey: "Software\Classes\NotPad.Recording";                   ValueType: string; ValueName: ""; ValueData: "NotPad Recording"; Flags: uninsdeletekey; Tasks: associate
Root: HKA; Subkey: "Software\Classes\NotPad.Recording\DefaultIcon";       ValueType: string; ValueName: ""; ValueData: "{app}\{#AppExe},0"; Tasks: associate
Root: HKA; Subkey: "Software\Classes\NotPad.Recording\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""; Tasks: associate

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[Code]
var
  DataDirPage: TInputDirWizardPage;

function DefaultDataDir(): String;
begin
  Result := ExpandConstant('{userappdata}\NotPad');
end;

procedure InitializeWizard();
begin
  DataDirPage := CreateInputDirPage(wpSelectDir,
    'Where should NotPad keep your data?',
    'Notes, screenshots and recordings live in one folder.',
    'Choose the folder, then click Next. Pick a drive with room for screen recordings. ' +
    'You can move it later from File > Move Data Folder.',
    False, '');
  DataDirPage.Add('');
  DataDirPage.Values[0] := DefaultDataDir();
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Chosen, DefaultDir: String;
begin
  if CurStep = ssPostInstall then
  begin
    DefaultDir := DefaultDataDir();
    Chosen := DataDirPage.Values[0];
    ForceDirectories(DefaultDir);
    ForceDirectories(Chosen);
    // The pointer file is what the application reads at start. When an older install already
    // holds data in the default folder and a different folder was chosen, the move-from file makes
    // the application carry everything across on its first start, with nothing open.
    if CompareText(Chosen, DefaultDir) <> 0 then
    begin
      SaveStringToFile(DefaultDir + '\data-location.txt', Chosen, False);
      if FileExists(DefaultDir + '\notpad.db') then
        SaveStringToFile(DefaultDir + '\data-move-from.txt', DefaultDir, False);
    end
    else if FileExists(DefaultDir + '\data-location.txt') then
      DeleteFile(DefaultDir + '\data-location.txt');
  end;
end;

[Messages]
; Stated in the wizard so that "my notes are still there" is not a surprise either way.
FinishedLabel=Setup has installed {#AppName} on your computer.%n%nYour notes, screenshots and recordings are stored in %APPDATA%\NotPad and are kept there until you delete them from inside the application. Uninstalling does not remove them.
