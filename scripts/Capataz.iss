; Instalador do Capataz para Windows (Inno Setup 6). Gerado por scripts\Pack-Capataz.ps1:
;   ISCC /DAppVersion=<versao> /DSourceDir=<pasta com os arquivos> /DOutputDir=<saida> Capataz.iss
;
; Faz o mesmo que install.ps1 (contrato lido por `capataz update` e `capataz uninstall`):
;   - arquivos em %LOCALAPPDATA%\Programs\Capataz, sem pedir administrador;
;   - a pasta entra no PATH do usuario;
;   - atalho "Capataz" no menu Iniciar (so se o pacote traz capataz-desktop.exe);
;   - chave HKCU\...\Uninstall\Capataz apontando para `capataz.exe uninstall`.
; Por isso o desinstalador do Inno fica desligado (Uninstallable=no): quem remove e o `capataz uninstall`.

#ifndef AppVersion
  #error Passe /DAppVersion=<versao>.
#endif
#ifndef SourceDir
  #error Passe /DSourceDir=<pasta com capataz.exe>.
#endif
#ifndef OutputDir
  #define OutputDir "."
#endif
; VersionInfo* exige numeros: a parte antes do "-" (0.1.0-beta.3 -> 0.1.0.0). O texto completo vai em ProductTextVersion.
#if Pos("-", AppVersion) > 0
  #define AppNumVersion Copy(AppVersion, 1, Pos("-", AppVersion) - 1)
#else
  #define AppNumVersion AppVersion
#endif

