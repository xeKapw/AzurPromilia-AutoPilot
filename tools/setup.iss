[Setup]
AppId=APAP-NEXT
AppName=APAP NEXT
AppVerName=APAP NEXT
AppVersion={#AppVersion}
AppPublisher=APAP NEXT
AppPublisherURL=https://github.com/xeKapw/AzurPromilia-AutoPilot
VersionInfoVersion={#AppVersion}.0
DefaultDirName={localappdata}\Programs\APAP-NEXT
DisableDirPage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\APAP-NEXT.exe
; Discard legacy unconditional file removals when upgrading in place.
UninstallLogMode=overwrite
WizardStyle=modern
Compression=lzma2/fast
SolidCompression=yes
RestartApplications=no
CloseApplications=no

[Languages]
Name: "zhCN"; MessagesFile: "{#LanguageFile}"

[CustomMessages]
ClosePermission=覆盖安装需要管理员权限来检查并关闭旧版工作台。未获得授权或无法启动检查，请重试。
ClosePending=旧版工作台或子会话仍在运行。请确认工作台中的退出提示，等待游戏和子会话正常退出后重试。安装文件尚未覆盖。
CloseFailed=无法确认旧版工作台已退出。请手动退出工作台及子会话，检查系统权限后重试。安装文件尚未覆盖。
CloseProgress=正在等待旧版工作台退出，请留意工作台中的子会话退出确认…
FileConflict=无法安全覆盖以下路径：%n%1%n文件已修改、不在原发行清单中，或路径不安全。请先备份并移走冲突文件，或选择空目录安装。
BadManifest=无法读取或验证安装包的 SHA256SUMS.txt，请重新下载安装包。
MissingRuntime=未检测到以下运行时，程序可能无法启动。请从微软官网下载并安装：%n%1%n仍要继续安装 APAP NEXT 吗？
WebRuntime=Microsoft Edge WebView2 运行时%nhttps://developer.microsoft.com/microsoft-edge/webview2/#download-section%n
VCRuntime=Microsoft Visual C++ 运行库 (x64)%nhttps://aka.ms/vs/17/release/vc_redist.x64.exe%n

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#Payload}\SHA256SUMS.txt"; DestName: "incoming.txt"; Flags: dontcopy
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall

[Icons]
Name: "{userprograms}\APAP NEXT"; Filename: "{app}\APAP-NEXT.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\APAP NEXT"; Filename: "{app}\APAP-NEXT.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\APAP-NEXT.exe"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,APAP NEXT}"; Flags: nowait postinstall skipifsilent

[Code]
const
  Manifest = 'SHA256SUMS.txt';
  PackageHash = '{#GetSHA256OfFile(Payload + "\SHA256SUMS.txt")}';
var
  Previous, Hashes, Incoming: TStringList;

function HasWebView(Root: Integer): Boolean;
var
  Version: String;
  PackedVersion: Int64;
begin
  Result := RegQueryStringValue(Root,
    'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version)
    and StrToVersion(Version, PackedVersion) and (PackedVersion > 0);
end;

#define HasDLL(str Name) FileExists(Payload + "\" + Name) ? "True" : "FileExists(ExpandConstant('{sys}\" + Name + "'))"
function HasVC: Boolean;
begin
  Result := {#HasDLL("msvcp140.dll")} and {#HasDLL("msvcp140_1.dll")} and
    {#HasDLL("vcruntime140.dll")} and {#HasDLL("vcruntime140_1.dll")};
end;

function InitializeSetup: Boolean;
var
  Missing: String;
begin
  Missing := '';
  if not (HasWebView(HKLM32) or HasWebView(HKCU)) then
    Missing := CustomMessage('WebRuntime');
  if not HasVC then Missing := Missing + CustomMessage('VCRuntime');
  Result := True;
  if Missing <> '' then
    Result := SuppressibleMsgBox(FmtMessage(CustomMessage('MissingRuntime'), [Missing]),
      mbConfirmation, MB_YESNO, IDYES) = IDYES;
end;

// A missing target is fine on first install. An unsafe target returns an empty path.
function ReleasePath(Rel: String): String;
var
  Path, Part, Ext: String;
  I: Integer;
  Entry: TFindRec;
begin
  Result := '';
  if (Rel = '') or (Copy(Rel, Length(Rel), 1) = '/') or (Pos('\', Rel) > 0) or (Pos(':', Rel) > 0) or
     (Pos('*', Rel) > 0) or (Pos('?', Rel) > 0) or (Pos(#0, Rel) > 0) then Exit;
  Ext := Lowercase(ExtractFileExt(Rel));
  if (Ext = '.db') or (Ext = '.sqlite') or (Ext = '.sqlite3') or
     (CompareText(Copy(Rel, 1, 5), 'unins') = 0) then Exit;
  Path := ExpandConstant('{app}');
  if FindFirst(Path, Entry) then begin
    FindClose(Entry);
    if (Entry.Attributes and $410) <> $10 then Exit;
  end;
  repeat
    I := Pos('/', Rel);
    if I = 0 then I := Length(Rel) + 1;
    Part := Copy(Rel, 1, I - 1);
    Delete(Rel, 1, I);
    if (Part = '') or (Copy(Part, 1, 1) = '.') or (Trim(Part) <> Part) or
       (Copy(Part, Length(Part), 1) = '.') or (Pos('~', Part) > 0) or (Pos('|', Part) > 0) then Exit;
    if Pos('|' + Lowercase(Part) + '|',
      '|local|records|maps|workshop|webview2|logs|settings.json|sightings.json|') > 0 then Exit;
    Path := Path + '\' + Part;
    if FindFirst(Path, Entry) then begin
      FindClose(Entry);
      if ((Entry.Attributes and $400) <> 0) or (CompareText(Entry.Name, Part) <> 0) or
         (((Entry.Attributes and $10) <> 0) <> (Rel <> '')) then Exit;
    end;
  until Rel = '';
  Result := Path;
end;

function ReadManifest(Path: String; Files: TStringList; IsPackage: Boolean): Boolean;
var
  Bytes: AnsiString;
  Line, Rel, Hash: String;
  Lines: TStringList;
  I, J: Integer;
begin
  Result := False;
  if (Path = '') or not LoadStringFromFile(Path, Bytes) then Exit;
  Hash := GetSHA256OfString(Bytes);
  if IsPackage and (CompareText(Hash, PackageHash) <> 0) then Exit;
  Lines := TStringList.Create;
  try
    Lines.Text := UTF8Decode(Bytes);
    for I := 0 to Lines.Count - 1 do begin
      Line := Lines[I];
      if Copy(Line, 65, 2) <> '  ' then Exit;
      for J := 1 to 64 do if Pos(Line[J], '0123456789abcdef') = 0 then Exit;
      Rel := Copy(Line, 67, MaxInt);
      if (Rel = '') or (CompareText(Rel, Manifest) = 0) or (Files.IndexOf(Rel) >= 0) then Exit;
      Files.Add(Rel);
      if not IsPackage then Hashes.Add(Copy(Line, 1, 64));
    end;
  finally
    Lines.Free;
  end;
  Files.Add(Manifest);
  if not IsPackage then Hashes.Add(Hash);
  Result := (Files.IndexOf('APAP-NEXT.exe') >= 0) and (Files.IndexOf('APAP-NEXT.dll') >= 0);
end;

// Keep the per-user installation and uninstall scope. Elevate only the close request.
function CloseInstalledWorkbench(): String;
var
  Target, Units, Script, PreviousStatus: String;
  Code, I: Integer;
begin
  Result := '';
  Target := ReleasePath('APAP-NEXT.exe');
  Result := CustomMessage('CloseFailed');
  if Target = '' then Exit;
  if not FileExists(Target) then begin
    Result := '';
    Exit;
  end;
  // Never interpolate a user-selected path as script text, including smart quotes.
  Units := IntToStr(Ord(Target[1]));
  for I := 2 to Length(Target) do Units := Units + ',' + IntToStr(Ord(Target[I]));
  Script :=
    '$ErrorActionPreference=''Stop''; $exe=-join [char[]](' + Units + '); ' +
    '$hostExe=[IO.Path]::Combine([IO.Path]::GetDirectoryName($exe),''apap_child_session_host.exe''); ' +
    '$sid=[Diagnostics.Process]::GetCurrentProcess().SessionId; ' +
    'function FindInstalled { foreach($file in @($exe,$hostExe)) { ' +
    'foreach($p in [Diagnostics.Process]::GetProcessesByName([IO.Path]::GetFileNameWithoutExtension($file))) { ' +
    'try { $path=$p.MainModule.FileName; if(!$path -and !$p.HasExited){exit 21}; if($path -eq $file){$p} } catch {if(!$p.HasExited){throw}} } } }; ' +
    '$running=@(FindInstalled); foreach($p in $running) { ' +
    'if(!$p.HasExited -and $p.SessionId -eq $sid -and $p.ProcessName -eq ''APAP-NEXT'' ' +
    '-and $p.MainWindowHandle -ne 0){[void]$p.CloseMainWindow()} }; ' +
    '$clock=[Diagnostics.Stopwatch]::StartNew(); foreach($p in $running) { ' +
    'if(!$p.WaitForExit([Math]::Max(0,90000-[int]$clock.ElapsedMilliseconds))){exit 20} }; ' +
    'if(@(FindInstalled).Count){exit 20}; exit 0';
  PreviousStatus := WizardForm.PreparingLabel.Caption;
  WizardForm.PreparingLabel.Caption := CustomMessage('CloseProgress');
  try
    if not ShellExec('runas', ExpandConstant('{sysnative}\WindowsPowerShell\v1.0\powershell.exe'),
        '-NoProfile -NonInteractive -Command "' + Script + '"', ExpandConstant('{win}'),
        SW_HIDE, ewWaitUntilTerminated, Code) then begin
      Log(Format('Close request failed: %d', [Code]));
      Result := CustomMessage('ClosePermission');
    end else begin
      Log(Format('Close request returned: %d', [Code]));
      if Code = 0 then Result := ''
      else if Code = 20 then Result := CustomMessage('ClosePending');
    end;
  finally
    WizardForm.PreparingLabel.Caption := PreviousStatus;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  I, Old: Integer;
  Rel, Path: String;
begin
  Result := CustomMessage('BadManifest');
  if Incoming = nil then begin
    Incoming := TStringList.Create;
    Previous := TStringList.Create;
    Hashes := TStringList.Create;
  end;
  Incoming.Clear;
  ExtractTemporaryFile('incoming.txt');
  if not ReadManifest(ExpandConstant('{tmp}\incoming.txt'), Incoming, True) then Exit;
  Previous.Clear;
  Hashes.Clear;
  Path := ReleasePath(Manifest);
  Result := FmtMessage(CustomMessage('FileConflict'), [Manifest]);
  if Path = '' then Exit;
  if FileExists(Path) and not ReadManifest(Path, Previous, False) then Exit;
  for I := 0 to Incoming.Count - 1 do begin
    Rel := Incoming[I];
    Result := FmtMessage(CustomMessage('FileConflict'), [Rel]);
    Path := ReleasePath(Rel);
    if Path = '' then Exit;
    if not FileExists(Path) then Continue;
    Old := Previous.IndexOf(Rel);
    if Old < 0 then Exit;
    try
      if CompareText(GetSHA256OfFile(Path), Hashes[Old]) <> 0 then Exit;
    except
      Log(GetExceptionMessage);
      Exit;
    end;
  end;
  Result := CloseInstalledWorkbench();
end;

procedure CleanRelease(Uninstalling: Boolean);
var
  I: Integer;
  Rel, Path: String;
begin
  if Uninstalling then begin
    Previous := TStringList.Create;
    Hashes := TStringList.Create;
    Incoming := TStringList.Create;
  end;
  try
    if Uninstalling then begin
      if not ReadManifest(ReleasePath(Manifest), Previous, False) then Exit;
      // Only the installer has an independent digest for its own manifest.
      Hashes[Previous.IndexOf(Manifest)] := PackageHash;
    end;
    for I := 0 to Previous.Count - 1 do begin
      Rel := Previous[I];
      if Incoming.IndexOf(Rel) >= 0 then Continue;
      Path := ReleasePath(Rel);
      if (Path = '') or not FileExists(Path) then Continue;
      try
        if CompareText(GetSHA256OfFile(Path), Hashes[I]) <> 0 then Continue;
        if not DeleteFile(Path) then Log('Cannot remove ' + Path);
        Path := ExtractFileDir(Path);
        while (Length(Path) > Length(ExpandConstant('{app}'))) and RemoveDir(Path) do
          Path := ExtractFileDir(Path);
      except
        Log(GetExceptionMessage);
      end;
    end;
  finally
    Incoming.Free;
    Hashes.Free;
    Previous.Free;
  end;
end;

procedure CurStepChanged(Step: TSetupStep);
begin
  if Step = ssPostInstall then CleanRelease(False);
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
begin
  if Step = usPostUninstall then begin
    CleanRelease(True);
    RemoveDir(ExpandConstant('{app}'));
  end;
end;
