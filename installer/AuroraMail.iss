; Instalador de Aurora Mail (Inno Setup 6)
; Compilar:  ISCC.exe installer\AuroraMail.iss      (antes: dotnet publish … -o publish\win-x64, ver README)
; Firmado:   ISCC.exe "/Ssigntool=<ruta>\signtool.exe sign /sha1 <huella> /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 $f" installer\AuroraMail.iss

#define AppName      "Aurora Mail"
#define AppVersion   "1.1.2"
#define AppPublisher "Dual Service Electronic"
#define AppURL       "https://dualserviceelectronic.com"
#define AppExe       "AuroraMail.exe"
#define SourceDir    "..\publish\win-x64"

[Setup]
AppId={{7544D9F5-D3DB-46E6-9226-EE6B8CE3EFE4}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}
VersionInfoVersion={#AppVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription=Instalador de {#AppName}
; Instalación por usuario: no pide permisos de administrador (como Teams o VS Code de usuario).
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=AuroraMail-Setup-{#AppVersion}-x64
SetupIconFile=..\src\AuroraMail\Assets\aurora.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern
; Imágenes del asistente con el icono de la app (generadas por tools\make-installer-images.ps1; 100/150/200 %)
WizardImageFile=wizard-large-100.bmp,wizard-large-150.bmp,wizard-large-200.bmp
WizardSmallImageFile=wizard-small-100.bmp,wizard-small-150.bmp,wizard-small-200.bmp
WizardImageStretch=no
DisableWelcomePage=no
; Pregunta el idioma (español o inglés); toda la app usa el elegido.
ShowLanguageDialog=yes
LicenseFile=..\LICENSE
Compression=lzma2/ultra64
SolidCompression=yes
LZMAUseSeparateProcess=yes
LZMANumBlockThreads=2
; Cierra Aurora Mail si está abierta (también en la bandeja) antes de actualizar o desinstalar.
CloseApplications=force
RestartApplications=no
#ifdef SIGNTOOL
SignTool=signtool
SignedUninstaller=yes
#endif

[Languages]
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
es.AppComment=Cliente de correo para Windows 11
en.AppComment=Email client for Windows 11

[UninstallDelete]
Type: files; Name: "{app}\language.txt"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Restos de versiones anteriores. resources.pri (1.0.0) contiene las pantallas antiguas: si se queda, la app nueva las carga y no abre.
Type: files; Name: "{app}\resources.pri"
Type: files; Name: "{app}\mscordaccore_*.dll"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; Mismo nombre y AppUserModelID que el acceso directo que crea la app: Windows lo necesita para los banners de notificación.
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; AppUserModelID: "AuroraMail.App"; Comment: "{cm:AppComment}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; Si el usuario activó "Iniciar con Windows", se quita al desinstalar.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "AuroraMail"; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/IM {#AppExe} /F"; Flags: runhidden; RunOnceId: "CerrarAuroraMail"

[Code]
{ Aurora Mail suele estar abierta en la bandeja del sistema: el Administrador de reinicio de Windows
  no siempre la cierra y la actualización fallaba con "Acceso denegado" en AuroraMail.dll.
  Se cierra antes de copiar archivos (los datos del usuario no se tocan). }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM AuroraMail.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  if ResultCode = 0 then Sleep(1000);
  Result := '';
end;

{ Idioma elegido al instalar: la app lo aplica en el siguiente arranque (también al reinstalar encima). }
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and not WizardSilent then
    SaveStringToFile(ExpandConstant('{app}\language.txt'), ActiveLanguage + '|' + GetDateTimeString('yyyymmddhhnnss', #0, #0), False);
end;

// Los datos del usuario (%LocalAppData%\AuroraMail: caché, ajustes, firmas) se conservan al desinstalar,
// y las contraseñas siguen en el Administrador de credenciales de Windows.
