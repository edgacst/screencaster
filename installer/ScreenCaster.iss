#define MyAppName "ScreenCaster"
; 버전은 build-installer.ps1이 ScreenCaster.csproj의 <Version>을 읽어 /DMyAppVersion=으로 넘겨 준다.
#ifndef MyAppVersion
  #define MyAppVersion "1.3.2"
#endif
#define MyAppPublisher "에드가씨에스트"
#define MyAppContact "010-8447-9973"
#define MyAppExeName "ScreenCaster.exe"

[Setup]
AppId={{7DF81A8D-B7D5-4F17-9F52-4AF79EE3A84D}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppContact={#MyAppContact}
AppComments=화면, 웹캠 및 마이크 녹화 프로그램 · 문의 {#MyAppContact}
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} 설치 프로그램 · 문의 {#MyAppContact}
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=ScreenCaster_Setup_{#MyAppVersion}_win-x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\ScreenCaster\Assets\ScreenCaster.ico
SetupLogging=yes
CloseApplications=yes
RestartApplications=no
UninstallDisplayName={#MyAppName} {#MyAppVersion}
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[Tasks]
Name: "desktopicon"; Description: "바탕 화면에 바로가기 만들기"; GroupDescription: "추가 바로가기:"; Flags: unchecked

[Files]
Source: "..\artifacts\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{#MyAppName} 실행"; Flags: nowait postinstall skipifsilent
; 앱 안의 자동 업데이트(조용한 설치)가 끝나면 ScreenCaster를 다시 실행한다.
Filename: "{app}\{#MyAppExeName}"; Flags: nowait; Check: WizardSilent
