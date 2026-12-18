
  #define MyAppName "Rig2Cast Station Bridge"
  #define MyAppVersion "1.2"
  #define MyAppPublisher "Rig2Cast YO3HEX"
  #define MyAppURL "https://www.rig2cast.com/"
  #define MyAppExeName "Rig2Cast.StationBridge.Windows.exe"

  [Setup]
  AppId={{847AA341-0374-445E-B996-8A3C8F603403}
  AppName={#MyAppName}
  AppVersion={#MyAppVersion}
  AppPublisher={#MyAppPublisher}
  AppPublisherURL={#MyAppURL}
  AppSupportURL={#MyAppURL}
  AppUpdatesURL={#MyAppURL}

  DefaultDirName={localappdata}\Programs\{#MyAppName}
  DefaultGroupName={#MyAppName}
  DisableProgramGroupPage=yes
  PrivilegesRequired=lowest

  ArchitecturesAllowed=x64compatible
  ArchitecturesInstallIn64BitMode=x64compatible

  UninstallDisplayIcon={app}\{#MyAppExeName}
  OutputDir=C:\HAM_RADIO\PROJECTS\HAMLIB_PORT\Rig2Cast\samples\Rig2Cast.CatBridge.Windows\Distro
  OutputBaseFilename=Rig2CastBridgeSetup
  Compression=lzma2
  SolidCompression=yes
  WizardStyle=modern dynamic

  CloseApplications=yes
  RestartApplications=no

  [Languages]
  Name: "english"; MessagesFile: "compiler:Default.isl"

  [Files]
  Source: "C:\HAM_RADIO\PROJECTS\HAMLIB_PORT\Rig2Cast\samples\Rig2Cast.CatBridge.Windows\bin\Release\net10.0-windows\win-x64\publish\{#MyAppExeName}"; \
      DestDir: "{app}"; \
      Flags: ignoreversion

  [Icons]
  Name: "{group}\{#MyAppName}"; \
      Filename: "{app}\{#MyAppExeName}"

  Name: "{group}\Uninstall {#MyAppName}"; \
      Filename: "{uninstallexe}"

  [Registry]
  Root: HKCU; \
      Subkey: "Software\Classes\rig2cast-bridge"; \
      ValueType: string; \
      ValueName: ""; \
      ValueData: "URL:Rig2Cast Station Bridge"; \
      Flags: uninsdeletekey

  Root: HKCU; \
      Subkey: "Software\Classes\rig2cast-bridge"; \
      ValueType: string; \
      ValueName: "URL Protocol"; \
      ValueData: ""

  Root: HKCU; \
      Subkey: "Software\Classes\rig2cast-bridge\DefaultIcon"; \
      ValueType: string; \
      ValueName: ""; \
      ValueData: """{app}\{#MyAppExeName}"",0"

  Root: HKCU; \
      Subkey: "Software\Classes\rig2cast-bridge\shell\open\command"; \
      ValueType: string; \
      ValueName: ""; \
      ValueData: """{app}\{#MyAppExeName}"" ""%1"""

  [Run]
  Filename: "{app}\{#MyAppExeName}"; \
      Description: "Open Rig2Cast Bridge settings"; \
      Flags: nowait postinstall skipifsilent
