; PhoneBox for Windows: a per-user installer (no administrator needed) built by tools/make-windows-installer.ps1.
;
; It installs into %LOCALAPPDATA%\PhoneBox\app, the folder the agent's own updater and scripts\install.ps1 use
; (AppPaths.InstallDir), so a copy installed here updates itself from the GitHub release like any other install. The folder
; is fixed on purpose (no folder page): the updater only replaces an agent that runs from it.
; Settings (%APPDATA%\PhoneBox) and the log are kept when PhoneBox is uninstalled, as scripts\uninstall.ps1 does without -Purge.
;
; Needs Inno Setup 6.3 or later (ArchitecturesAllowed=x64compatible). Defines passed with /D:
;   AppVersion     the release version, e.g. 0.9.28
;   SourceExe      the published PhoneBoxAgent.exe (signed, when the release signs it)
;   SourceNotices  THIRD-PARTY-NOTICES.txt
;   OutDir         where PhoneBox-<version>-win-x64-setup.exe is written

#ifndef AppVersion
  #error Pass /DAppVersion=x.y.z
#endif
#ifndef SourceExe
  #error Pass /DSourceExe=path\to\PhoneBoxAgent.exe
#endif
#ifndef SourceNotices
  #error Pass /DSourceNotices=path\to\THIRD-PARTY-NOTICES.txt
#endif
#ifndef OutDir
  #define OutDir "."
#endif

