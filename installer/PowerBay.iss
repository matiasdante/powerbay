; Instalador en línea de PowerBay (Inno Setup 6.1 o superior).
;
; Instala la app y descarga durante la instalación sus dependencias:
;   - librerías nativas de terceros (FFmpeg, soxr, projectM, GLEW, OpenSSL): zip del mismo release, con SHA256 fijo
;   - Visual C++ Redistributable x64 y .NET Runtime 10, solo si faltan (instaladores oficiales de Microsoft)
;   - yt-dlp (opcional): último release oficial, verificado contra su SHA2-256SUMS
;   - pb-tidal.exe, pb-spotify.exe y pb-youtube.exe (sidecars de streaming): descargados aparte con SHA256 fijado hacia {app}\tools\
;
; Uso: ISCC /DAppVersion=0.1.0 /DSourceDir=..\publish /DNativeUrl=<url del zip> /DNativeSha256=<sha256> /DVcMinor=44 installer\PowerBay.iss
; Con /DSIGN=1 firma el instalador y el desinstalador con la herramienta "signtool" definida en la línea de comandos (/S).

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish"
#endif
#ifndef NativeUrl
  #define NativeUrl "https://github.com/matiasdante/powerbay/releases/download/v0.0.0/PowerBay-native-x64.zip"
#endif
#ifndef NativeSha256
  #define NativeSha256 ""
#endif
#ifndef PbtidalUrl
  #define PbtidalUrl ""
#endif
#ifndef PbtidalSha256
  #define PbtidalSha256 ""
#endif
#ifndef PbspotifyUrl
  #define PbspotifyUrl ""
#endif
#ifndef PbspotifySha256
  #define PbspotifySha256 ""
#endif
#ifndef PbyoutubeUrl
  #define PbyoutubeUrl ""
#endif
#ifndef PbyoutubeSha256
  #define PbyoutubeSha256 ""
#endif
; Versión menor (14.x) mínima del runtime de C++ con la que se compiló el core
#ifndef VcMinor
  #define VcMinor "40"
#endif

