; SigxorTermWork installer (NSIS 3, Unicode).
;
; Per-user install to %LOCALAPPDATA%\Programs\SigxorTermWork, no elevation needed.
; User data stays in Documents\FNSoftware\SigxorTermWork and is only removed when the
; user confirms during uninstall.
;
; Build with:
;   makensis /DAPP_VERSION=0.1.0 /DSOURCE_EXE=... /DOUTFILE=... installer.nsi
;
; 本文件必须保存为 UTF-8 with BOM，否则 makensis 按 ANSI 解析中文会乱码。

Unicode True
ManifestDPIAware true
ManifestSupportedOS Win10

!include "MUI2.nsh"
!include "x64.nsh"

!ifndef APP_VERSION
    !error "APP_VERSION is required"
!endif
!ifndef SOURCE_EXE
    !error "SOURCE_EXE is required"
!endif
!ifndef OUTFILE
    !error "OUTFILE is required"
!endif
!ifndef APP_EXE
    !define APP_EXE "SigxorTermWork.exe"
!endif
!ifndef LICENSE_FILE
    !define LICENSE_FILE "..\LICENSE"
!endif
!ifndef NOTICE_FILE
    !define NOTICE_FILE "..\NOTICE"
!endif
!ifndef ICON_FILE
    !define ICON_FILE "..\SigxorTermWork\Resources\icon.ico"
!endif

!define APP_NAME "SigxorTermWork"
!define APP_DISPLAY_NAME "燧岚工作台"
!define APP_SEARCH_ALIAS "Sigxor Term Work"
!define PRODUCT_PUBLISHER "燧岚"
!define PRODUCT_UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}"
!define RUN_KEY "Software\Microsoft\Windows\CurrentVersion\Run"
!define SHORTCUT_DESC "SigxorTermWork 燧岚工作台：多终端与多工作空间管理"

; 旧标识 / 旧显示名（仅用于安装与卸载清理，BRAND-08）
!define APP_LEGACY_APP_NAME "TermWork"
!define APP_LEGACY_DISPLAY_NAME "燧岚终端台"
!define APP_LEGACY_ALIAS "TermDeck"
!define APP_LEGACY_EXE "TermWork.exe"
!define LEGACY_INSTALL_DIR "$LOCALAPPDATA\Programs\${APP_LEGACY_APP_NAME}"
!define LEGACY_UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_LEGACY_APP_NAME}"
!define UNINST_EXE "Uninstall.exe"

Name "${APP_DISPLAY_NAME} ${APP_VERSION}"
OutFile "${OUTFILE}"
InstallDir "$LOCALAPPDATA\Programs\${APP_NAME}"
InstallDirRegKey HKCU "${PRODUCT_UNINST_KEY}" "InstallLocation"
RequestExecutionLevel user
SetCompressor /SOLID lzma
SetCompressorDictSize 64
BrandingText "${PRODUCT_PUBLISHER}"

VIProductVersion "${APP_VERSION}.0"
VIAddVersionKey /LANG=2052 "ProductName" "${APP_DISPLAY_NAME}"
VIAddVersionKey /LANG=2052 "FileDescription" "${APP_DISPLAY_NAME} 安装程序"
VIAddVersionKey /LANG=2052 "FileVersion" "${APP_VERSION}"
VIAddVersionKey /LANG=2052 "ProductVersion" "${APP_VERSION}"
VIAddVersionKey /LANG=2052 "CompanyName" "${PRODUCT_PUBLISHER}"
VIAddVersionKey /LANG=2052 "LegalCopyright" "© 2026 pengcunfu <contact@fireneb.com>"

!define MUI_ABORTWARNING
!define MUI_ICON "${ICON_FILE}"
!define MUI_UNICON "${ICON_FILE}"
!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "运行 ${APP_DISPLAY_NAME}"
!define MUI_LICENSEPAGE_TEXT_TOP "请阅读以下许可协议。"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "${LICENSE_FILE}"
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

