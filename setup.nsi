Unicode True
!uninstfinalize '"${SIGNTOOL}" sign /q /fd SHA256 /s My /sha1 ${THUMB} "%1"' = 0
!include "MUI2.nsh"
!include "x64.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!define UNKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\Namao"
!define MUI_ICON "Rill\Namao.ico"
!define MUI_UNICON "Rill\Namao.ico"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\Namao.exe"
!define MUI_FINISHPAGE_RUN_PARAMETERS "--keep-in-tray"
!define MUI_FINISHPAGE_RUN_TEXT "Open Namao and keep downloads running in the tray"
!define MUI_FINISHPAGE_SHOWREADME
!define MUI_FINISHPAGE_SHOWREADME_TEXT "Start Namao in the tray when I sign in to Windows"
!define MUI_FINISHPAGE_SHOWREADME_FUNCTION StartWithWindows
!define RUNKEY "Software\Microsoft\Windows\CurrentVersion\Run"
!define MUI_WELCOMEPAGE_TEXT "Install Namao for your Windows account. The Windows runtime and media tools are included.$\r$\n$\r$\nIf you already use Namao, choose Exit from the tray before continuing.$\r$\n$\r$\nBrowser integration is optional. You can enable it later in Settings."
!define MUI_FINISHPAGE_TEXT "Use Add links to start a download. For video controls, open Settings, enable the browser connection and load the included extension. The Start menu includes a setup guide."
Name "Namao"
Caption "Namao Setup"
OutFile "dist\Namao-Setup-x64.exe"
InstallDir "$LOCALAPPDATA\Programs\Namao"
RequestExecutionLevel user
SetCompressor /FINAL zlib
ShowInstDetails nevershow
BrandingText "Namao   /   ${RELEASE}"
VIProductVersion "${RELEASE}.0"
VIAddVersionKey "ProductName" "Namao"
VIAddVersionKey "FileDescription" "Namao Download Manager Setup"
VIAddVersionKey "FileVersion" "${RELEASE}"
VIAddVersionKey "LegalCopyright" "Namao contributors"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Function StartWithWindows
  SetRegView 64
  ReadRegStr $0 HKCU "${RUNKEY}" "Namao"
  StrCmp $0 "" 0 done
  WriteRegStr HKCU "${RUNKEY}" "Namao" '"$INSTDIR\Namao.exe" --tray'
  done:
FunctionEnd

Var ExtractOnly
Var Upgrade
Var Destination
Var Backup
Var Attempts
; Reject equal versions and downgrades, even if a different update won the race.
Function CheckUpgrade
  StrCmp $Upgrade 1 0 allowed
  IfFileExists "$Destination\Namao.exe" 0 deny
  IfFileExists "$Destination\Namao.Bridge.exe" 0 deny
  IfFileExists "$Destination\Namao.files" 0 deny
  IfFileExists "$Destination\Namao.sig" 0 deny
  ClearErrors
  GetDLLVersion "$Destination\Namao.exe" $R0 $R1
  IfErrors deny
  IntCmpU $R0 ${VERSIONHIGH} patch allowed deny
  patch:
  IntCmpU $R1 ${VERSIONLOW} deny allowed deny
  deny:
    SetErrorLevel 5
    Abort
  allowed:
FunctionEnd

!macro CheckUnlocked FILE BUSY
  ; OPEN_EXISTING, write access, exclusive. Never create an absent executable.
  System::Call 'kernel32::CreateFileW(w "${FILE}", i 0x40000000, i 0, p 0, i 3, i 0x80, p 0) p .r0'
  StrCmp $0 -1 ${BUSY}
  System::Call 'kernel32::CloseHandle(p r0)'
!macroend
Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "Namao requires 64-bit Windows." /SD IDOK
    Abort
  ${EndIf}
  StrCpy $ExtractOnly 0
  StrCpy $Upgrade 0
  ${GetParameters} $0
  ClearErrors
  ${GetOptions} $0 "/NAMAOUPDATE" $1
  IfErrors regular
    IfSilent 0 refused
    ${GetFileName} "$INSTDIR" $1
    StrCmp $1 "Namao" 0 refused
    IfFileExists "$INSTDIR\Namao.sig" 0 refused
    IfFileExists "$INSTDIR\Namao.files" 0 refused
    IfFileExists "$INSTDIR\Namao.exe" 0 refused
    StrCpy $Upgrade 1
    StrCpy $Destination "$INSTDIR"
    Call CheckUpgrade
    Return
  refused:
    SetErrorLevel 3
    Abort
  regular:
  ClearErrors
  ${GetOptions} $0 "/EXTRACTONLY" $1
  IfErrors normal
    IfSilent 0 normal
    StrCpy $ExtractOnly 1
    Return
  normal:
    StrCpy $INSTDIR "$LOCALAPPDATA\Programs\Namao"
    IfFileExists "$INSTDIR\Namao.exe" 0 done
    !insertmacro CheckUnlocked "$INSTDIR\Namao.exe" locked
    Goto done
  locked:
    MessageBox MB_ICONSTOP "Exit Namao from the system tray and try again." /SD IDOK
    Abort
  done:
