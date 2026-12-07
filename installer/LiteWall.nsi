; LiteWall installer (built with makensis; see scripts/build-release.sh).
;
; Per-user install into %LOCALAPPDATA%\Programs\LiteWall - no admin prompt, so the
; auto-updater can install new versions silently with /S. Your settings and notes
; live in %APPDATA%\LiteWall and are never touched here, so they survive updates
; and uninstalls.

Unicode true
!include "MUI2.nsh"

!ifndef VERSION
  !define VERSION "0.0.0"
!endif
!ifndef REPO
  !define REPO ""
!endif
!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\LiteWall"

Name "LiteWall"
OutFile "..\dist\LiteWall-${VERSION}-setup.exe"
RequestExecutionLevel user
InstallDir "$LOCALAPPDATA\Programs\LiteWall"
InstallDirRegKey HKCU "Software\LiteWall" "InstallDir"
SetCompressor /SOLID lzma
ShowInstDetails show
ShowUninstDetails show

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "LiteWall"
VIAddVersionKey "FileDescription" "LiteWall installer"
VIAddVersionKey "FileVersion" "${VERSION}.0"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "CompanyName" "LiteWall"
VIAddVersionKey "LegalCopyright" "LiteWall"

!define MUI_ICON "LiteWall.ico"
!define MUI_UNICON "LiteWall.ico"
!define MUI_FINISHPAGE_RUN "$INSTDIR\LiteWall.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Start LiteWall now"

!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Section "LiteWall"
  SetOutPath "$INSTDIR"
  ; Give a running LiteWall a moment to close by itself (the updater closes it), then make sure
  ; it's gone so its file isn't locked. Ignored if it isn't running.
  Sleep 1500
  nsExec::Exec 'taskkill /im LiteWall.exe /f'
  Sleep 500

  File "LiteWall.exe"
  File "LiteWall.ico"
  WriteUninstaller "$INSTDIR\uninstall.exe"

  CreateShortcut "$SMPROGRAMS\LiteWall.lnk" "$INSTDIR\LiteWall.exe" "" "$INSTDIR\LiteWall.ico"

  WriteRegStr HKCU "Software\LiteWall" "InstallDir" "$INSTDIR"
  !if "${REPO}" != ""
    ; Where to look for updates (backup for the copy built into LiteWall.exe).
    WriteRegStr HKCU "Software\LiteWall" "UpdateRepo" "${REPO}"
  !endif
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayName" "LiteWall"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINST_KEY}" "Publisher" "LiteWall"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\LiteWall.ico"
  WriteRegStr HKCU "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegStr HKCU "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoRepair" 1

  ; After a silent update, start LiteWall again from wherever it was installed.
  IfSilent 0 +2
    Exec '"$INSTDIR\LiteWall.exe"'
SectionEnd

Section "Uninstall"
  nsExec::Exec 'taskkill /im LiteWall.exe /f'
  Sleep 500
  Delete "$INSTDIR\LiteWall.exe"
  Delete "$INSTDIR\LiteWall.ico"
  Delete "$INSTDIR\uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$SMPROGRAMS\LiteWall.lnk"
  ; Don't start a deleted LiteWall at next logon.
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "LiteWall"
  DeleteRegKey HKCU "${UNINST_KEY}"
  DeleteRegKey HKCU "Software\LiteWall"
  ; Settings and notes in %APPDATA%\LiteWall are left in place on purpose.
SectionEnd