; ---------------------------------------------------------------------------
; Init: verify 64-bit Windows, check runtimes.
; ---------------------------------------------------------------------------
Function .onInit
    SetRegView 64
    SetShellVarContext current

    ${IfNot} ${RunningX64}
        MessageBox MB_ICONSTOP "本程序仅支持 64 位 Windows 10 / 11。" /SD IDOK
        Abort
    ${EndIf}

    ; The host is framework-dependent: warn when the .NET 10 Desktop Runtime is missing.
    ClearErrors
    FindFirst $0 $1 "$PROGRAMFILES64\dotnet\shared\Microsoft.WindowsDesktop.App\10.*"
    ${If} ${Errors}
        MessageBox MB_YESNO|MB_ICONQUESTION \
            "未检测到 .NET 10 Desktop Runtime。$\r$\n$\r$\n程序运行需要它，安装程序将继续。是否现在打开下载页面？" \
            /SD IDNO IDNO +2
        ExecShell "open" "https://dotnet.microsoft.com/download/dotnet/10.0"
    ${Else}
        FindClose $0
    ${EndIf}

    ; The Vue shell requires the WebView2 Runtime; the installer warns but continues.
    ClearErrors
    ReadRegStr $2 HKLM "SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}" "pv"
    ${If} $2 == ""
        ReadRegStr $2 HKLM "SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}" "pv"
    ${EndIf}
    ${If} $2 == ""
        ReadRegStr $2 HKCU "Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}" "pv"
    ${EndIf}
    ${If} $2 == ""
        MessageBox MB_YESNO|MB_ICONEXCLAMATION \
            "未检测到 Microsoft Edge WebView2 Runtime。$\r$\n$\r$\n界面需要它，安装程序将继续。是否现在打开下载页面？" \
            /SD IDYES IDNO +2
        ExecShell "open" "https://go.microsoft.com/fwlink/p/?LinkId=2124703"
    ${EndIf}
FunctionEnd

; ---------------------------------------------------------------------------
; Silent install (upgrade): start the app after install, matching the
; default-checked "run" option on the interactive finish page.
; ---------------------------------------------------------------------------
Function .onInstSuccess
    IfSilent 0 +2
    Exec '"$INSTDIR\${APP_EXE}"'
FunctionEnd

