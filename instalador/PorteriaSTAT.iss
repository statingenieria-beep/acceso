; Instalador de Portería STAT (Inno Setup 6).
; Se instala por usuario, sin pedir permisos de administrador, igual que los datos del programa
; (que viven en %LOCALAPPDATA% y NO se borran al desinstalar).
; Compilar: iscc /DVersion=1.5.0 /DOrigen=..\publish PorteriaSTAT.iss

#ifndef Version
  #define Version "0.0.0"
#endif
#ifndef Origen
  #define Origen "..\publish"
#endif

[Setup]
AppId={{7B0E6C52-3F4A-4B8B-9C1E-5A2D8F0C7A11}
AppName=Portería STAT
AppVersion={#Version}
AppVerName=Portería STAT {#Version}
AppPublisher=STAT S.A.S.
AppPublisherURL=https://porteria.mystatapp.com/
AppSupportURL=https://porteria.mystatapp.com/
DefaultDirName={localappdata}\Programs\Porteria STAT
DefaultGroupName=Portería STAT
DisableProgramGroupPage=yes
DisableDirPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir=salida
OutputBaseFilename=Instalar-Porteria-STAT
SetupIconFile=..\src\StatPorteria.App\Marca\porteria.ico
UninstallDisplayIcon={app}\STAT Porteria.exe
UninstallDisplayName=Portería STAT
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "escritorio"; Description: "Crear un acceso directo en el escritorio"; GroupDescription: "Accesos directos:"

[Files]
Source: "{#Origen}\STAT Porteria.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\Portería STAT"; Filename: "{app}\STAT Porteria.exe"
Name: "{group}\Desinstalar Portería STAT"; Filename: "{uninstallexe}"
Name: "{userdesktop}\Portería STAT"; Filename: "{app}\STAT Porteria.exe"; Tasks: escritorio

[Run]
Filename: "{app}\STAT Porteria.exe"; Description: "Abrir Portería STAT"; Flags: nowait postinstall skipifsilent
; Actualización automática (instalación silenciosa): vuelve a abrir el programa al terminar.
Filename: "{app}\STAT Porteria.exe"; Flags: nowait; Check: WizardSilent
