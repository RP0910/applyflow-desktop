Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"

!ifndef VERSION
  !define VERSION "2.3.21"
!endif
!ifndef PUBLISHDIR
  !define PUBLISHDIR "..\publish\win-x64"
!endif
!ifndef OUTFILE
  !define OUTFILE "..\release\ApplyFlow-Setup-${VERSION}.exe"
!endif

!define APPNAME "ApplyFlow"
!define PUBLISHER "ApplyFlow"
!define EXENAME "ApplyFlow.exe"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\ApplyFlow"

Name "${APPNAME}"
OutFile "${OUTFILE}"
InstallDir "$LOCALAPPDATA\Programs\ApplyFlow"
InstallDirRegKey HKCU "Software\ApplyFlow" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma
BrandingText "ApplyFlow ${VERSION}"

!define MUI_ICON "..\icon.ico"
!define MUI_UNICON "..\icon.ico"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "Install ApplyFlow ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "This installs ApplyFlow on this Windows account.$\r$\n$\r$\nYour applications, resumes and settings stay in %APPDATA%\ApplyFlow, including data saved by the Electron version."
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXENAME}"
!define MUI_FINISHPAGE_RUN_TEXT "Start ApplyFlow"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

Function .onInit
  nsExec::ExecToLog 'taskkill /IM ApplyFlow.exe /F'
  Pop $0
FunctionEnd

Section "ApplyFlow" SecMain
  SetOutPath "$INSTDIR"
  File /r "${PUBLISHDIR}\*.*"

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  CreateDirectory "$SMPROGRAMS\ApplyFlow"
  CreateShortCut "$SMPROGRAMS\ApplyFlow\ApplyFlow.lnk" "$INSTDIR\${EXENAME}" "" "$INSTDIR\${EXENAME}" 0
  CreateShortCut "$SMPROGRAMS\ApplyFlow\Uninstall ApplyFlow.lnk" "$INSTDIR\Uninstall.exe"
  CreateShortCut "$DESKTOP\ApplyFlow.lnk" "$INSTDIR\${EXENAME}" "" "$INSTDIR\${EXENAME}" 0

  WriteRegStr HKCU "Software\ApplyFlow" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayName" "ApplyFlow"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTKEY}" "Publisher" "${PUBLISHER}"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\${EXENAME}"
  WriteRegStr HKCU "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${UNINSTKEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  nsExec::ExecToLog 'taskkill /IM ApplyFlow.exe /F'
  Pop $0

  Delete "$DESKTOP\ApplyFlow.lnk"
  Delete "$SMPROGRAMS\ApplyFlow\ApplyFlow.lnk"
  Delete "$SMPROGRAMS\ApplyFlow\Uninstall ApplyFlow.lnk"
  RMDir "$SMPROGRAMS\ApplyFlow"

  DeleteRegKey HKCU "${UNINSTKEY}"
  DeleteRegKey HKCU "Software\ApplyFlow"

  ; Keep %APPDATA%\ApplyFlow so applications and settings survive an uninstall.
  RMDir /r "$INSTDIR"
SectionEnd