FunctionEnd

Section "Namao"
  SetShellVarContext current
  SetRegView 64
  StrCpy $Destination "$INSTDIR"
  StrCmp $ExtractOnly 1 payload
  StrCmp $Upgrade 1 stage
  IfFileExists "$Destination\Namao.exe" 0 payload
  stage:
  Call CheckUpgrade
  StrCpy $Backup "$Destination.previous-${RELEASE}"
  IfFileExists "$Backup\*.*" blocked
  StrCpy $INSTDIR "$Destination.incoming-${RELEASE}"
  ; Require a new staging directory. A concurrent setup must not share it.
  System::Call 'kernel32::CreateDirectoryW(w "$INSTDIR", p 0) i .r0'
  StrCmp $0 0 blocked
  payload:
  ClearErrors
  SetOutPath "$INSTDIR"
  SetOverwrite on
  !include "dist\install-files.nsh"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  IfErrors blocked
  StrCmp $ExtractOnly 1 done
  StrCmp "$Destination" "$INSTDIR" register
  SetOutPath "$TEMP"
  StrCpy $Attempts 60
  retry:
    Call CheckUpgrade
    ClearErrors
    !insertmacro CheckUnlocked "$Destination\Namao.exe" wait
    !insertmacro CheckUnlocked "$Destination\Namao.Bridge.exe" wait
    Call CheckUpgrade
    Rename "$Destination" "$Backup"
    IfErrors wait
    Rename "$INSTDIR" "$Destination"
    IfErrors rollback
    StrCpy $INSTDIR "$Destination"
    StrCmp $Upgrade 1 0 register
    ReadRegStr $0 HKCU "${UNKEY}" "InstallLocation"
    StrCmp "$0" "$Destination" 0 done
    Goto register
  wait:
    IntOp $Attempts $Attempts - 1
    IntCmp $Attempts 0 blocked blocked
    Sleep 500
    Goto retry
  rollback:
    Rename "$Backup" "$Destination"
  blocked:
    SetErrorLevel 4
    MessageBox MB_ICONSTOP "Setup could not replace Namao. Check the current and previous folders." /SD IDOK
    Abort
  register:
  CreateShortcut "$SMPROGRAMS\Namao.lnk" "$INSTDIR\Namao.exe"
  CreateShortcut "$SMPROGRAMS\Namao Guide.lnk" "$INSTDIR\Namao-Guide.html"
  WriteRegStr HKCU "${UNKEY}" "DisplayName" "Namao"
  WriteRegStr HKCU "${UNKEY}" "DisplayVersion" "${RELEASE}"
  WriteRegStr HKCU "${UNKEY}" "DisplayIcon" "$INSTDIR\Namao.exe"
  WriteRegStr HKCU "${UNKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${UNKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNKEY}" "NoRepair" 1
  done:
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  SetRegView 64
  ReadRegStr $0 HKCU "${UNKEY}" "InstallLocation"
  StrCmp $0 "$INSTDIR" 0 files
  IfFileExists "$INSTDIR\Namao.exe" 0 shortcuts
  ClearErrors
  !insertmacro CheckUnlocked "$INSTDIR\Namao.exe" locked
  ExecWait '"$INSTDIR\Namao.exe" --disconnect-browser' $0
  IntCmp $0 0 shortcuts locked locked
  shortcuts:
  ReadRegStr $1 HKCU "${RUNKEY}" "Namao"
  StrCmp $1 '"$INSTDIR\Namao.exe" --tray' 0 +2
    DeleteRegValue HKCU "${RUNKEY}" "Namao"
  Delete "$SMPROGRAMS\Namao.lnk"
  Delete "$SMPROGRAMS\Namao Guide.lnk"
  DeleteRegKey HKCU "${UNKEY}"
  files:
  !include "dist\uninstall-files.nsh"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  Goto done
  locked:
  MessageBox MB_ICONSTOP "Exit Namao from the system tray and try again." /SD IDOK
  Abort
  done:
SectionEnd