; ---------------------------------------------------------------------------
; Install
; ---------------------------------------------------------------------------
Section "主程序" SecMain
    SectionIn RO
    SetShellVarContext current

    ; Close the running app (gracefully first, then force) only when installation
    ; actually begins, so opening the installer never kills a running instance.
    nsExec::ExecToLog 'taskkill /IM "${APP_EXE}" /T'
    Pop $0
    Sleep 1200
    nsExec::ExecToLog 'taskkill /IM "${APP_EXE}" /F /T'
    Pop $0
    Sleep 300

    SetOutPath "$INSTDIR"
    SetOverwrite on

    File "/oname=${APP_EXE}" "${SOURCE_EXE}"
    File "/oname=NOTICE" "${NOTICE_FILE}"
    File "/oname=LICENSE" "${LICENSE_FILE}"

    WriteUninstaller "$INSTDIR\${UNINST_EXE}"

    ; 清理旧显示名「燧岚终端台」与旧标识 TermWork 遗留的开始菜单目录、快捷方式与桌面快捷方式（BRAND-08）
    Delete "$DESKTOP\${APP_LEGACY_DISPLAY_NAME}.lnk"
    Delete "$DESKTOP\燧岚工作台.lnk"
    Delete "$DESKTOP\${APP_LEGACY_APP_NAME}.lnk"
    Delete "$DESKTOP\${APP_LEGACY_ALIAS}.lnk"
    Delete "$DESKTOP\${APP_SEARCH_ALIAS}.lnk"

    Delete "$SMPROGRAMS\${APP_LEGACY_DISPLAY_NAME}\*.lnk"
    RMDir "$SMPROGRAMS\${APP_LEGACY_DISPLAY_NAME}"
    Delete "$SMPROGRAMS\燧岚工作台\*.lnk"
    RMDir "$SMPROGRAMS\燧岚工作台"
    Delete "$SMPROGRAMS\${APP_LEGACY_APP_NAME}\*.lnk"
    RMDir "$SMPROGRAMS\${APP_LEGACY_APP_NAME}"

    ; 清理旧标识 TermWork 遗留：旧实例、安装目录、自启值、卸载项与右键菜单
    nsExec::ExecToLog 'taskkill /IM "${APP_LEGACY_EXE}" /T'
    Pop $0
    Sleep 800
    nsExec::ExecToLog 'taskkill /IM "${APP_LEGACY_EXE}" /F /T'
    Pop $0
    Sleep 300

    Delete "${LEGACY_INSTALL_DIR}\${APP_LEGACY_EXE}.bak"
    Delete "${LEGACY_INSTALL_DIR}\${APP_LEGACY_EXE}.rollback"
    Delete "${LEGACY_INSTALL_DIR}\.update_ok"
    Delete "${LEGACY_INSTALL_DIR}\${APP_LEGACY_EXE}"
    Delete "${LEGACY_INSTALL_DIR}\NOTICE"
    Delete "${LEGACY_INSTALL_DIR}\LICENSE"
    Delete "${LEGACY_INSTALL_DIR}\${UNINST_EXE}"
    RMDir "${LEGACY_INSTALL_DIR}"

    DeleteRegValue HKCU "${RUN_KEY}" "${APP_LEGACY_APP_NAME}"
    DeleteRegKey HKCU "${LEGACY_UNINST_KEY}"
    DeleteRegKey HKCU "Software\Classes\Directory\shell\${APP_LEGACY_APP_NAME}"
    DeleteRegKey HKCU "Software\Classes\Directory\Background\shell\${APP_LEGACY_APP_NAME}"
    DeleteRegKey HKCU "Software\Classes\Drive\shell\${APP_LEGACY_APP_NAME}"

    ; 开始菜单目录统一为无空格的 SigxorTermWork；目录内只放「燧岚工作台」与
    ; 「Sigxor Term Work」两个启动快捷方式。不创建卸载快捷方式，卸载走
    ; Windows「设置 > 应用」中的卸载项。
    CreateDirectory "$SMPROGRAMS\${APP_NAME}"
    Delete "$SMPROGRAMS\${APP_NAME}\*.lnk"
    CreateShortCut "$SMPROGRAMS\${APP_NAME}\${APP_DISPLAY_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0 SW_SHOWNORMAL "" "${SHORTCUT_DESC}"
    CreateShortCut "$SMPROGRAMS\${APP_NAME}\${APP_SEARCH_ALIAS}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0 SW_SHOWNORMAL "" "${SHORTCUT_DESC}"

    WriteRegStr HKCU "${PRODUCT_UNINST_KEY}" "DisplayName" "${APP_DISPLAY_NAME}"
    WriteRegStr HKCU "${PRODUCT_UNINST_KEY}" "DisplayVersion" "${APP_VERSION}"
    WriteRegStr HKCU "${PRODUCT_UNINST_KEY}" "Publisher" "${PRODUCT_PUBLISHER}"
    WriteRegStr HKCU "${PRODUCT_UNINST_KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${PRODUCT_UNINST_KEY}" "DisplayIcon" "$INSTDIR\${APP_EXE}"
    WriteRegStr HKCU "${PRODUCT_UNINST_KEY}" "UninstallString" "$INSTDIR\${UNINST_EXE}"
    WriteRegStr HKCU "${PRODUCT_UNINST_KEY}" "QuietUninstallString" "$INSTDIR\${UNINST_EXE} /S"
    WriteRegDWORD HKCU "${PRODUCT_UNINST_KEY}" "NoModify" 1
    WriteRegDWORD HKCU "${PRODUCT_UNINST_KEY}" "NoRepair" 1