[Setup]
; never change: it is how a later installer recognises (and upgrades) this one
AppId={{F4854D0A-0000-4AB6-A333-D4E0280DCB74}
AppName=PhoneBox
AppVersion={#AppVersion}
AppVerName=PhoneBox {#AppVersion}
AppPublisher=PhoneBox
AppPublisherURL=https://github.com/suarez1997francisco-cloud/phonebox
AppSupportURL=https://github.com/suarez1997francisco-cloud/phonebox/issues
AppUpdatesURL=https://github.com/suarez1997francisco-cloud/phonebox/releases
DefaultDirName={localappdata}\PhoneBox\app
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutDir}
OutputBaseFilename=PhoneBox-{#AppVersion}-win-x64-setup
SetupIconFile=..\..\agent\PhoneBox.Agent\phonebox.ico
UninstallDisplayIcon={app}\PhoneBoxAgent.exe
UninstallDisplayName=PhoneBox
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; Spanish on a Spanish Windows, English elsewhere, without asking
ShowLanguageDialog=no
LanguageDetectionMethod=uilanguage
; the agent is stopped by hand (see [Code]); the Restart Manager would ask the user to close it
; Setup restores the last install's tasks over /TASKS, so a task could never be unticked from the command line
UsePreviousTasks=no
CloseApplications=no
RestartApplications=no

[Languages]
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
es.Autostart=Abrir PhoneBox al iniciar Windows
en.Autostart=Start PhoneBox with Windows
es.Wifi=Dejar que el celular se conecte por Wi-Fi (abre el firewall en redes privadas; pide permiso una vez)
en.Wifi=Let the phone connect over Wi-Fi (opens the firewall on private networks; asks for permission once)
es.PrivateNet=Marcar mi red como privada (red de casa: sin esto Windows bloquea al celular)
en.PrivateNet=Mark my network as private (a home network: without it Windows blocks the phone)
es.StartNow=Abrir PhoneBox y vincular el celular
en.StartNow=Start PhoneBox and pair the phone
es.FirewallStatus=Abriendo el firewall para el celular...
en.FirewallStatus=Opening the firewall for the phone...

[Tasks]
; ticked by default: installing is the moment to set everything up, so the phone just connects afterwards
Name: "autostart"; Description: "{cm:Autostart}"
Name: "wifi"; Description: "{cm:Wifi}"
Name: "wifi\privatenet"; Description: "{cm:PrivateNet}"

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceNotices}"; DestDir: "{app}"; Flags: ignoreversion
Source: "permitir-red.ps1"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
; the same shortcuts scripts\install.ps1 and the tray menu make, so they recognise each other
Name: "{userprograms}\PhoneBox"; Filename: "{app}\PhoneBoxAgent.exe"; WorkingDir: "{app}"; Comment: "PhoneBox agent"
Name: "{userprograms}\PhoneBox - Vincular celular"; Filename: "{app}\PhoneBoxAgent.exe"; Parameters: "--modo-conectar"; WorkingDir: "{app}"; Comment: "Muestra el código para conectar el celular por Wi-Fi"
Name: "{userstartup}\PhoneBox"; Filename: "{app}\PhoneBoxAgent.exe"; WorkingDir: "{app}"; Comment: "PhoneBox agent"; Tasks: autostart

[Run]
; one administrator prompt for the firewall (and the network type); the rest of the install needs none
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\permitir-red.ps1"" -Exe ""{app}\PhoneBoxAgent.exe"" -PrivateNetwork"; Verb: "runas"; Flags: shellexec waituntilterminated runhidden; StatusMsg: "{cm:FirewallStatus}"; Tasks: wifi\privatenet
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\permitir-red.ps1"" -Exe ""{app}\PhoneBoxAgent.exe"""; Verb: "runas"; Flags: shellexec waituntilterminated runhidden; StatusMsg: "{cm:FirewallStatus}"; Tasks: wifi and not wifi\privatenet
; --modo-conectar: Wi-Fi on and the pairing dialog (QR for the phone app + six-digit code) opens in the browser
Filename: "{app}\PhoneBoxAgent.exe"; Parameters: "--modo-conectar"; WorkingDir: "{app}"; Description: "{cm:StartNow}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\permitir-red.ps1"" -Exe ""{app}\PhoneBoxAgent.exe"" -Remove"; Verb: "runas"; Flags: shellexec waituntilterminated runhidden; RunOnceId: "PhoneBoxFirewall"

[UninstallDelete]
; the whole app folder is ours: what the updater leaves behind (*.old, downloads) goes too
Type: filesandordirs; Name: "{app}"
; also the Start-with-Windows shortcut the tray menu may have added after install
Type: files; Name: "{userstartup}\PhoneBox.lnk"

[Code]
procedure StopAgent(MayElevate: Boolean);
var
  Code: Integer;
begin
  { a running agent holds PhoneBoxAgent.exe; 128 means it was not running, which is fine }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM PhoneBoxAgent.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  { 1: access denied, an agent started as administrator (an old .bat did that): stopped with one elevated taskkill,
    or replacing its file fails with "DeleteFile: code 5" }
  if (Code = 1) and MayElevate then
  begin
    ShellExec('runas', ExpandConstant('{sys}\taskkill.exe'), '/F /IM PhoneBoxAgent.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Sleep(1000);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  // /DIR could point the app folder anywhere, and uninstalling deletes it: only the folder the agent updates itself in is accepted
  if CompareText(ExpandConstant('{app}'), ExpandConstant('{localappdata}\PhoneBox\app')) <> 0 then
  begin
    Result := 'PhoneBox installs only into ' + ExpandConstant('{localappdata}\PhoneBox\app') + ' (the folder it updates itself in).';
    Exit;
  end;
  StopAgent(not WizardSilent);
  Result := '';
end;

var
  AutostartPreselected: Boolean;

procedure CurPageChanged(CurPageID: Integer);
begin
  { a Start-with-Windows shortcut that is already there (made by the installer or by the tray menu) keeps its box ticked, once.
    Not in a silent run: Setup passes the tasks page there too, and this would undo an explicit /TASKS=!autostart }
  if (CurPageID = wpSelectTasks) and not AutostartPreselected and not WizardSilent then
  begin
    AutostartPreselected := True;
    if FileExists(ExpandConstant('{userstartup}\PhoneBox.lnk')) then WizardSelectTasks('autostart');
  end;
end;

function KeepAutostart: Boolean;
begin
  // A silent install with neither /TASKS nor /MERGETASKS says nothing about it, so a shortcut that is already there stays.
  // Otherwise the box in the wizard (ticked from the start when the shortcut exists, see CurPageChanged) or the switch decides.
  if WizardSilent and (ExpandConstant('{param:TASKS|}') = '') and (ExpandConstant('{param:MERGETASKS|}') = '') then Result := True
  else Result := WizardIsTaskSelected('autostart');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  // installing with "Start PhoneBox with Windows" unticked leaves no Startup shortcut, so unticking it on an upgrade turns it off
  if CurStep = ssInstall then
  begin
    Log('autostart kept: ' + IntToStr(Ord(KeepAutostart)) + ', task selected: ' + IntToStr(Ord(WizardIsTaskSelected('autostart'))));
    if not KeepAutostart then DeleteFile(ExpandConstant('{userstartup}\PhoneBox.lnk'));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then StopAgent(not UninstallSilent);
end;
