#define MyAppName "Smart Waste Segregation AI & RL Host"
#define MyAppVersion "1.2.0"
#define MyAppPublisher "PRPWA Smart Waste Project"
#define MyAppExeName "LiveCamHost.exe"

[Setup]
AppId={{8F9B3C12-4A7D-4C2B-9E81-5A3D21F7409B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\SmartWasteAI
DefaultGroupName=Smart Waste AI
DisableProgramGroupPage=yes
PrivilegesRequired=admin
OutputDir=..\dist
OutputBaseFilename=SmartWasteSetup
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "ch343driver"; Description: "Install ESP32-S3 USB CH343 Driver (offline, recommended)"; GroupDescription: "Hardware & Connectivity:"
Name: "firewallrule"; Description: "Allow Windows Firewall port 1988 for Local Dashboard server"; GroupDescription: "Hardware & Connectivity:"
Name: "copysource"; Description: "Also copy full editable source code & Edge Impulse archives to {app}\source"; GroupDescription: "Developer & Training Options:"; Flags: unchecked
Name: "installgit"; Description: "Install Git for Windows if missing (needed only to push new RL episodes back to Git)"; GroupDescription: "Developer & Training Options:"; Flags: unchecked

[Files]
; Self-contained .NET 10 win-x64 application, native CNN DLLs, wwwroot, firmware & seeded shared-rl dataset
Source: "..\installer-staging\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Signed offline WCH CH343 USB-to-Serial driver
Source: "..\drivers\ch343\*"; DestDir: "{app}\drivers\ch343"; Flags: ignoreversion recursesubdirs createallsubdirs
; Optional full source + Edge Impulse trained zip datasets
Source: "..\installer-staging\source\*"; DestDir: "{app}\source"; Tasks: copysource; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Smart Waste AI Host"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{sys}\pnputil.exe"; Parameters: "/add-driver ""{app}\drivers\ch343\CH343SER.INF"" /install"; Flags: runhidden waituntilterminated; Tasks: ch343driver; StatusMsg: "Installing WCH CH343 USB-Serial driver for ESP32-S3..."
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""SmartWaste AI Host"""; Flags: runhidden waituntilterminated; Tasks: firewallrule
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""SmartWaste AI Host"" dir=in action=allow protocol=TCP localport=1988"; Flags: runhidden waituntilterminated; Tasks: firewallrule; StatusMsg: "Configuring Windows Firewall rule for port 1988..."
Filename: "{cmd}"; Parameters: "/c where git >nul 2>nul || winget install --exact --id Git.Git --silent --accept-package-agreements --accept-source-agreements"; Flags: waituntilterminated; Tasks: installgit; StatusMsg: "Checking / installing Git for Windows..."
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""SmartWaste AI Host"""; Flags: runhidden; RunOnceId: "RemoveFirewallRule"
