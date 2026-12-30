; CertiLab Professional Windows Installer (Inno Setup 6.3+)
; License: Inno Setup License (free for commercial & educational use)
; Build example:
;   ISCC.exe /DMyAppVersion=2.0.0 /DStageDir=..\Release\_inno_stage Installer\CertiLab.iss

#ifndef MyAppVersion
  #define MyAppVersion "2.0.0"
#endif

#ifndef StageDir
  #define StageDir "..\Release\_inno_stage"
#endif

#ifndef OutputDirPath
  #define OutputDirPath "..\Release"
#endif

#define MyAppName "CertiLab"
#define MyAppPublisher "CertiLab"
#define MyAppURL "https://excel-practice-lms.vercel.app"
#define MyAppExeName "MosPractice.Desktop.exe"

[Setup]
AppId={{8D6B4F1C-5E2A-4D79-9B31-7A1E4C8F2026}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/tai-add-in
AppUpdatesURL={#MyAppURL}/tai-add-in
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
LicenseFile=LICENSE-CertiLab.txt
OutputDir={#OutputDirPath}
OutputBaseFilename=CertiLab-Setup
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=auto
UninstallDisplayName={#MyAppName} v{#MyAppVersion}
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=certilab.ico
VersionInfoVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=CertiLab Setup - MOS Practice & Exam Simulation Platform
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
ShowLanguageDialog=yes
UsePreviousLanguage=yes
UsePreviousAppDir=yes
CloseApplications=yes
RestartApplications=no
SetupLogging=yes

[Languages]
Name: "vi"; MessagesFile: "compiler:Default.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Messages]
vi.WelcomeLabel1=Chào mừng bạn đến với trình cài đặt [name]
vi.WelcomeLabel2=Trình cài đặt sẽ cài đặt [name/ver] lên máy tính của bạn.%n%nHỗ trợ đầy đủ 3 môn MOS: Excel (MO-210), Word (MO-110), PowerPoint (MO-310).%n%nBạn nên đóng các ứng dụng Office trước khi tiếp tục.
vi.ButtonNext=&Tiếp tục >
vi.ButtonBack=< &Quay lại
vi.ButtonInstall=&Cài đặt
vi.ButtonCancel=Hủy
vi.ButtonFinish=&Hoàn tất
vi.FinishedHeadingLabel=Hoàn tất cài đặt [name]
vi.FinishedLabelNoIcons=Đã cài đặt [name] thành công lên máy tính của bạn.
vi.FinishedLabel=Đã cài đặt [name] thành công. Bạn có thể mở ứng dụng từ lối tắt trên màn hình hoặc Start Menu.
vi.SetupWindowTitle=Cài đặt - %1
vi.UninstallAppTitle=Gỡ cài đặt %1
vi.UninstallAppFullTitle=Gỡ cài đặt %1

[CustomMessages]
vi.CompApp=Ứng dụng CertiLab Desktop (Word · Excel · PowerPoint)
vi.CompExcelAddIn=Tiện ích mở rộng Excel-DNA (tab Practice trong Excel)
vi.TaskDesktopIcon=Tạo biểu tượng trên màn hình chính (Desktop)
vi.TaskStartMenu=Tạo lối tắt trong Start Menu
vi.LaunchApp=Mở CertiLab
vi.OfficeMissingTitle=Chưa phát hiện Microsoft Office
vi.OfficeMissingBody=Trình cài đặt chưa tìm thấy Microsoft Excel, Word hoặc PowerPoint trên máy.%n%nBạn vẫn có thể cài CertiLab ngay bây giờ, nhưng cần cài Microsoft Office (2016/2019/2021/365) để làm bài trực tiếp.
vi.WebView2MissingBody=Máy tính chưa có Microsoft Edge WebView2 Runtime. CertiLab có thể mở bằng giao diện dự phòng, hoặc bạn có thể cho phép tải và cài đặt WebView2 Runtime chính thức từ Microsoft.
vi.InstallingPrereqs=Đang kiểm tra và cài đặt thành phần bổ trợ (WebView2 / .NET 8 cho Excel Add-in)...
vi.AppRunningMsg=CertiLab đang chạy. Vui lòng đóng CertiLab (hoặc bấm OK để chờ/thử lại) trước khi tiếp tục cài đặt.
vi.ExcelRunningMsg=Microsoft Excel đang mở. Vui lòng lưu tệp và đóng Excel trước khi cài đặt tiện ích mở rộng Excel, hoặc bỏ chọn thành phần Excel-DNA để tiếp tục ngay.
vi.KeepDataQuestion=Bạn có muốn GIỮ LẠI dữ liệu học tập, bài làm và lịch sử thi (%LOCALAPPDATA%\CertiLab)?%n%n• Chọn YES (Khuyên dùng) để giữ nguyên toàn bộ dữ liệu.%n• Chọn NO để xóa sạch dữ liệu cá nhân.

en.CompApp=CertiLab Desktop Application (Word · Excel · PowerPoint)
en.CompExcelAddIn=Excel-DNA Add-in (Practice tab in Excel)
en.TaskDesktopIcon=Create a Desktop shortcut
en.TaskStartMenu=Create Start Menu shortcuts
en.LaunchApp=Launch CertiLab
en.OfficeMissingTitle=Microsoft Office Not Detected
en.OfficeMissingBody=Setup did not detect Microsoft Excel, Word, or PowerPoint on this computer.%n%nYou can still install CertiLab now, but Microsoft Office (2016/2019/2021/365) is required to run practice exams.
en.WebView2MissingBody=Microsoft Edge WebView2 Runtime is not installed. CertiLab will still launch with a fallback UI, or Setup can download and install the official WebView2 Runtime from Microsoft.
en.InstallingPrereqs=Checking and installing runtime prerequisites (WebView2 / .NET 8 for Excel Add-in)...
en.AppRunningMsg=CertiLab is currently running. Please close CertiLab before continuing.
en.ExcelRunningMsg=Microsoft Excel is currently running. Please save your work and close Excel before installing the Excel add-in, or uncheck the Excel-DNA component to continue immediately.
en.KeepDataQuestion=Do you want to KEEP your study data, saved exams, and history (%LOCALAPPDATA%\CertiLab)?%n%n• Click YES (Recommended) to keep all data.%n• Click NO to permanently delete personal data.

[Components]
Name: "app"; Description: "{cm:CompApp}"; Types: full compact custom; Flags: fixed
Name: "excel_addin"; Description: "{cm:CompExcelAddIn}"; Types: full

[Tasks]
Name: "desktopicon"; Description: "{cm:TaskDesktopIcon}"; GroupDescription: "Shortcuts:"
Name: "startmenu"; Description: "{cm:TaskStartMenu}"; GroupDescription: "Shortcuts:"; Flags: checkedonce

[Files]
Source: "Ensure-Prereqs.ps1"; Flags: dontcopy
Source: "{#StageDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: app; Excludes: "MosPractice32.xll,MosPractice64.xll,MosPractice.xll"
Source: "{#StageDir}\MosPractice64.xll"; DestDir: "{app}"; DestName: "CertiLab.xll"; Flags: ignoreversion skipifsourcedoesntexist; Components: excel_addin; Check: IsOffice64Bit
Source: "{#StageDir}\MosPractice32.xll"; DestDir: "{app}"; DestName: "CertiLab.xll"; Flags: ignoreversion skipifsourcedoesntexist; Components: excel_addin; Check: not IsOffice64Bit

[Icons]
Name: "{autoprograms}\{#MyAppName}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: startmenu
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Protocol certilab:// (and backward-compatible mospractice://)
Root: HKA; Subkey: "Software\Classes\certilab"; ValueType: string; ValueName: ""; ValueData: "URL:CertiLab Protocol"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\certilab"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\certilab\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"",0"
Root: HKA; Subkey: "Software\Classes\certilab\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""--uri"" ""%1"""

Root: HKA; Subkey: "Software\Classes\mospractice"; ValueType: string; ValueName: ""; ValueData: "URL:CertiLab Legacy Protocol"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\mospractice"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\mospractice\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""--uri"" ""%1"""

; File associations: .certilab (and legacy .mospractice / .expractice)
Root: HKA; Subkey: "Software\Classes\.certilab"; ValueType: string; ValueName: ""; ValueData: "CertiLab.Package"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\.mospractice"; ValueType: string; ValueName: ""; ValueData: "CertiLab.Package"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\.expractice"; ValueType: string; ValueName: ""; ValueData: "CertiLab.Package"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\CertiLab.Package"; ValueType: string; ValueName: ""; ValueData: "CertiLab Exam Package"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\CertiLab.Package\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"",0"
Root: HKA; Subkey: "Software\Classes\CertiLab.Package\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""

; Trusted Locations for Excel add-in
Root: HKCU; Subkey: "Software\Microsoft\Office\16.0\Excel\Security\Trusted Locations\CertiLab"; ValueType: string; ValueName: "Path"; ValueData: "{app}\"; Components: excel_addin; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Office\16.0\Excel\Security\Trusted Locations\CertiLab"; ValueType: dword; ValueName: "AllowSubfolders"; ValueData: 1; Components: excel_addin
Root: HKCU; Subkey: "Software\Microsoft\Office\16.0\Excel\Security\Trusted Locations\CertiLab"; ValueType: string; ValueName: "Description"; ValueData: "CertiLab Excel Add-in"; Components: excel_addin

[Run]
; Unchecked by default so silent installs & normal installs never auto-launch unexpectedly
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent unchecked

[Code]
var
  UpdateParentPid: Integer;
  UpdateExpectedVer: String;

function IsWebView2Installed: Boolean;
var
  Ver: String;
begin
  Result :=
    (RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Ver) and (Ver <> '') and (Ver <> '0.0.0.0')) or
    (RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Ver) and (Ver <> '') and (Ver <> '0.0.0.0')) or
    (RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Ver) and (Ver <> '') and (Ver <> '0.0.0.0'));
end;

function IsOfficeInstalled: Boolean;
var
  P: String;
begin
  Result :=
    RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\excel.exe', '', P) or
    RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\winword.exe', '', P) or
    RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\powerpnt.exe', '', P) or
    RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\excel.exe', '', P) or
    RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\winword.exe', '', P) or
    RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\powerpnt.exe', '', P) or
    RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\App Paths\excel.exe', '', P);
end;

function IsOffice64Bit: Boolean;
var
  Bitness: String;
begin
  if not IsWin64 then
  begin
    Result := False;
    Exit;
  end;

  Result := True;
  if RegQueryStringValue(HKLM64, 'SOFTWARE\Microsoft\Office\ClickToRun\Configuration', 'Platform', Bitness) and (Bitness <> '') then
    Result := (CompareText(Bitness, 'x64') = 0)
  else if RegQueryStringValue(HKLM32, 'SOFTWARE\Microsoft\Office\ClickToRun\Configuration', 'Platform', Bitness) and (Bitness <> '') then
    Result := (CompareText(Bitness, 'x64') = 0)
  else if RegQueryStringValue(HKLM64, 'SOFTWARE\Microsoft\Office\16.0\Outlook', 'Bitness', Bitness) and (Bitness <> '') then
    Result := (CompareText(Bitness, 'x64') = 0)
  else if RegQueryStringValue(HKLM32, 'SOFTWARE\Microsoft\Office\16.0\Outlook', 'Bitness', Bitness) and (Bitness <> '') then
    Result := (CompareText(Bitness, 'x64') = 0)
  else if FileExists(ExpandConstant('{commonpf64}\Microsoft Office\root\Office16\EXCEL.EXE')) or
          FileExists(ExpandConstant('{commonpf64}\Microsoft Office\Office16\EXCEL.EXE')) then
    Result := True
  else if FileExists(ExpandConstant('{commonpf32}\Microsoft Office\root\Office16\EXCEL.EXE')) or
          FileExists(ExpandConstant('{commonpf32}\Microsoft Office\Office16\EXCEL.EXE')) then
    Result := False;
end;

function HasVersion8Subdir(const ParentDir: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if not DirExists(ParentDir) then
    Exit;
  if FindFirst(ParentDir + '\8.*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          Result := True;
          Break;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function IsNet8DesktopRuntimeInstalled(const For64BitOffice: Boolean): Boolean;
begin
  if For64BitOffice then
  begin
    Result :=
      (IsWin64 and HasVersion8Subdir(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App'))) or
      (RegValueExists(HKCU, 'Environment', 'DOTNET_ROOT') and HasVersion8Subdir(ExpandConstant('{localappdata}\CertiLab\dotnet\shared\Microsoft.WindowsDesktop.App')));
  end
  else
  begin
    Result :=
      HasVersion8Subdir(ExpandConstant('{commonpf32}\dotnet\shared\Microsoft.WindowsDesktop.App')) or
      (RegValueExists(HKCU, 'Environment', 'DOTNET_ROOT(x86)') and HasVersion8Subdir(ExpandConstant('{localappdata}\CertiLab\dotnet-x86\shared\Microsoft.WindowsDesktop.App')));
  end;
end;

function IsProcessRunning(const ExeName: String): Boolean;
var
  ResultCode: Integer;
begin
  ResultCode := 1;
  if Exec(ExpandConstant('{cmd}'), '/C tasklist /FI "IMAGENAME eq ' + ExeName + '" | find /I "' + ExeName + '" >nul', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := (ResultCode = 0)
  else
    Result := False;
end;

function IsOurXllEntry(const Val: String): Boolean;
var
  L: String;
begin
  L := LowerCase(Val);
  Result :=
    (Pos('certilab.xll', L) > 0) or
    (Pos('mospractice.xll', L) > 0) or
    (Pos('mospractice64.xll', L) > 0) or
    (Pos('mospractice32.xll', L) > 0) or
    (Pos('excelpractice.xll', L) > 0);
end;

function ExcelOpenSlotName(const Index: Integer): String;
begin
  if Index = 0 then
    Result := 'OPEN'
  else
    Result := 'OPEN' + IntToStr(Index);
end;

procedure UpdateExcelOpenRegistry(const OfficeVer, AddXllPath: String; const CreateIfMissing: Boolean);
var
  OptKey, Slot, Val: String;
  Kept: TArrayOfString;
  KeptCount, I: Integer;
begin
  OptKey := 'Software\Microsoft\Office\' + OfficeVer + '\Excel\Options';
  if (not CreateIfMissing) and (not RegKeyExists(HKCU, OptKey)) then
    Exit;

  SetArrayLength(Kept, 32);
  KeptCount := 0;
  for I := 0 to 20 do
  begin
    Slot := ExcelOpenSlotName(I);
    if RegQueryStringValue(HKCU, OptKey, Slot, Val) then
    begin
      if (Val <> '') and (not IsOurXllEntry(Val)) and (KeptCount < 30) then
      begin
        Kept[KeptCount] := Val;
        KeptCount := KeptCount + 1;
      end;
      RegDeleteValue(HKCU, OptKey, Slot);
    end;
  end;

  for I := 0 to KeptCount - 1 do
  begin
    RegWriteStringValue(HKCU, OptKey, ExcelOpenSlotName(I), Kept[I]);
  end;

  if AddXllPath <> '' then
  begin
    RegWriteStringValue(HKCU, OptKey, ExcelOpenSlotName(KeptCount), '/R "' + AddXllPath + '"');
  end;
end;

procedure RegisterExcelAddIn;
var
  XllPath: String;
begin
  XllPath := ExpandConstant('{app}\CertiLab.xll');
  if WizardIsComponentSelected('excel_addin') and FileExists(XllPath) then
  begin
    UpdateExcelOpenRegistry('16.0', XllPath, True);
    UpdateExcelOpenRegistry('15.0', XllPath, False);
    UpdateExcelOpenRegistry('14.0', XllPath, False);
  end
  else
  begin
    // Clean any stale legacy OPEN entries if user deselected excel_addin during upgrade
    UpdateExcelOpenRegistry('16.0', '', False);
    UpdateExcelOpenRegistry('15.0', '', False);
    UpdateExcelOpenRegistry('14.0', '', False);
  end;
end;

procedure UnregisterExcelAddIn;
begin
  UpdateExcelOpenRegistry('16.0', '', False);
  UpdateExcelOpenRegistry('15.0', '', False);
  UpdateExcelOpenRegistry('14.0', '', False);
end;

procedure CleanupLegacyRegistrations;
var
  OldAppSrv, NewDataDir, NewDataSrv: String;
  Lines: TArrayOfString;
begin
  // Preserve custom school lms-server.txt from legacy %LOCALAPPDATA%\MosPractice\App before cleaning old App binaries
  NewDataDir := ExpandConstant('{localappdata}\CertiLab');
  ForceDirectories(NewDataDir);
  NewDataSrv := NewDataDir + '\lms-server.txt';
  OldAppSrv := ExpandConstant('{localappdata}\MosPractice\App\lms-server.txt');
  if FileExists(OldAppSrv) and (not FileExists(NewDataSrv)) then
  begin
    if LoadStringsFromFile(OldAppSrv, Lines) then
      SaveStringsToFile(NewDataSrv, Lines, False);
  end;

  // Remove legacy MosPractice / ExcelPractice uninstall entries, old classes, and old desktop/start-menu shortcuts
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\MosPractice');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\ExcelPractice');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Microsoft\Office\16.0\Excel\Security\Trusted Locations\MosPractice');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Microsoft\Office\16.0\Excel\Security\Trusted Locations\LocationMosPractice');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Microsoft\Office\16.0\Excel\Security\Trusted Locations\LocationExcelPractice');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\MosPractice.Package');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\MosPractice.ExamPackage');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\ExcelPractice.Package');
  DeleteFile(ExpandConstant('{userdesktop}\MosPractice.lnk'));
  DeleteFile(ExpandConstant('{userdesktop}\ExcelPractice.lnk'));
  DelTree(ExpandConstant('{userprograms}\MosPractice'), True, True, True);

  // Remove only legacy binary folders (\App), leaving legacy user data untouched for EnsureDataMigrated()
  DelTree(ExpandConstant('{localappdata}\MosPractice\App'), True, True, True);
  DelTree(ExpandConstant('{localappdata}\ExcelPractice\App'), True, True, True);
end;

procedure WriteInitialLanguagePref;
var
  DataDir, PrefFile, LangCode: String;
begin
  DataDir := ExpandConstant('{localappdata}\CertiLab');
  ForceDirectories(DataDir);
  PrefFile := DataDir + '\install-lang.txt';
  if ActiveLanguage = 'en' then LangCode := 'en' else LangCode := 'vi';
  SaveStringToFile(PrefFile, LangCode, False);
end;

procedure EnsureRuntimePrerequisites;
var
  Office64, NeedNet8, NeedWv2: Boolean;
  ScriptPath, ArchArg, Params: String;
  ResultCode: Integer;
begin
  Office64 := IsOffice64Bit;
  NeedNet8 := WizardIsComponentSelected('excel_addin') and (not IsNet8DesktopRuntimeInstalled(Office64));
  NeedWv2 := not IsWebView2Installed;

  if NeedNet8 or NeedWv2 then
  begin
    WizardForm.StatusLabel.Caption := CustomMessage('InstallingPrereqs');
    ExtractTemporaryFile('Ensure-Prereqs.ps1');
    ScriptPath := ExpandConstant('{tmp}\Ensure-Prereqs.ps1');
    if Office64 then ArchArg := 'x64' else ArchArg := 'x86';
    Params := '-NoProfile -ExecutionPolicy Bypass -File ' + AddQuotes(ScriptPath) + ' -ExcelArch ' + ArchArg;
    if NeedNet8 then Params := Params + ' -NeedNet8';
    if NeedWv2 then Params := Params + ' -NeedWebView2';
    if IsAdminInstallMode then Params := Params + ' -IsAdmin';
    Exec('powershell.exe', Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;

  if (not IsWebView2Installed) and (not WizardSilent) then
  begin
    if MsgBox(CustomMessage('WebView2MissingBody'), mbConfirmation, MB_YESNO) = IDYES then
    begin
      ShellExec('open', 'https://go.microsoft.com/fwlink/p/?LinkId=2124703', '', '', SW_SHOWNORMAL, ewNoWait, ResultCode);
    end;
  end;
end;

procedure ParseUpdateFromFlag;
var
  I: Integer;
  Arg: String;
begin
  UpdateParentPid := 0;
  UpdateExpectedVer := '';
  for I := 1 to ParamCount do
  begin
    Arg := ParamStr(I);
    if (CompareText(Arg, '--update-from') = 0) and (I + 2 <= ParamCount) then
    begin
      UpdateParentPid := StrToIntDef(ParamStr(I + 1), 0);
      UpdateExpectedVer := ParamStr(I + 2);
      Break;
    end;
  end;
end;

function InitializeSetup: Boolean;
var
  I: Integer;
begin
  Result := True;
  ParseUpdateFromFlag;
  if UpdateParentPid > 0 then
  begin
    for I := 1 to 20 do
    begin
      if not IsProcessRunning('MosPractice.Desktop.exe') then
        Break;
      Sleep(250);
    end;
  end;
  if (not WizardSilent) and (not IsOfficeInstalled) then
  begin
    MsgBox(CustomMessage('OfficeMissingBody'), mbInformation, MB_OK);
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = wpReady) and (not WizardSilent) then
  begin
    if WizardIsComponentSelected('excel_addin') and IsProcessRunning('EXCEL.EXE') then
    begin
      if MsgBox(CustomMessage('ExcelRunningMsg'), mbConfirmation, MB_YESNO) = IDNO then
      begin
        Result := False;
        Exit;
      end;
    end;
    if IsProcessRunning('MosPractice.Desktop.exe') then
    begin
      MsgBox(CustomMessage('AppRunningMsg'), mbInformation, MB_OK);
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    CleanupLegacyRegistrations;
    RegisterExcelAddIn;
    if UpdateExpectedVer = '' then
      WriteInitialLanguagePref;
    EnsureRuntimePrerequisites;
    if (UpdateExpectedVer <> '') then
    begin
      Exec(ExpandConstant('{app}\{#MyAppExeName}'), '--home --post-update-verify ' + UpdateExpectedVer, '', SW_SHOWNORMAL, ewNoWait, ResultCode);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    UnregisterExcelAddIn;
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\CertiLab');
    if (not UninstallSilent) and DirExists(DataDir) then
    begin
      if MsgBox(CustomMessage('KeepDataQuestion'), mbConfirmation, MB_YESNO or MB_DEFBUTTON1) = IDNO then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
