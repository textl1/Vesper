; Установщик Vesper (Inno Setup 6). Собирается командой build_installer.bat, вручную его запускать не нужно.
#ifndef AppVer
  #define AppVer "1.0.1"
#endif

[Setup]
; Этот AppId не менять: по нему Windows узнаёт «тот же» Vesper при обновлении
AppId={{F05AEA5B-9CE4-4974-89D7-67C0C5A0DFE2}
AppName=Vesper
AppVersion={#AppVer}
AppPublisher=Vesper
DefaultDirName={localappdata}\Programs\Vesper
DefaultGroupName=Vesper
DisableProgramGroupPage=yes
; Без прав администратора: ставится в папку пользователя, окно «Разрешить изменения?» не появляется
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=Output
OutputBaseFilename=Vesper_Setup
SetupIconFile=..\src\Jarvis.App\vesper.ico
UninstallDisplayIcon={app}\Jarvis.App.exe
UninstallDisplayName=Vesper
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Ярлык на рабочем столе"; GroupDescription: "Дополнительно:"
Name: "autostart"; Description: "Запускать вместе с Windows (свёрнутым в трей)"; GroupDescription: "Дополнительно:"; Flags: unchecked

[Files]
Source: "publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Vesper"; Filename: "{app}\Jarvis.App.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\Vesper"; Filename: "{app}\Jarvis.App.exe"; WorkingDir: "{app}"; Tasks: desktopicon
Name: "{userstartup}\Vesper"; Filename: "{app}\Jarvis.App.exe"; Parameters: "--tray"; WorkingDir: "{app}"; Tasks: autostart

[Run]
Filename: "{app}\Jarvis.App.exe"; Description: "Запустить Vesper"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: files; Name: "{userstartup}\Vesper.lnk"
Type: files; Name: "{userstartup}\Jarvis.lnk"

[Code]
procedure KillVesper;
var
  R: Integer;
begin
  { Vesper живёт в трее и держит свои файлы: закрываем его, иначе их нельзя заменить или удалить }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM Jarvis.App.exe', '', SW_HIDE, ewWaitUntilTerminated, R);
  Sleep(800);
end;

procedure InitializeWizard;
begin
  { если автозапуск у Vesper уже был включён, оставляем его включённым и после обновления }
  if FileExists(ExpandConstant('{userstartup}\Vesper.lnk')) or FileExists(ExpandConstant('{userstartup}\Jarvis.lnk')) then
    WizardSelectTasks('autostart');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  KillVesper;
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  KillVesper;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Data: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    Data := ExpandConstant('{userappdata}\Vesper');
    if (not UninstallSilent) and DirExists(Data) then
      if MsgBox('Удалить также настройки, ключи и заметки Vesper?'#13#10'(папка ' + Data + ')',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(Data, True, True, True);
  end;
end;