SectionEnd

; /o：桌面快捷方式为可选组件，默认不勾选，安装器不得默认在桌面创建快捷方式
Section /o "创建桌面快捷方式" SecDesktop
    SetShellVarContext current
    CreateShortCut "$DESKTOP\${APP_DISPLAY_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0 SW_SHOWNORMAL "" "${SHORTCUT_DESC}"
SectionEnd

; 资源管理器右键菜单：文件夹、文件夹空白处（当前目录）与磁盘根目录。
; 按当前用户写入 HKCU\Software\Classes，无需管理员权限；卸载时清理。
Section "添加右键菜单（在燧岚工作台打开）" SecContextMenu
    SetShellVarContext current
    SetRegView 64

    WriteRegStr HKCU "Software\Classes\Directory\shell\${APP_NAME}" "" "在燧岚工作台打开"
    WriteRegStr HKCU "Software\Classes\Directory\shell\${APP_NAME}" "Icon" "$INSTDIR\${APP_EXE},0"
    WriteRegStr HKCU "Software\Classes\Directory\shell\${APP_NAME}\command" "" '"$INSTDIR\${APP_EXE}" --open "%1"'

    WriteRegStr HKCU "Software\Classes\Directory\Background\shell\${APP_NAME}" "" "在燧岚工作台打开"
    WriteRegStr HKCU "Software\Classes\Directory\Background\shell\${APP_NAME}" "Icon" "$INSTDIR\${APP_EXE},0"
    WriteRegStr HKCU "Software\Classes\Directory\Background\shell\${APP_NAME}\command" "" '"$INSTDIR\${APP_EXE}" --open "%V"'

    WriteRegStr HKCU "Software\Classes\Drive\shell\${APP_NAME}" "" "在燧岚工作台打开"
    WriteRegStr HKCU "Software\Classes\Drive\shell\${APP_NAME}" "Icon" "$INSTDIR\${APP_EXE},0"
    WriteRegStr HKCU "Software\Classes\Drive\shell\${APP_NAME}\command" "" '"$INSTDIR\${APP_EXE}" --open "%1"'
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
    !insertmacro MUI_DESCRIPTION_TEXT ${SecMain} "${APP_DISPLAY_NAME} 主程序、开始菜单快捷方式与卸载程序。"
    !insertmacro MUI_DESCRIPTION_TEXT ${SecDesktop} "在桌面上创建 ${APP_DISPLAY_NAME} 快捷方式。"
    !insertmacro MUI_DESCRIPTION_TEXT ${SecContextMenu} "在文件夹、文件夹空白处与磁盘的右键菜单中添加「在燧岚工作台打开」。"
!insertmacro MUI_FUNCTION_DESCRIPTION_END

