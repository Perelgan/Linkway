Unicode True
RequestExecutionLevel user
SetCompressor /SOLID lzma

!include "MUI2.nsh"
!include "x64.nsh"
!ifndef APP_NAME
  !define APP_NAME "Linkway"
!endif
!define APP_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}"

Name "${APP_NAME}"
OutFile "${SETUP_FILE}"
InstallDir "$LOCALAPPDATA\Programs\${APP_NAME}"
Icon "..\VPNDesktop\Assets\Linkway.ico"
UninstallIcon "..\VPNDesktop\Assets\Linkway.ico"
VIProductVersion "${FILE_VERSION}"
VIAddVersionKey "ProductName" "Linkway"
VIAddVersionKey "FileDescription" "Linkway Windows Installer"
VIAddVersionKey "FileVersion" "${APP_VERSION}"
VIAddVersionKey "ProductVersion" "${APP_VERSION}"
VIAddVersionKey "LegalCopyright" "Perelgan"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\VPNDesktop.exe"
!define MUI_FINISHPAGE_RUN_NOTCHECKED
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "Russian"

!macro CheckState Uninstall
    InitPluginsDir
    File "/oname=$PLUGINSDIR\Check-InstallState.ps1" "${CHECK_STATE}"
    System::Call 'Kernel32::SetEnvironmentVariableW(w "LINKWAY_SETUP_UNINSTALL", w "${Uninstall}")'
    System::Call 'Kernel32::SetEnvironmentVariableW(w "LINKWAY_SETUP_LAUNCHER", w "$INSTDIR\VPNDesktop.exe")'
    nsExec::ExecToStack /TIMEOUT=15000 '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$PLUGINSDIR\Check-InstallState.ps1"'
    Pop $0
    Pop $1
    StrCmp $0 "0" done
    StrCmp $0 "10" running
    StrCmp $0 "11" startup
    MessageBox MB_OK|MB_ICONSTOP "Не удалось проверить, работает ли Linkway." /SD IDOK
    Goto stop
  running:
    MessageBox MB_OK|MB_ICONEXCLAMATION "Отключите VPN и выйдите из Linkway, включая окно в трее, затем повторите операцию." /SD IDOK
    Goto stop
  startup:
    MessageBox MB_OK|MB_ICONEXCLAMATION "В Linkway отключите подключение VPN при входе в Windows и повторите удаление." /SD IDOK
  stop:
    SetErrorLevel 2
    Abort
  done:
!macroend

Function .onInit
    SetShellVarContext current
    ${IfNot} ${RunningX64}
        MessageBox MB_OK|MB_ICONSTOP "Для Linkway требуется Windows x64." /SD IDOK
        SetErrorLevel 2
        Abort
    ${EndIf}
    SetRegView 64
    StrCpy $INSTDIR "$LOCALAPPDATA\Programs\${APP_NAME}"
FunctionEnd

Section "Linkway"
    !insertmacro CheckState 0
    SetOutPath "$INSTDIR"
    SetOverwrite on
    ClearErrors
    File /r "${BUNDLE_DIR}\*.*"
    IfErrors failed
    WriteUninstaller "$INSTDIR\Uninstall.exe"
    IfErrors failed
    CreateShortcut "$SMPROGRAMS\${APP_NAME}.lnk" "$INSTDIR\VPNDesktop.exe"
    IfErrors failed
    WriteRegStr HKCU "${APP_KEY}" "DisplayName" "${APP_NAME}"
    WriteRegStr HKCU "${APP_KEY}" "DisplayVersion" "${APP_VERSION}"
    WriteRegStr HKCU "${APP_KEY}" "Publisher" "Perelgan"
    WriteRegStr HKCU "${APP_KEY}" "DisplayIcon" "$INSTDIR\VPNDesktop.exe"
    WriteRegStr HKCU "${APP_KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${APP_KEY}" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
    WriteRegStr HKCU "${APP_KEY}" "QuietUninstallString" '$\"$INSTDIR\Uninstall.exe$\" /S'
    WriteRegDWORD HKCU "${APP_KEY}" "NoModify" 1
    WriteRegDWORD HKCU "${APP_KEY}" "NoRepair" 1
    IfErrors failed
    Goto complete
  failed:
    MessageBox MB_OK|MB_ICONSTOP "Не удалось установить Linkway. Закройте приложение и повторите установку." /SD IDOK
    SetErrorLevel 3
    Abort
  complete:
SectionEnd

Function un.onInit
    SetShellVarContext current
    SetRegView 64
    StrCmp $INSTDIR "$LOCALAPPDATA\Programs\${APP_NAME}" safe
    SetErrorLevel 2
    Abort
  safe:
FunctionEnd

Section "Uninstall"
    !insertmacro CheckState 1
    ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "VPNDesktop"
    StrCmp $0 '$\"$INSTDIR\VPNDesktop.exe$\"' 0 +2
    DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "VPNDesktop"
    !include "${UNINSTALL_FILES}"
    Delete "$SMPROGRAMS\${APP_NAME}.lnk"
    DeleteRegKey HKCU "${APP_KEY}"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"
SectionEnd
