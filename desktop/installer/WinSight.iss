; WinSight installer for Windows 11 (x64)
; Canonical mainline Inno Setup 6/7 installer script.
; Default installation directory: C:\Program Files\WinSight (64-bit Program Files).
; User data (index, settings, logs) lives under %LOCALAPPDATA%\WinSight\Data\ (or legacy NativePreview\ on upgrade).
; Disposable caches live under %LOCALAPPDATA%\WinSight\Cache\.
; Build via scripts/Build-NativeInstaller.ps1.

#ifndef PayloadDir
  #error Pass /DPayloadDir=<staged app folder>; use scripts/Build-NativeInstaller.ps1.
#endif
#ifndef FilesInclude
  #error Pass /DFilesInclude=<generated [Files] list>; use scripts/Build-NativeInstaller.ps1.
#endif
#ifndef Vendor
  #define Vendor "all"
#endif
#if Vendor == "amd"
  #define VendorLabel "AMD (Ryzen AI)"
  #define SetupBaseName "WinSight-" + AppVersion + "-x64-amd-setup"
#elif Vendor == "intel"
  #define VendorLabel "Intel (OpenVINO)"
  #define SetupBaseName "WinSight-" + AppVersion + "-x64-intel-setup"
#elif Vendor == "app-only"
  #define VendorLabel "程序增量更新 (App Only)"
  #define SetupBaseName "WinSight-" + AppVersion + "-x64-app-setup"
#else
  #define VendorLabel "全平台通用 (Shape B)"
  #define SetupBaseName "WinSight-" + AppVersion + "-x64-setup"
#endif
#ifndef AppVersion
  #define AppVersion "1.6.1"
#endif
#ifndef NumericVersion
  #define NumericVersion "1.6.1.0"
#endif
#ifndef OutputDir
  #define OutputDir "."
#endif

