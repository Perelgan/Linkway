Unicode True
SetCompressor zlib

!include "MUI2.nsh"
!include "x64.nsh"
!include "Sections.nsh"
!ifndef APP_NAME
  !define APP_NAME "Linkway"
!endif
!define APP_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}"
!define MULTIUSER_EXECUTIONLEVEL Highest
!define MULTIUSER_MUI
!define MULTIUSER_USE_PROGRAMFILES64
!define MULTIUSER_INSTALLMODE_COMMANDLINE
!define MULTIUSER_INSTALLMODE_DEFAULT_CURRENTUSER
!define MULTIUSER_INSTALLMODE_DEFAULT_REGISTRY_KEY "${APP_KEY}"
!define MULTIUSER_INSTALLMODE_DEFAULT_REGISTRY_VALUENAME "InstallLocation"
!define MULTIUSER_INSTALLMODE_INSTDIR "${APP_NAME}"
!define MULTIUSER_INSTALLMODE_INSTDIR_REGISTRY_KEY "${APP_KEY}"
!define MULTIUSER_INSTALLMODE_INSTDIR_REGISTRY_VALUENAME "InstallLocation"
!define MULTIUSER_INSTALLMODE_FUNCTION LoadShortcutChoices
!define MULTIUSER_INIT_TEXT_ALLUSERSNOTPOSSIBLE "Для установки Linkway для всех пользователей нужны права администратора."
!include "MultiUser.nsh"

Var OriginalDirectory
Var RegisteredDirectory

Name "${APP_NAME}"
OutFile "${SETUP_FILE}"
Icon "..\Linkway\Assets\Linkway.ico"
UninstallIcon "..\Linkway\Assets\Linkway.ico"
VIProductVersion "${FILE_VERSION}"
VIAddVersionKey "ProductName" "Linkway"
VIAddVersionKey "FileDescription" "Linkway Windows Installer"
VIAddVersionKey "FileVersion" "${APP_VERSION}"
VIAddVersionKey "ProductVersion" "${APP_VERSION}"
VIAddVersionKey "LegalCopyright" "Perelgan"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MULTIUSER_PAGE_INSTALLMODE
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE DirectorySelected
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\Linkway.exe"
!define MUI_FINISHPAGE_RUN_NOTCHECKED
!define MUI_FINISHPAGE_RUN_FUNCTION LaunchLinkway
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "Russian"

!macro CheckState Uninstall
    InitPluginsDir
    File "/oname=$PLUGINSDIR\Check-InstallState.ps1" "${CHECK_STATE}"
    System::Call 'Kernel32::SetEnvironmentVariableW(w "LINKWAY_SETUP_UNINSTALL", w "${Uninstall}")'
    System::Call 'Kernel32::SetEnvironmentVariableW(w "LINKWAY_SETUP_LAUNCHER", w "$INSTDIR\Linkway.exe")'
    System::Call 'Kernel32::SetEnvironmentVariableW(w "LINKWAY_SETUP_DIRECTORY", w "$INSTDIR")'
    System::Call 'Kernel32::SetEnvironmentVariableW(w "LINKWAY_SETUP_REGISTERED", w "$RegisteredDirectory")'
    System::Call 'Kernel32::SetEnvironmentVariableW(w "LINKWAY_SETUP_SCOPE", w "$MultiUser.InstallMode")'
    nsExec::ExecToStack /TIMEOUT=15000 '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$PLUGINSDIR\Check-InstallState.ps1"'
    Pop $0
    Pop $1
    StrCmp $0 "0" done
    StrCmp $0 "10" running
    StrCmp $0 "11" startup
    StrCmp $0 "13" directory
    StrCmp $0 "14" permissions
    StrCpy $0 12
    MessageBox MB_OK|MB_ICONSTOP "Не удалось проверить, работает ли Linkway." /SD IDOK
    Goto stop
  running:
    MessageBox MB_OK|MB_ICONEXCLAMATION "Отключите VPN и выйдите из Linkway, включая окно в трее, затем повторите операцию." /SD IDOK
    Goto stop
  startup:
    MessageBox MB_OK|MB_ICONEXCLAMATION "В Linkway отключите подключение VPN при входе в Windows и повторите удаление." /SD IDOK
    Goto stop
  directory:
    MessageBox MB_OK|MB_ICONEXCLAMATION "Выберите отдельную пустую папку на локальном диске. Чтобы перенести установленный Linkway, сначала удалите его." /SD IDOK
    Goto stop
  permissions:
    MessageBox MB_OK|MB_ICONSTOP "Для установки для всех пользователей выберите папку на диске NTFS, доступную для изменения только администраторам. Можно использовать папку по умолчанию в Program Files." /SD IDOK
  stop:
    SetErrorLevel $0
    Abort
  done:
