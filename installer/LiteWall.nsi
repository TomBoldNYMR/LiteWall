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

!define MUI_PAGE_CUSTOMFUNCTION_LEAVE CheckFolder
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

; Can this account write into $INSTDIR? Sets $0 to 1 if so, 0 if not.
!macro TryWrite
  StrCpy $0 0
  ClearErrors
  CreateDirectory "$INSTDIR"
  FileOpen $1 "$INSTDIR\.litewall-write-test" w
  IfErrors +4
    FileClose $1
    Delete "$INSTDIR\.litewall-write-test"
    StrCpy $0 1
!macroend

Function CheckFolder
  !insertmacro TryWrite
  StrCmp $0 1 +3
    MessageBox MB_ICONEXCLAMATION|MB_OK "LiteWall can't be installed in this folder without administrator rights, and it wouldn't be able to update itself there.$\r$\n$\r$\nPlease choose a folder in your own user area, such as the one suggested:$\r$\n$LOCALAPPDATA\Programs\LiteWall"
    Abort
FunctionEnd

Section "LiteWall"
  ; Silent update into a folder we can't write to (e.g. Program Files): use the personal folder instead.
  IfSilent 0 folder_ok
    !insertmacro TryWrite
    StrCmp $0 1 folder_ok
    StrCpy $INSTDIR "$LOCALAPPDATA\Programs\LiteWall"
  folder_ok:
  SetOutPath "$INSTDIR"
  ; Give a running LiteWall a moment to close by itself (the updater closes it), then make sure
  ; it's gone so its file isn't locked. Ignored if it isn't running.
  Sleep 1500
  nsExec::Exec 'taskkill /im LiteWall.exe /f'
  nsExec::Exec 'taskkill /im LiteWallPlayer.exe /f'
  Sleep 500

  File "LiteWall.exe"
  File "LiteWall.ico"
  !if /FileExists "LiteWallPlayer.exe"
    File "LiteWallPlayer.exe"   ; the C++ video player (optional, switched on in Options)
  !endif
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
  nsExec::Exec 'taskkill /im LiteWallPlayer.exe /f'
  Sleep 500
  ; Put back the wallpaper LiteWall replaced with a still of the video, and remove the sign-in task.
  ExecWait '"$INSTDIR\LiteWall.exe" --restore-wallpaper'
  ReadEnvStr $1 USERNAME
  nsExec::Exec 'schtasks /delete /tn "LiteWall - $1" /f'
  Delete "$INSTDIR\LiteWall.exe"
  Delete "$INSTDIR\LiteWallPlayer.exe"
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
