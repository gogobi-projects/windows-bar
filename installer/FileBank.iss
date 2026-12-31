#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

[Setup]
AppId=GogobiProjects.FileBank
AppName=File Bank
AppVersion={#AppVersion}
AppPublisher=gogobi-projects
AppPublisherURL=https://github.com/gogobi-projects/windows-bar
DefaultDirName={localappdata}\Programs\FileBank
DefaultGroupName=File Bank
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
MinVersion=10.0
AppMutex=Local\FileBank_109D7E
CloseApplications=no
UninstallDisplayIcon={app}\FileBank.exe
OutputDir=work
OutputBaseFilename=FileBankSetup

[Files]
Source: "work\FileBank.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\File Bank"; Filename: "{app}\FileBank.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\FileBank.exe"; Description: "Launch File Bank"; Flags: nowait postinstall skipifsilent