; ---------------------------------------------------------------------------
; Uninstall
; ---------------------------------------------------------------------------
Section "Uninstall"
    SetRegView 64
    SetShellVarContext current

    nsExec::ExecToLog 'taskkill /IM "${APP_EXE}" /T'
    Pop $0
    Sleep 800
    nsExec::ExecToLog 'taskkill /IM "${APP_EXE}" /F /T'
    Pop $0
    Sleep 300

    Delete "$DESKTOP\${APP_DISPLAY_NAME}.lnk"
    Delete "$DESKTOP\${APP_SEARCH_ALIAS}.lnk"
    Delete "$DESKTOP\${APP_LEGACY_DISPLAY_NAME}.lnk"
    Delete "$DESKTOP\燧岚工作台.lnk"
    Delete "$DESKTOP\${APP_LEGACY_APP_NAME}.lnk"
    Delete "$DESKTOP\${APP_LEGACY_ALIAS}.lnk"

    Delete "$SMPROGRAMS\${APP_NAME}\${APP_DISPLAY_NAME}.lnk"
    Delete "$SMPROGRAMS\${APP_NAME}\${APP_SEARCH_ALIAS}.lnk"
    Delete "$SMPROGRAMS\${APP_NAME}\卸载.lnk"
    Delete "$SMPROGRAMS\${APP_NAME}\${APP_LEGACY_APP_NAME}.lnk"
    RMDir "$SMPROGRAMS\${APP_NAME}"

    Delete "$SMPROGRAMS\${APP_LEGACY_DISPLAY_NAME}\*.lnk"
    RMDir "$SMPROGRAMS\${APP_LEGACY_DISPLAY_NAME}"
    Delete "$SMPROGRAMS\燧岚工作台\*.lnk"
    RMDir "$SMPROGRAMS\燧岚工作台"
    Delete "$SMPROGRAMS\${APP_LEGACY_APP_NAME}\*.lnk"
    RMDir "$SMPROGRAMS\${APP_LEGACY_APP_NAME}"

    Delete "$INSTDIR\${APP_EXE}"
    Delete "$INSTDIR\NOTICE"
    Delete "$INSTDIR\LICENSE"
    Delete "$INSTDIR\${UNINST_EXE}"
    RMDir "$INSTDIR"

    DeleteRegKey HKCU "${PRODUCT_UNINST_KEY}"
    DeleteRegKey HKCU "${LEGACY_UNINST_KEY}"
    DeleteRegValue HKCU "${RUN_KEY}" "${APP_NAME}"
    DeleteRegValue HKCU "${RUN_KEY}" "${APP_LEGACY_APP_NAME}"

    ; 清理右键菜单（新标识与旧标识）
    DeleteRegKey HKCU "Software\Classes\Directory\shell\${APP_NAME}"
    DeleteRegKey HKCU "Software\Classes\Directory\Background\shell\${APP_NAME}"
    DeleteRegKey HKCU "Software\Classes\Drive\shell\${APP_NAME}"
    DeleteRegKey HKCU "Software\Classes\Directory\shell\${APP_LEGACY_APP_NAME}"
    DeleteRegKey HKCU "Software\Classes\Directory\Background\shell\${APP_LEGACY_APP_NAME}"
    DeleteRegKey HKCU "Software\Classes\Drive\shell\${APP_LEGACY_APP_NAME}"

    ; 旧标识 TermWork 遗留的安装目录与进程
    nsExec::ExecToLog 'taskkill /IM "${APP_LEGACY_EXE}" /T'
    Pop $0
    Sleep 400
    nsExec::ExecToLog 'taskkill /IM "${APP_LEGACY_EXE}" /F /T'
    Pop $0
    Delete "${LEGACY_INSTALL_DIR}\${APP_LEGACY_EXE}.bak"
    Delete "${LEGACY_INSTALL_DIR}\${APP_LEGACY_EXE}.rollback"
    Delete "${LEGACY_INSTALL_DIR}\.update_ok"
    Delete "${LEGACY_INSTALL_DIR}\${APP_LEGACY_EXE}"
    Delete "${LEGACY_INSTALL_DIR}\NOTICE"
    Delete "${LEGACY_INSTALL_DIR}\LICENSE"
    Delete "${LEGACY_INSTALL_DIR}\${UNINST_EXE}"
    RMDir "${LEGACY_INSTALL_DIR}"

    MessageBox MB_YESNO|MB_ICONQUESTION \
        "是否同时删除用户配置与数据？$\r$\n$\r$\n包括 文档\FNSoftware\SigxorTermWork（工作空间列表、会话与缓存）。$\r$\n选择「否」将保留这些数据，重新安装后可继续使用。" \
        /SD IDNO IDNO +2
    RMDir /r "$DOCUMENTS\FNSoftware\SigxorTermWork"
SectionEnd