!macroend

Function .onInit
    ${IfNot} ${RunningX64}
        MessageBox MB_OK|MB_ICONSTOP "Для Linkway требуется Windows x64." /SD IDOK
        SetErrorLevel 2
        Abort
    ${EndIf}
    SetRegView 64
    StrCpy $OriginalDirectory $INSTDIR
    !insertmacro MULTIUSER_INIT
    StrCmp $OriginalDirectory "" ready
    StrCpy $INSTDIR $OriginalDirectory
  ready:
FunctionEnd

Section "Linkway"
    SectionIn RO
    Call NormalizeDirectory
    ReadRegStr $RegisteredDirectory SHCTX "${APP_KEY}" "InstallLocation"
    ReadRegStr $0 HKCU "${APP_KEY}" "InstallLocation"
    ReadRegStr $1 HKLM "${APP_KEY}" "InstallLocation"
    ${If} $MultiUser.InstallMode == "AllUsers"
        StrCpy $1 $0
    ${EndIf}
    ${If} $1 != ""
    ${AndIf} $1 == $INSTDIR
        MessageBox MB_OK|MB_ICONSTOP "Эта папка используется установкой Linkway с другим набором пользователей." /SD IDOK
        SetErrorLevel 2
        Abort
    ${EndIf}
    !insertmacro CheckState 0
    SetOutPath "$INSTDIR"
    SetOverwrite on
    ClearErrors
    File /r "${BUNDLE_DIR}\*.*"
    IfErrors failed
    ; Preserve custom/pinned shortcuts and existing scheduled task actions.
    ${If} ${FileExists} "$INSTDIR\VPNDesktop.exe"
        CopyFiles /SILENT "$INSTDIR\Linkway.exe" "$INSTDIR\VPNDesktop.exe"
        IfErrors failed
    ${EndIf}
    WriteUninstaller "$INSTDIR\Uninstall.exe"
    IfErrors failed
    WriteRegStr SHCTX "${APP_KEY}" "DisplayName" "${APP_NAME}"
    WriteRegStr SHCTX "${APP_KEY}" "DisplayVersion" "${APP_VERSION}"
    WriteRegStr SHCTX "${APP_KEY}" "Publisher" "Perelgan"
    WriteRegStr SHCTX "${APP_KEY}" "DisplayIcon" "$INSTDIR\Linkway.exe"
    WriteRegStr SHCTX "${APP_KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr SHCTX "${APP_KEY}" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
    WriteRegStr SHCTX "${APP_KEY}" "QuietUninstallString" '$\"$INSTDIR\Uninstall.exe$\" /S'
    WriteRegDWORD SHCTX "${APP_KEY}" "EstimatedSize" ${SIZE_KIB}
    WriteRegDWORD SHCTX "${APP_KEY}" "NoModify" 1
    WriteRegDWORD SHCTX "${APP_KEY}" "NoRepair" 1
    IfErrors failed
    Delete "$SMPROGRAMS\${APP_NAME}.lnk"
    Delete "$DESKTOP\${APP_NAME}.lnk"
    Goto complete
  failed:
    MessageBox MB_OK|MB_ICONSTOP "Не удалось установить Linkway. Закройте приложение и повторите установку." /SD IDOK
    SetErrorLevel 3
    Abort
  complete:
SectionEnd

Section "Ярлык в меню Пуск" SecStartMenu
    CreateShortcut "$SMPROGRAMS\${APP_NAME}.lnk" "$INSTDIR\Linkway.exe"
    CreateShortcut "$SMPROGRAMS\${APP_NAME} — восстановление сети.lnk" "$INSTDIR\Linkway.exe" "--restore-network"
SectionEnd

Section /o "Ярлык на рабочем столе" SecDesktop
    CreateShortcut "$DESKTOP\${APP_NAME}.lnk" "$INSTDIR\Linkway.exe"
SectionEnd

Function DirectorySelected
    Call NormalizeDirectory
    ReadRegStr $RegisteredDirectory SHCTX "${APP_KEY}" "InstallLocation"
    !insertmacro CheckState 0
FunctionEnd

Function NormalizeDirectory
    System::Call 'Kernel32::GetFullPathNameW(w "$INSTDIR", i ${NSIS_MAX_STRLEN}, w .r0, p 0) i .r1'
    ${If} $1 > 0
    ${AndIf} $1 < ${NSIS_MAX_STRLEN}
        StrCpy $INSTDIR $0
    ${EndIf}
    StrCpy $0 $INSTDIR 1 -1
    ${If} $0 == "\"
        StrCpy $INSTDIR $INSTDIR -1
    ${EndIf}
FunctionEnd

Function LoadShortcutChoices
    ReadRegStr $0 SHCTX "${APP_KEY}" "InstallLocation"
    ${If} $0 == ""
    ${OrIf} ${FileExists} "$SMPROGRAMS\${APP_NAME}.lnk"
        !insertmacro SelectSection ${SecStartMenu}
    ${Else}
        !insertmacro UnselectSection ${SecStartMenu}
    ${EndIf}
    ${If} ${FileExists} "$DESKTOP\${APP_NAME}.lnk"
        !insertmacro SelectSection ${SecDesktop}
    ${Else}
        !insertmacro UnselectSection ${SecDesktop}
    ${EndIf}
FunctionEnd

Function LaunchLinkway
    ExecShell "open" "$WINDIR\explorer.exe" '$\"$INSTDIR\Linkway.exe$\"' SW_SHOWNORMAL
FunctionEnd

Function un.onInit
    SetRegView 64
    StrCpy $OriginalDirectory $INSTDIR
    !insertmacro MULTIUSER_UNINIT
    ReadRegStr $0 HKCU "${APP_KEY}" "InstallLocation"
    ${If} $0 == $OriginalDirectory
        Call un.MultiUser.InstallMode.CurrentUser
    ${Else}
        Call un.MultiUser.InstallMode.AllUsers
    ${EndIf}
    ReadRegStr $RegisteredDirectory SHCTX "${APP_KEY}" "InstallLocation"
    ${If} $RegisteredDirectory == ""
    ${OrIf} $RegisteredDirectory != $OriginalDirectory
        MessageBox MB_OK|MB_ICONSTOP "Для удаления Linkway запустите удаление из списка установленных приложений. Для общей установки нужны права администратора." /SD IDOK
        SetErrorLevel 2
        Abort
    ${EndIf}
    StrCpy $INSTDIR $OriginalDirectory
FunctionEnd

Section "Uninstall"
    !insertmacro CheckState 1
    ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "Linkway"
    StrCmp $0 '$\"$INSTDIR\Linkway.exe$\"' 0 +2
    DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "Linkway"
    !include "${UNINSTALL_FILES}"
    Delete "$SMPROGRAMS\${APP_NAME}.lnk"
    Delete "$SMPROGRAMS\${APP_NAME} — восстановление сети.lnk"
    Delete "$DESKTOP\${APP_NAME}.lnk"
    DeleteRegKey SHCTX "${APP_KEY}"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"
SectionEnd