[Setup]
AppId={{6E1C0B52-3A4D-4B7E-9C58-CA7A7A2D0F11}
AppName=Capataz
AppVersion={#AppVersion}
AppPublisher=Davi Luis
DefaultDirName={localappdata}\Programs\Capataz
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
Uninstallable=no
CreateUninstallRegKey=no
ChangesEnvironment=yes
CloseApplications=yes
RestartApplications=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
LicenseFile={#SourceDir}\LICENSE
SetupIconFile={#SourcePath}\..\src\Capataz.Desktop\capataz.ico
OutputDir={#OutputDir}
OutputBaseFilename=capataz-{#AppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion={#AppNumVersion}.0
VersionInfoProductVersion={#AppNumVersion}.0
VersionInfoProductTextVersion={#AppVersion}
VersionInfoCompany=Davi Luis
VersionInfoProductName=Capataz
VersionInfoDescription=Instalador do Capataz

[Languages]
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"; InfoBeforeFile: "setup-privacy.txt"
Name: "en"; MessagesFile: "compiler:Default.isl"; InfoBeforeFile: "setup-privacy.en.txt"

[Tasks]
Name: "startmenu"; Description: "Criar um atalho no menu Iniciar"; Flags: checkedonce

[Files]
Source: "{#SourceDir}\capataz.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\capataz-desktop.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\Update-Capataz.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
; {userprograms}\Capataz vira Capataz.lnk, o caminho que `capataz uninstall` remove.
Name: "{userprograms}\Capataz"; Filename: "{app}\capataz-desktop.exe"; WorkingDir: "{app}"; Tasks: startmenu

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz"; ValueType: string; ValueName: "DisplayName"; ValueData: "Capataz"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz"; ValueType: string; ValueName: "DisplayVersion"; ValueData: "{#AppVersion}"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz"; ValueType: string; ValueName: "Publisher"; ValueData: "Davi Luis"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz"; ValueType: string; ValueName: "InstallLocation"; ValueData: "{app}"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz"; ValueType: string; ValueName: "UninstallString"; ValueData: """{app}\capataz.exe"" uninstall"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz"; ValueType: string; ValueName: "QuietUninstallString"; ValueData: """{app}\capataz.exe"" uninstall --yes --keep-data"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz"; ValueType: dword; ValueName: "NoModify"; ValueData: 1
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz"; ValueType: dword; ValueName: "NoRepair"; ValueData: 1

[Run]
Filename: "{app}\capataz-desktop.exe"; Description: "Abrir o Capataz"; Flags: nowait postinstall skipifsilent unchecked

[Code]
// Acrescenta a pasta ao PATH do usuario, sem duplicar e sem expandir as variaveis ja gravadas.
procedure AddToUserPath(Dir: string);
var
  Cur: string;
begin
  if not RegQueryStringValue(HKCU, 'Environment', 'Path', Cur) then Cur := '';
  if Pos(';' + Lowercase(Dir) + ';', ';' + Lowercase(Cur) + ';') > 0 then Exit;
  if (Cur <> '') and (Cur[Length(Cur)] <> ';') then Cur := Cur + ';';
  RegWriteExpandStringValue(HKCU, 'Environment', 'Path', Cur + Dir);
end;

// Instalar por cima de uma versao em uso (o caso do `winget upgrade`): fecha o desktop e para o servidor antes de
// copiar os arquivos. Job rodando: pergunta; em modo silencioso, aborta sem interromper nada.
function RunCapataz(Exe, Params: string): Integer;
var
  Code: Integer;
begin
  if not Exec(Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then Code := -1;
  Result := Code;
end;

// GET /health do servidor local (CAPATAZ_URL, como a CLI). False se ninguem responde.
function GetHealth(var Body: string): Boolean;
var
  Http: Variant;
  Url: string;
begin
  Result := False;
  Body := '';
  Url := GetEnv('CAPATAZ_URL');
  if Url = '' then Url := 'http://127.0.0.1:5317';
  if Url[Length(Url)] = '/' then Url := Copy(Url, 1, Length(Url) - 1);
  try
    Http := CreateOleObject('WinHttp.WinHttpRequest.5.1');
    Http.SetTimeouts(2000, 2000, 5000, 5000);
    Http.Open('GET', Url + '/health', False);
    Http.Send('');
    Result := Http.Status = 200;
    if Result then Body := Http.ResponseText;
  except
    Result := False;
  end;
end;

// Jobs em andamento segundo o /health. Sem o campo (servidor antigo) nao da para saber: conta como 1.
function RunningJobs(Body: string): Integer;
var
  P: Integer;
  Digits: string;
begin
  Result := 1;
  P := Pos('"runningJobs":', Body);
  if P = 0 then Exit;
  P := P + Length('"runningJobs":');
  Digits := '';
  while (P <= Length(Body)) and (Body[P] >= '0') and (Body[P] <= '9') do
  begin
    Digits := Digits + Body[P];
    P := P + 1;
  end;
  Result := StrToIntDef(Digits, 1);
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  Dir, Exe, Desktop, Health: string;
  I: Integer;
begin
  Result := '';
  Dir := ExpandConstant('{app}');
  Exe := Dir + '\capataz.exe';
  Desktop := Dir + '\capataz-desktop.exe';
  if not FileExists(Exe) then Exit;
  if not GetHealth(Health) then
  begin
    if FileExists(Desktop) then RunCapataz(Desktop, '--quit');
    Exit;
  end;

  if RunningJobs(Health) > 0 then
  begin
    if WizardSilent then
    begin
      Result := 'Ha jobs do Capataz em andamento. Nada foi alterado: espere terminarem (ou rode "capataz stop") e instale de novo.';
      Exit;
    end;
    if MsgBox('Ha jobs do Capataz em andamento. Instalar agora vai interrompe-los (da para retomar com "capataz resume"). Continuar?',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDNO then
    begin
      Result := 'Instalacao cancelada: ha jobs em andamento.';
      Exit;
    end;
  end;

  if FileExists(Desktop) then RunCapataz(Desktop, '--quit');
  RunCapataz(Exe, 'stop');
  for I := 1 to 60 do
  begin
    if not GetHealth(Health) then Exit;
    Sleep(500);
  end;
  Result := 'Nao foi possivel parar o servidor do Capataz. Rode "capataz stop" e instale de novo.';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then AddToUserPath(ExpandConstant('{app}'));
end;
