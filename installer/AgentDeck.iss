; One-click per-user installer. Build with scripts/Build-Installer.ps1.
; Installs to %LOCALAPPDATA%\Programs\AgentDeck (no admin), adds Start menu and
; desktop shortcuts (pin either to the taskbar), then opens AgentDeck.
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
; Optional: pass /DAppCommit=<full sha> so the installer's own name says which commit it carries.
#ifndef AppCommit
  #define AppCommit "unknown"
#endif

[Setup]
AppId={{664B9DA1-9EC4-4F83-8D34-53AB6F5FC5AF}
AppName=AgentDeck
AppVersion={#AppVersion}
AppVerName=AgentDeck {#AppVersion} ({#AppCommit})
AppPublisher=AgentDeck
AppPublisherURL=https://agentdeck-preview.pages.dev
DefaultDirName={autopf}\AgentDeck
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableWelcomePage=yes
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableFinishedPage=yes
CloseApplications=force
SetupIconFile=..\src\AgentDeck\AgentDeck.ico
UninstallDisplayIcon={app}\AgentDeck.exe
OutputDir=..\artifacts\installer
OutputBaseFilename=AgentDeck-Setup
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern

[Files]
Source: "..\publish\SecondBrain\*"; DestDir: "{app}\SecondBrain"; Flags: ignoreversion recursesubdirs
Source: "..\publish\GodsEye\*"; DestDir: "{app}\GodsEye"; Flags: ignoreversion recursesubdirs
Source: "..\publish\WorldMonitor\*"; DestDir: "{app}\WorldMonitor"; Flags: ignoreversion recursesubdirs
Source: "..\publish\Watch\*"; DestDir: "{app}\Watch"; Flags: ignoreversion recursesubdirs
Source: "..\publish\Blender\*"; DestDir: "{app}\Blender"; Flags: ignoreversion recursesubdirs
Source: "..\publish\AgentDeck.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\publish\Hermes\*"; DestDir: "{app}\Hermes"; Flags: ignoreversion recursesubdirs
Source: "..\publish\Ultron\*"; DestDir: "{app}\Ultron"; Flags: ignoreversion recursesubdirs
Source: "..\publish\Terminal\*"; DestDir: "{app}\Terminal"; Flags: ignoreversion recursesubdirs
Source: "..\publish\runtimes\*"; DestDir: "{app}\runtimes"; Flags: ignoreversion recursesubdirs
; Jarvis: Kokoro voices, the voice-server scripts and the HUD page load from beside the exe (missing voices left him silent).
Source: "..\publish\voices\bm_*.npy"; DestDir: "{app}\voices"; Flags: ignoreversion
Source: "..\publish\Voice\*"; DestDir: "{app}\Voice"; Flags: ignoreversion recursesubdirs
Source: "..\publish\Jarvis\*"; DestDir: "{app}\Jarvis"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\AgentDeck"; Filename: "{app}\AgentDeck.exe"; AppUserModelID: "AgentDeck"

[UninstallDelete]
Type: files; Name: "{autodesktop}\AgentDeck.lnk"

[Run]
Filename: "{app}\AgentDeck.exe"; Flags: nowait skipifsilent

[Code]
// The desktop shortcut is made here, not in [Icons]: a Desktop that OneDrive redirects can refuse the save
// (0x800701C0, untrusted mount point), and an [Icons] failure stops setup with an error box. The Start menu shortcut always exists.
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    try
      CreateShellLink(ExpandConstant('{autodesktop}\AgentDeck.lnk'), 'AgentDeck', ExpandConstant('{app}\AgentDeck.exe'), '', ExpandConstant('{app}'), '', 0, SW_SHOWNORMAL);
    except
      Log('Desktop shortcut skipped: ' + GetExceptionMessage);
    end;
end;
