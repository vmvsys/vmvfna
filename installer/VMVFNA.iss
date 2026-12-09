; VMVFNA installer (Inno Setup 6). Built by scripts/installer.ps1, which supplies the three definitions below.
#ifndef BuildNumber
  #error BuildNumber (DDMMYYHHmm) is required
#endif
#ifndef NumericVersion
  #error NumericVersion is required
#endif
#ifndef SourceDir
  #error SourceDir (folder with VMVFNA.exe) is required
#endif

; "x64compatible" (also installs on Windows on ARM under emulation) or "arm64" for the native ARM64 build.
#ifndef Arch
  #define Arch "x64compatible"
#endif
#ifndef Suffix
  #define Suffix ""
#endif

; The short name stays the name of files, folders and shortcuts, so that an upgrade replaces the earlier version.
#define Name "VMVFNA"
#define Title "Field Network Assistant"
#define Publisher "VMV Systems"
#define Website "https://vmvsys.net"
#define Contact "max@vmvsys.net"

[Setup]
AppId={{7B1F4E0A-5C2D-4A8B-9E36-2D6A1C0F8B54}
AppName={#Title}
AppVersion={#BuildNumber}
AppVerName={#Title} ({#Name}) {#BuildNumber}
AppPublisher={#Publisher}
AppPublisherURL={#Website}
AppSupportURL={#Website}
AppContact={#Contact}
AppCopyright=© 2026 {#Publisher}
VersionInfoVersion={#NumericVersion}
VersionInfoCompany={#Publisher}
VersionInfoCopyright=© 2026 {#Publisher}
VersionInfoDescription={#Title} ({#Name}) Setup
VersionInfoProductName={#Title}
VersionInfoProductTextVersion={#BuildNumber}
DefaultDirName={autopf}\{#Name}
DefaultGroupName={#Name}
DisableProgramGroupPage=yes
UninstallDisplayName={#Title} ({#Name})
UninstallDisplayIcon={app}\{#Name}.exe
OutputBaseFilename={#Name}-Setup-{#BuildNumber}{#Suffix}
SetupIconFile=..\src\FieldNetworkAssistant.App\Assets\app.ico
; Program Files is writable by administrators only, which also protects the elevated helper (the same file).
PrivilegesRequired=admin
ArchitecturesAllowed={#Arch}
ArchitecturesInstallIn64BitMode={#Arch}
MinVersion=10.0.19041
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
AppMutex=Local\{#Name}.SingleInstance
CloseApplications=yes
RestartApplications=no
; Setup follows the Windows display language: Russian on Russian Windows, English (the first entry) otherwise.
ShowLanguageDialog=no
LanguageDetectionMethod=uilanguage

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\{#Name}.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\docs\ru.md"; DestDir: "{app}"; DestName: "README.ru.md"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#Name}"; Filename: "{app}\{#Name}.exe"
Name: "{autodesktop}\{#Name}"; Filename: "{app}\{#Name}.exe"; Tasks: desktopicon

[Registry]
; Created by the application only when the user enables "open at sign-in"; removed with the program.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#Name}"; Flags: dontcreatekey uninsdeletevalue

[Run]
Filename: "{app}\{#Name}.exe"; Description: "{cm:LaunchProgram,{#Name}}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
; Removes the IP addresses the application added, and nothing else, before the program is deleted.
Filename: "{app}\{#Name}.exe"; Parameters: "--cleanup --quiet"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveAddedAddresses"

[UninstallDelete]
; Machine-wide registry of added addresses and the helper log. Per-user settings and device lists are kept.
Type: filesandordirs; Name: "{commonappdata}\{#Name}"
