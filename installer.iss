; Instalador de LiveWall (Inno Setup 6).  Se compila con build-installer.bat
; Requiere haber ejecutado antes build.bat (carpeta "publish" autocontenida + mpv).

#define AppName "LiveWall"
#define AppVersion "1.5.0"
#define AppExe "LiveWall.exe"

#if !FileExists(SourcePath + "publish\" + AppExe)
  #error "Falta publish\LiveWall.exe. Ejecuta build.bat antes de compilar el instalador."
#endif
#if !FileExists(SourcePath + "publish\mpv\mpv.exe")
  #error "Falta publish\mpv\mpv.exe. Ejecuta build.bat (descarga mpv automaticamente)."
#endif

[Setup]
AppId={{B7C1F3A2-5D1E-4C77-9A3B-2F6E8D0C4A11}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppName}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Instalación para el usuario actual: no pide permisos de administrador.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=installer-output
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#AppExe}
; Cierra LiveWall si está abierto al instalar o actualizar.
CloseApplications=yes
RestartApplications=no
AppMutex=Local\LiveWall.SingleInstance

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Todo el contenido autocontenido: LiveWall.exe, el runtime de .NET 8 y la carpeta mpv\.
Source: "publish\*"; DestDir: "{app}"; Excludes: "Samples\*"; Flags: ignoreversion recursesubdirs createallsubdirs
; Fondos de ejemplo: se guardan tal cual, sin comprimir (los vídeos ya vienen comprimidos y así no se tocan).
Source: "publish\Samples\*"; DestDir: "{app}\Samples"; Flags: ignoreversion nocompression

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Si la app se configuró para iniciar con Windows, al desinstalar se quita esa entrada.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "LiveWall"; Flags: dontcreatekey uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Los ajustes y el log (%AppData%\LiveWall) se conservan a propósito.
Type: filesandordirs; Name: "{app}"
