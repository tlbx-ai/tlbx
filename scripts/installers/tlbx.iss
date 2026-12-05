; tlbx Windows Native Installer (Inno Setup 6)
; Supports both Administrator (System Service, survives remote reboot) and
; Standard User (Per-User autostart, no UAC required) via PrivilegesRequiredOverridesAllowed=dialog.
;
; Build invocation (from CI or local):
;   iscc /DAppVersion=12.0.0-dev /DPayloadDir=dist\win-x64 /DArchTag=win-x64 /DOutputDir=dist\installers scripts\installers\tlbx.iss

#ifndef AppVersion
  #define AppVersion "12.0.0-dev"
#endif
#ifndef PayloadDir
  #define PayloadDir "..\..\dist\win-x64"
#endif
#ifndef ArchTag
  #define ArchTag "win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\dist\installers"
#endif

[Setup]
AppId={{8D6B4F9A-5E3C-4A21-9F1B-7C02D4E91A3B}
AppName=tlbx
AppVersion={#AppVersion}
AppVerName=tlbx {#AppVersion}
AppPublisher=tlbx-ai
AppPublisherURL=https://tlbx.ai
AppSupportURL=https://github.com/tlbx-ai/tlbx/issues
DefaultDirName={autopf}\tlbx
DisableDirPage=yes
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=tlbx-setup-{#ArchTag}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible x86compatible
#if ArchTag == "win-x64"
ArchitecturesInstallIn64BitMode=x64compatible
#endif
UninstallDisplayName=tlbx
UninstallDisplayIcon={app}\tlbx.exe

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{tmp}\tlbx-payload"; Flags: ignoreversion recursesubdirs createallsubdirs

[Run]
; Delegate installation, legacy MidTerm migration, service/autostart registration, and health check to tlbx.exe setup.
Filename: "{tmp}\tlbx-payload\tlbx.exe"; Parameters: "setup --from-dir ""{tmp}\tlbx-payload"" --no-browser"; StatusMsg: "Installing tlbx service and migrating settings..."; Flags: runhidden waituntilterminated
Filename: "http://127.0.0.1:2000"; Description: "Open tlbx in browser"; Flags: shellexec postinstall nowait skipifsilent

[UninstallRun]
Filename: "{app}\tlbx.exe"; Parameters: "uninstall --yes"; RunOnceId: "TlbxUninstall"; Flags: runhidden waituntilterminated
