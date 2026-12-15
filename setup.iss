; setup.iss - the installer people download, Onsay-Setup.exe, made by build.ps1 -Installer with Inno Setup (open source,
; from jrsoftware.org), which passes Version, App (the built app) and Splash. One installer for 32 and 64 bit Windows 7
; SP1 and later, with nothing to click once Windows has asked for admin: it shows the splash with a bar under it while
; it puts him in Program Files, installs Onsay's service (service/), which runs the abilities that need admin, adds him to
; the Start menu and the desktop, and opens him as the person who ran it. Onsay can't be used without admin.

[Setup]
; AppId names his entry in Programs and Features, Onsay_is1, the same as the old app's.
AppId=Onsay
AppName=Onsay
AppVersion={#Version}
AppPublisher=Onsay
AppPublisherURL=https://onsay.dev
DefaultDirName={autopf}\Onsay
PrivilegesRequired=admin
MinVersion=6.1sp1
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableWelcomePage=yes
DisableFinishedPage=yes
SetupIconFile=onsay.ico
UninstallDisplayIcon={app}\Onsay.exe
UninstallDisplayName=Onsay
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
OutputBaseFilename=Onsay-Setup
CloseApplications=force

[Files]
Source: "{#App}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
Source: "{#Splash}"; DestName: "splash.bmp"; Flags: dontcopy

[Icons]
Name: "{autoprograms}\Onsay"; Filename: "{app}\Onsay.exe"
Name: "{autodesktop}\Onsay"; Filename: "{app}\Onsay.exe"

[Run]
Filename: "{app}\OnsayService.exe"; Parameters: "--install"; Flags: runhidden waituntilterminated
Filename: "{app}\Onsay.exe"; Flags: nowait skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{app}\OnsayService.exe"; Parameters: "--uninstall"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveService"
Filename: "{cmd}"; Parameters: "/c taskkill /im Onsay.exe /f"; Flags: runhidden; RunOnceId: "StopOnsay"

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
// .NET Framework 4.8 comes with Windows 10 and 11, but Windows 7 and 8 need it from Microsoft. Missing it, the
// installer says so and opens where to get it.
function InitializeSetup(): Boolean;
var
  frameworkRelease: Cardinal;
  resultCode: Integer;
begin
  Result := True;
  if not (RegQueryDWordValue(HKLM, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', frameworkRelease) and (frameworkRelease >= 528040)) then
  begin
    if MsgBox('Onsay needs .NET Framework 4.8, which this computer doesn''t have yet. It comes free from Microsoft.' + #13#10#13#10 + 'Open its page now?', mbInformation, MB_YESNO) = IDYES then
      ShellExec('open', 'https://dotnet.microsoft.com/download/dotnet-framework/net48', '', '', SW_SHOWNORMAL, ewNoWait, resultCode);
    Result := False;
  end;
end;

// A running service holds its files and its abilities', so it stops before they are replaced. --install starts it again.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  resultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\net.exe'), 'stop OnsayService', '', SW_HIDE, ewWaitUntilTerminated, resultCode);
  Result := '';
end;

// The splash in place of the wizard: a borderless window the size of the picture, 560 by 340, with the progress bar
// under "Getting him ready for you".
procedure InitializeWizard();
var
  splash: TBitmapImage;
begin
  ExtractTemporaryFile('splash.bmp');
  WizardForm.BorderStyle := bsNone;
  WizardForm.ClientWidth := ScaleX(560);
  WizardForm.ClientHeight := ScaleY(340);
  WizardForm.Position := poScreenCenter;
  WizardForm.OuterNotebook.Visible := False;
  WizardForm.Bevel.Visible := False;
  splash := TBitmapImage.Create(WizardForm);
  splash.Parent := WizardForm;
  splash.SetBounds(0, 0, WizardForm.ClientWidth, WizardForm.ClientHeight);
  splash.Stretch := True;
  splash.Bitmap.LoadFromFile(ExpandConstant('{tmp}\splash.bmp'));
  WizardForm.ProgressGauge.Parent := WizardForm;
  WizardForm.ProgressGauge.SetBounds(ScaleX(216), ScaleY(230), ScaleX(192), ScaleY(6));
end;

// Every page but the installing itself is passed at once. Next is pressed by a posted message, so the press lands once
// the page has finished showing; the buttons are moved out of sight rather than hidden, since a hidden button can't be
// pressed.
procedure CurPageChanged(CurPageID: Integer);
begin
  WizardForm.BackButton.Left := -ScaleX(1000);
  WizardForm.NextButton.Left := -ScaleX(1000);
  WizardForm.CancelButton.Left := -ScaleX(1000);
  if CurPageID <> wpInstalling then
    PostMessage(WizardForm.NextButton.Handle, $00F5, 0, 0);   // BM_CLICK
end;
