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

[Setup]
AppId={{6E1C0B52-3A4D-4B7E-9C58-CA7A7A2D0F11}
AppName=Capataz
AppVersion={#AppVersion}
AppPublisher=Capataz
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
OutputDir={#OutputDir}
OutputBaseFilename=capataz-{#AppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion=0.0.0.0
VersionInfoProductName=Capataz

[Languages]
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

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
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz"; ValueType: string; ValueName: "Publisher"; ValueData: "Capataz"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz"; ValueType: string; ValueName: "InstallLocation"; ValueData: "{app}"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz"; ValueType: string; ValueName: "UninstallString"; ValueData: """{app}\capataz.exe"" uninstall"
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

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then AddToUserPath(ExpandConstant('{app}'));
end;