[Setup]
AppId={{B766F41C-FE0A-4256-98C6-CBE50D16C4D3}
AppName=PowerBay
AppVersion={#AppVersion}
AppVerName=PowerBay {#AppVersion}
AppPublisher=PowerBay
AppPublisherURL=https://github.com/matiasdante/powerbay
AppSupportURL=https://github.com/matiasdante/powerbay/issues
DefaultDirName={autopf}\PowerBay
DefaultGroupName=PowerBay
UninstallDisplayIcon={app}\PowerBay.exe
SetupIconFile=..\src\PowerBay.App\Assets\icon.ico
LicenseFile=..\LICENSE
OutputDir=..\dist
OutputBaseFilename=PowerBay-{#AppVersion}-x64-setup
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Sin administrador por defecto (se instala en el perfil del usuario); el asistente permite elegir "para todos".
; Los prerrequisitos de Microsoft piden elevación por su cuenta cuando hacen falta.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
#ifdef SIGN
SignTool=signtool
SignedUninstaller=yes
#endif

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
spanish.DownloadingTitle=Descargando componentes
spanish.DownloadingDesc=Se descargan las dependencias de PowerBay. Hace falta conexión a internet.
spanish.DownloadFailed=No se pudo descargar un componente necesario:%n%n%1%n%nRevisá tu conexión a internet y volvé a intentar.
spanish.YtDlpFailed=No se pudo descargar yt-dlp. PowerBay funciona igual, pero las pistas en línea no se van a reproducir hasta que copies yt-dlp.exe en:%n%1
spanish.SidecarFailed=No se pudo descargar %1. PowerBay funciona igual usando música local o yt-dlp; podés copiarlo luego en:%n%2
spanish.PrereqFailed=No se pudo instalar %1 (código %2).
spanish.ExtractFailed=No se pudieron extraer las librerías descargadas (código %1).
english.DownloadingTitle=Downloading components
english.DownloadingDesc=PowerBay's dependencies are being downloaded. An internet connection is required.
english.DownloadFailed=A required component could not be downloaded:%n%n%1%n%nCheck your internet connection and try again.
english.YtDlpFailed=yt-dlp could not be downloaded. PowerBay still works, but online tracks will not play until you copy yt-dlp.exe into:%n%1
english.SidecarFailed=Could not download %1. PowerBay still works with local music or yt-dlp; you can copy it later into:%n%2
english.PrereqFailed=Could not install %1 (code %2).
english.ExtractFailed=The downloaded libraries could not be extracted (code %1).

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Dirs]
Name: "{app}\tools"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\docs\THIRD_PARTY.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\PowerBay"; Filename: "{app}\PowerBay.exe"
Name: "{group}\{cm:UninstallProgram,PowerBay}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\PowerBay"; Filename: "{app}\PowerBay.exe"; Tasks: desktopicon

[Run]
; WorkingDir: la app lanzada desde el instalador no debe heredar su carpeta de trabajo (temporal y efímera) ni pasársela a yt-dlp.
Filename: "{app}\PowerBay.exe"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,PowerBay}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Las librerías y yt-dlp se bajan después de copiar los archivos, así que el desinstalador no los conoce.
; Los datos del usuario (biblioteca, ajustes) viven en %LOCALAPPDATA%\PowerBay y no se tocan.
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\tools\yt-dlp.exe"
Type: files; Name: "{app}\tools\pb-tidal.exe"
Type: files; Name: "{app}\tools\pb-spotify.exe"
Type: files; Name: "{app}\tools\pb-youtube.exe"

[Code]
const
  NativeUrl = '{#NativeUrl}';
  NativeSha256 = '{#NativeSha256}';
  PbtidalUrl = '{#PbtidalUrl}';
  PbtidalSha256 = '{#PbtidalSha256}';
  PbspotifyUrl = '{#PbspotifyUrl}';
  PbspotifySha256 = '{#PbspotifySha256}';
  PbyoutubeUrl = '{#PbyoutubeUrl}';
  PbyoutubeSha256 = '{#PbyoutubeSha256}';
  VcMinor = {#VcMinor};
  DotNetUrl = 'https://aka.ms/dotnet/10.0/dotnet-runtime-win-x64.exe';
  VcUrl = 'https://aka.ms/vs/17/release/vc_redist.x64.exe';
  YtDlpUrl = 'https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe';
  YtDlpSumsUrl = 'https://github.com/yt-dlp/yt-dlp/releases/latest/download/SHA2-256SUMS';

var
  DlPage: TDownloadWizardPage;
  YtDlpReady: Boolean;
  PbTidalReady: Boolean;
  PbSpotifyReady: Boolean;
  PbYoutubeReady: Boolean;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  Result := True;
end;

procedure InitializeWizard;
begin
  DlPage := CreateDownloadPage(CustomMessage('DownloadingTitle'), CustomMessage('DownloadingDesc'), @OnDownloadProgress);
end;

function IsDotNetInstalled: Boolean;
var
  Names: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if RegGetValueNames(HKLM64, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.NETCore.App', Names) then
    for I := 0 to GetArrayLength(Names) - 1 do
      if Pos('10.', Names[I]) = 1 then
      begin
        Result := True;
        Exit;
      end;
end;

function IsVcRedistOk: Boolean;
var
  Installed, Major, Minor: Cardinal;
  Key: String;
begin
  Key := 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64';
  Result := RegQueryDWordValue(HKLM64, Key, 'Installed', Installed) and (Installed = 1)
    and RegQueryDWordValue(HKLM64, Key, 'Major', Major) and RegQueryDWordValue(HKLM64, Key, 'Minor', Minor)
    and ((Major > 14) or ((Major = 14) and (Minor >= VcMinor)));
end;

{ yt-dlp es opcional: si algo falla se avisa y la instalación sigue. }
procedure DownloadYtDlp;
var
  Lines: TStringList;
  Sums, Hash, L: String;
  I: Integer;
begin
  YtDlpReady := False;
  Hash := '';
  try
    DownloadTemporaryFile(YtDlpSumsUrl, 'SHA2-256SUMS', '', nil);
    Lines := TStringList.Create;
    try
      Lines.LoadFromFile(ExpandConstant('{tmp}\SHA2-256SUMS'));
      for I := 0 to Lines.Count - 1 do
      begin
        L := Trim(Lines[I]);
        if (Length(L) >= 76) and (Copy(L, Length(L) - 11, 12) = '  yt-dlp.exe') then
        begin
          Hash := Copy(L, 1, 64);
          Break;
        end;
      end;
    finally
      Lines.Free;
    end;
    if Hash = '' then RaiseException('SHA2-256SUMS sin entrada para yt-dlp.exe');
    DlPage.Clear;
    DlPage.Add(YtDlpUrl, 'yt-dlp.exe', Hash);
    DlPage.Show;
    try
      DlPage.Download;
      YtDlpReady := True;
    finally
      DlPage.Hide;
    end;
  except
    Log('yt-dlp: ' + GetExceptionMessage);
    SuppressibleMsgBox(FmtMessage(CustomMessage('YtDlpFailed'), [ExpandConstant('{app}\tools')]), mbInformation, MB_OK, IDOK);
  end;
end;

{ Sidecar opcional: descarga aparte con SHA256 fijado; si falla avisa sin abortar la instalación. }
procedure DownloadSidecar(const Url, Sha256, FileName: String; var Ready: Boolean);
begin
  Ready := False;
  if (Url = '') or (Sha256 = '') then Exit;
  try
    DlPage.Clear;
    DlPage.Add(Url, FileName, Sha256);
    DlPage.Show;
    try
      DlPage.Download;
      Ready := True;
    finally
      DlPage.Hide;
    end;
  except
    Log(FileName + ': ' + GetExceptionMessage);
    SuppressibleMsgBox(FmtMessage(CustomMessage('SidecarFailed'), [FileName, ExpandConstant('{app}\tools')]), mbInformation, MB_OK, IDOK);
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID <> wpReady then Exit;

  DlPage.Clear;
  DlPage.Add(NativeUrl, 'powerbay-native.zip', NativeSha256);
  if not IsDotNetInstalled then DlPage.Add(DotNetUrl, 'dotnet-runtime.exe', '');
  if not IsVcRedistOk then DlPage.Add(VcUrl, 'vc_redist.x64.exe', '');
  DlPage.Show;
  try
    try
      DlPage.Download;
    except
      if not DlPage.AbortedByUser then
        SuppressibleMsgBox(FmtMessage(CustomMessage('DownloadFailed'), [GetExceptionMessage]), mbCriticalError, MB_OK, IDOK);
      Result := False;
    end;
  finally
    DlPage.Hide;
  end;

  if Result then
  begin
    DownloadYtDlp;
    DownloadSidecar(PbtidalUrl, PbtidalSha256, 'pb-tidal.exe', PbTidalReady);
    DownloadSidecar(PbspotifyUrl, PbspotifySha256, 'pb-spotify.exe', PbSpotifyReady);
    DownloadSidecar(PbyoutubeUrl, PbyoutubeSha256, 'pb-youtube.exe', PbYoutubeReady);
  end;
end;

function RunPrereq(const FileName, Title: String): String;
var
  Code: Integer;
begin
  Result := '';
  if not FileExists(ExpandConstant('{tmp}\' + FileName)) then Exit;
  { 0 = ok, 1638 = ya hay una versión igual o más nueva, 3010 = ok pero pide reiniciar }
  if not ShellExec('runas', ExpandConstant('{tmp}\' + FileName), '/install /quiet /norestart', '', SW_SHOWNORMAL, ewWaitUntilTerminated, Code)
     or ((Code <> 0) and (Code <> 1638) and (Code <> 3010)) then
    Result := FmtMessage(CustomMessage('PrereqFailed'), [Title, IntToStr(Code)]);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := RunPrereq('vc_redist.x64.exe', 'Visual C++ Redistributable');
  if Result = '' then Result := RunPrereq('dotnet-runtime.exe', '.NET Runtime 10');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
  Params: String;
begin
  if CurStep <> ssPostInstall then Exit;

  Params := '-NoProfile -ExecutionPolicy Bypass -Command "Expand-Archive -LiteralPath ''' + ExpandConstant('{tmp}\powerbay-native.zip')
    + ''' -DestinationPath ''' + ExpandConstant('{app}') + ''' -Force"';
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
    SuppressibleMsgBox(FmtMessage(CustomMessage('ExtractFailed'), [IntToStr(Code)]), mbCriticalError, MB_OK, IDOK);

  { Si la copia falla se avisa, en vez de dejar la app sin yt-dlp o sidecars en silencio. }
  if YtDlpReady and not FileCopy(ExpandConstant('{tmp}\yt-dlp.exe'), ExpandConstant('{app}\tools\yt-dlp.exe'), False) then
    SuppressibleMsgBox(FmtMessage(CustomMessage('YtDlpFailed'), [ExpandConstant('{app}\tools')]), mbInformation, MB_OK, IDOK);
  if PbTidalReady and not FileCopy(ExpandConstant('{tmp}\pb-tidal.exe'), ExpandConstant('{app}\tools\pb-tidal.exe'), False) then
    SuppressibleMsgBox(FmtMessage(CustomMessage('SidecarFailed'), ['pb-tidal.exe', ExpandConstant('{app}\tools')]), mbInformation, MB_OK, IDOK);
  if PbSpotifyReady and not FileCopy(ExpandConstant('{tmp}\pb-spotify.exe'), ExpandConstant('{app}\tools\pb-spotify.exe'), False) then
    SuppressibleMsgBox(FmtMessage(CustomMessage('SidecarFailed'), ['pb-spotify.exe', ExpandConstant('{app}\tools')]), mbInformation, MB_OK, IDOK);
  if PbYoutubeReady and not FileCopy(ExpandConstant('{tmp}\pb-youtube.exe'), ExpandConstant('{app}\tools\pb-youtube.exe'), False) then
    SuppressibleMsgBox(FmtMessage(CustomMessage('SidecarFailed'), ['pb-youtube.exe', ExpandConstant('{app}\tools')]), mbInformation, MB_OK, IDOK);
end;