[Setup]
AppId={{3F8B2A64-7C1D-4E5A-9B0E-5D2C8A1F6E77}
AppName=WinSight
AppVersion={#AppVersion}
VersionInfoVersion={#NumericVersion}
AppPublisher=WinSight
AppPublisherURL=https://github.com/shawnshi/WinSight
AppSupportURL=https://github.com/shawnshi/WinSight/issues
AppUpdatesURL=https://github.com/shawnshi/WinSight/releases
DefaultDirName={autopf64}\WinSight
DefaultGroupName=WinSight
DisableProgramGroupPage=yes
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
SetupIconFile=..\..\Resources\AppIcon\WinSight.ico
UninstallDisplayName=WinSight
UninstallDisplayIcon={app}\WinSight.App.exe
OutputDir={#OutputDir}
OutputBaseFilename={#SetupBaseName}
; ONNX external weights compress to roughly 27-42% with LZMA (sampled), so no entry uses nocompression.
; ultra64 implies a 64 MiB dictionary, which is also the decompression memory needed by Setup.
Compression=lzma2/ultra64
#if Ver < EncodeVer(7, 0, 0)
LZMAUseSeparateProcess=yes
#endif
LZMANumBlockThreads=8
SolidCompression=yes
DiskSpanning=yes
DiskSliceSize=2100000000
WizardStyle=modern
SetupLogging=yes
ChangesEnvironment=yes

; Graceful process termination across active WinSight execution roles
CloseApplications=yes
CloseApplicationsFilter=WinSight.App.exe,winsight-native.exe,winsight-mcp.exe,WinSight.InferenceHost.exe,WinSight.OcrHost.exe,WinSight.WinMlHost.exe,WinSight.FoundryHost.exe
RestartApplications=no

#ifdef ExtraDiskSpace
ExtraDiskSpaceRequired={#ExtraDiskSpace}
#endif

#ifdef SignToolName
SignTool={#SignToolName}
SignedUninstaller=yes
#endif

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式 (&Desktop shortcut)"; Flags: unchecked
Name: "addtopath"; Description: "将 WinSight 工具添加至系统 PATH 环境变量 (&Add to PATH)"; Flags: unchecked

; Generated per vendor by Build-NativeInstaller.ps1: [InstallDelete] drops the per-host .NET runtime copies of
; earlier self-contained releases (all hosts now share {app}\runtime), and [Files] lists the common payload
; plus this vendor's models only; identical content is stored once (MergeDuplicateFiles keys on Source).
#include FilesInclude

[Icons]
Name: "{autoprograms}\WinSight"; Filename: "{app}\WinSight.App.exe"
Name: "{autodesktop}\WinSight"; Filename: "{app}\WinSight.App.exe"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\WinSight.App.exe"; ValueType: string; ValueData: "{app}\WinSight.App.exe"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\WinSight.App.exe"; ValueType: string; ValueName: "Path"; ValueData: "{app}"
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\winsight-native.exe"; ValueType: string; ValueData: "{app}\winsight-native.exe"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\winsight-native.exe"; ValueType: string; ValueName: "Path"; ValueData: "{app}"

[Run]
Filename: "{app}\WinSight.App.exe"; Description: "启动 WinSight (Start WinSight)"; Flags: nowait postinstall skipifsilent runascurrentuser

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  RunValue = 'WinSight';
  UserEnvKey = 'Environment';
  SystemEnvKey = 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';
  REG_SZ = 1;
  REG_EXPAND_SZ = 2;
  KEY_QUERY_VALUE = $0001;
  KEY_WOW64_64KEY = $0100;
  EVENT_MODIFY_STATE = $0002;
  ERROR_SUCCESS = 0;

type
  TRegHandle = INT_PTR;

function RegOpenKeyExW(hKey: TRegHandle; lpSubKey: string; ulOptions: Cardinal; samDesired: Cardinal; var phkResult: TRegHandle): Integer;
  external 'RegOpenKeyExW@advapi32.dll stdcall';
function RegQueryValueExW(hKey: TRegHandle; lpValueName: string; lpReserved: DWORD_PTR; var lpType: Cardinal; lpData: DWORD_PTR; var lpcbData: Cardinal): Integer;
  external 'RegQueryValueExW@advapi32.dll stdcall';
function RegCloseKey(hKey: TRegHandle): Integer;
  external 'RegCloseKey@advapi32.dll stdcall';
function OpenEventW(dwDesiredAccess: Cardinal; bInheritHandle: Boolean; lpName: string): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(hEvent: THandle): Boolean;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function GetRegValueType(const RootKey: Integer; const SubKey, ValueName, CurrentVal: String): Cardinal;
var
  Handle: TRegHandle;
  Sam, RegType, DataSize: Cardinal;
begin
  if (RootKey = HKEY_LOCAL_MACHINE) or (Pos('%', CurrentVal) > 0) then
    Result := REG_EXPAND_SZ
  else
    Result := REG_SZ;

  Sam := KEY_QUERY_VALUE;
  if Is64BitInstallMode then
    Sam := Sam or KEY_WOW64_64KEY;
  Handle := 0;
  if RegOpenKeyExW(RootKey, SubKey, 0, Sam, Handle) = ERROR_SUCCESS then
  begin
    try
      RegType := 0;
      DataSize := 0;
      if RegQueryValueExW(Handle, ValueName, 0, RegType, 0, DataSize) = ERROR_SUCCESS then
      begin
        if (RegType = REG_SZ) or (RegType = REG_EXPAND_SZ) then
          Result := RegType;
      end;
    finally
      RegCloseKey(Handle);
    end;
  end;
end;

procedure WritePathValue(const RootKey: Integer; const TargetKey, PathValue: String; const ValueType: Cardinal);
begin
  if ValueType = REG_EXPAND_SZ then
    RegWriteExpandStringValue(RootKey, TargetKey, 'Path', PathValue)
  else
    RegWriteStringValue(RootKey, TargetKey, 'Path', PathValue);
end;

function GetCpuVendor(): String;
var
  Vendor: String;
begin
  if RegQueryStringValue(HKEY_LOCAL_MACHINE, 'HARDWARE\DESCRIPTION\System\CentralProcessor\0', 'VendorIdentifier', Vendor) then
    Result := Uppercase(Vendor)
  else
    Result := '';
end;

function IsAmdCpu(): Boolean;
begin
  Result := Pos('AMD', GetCpuVendor()) > 0;
end;

function IsIntelCpu(): Boolean;
begin
  Result := Pos('INTEL', GetCpuVendor()) > 0;
end;

{ Each installer carries one vendor's models only; /IGNORECPUVENDOR bypasses the check for tests. }
function HasCmdLineSwitch(const Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), Name) = 0 then
      Result := True;
end;

function InitializeSetup(): Boolean;
begin
#if Vendor == "amd"
  Result := IsAmdCpu();
#elif Vendor == "intel"
  Result := IsIntelCpu();
#else
  // Shape B unified release: supported on all x64 systems; models installed conditionally per CPU vendor.
  Result := True;
#endif
  if not Result and HasCmdLineSwitch('/IGNORECPUVENDOR') then
  begin
    Log('CPU vendor check bypassed by /IGNORECPUVENDOR; detected vendor: ' + GetCpuVendor());
    Result := True;
  end;
  if not Result then
    SuppressibleMsgBox('此安装包仅适用于 {#VendorLabel} 处理器，当前处理器为：' + GetCpuVendor() + #13#10 +
      '请下载与本机 CPU 匹配的 WinSight 安装包。' + #13#10#13#10 +
      'This installer is built for {#VendorLabel} CPUs only. Please download the package that matches this PC.',
      mbCriticalError, MB_OK, IDOK);
end;

procedure AddToPath();
var
  AppDir, BinDir, NormAppDir, NormBinDir, OldPath, NewPath, TargetKey, Rest, Segment, Rebuilt: String;
  RootKey, SepPos: Integer;
  ValType: Cardinal;
  AlreadyPresent: Boolean;
begin
  AppDir := ExpandConstant('{app}');
  BinDir := AddBackslash(AppDir) + 'bin';
  NormAppDir := RemoveBackslashUnlessRoot(AppDir);
  NormBinDir := RemoveBackslashUnlessRoot(BinDir);
  if IsAdminInstallMode then
  begin
    RootKey := HKEY_LOCAL_MACHINE;
    TargetKey := SystemEnvKey;
  end
  else
  begin
    RootKey := HKEY_CURRENT_USER;
    TargetKey := UserEnvKey;
  end;

  if RegQueryStringValue(RootKey, TargetKey, 'Path', OldPath) then
  begin
    ValType := GetRegValueType(RootKey, TargetKey, 'Path', OldPath);
    AlreadyPresent := False;
    Rebuilt := '';
    Rest := OldPath;
    while Length(Rest) > 0 do
    begin
      SepPos := Pos(';', Rest);
      if SepPos > 0 then
      begin
        Segment := Trim(Copy(Rest, 1, SepPos - 1));
        Delete(Rest, 1, SepPos);
      end
      else
      begin
        Segment := Trim(Rest);
        Rest := '';
      end;
      if Length(Segment) = 0 then
        Continue;
      // Migrate away from exposing app root (160+ DLLs) on PATH in favor of app\bin
      if CompareText(RemoveBackslashUnlessRoot(Segment), NormAppDir) = 0 then
        Continue;
      if CompareText(RemoveBackslashUnlessRoot(Segment), NormBinDir) = 0 then
        AlreadyPresent := True;
      if Length(Rebuilt) > 0 then
        Rebuilt := Rebuilt + ';' + Segment
      else
        Rebuilt := Segment;
    end;
    if not AlreadyPresent then
    begin
      if Length(Rebuilt) > 0 then
        NewPath := Rebuilt + ';' + NormBinDir
      else
        NewPath := NormBinDir;
      WritePathValue(RootKey, TargetKey, NewPath, ValType);
    end
    else if Rebuilt <> OldPath then
      WritePathValue(RootKey, TargetKey, Rebuilt, ValType);
  end
  else
    RegWriteExpandStringValue(RootKey, TargetKey, 'Path', NormBinDir);
end;

procedure RemoveFromPath();
var
  AppDir, BinDir, NormAppDir, NormBinDir, CurrentPath, TargetKey, Rest, Segment, Rebuilt: String;
  RootKey, SepPos: Integer;
  ValType: Cardinal;
  Removed: Boolean;
begin
  AppDir := ExpandConstant('{app}');
  BinDir := AddBackslash(AppDir) + 'bin';
  NormAppDir := RemoveBackslashUnlessRoot(AppDir);
  NormBinDir := RemoveBackslashUnlessRoot(BinDir);
  if IsAdminInstallMode then
  begin
    RootKey := HKEY_LOCAL_MACHINE;
    TargetKey := SystemEnvKey;
  end
  else
  begin
    RootKey := HKEY_CURRENT_USER;
    TargetKey := UserEnvKey;
  end;

  if RegQueryStringValue(RootKey, TargetKey, 'Path', CurrentPath) then
  begin
    ValType := GetRegValueType(RootKey, TargetKey, 'Path', CurrentPath);
    Removed := False;
    Rebuilt := '';
    Rest := CurrentPath;
    while Length(Rest) > 0 do
    begin
      SepPos := Pos(';', Rest);
      if SepPos > 0 then
      begin
        Segment := Trim(Copy(Rest, 1, SepPos - 1));
        Delete(Rest, 1, SepPos);
      end
      else
      begin
        Segment := Trim(Rest);
        Rest := '';
      end;
      if Length(Segment) = 0 then
        Continue;
      if (CompareText(RemoveBackslashUnlessRoot(Segment), NormBinDir) = 0) or
         (CompareText(RemoveBackslashUnlessRoot(Segment), NormAppDir) = 0) then
      begin
        Removed := True;
        Continue;
      end;
      if Length(Rebuilt) > 0 then
        Rebuilt := Rebuilt + ';' + Segment
      else
        Rebuilt := Segment;
    end;
    if Removed then
      WritePathValue(RootKey, TargetKey, Rebuilt, ValType);
  end;
end;

procedure StopHeadlessWinSightProcesses();
var
  TaskKillPath: String;
  ShutdownEvt, ProbeEvt: THandle;
  ResultCode, WaitedMs: Integer;
begin
  { Signal running WinSight.App instances to flush SQLite WAL and exit cleanly before forced fallback. }
  ShutdownEvt := OpenEventW(EVENT_MODIFY_STATE, False, 'Local\WinSight_Shutdown');
  if ShutdownEvt <> 0 then
  begin
    SetEvent(ShutdownEvt);
    CloseHandle(ShutdownEvt);
    Log('Signaled Local\WinSight_Shutdown; waiting up to 4000 ms for graceful exit.');
    WaitedMs := 0;
    while WaitedMs < 4000 do
    begin
      Sleep(200);
      WaitedMs := WaitedMs + 200;
      ProbeEvt := OpenEventW(EVENT_MODIFY_STATE, False, 'Local\WinSight_Shutdown');
      if ProbeEvt = 0 then
      begin
        Log('WinSight.App exited gracefully in ' + IntToStr(WaitedMs) + ' ms.');
        Break;
      end;
      CloseHandle(ProbeEvt);
    end;
  end;

  TaskKillPath := ExpandConstant('{sys}\taskkill.exe');
  if FileExists(TaskKillPath) then
  begin
    { Allow winsight-mcp.exe a brief graceful exit window before forced termination }
    Exec(TaskKillPath, '/IM winsight-mcp.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(350);
    Exec(TaskKillPath,
      '/F /T /IM winsight-mcp.exe /IM winsight-native.exe /IM WinSight.InferenceHost.exe /IM WinSight.OcrHost.exe /IM WinSight.WinMlHost.exe /IM WinSight.FoundryHost.exe /IM WinSight.App.exe',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Log('StopHeadlessWinSightProcesses taskkill ResultCode=' + IntToStr(ResultCode));
    Sleep(300);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopHeadlessWinSightProcesses();
  Result := '';
end;

procedure PrepareTargetFileForReplace();
var
  TargetPath, BackupPath: String;
begin
  TargetPath := ExpandConstant(CurrentFileName);
  if not FileExists(TargetPath) then
    Exit;
  if DeleteFile(TargetPath) then
    Exit;

  Log('Target file locked before replace: ' + TargetPath + '; stopping WinSight processes and retrying.');
  StopHeadlessWinSightProcesses();
  if DeleteFile(TargetPath) then
    Exit;

  BackupPath := TargetPath + '.' + GetDateTimeString('yyyymmddhhnnss', '', '') + '.old';
  if RenameFile(TargetPath, BackupPath) then
    Log('Renamed locked target file aside for replacement: ' + BackupPath)
  else
    Log('Warning: failed to delete or rename locked target file: ' + TargetPath);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if WizardIsTaskSelected('addtopath') then
      AddToPath();
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir, AppDir, NormAppDir, UserRunKey, RunCmd: String;
  Subkeys: TArrayOfString;
  I: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopHeadlessWinSightProcesses();
    AppDir := ExpandConstant('{app}');
    NormAppDir := RemoveBackslashUnlessRoot(AppDir);
    { Purge login run item if registered }
    RegDeleteValue(HKEY_CURRENT_USER, RunKey, RunValue);
    if RegGetSubkeyNames(HKEY_USERS, '', Subkeys) then
    begin
      for I := 0 to GetArrayLength(Subkeys) - 1 do
      begin
        if (CompareText(Subkeys[I], '.DEFAULT') = 0) or
           (Pos('_CLASSES', Uppercase(Subkeys[I])) > 0) then
          Continue;
        UserRunKey := Subkeys[I] + '\' + RunKey;
        if RegQueryStringValue(HKEY_USERS, UserRunKey, RunValue, RunCmd) then
        begin
          if (Pos(Uppercase(NormAppDir), Uppercase(RunCmd)) > 0) or
             (Pos('WINSIGHT.APP.EXE', Uppercase(RunCmd)) > 0) then
            RegDeleteValue(HKEY_USERS, UserRunKey, RunValue);
        end;
      end;
    end;
    { Clean up any *.old backup files left by PrepareTargetFileForReplace }
    DeleteFile(AppDir + '\*.old');
    DelTree(AppDir + '\runtime\*.old', False, True, False);
    DelTree(AppDir + '\bridge\*.old', False, True, False);
    { Cleanly remove from PATH }
    RemoveFromPath();
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    { Disposable runtime caches can always be pruned safely on uninstall. }
    DelTree(ExpandConstant('{localappdata}\WinSight\Cache'), True, True, True);
    DelTree(ExpandConstant('{localappdata}\WinSight\ThumbCache'), True, True, True);
    DelTree(ExpandConstant('{localappdata}\WinSight\WebView2Preview'), True, True, True);
    DelTree(ExpandConstant('{localappdata}\WinSight\vaip_cache_stage'), True, True, True);

    DataDir := ExpandConstant('{localappdata}\WinSight\Data');
    { Index, settings and logs belong to the user: preserve on silent uninstalls and ask interactively }
    if (DirExists(DataDir) or DirExists(ExpandConstant('{localappdata}\WinSight\NativePreview'))) and not UninstallSilent then
      if MsgBox('是否同时删除 WinSight 的本地索引数据库、配置文件与日志？' + #13#10 + ExpandConstant('{localappdata}\WinSight'),
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
        DelTree(ExpandConstant('{localappdata}\WinSight\NativePreview'), True, True, True);
        RemoveDir(ExpandConstant('{localappdata}\WinSight'));
      end;
  end;
end;
