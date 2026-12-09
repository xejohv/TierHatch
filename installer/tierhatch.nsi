Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"

; TierHatch 安装脚本。
; 与 ClipHatch 版本的最大差别：不再注册系统服务，也不再建 SYSTEM 计划任务。
; EasyTier 的 easytier-core.exe 由主程序作为子进程托管，退出即收，
; 所以这里只需要把二进制放到位，其余交给程序自己管理。

!define APPNAME "TierHatch"
!define VERSION "1.0.14"
!define PUBLISHER "TierHatch"

Name "${APPNAME}"
OutFile "..\out\TierHatch-${VERSION}-win-x64-setup.exe"
InstallDir "$PROGRAMFILES64\${APPNAME}"
InstallDirRegKey HKLM "Software\${APPNAME}" "InstallDir"
RequestExecutionLevel admin
SetCompressor /SOLID lzma

VIProductVersion "1.0.14.0"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "CompanyName" "${PUBLISHER}"
VIAddVersionKey "FileDescription" "${APPNAME} - EasyTier 与剪贴板/文件同步一体化客户端"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Copyright (c) 2026 xejohv"

!define MUI_ICON "..\stage\icon.ico"
!define MUI_UNICON "..\stage\icon.ico"
!define MUI_WELCOMEPAGE_TITLE "TierHatch 安装"
!define MUI_WELCOMEPAGE_TEXT "本安装包将安装：$\r$\n$\r$\n  • EasyTier（虚拟组网内核）$\r$\n  • TierHatch ${VERSION}（跨机剪贴板与文件同步）$\r$\n$\r$\n装好后任务栏会出现 TierHatch 图标。第一次使用只需粘贴一条连接信息，组网与配对一次完成，不需要注册账号。"

!define MUI_FINISHPAGE_RUN "$INSTDIR\TierHatch.exe"
!define MUI_FINISHPAGE_RUN_TEXT "立即启动 TierHatch"
!define MUI_FINISHPAGE_SHOWREADME "$INSTDIR\使用说明.txt"
!define MUI_FINISHPAGE_SHOWREADME_TEXT "查看使用说明"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "..\LICENSE"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

Function .onInit
  ; 装到 Program Files、写 HKLM，快捷方式也要对全体用户可见；
  ; 否则提权后 $SMPROGRAMS 落在管理员账户下，普通用户开始菜单里看不到。
  SetShellVarContext all
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "本安装包仅支持 64 位 Windows。"
    Abort
  ${EndIf}
FunctionEnd

Section "TierHatch 核心" SecCore
  SectionIn RO

  ; 先结束旧进程再覆盖文件，否则正在运行的 exe 无法替换。
  ; 同时杀 ClipboardSync.exe：早期版本主程序叫这个名字，两个进程并存会双监听、双 offer。
  ; 也杀 easytier-core.exe：上一次退出不干净时会占住 RPC 端口。
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM TierHatch.exe'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM ClipboardSync.exe'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM easytier-core.exe'
  Sleep 2000

  SetOutPath "$INSTDIR"
  SetOverwrite on
  File "..\stage\TierHatch\TierHatch.exe"
  ; 必须落在 Assets 子目录：快捷方式、卸载项和程序内部都按 Assets\tierhatch.ico 引用，
  ; 之前直接解到安装根目录，导致三者同时指向一个不存在的路径。
  SetOutPath "$INSTDIR\Assets"
  File "..\stage\TierHatch\Assets\tierhatch.ico"
  SetOutPath "$INSTDIR"
  File "..\LICENSE"
  File "..\installer\使用说明.txt"

  ; EasyTier 整套随包：core 负责组网，cli 负责状态查询，
  ; 同目录的 dll 与 driver 是 Windows 下创建虚拟网卡所必需的。
  SetOutPath "$INSTDIR\EasyTier"
  File /r "..\stage\EasyTier\*.*"

  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\uninstall.exe"

  CreateDirectory "$SMPROGRAMS\${APPNAME}"
  CreateShortcut "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk" "$INSTDIR\TierHatch.exe" "" "$INSTDIR\Assets\tierhatch.ico" 0
  CreateShortcut "$SMPROGRAMS\${APPNAME}\卸载 ${APPNAME}.lnk" "$INSTDIR\uninstall.exe"

  ; 桌面上只能有一个图标。老版本创建在当前用户桌面，新版本创建在公共桌面，
  ; 两个位置同时存在时 Windows 会把同名 lnk 显示成两个图标。先两边清干净再建。
  SetShellVarContext current
  Delete "$DESKTOP\${APPNAME}.lnk"
  SetShellVarContext all
  Delete "$DESKTOP\${APPNAME}.lnk"
  CreateShortcut "$DESKTOP\${APPNAME}.lnk" "$INSTDIR\TierHatch.exe" "" "$INSTDIR\Assets\tierhatch.ico" 0

  WriteRegStr HKLM "Software\${APPNAME}" "InstallDir" "$INSTDIR"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayName" "${APPNAME}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "Publisher" "${PUBLISHER}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayIcon" "$INSTDIR\TierHatch.exe,0"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "UninstallString" "$INSTDIR\uninstall.exe"
  WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "NoModify" 1
  WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "NoRepair" 1
SectionEnd

Function un.onInit
  SetShellVarContext all
FunctionEnd

Section "Uninstall"
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM TierHatch.exe'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM easytier-core.exe'
  Sleep 1500

  Delete "$INSTDIR\TierHatch.exe"
  Delete "$INSTDIR\uninstall.exe"
  Delete "$INSTDIR\LICENSE"
  Delete "$INSTDIR\使用说明.txt"
  Delete "$INSTDIR\Assets\tierhatch.ico"
  Delete "$INSTDIR\tierhatch.ico"

  RMDir /r "$INSTDIR\EasyTier"
  RMDir /r "$INSTDIR\Assets"
  RMDir "$INSTDIR"

  Delete "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk"
  Delete "$SMPROGRAMS\${APPNAME}\卸载 ${APPNAME}.lnk"
  RMDir "$SMPROGRAMS\${APPNAME}"
  Delete "$DESKTOP\${APPNAME}.lnk"
  SetShellVarContext current
  Delete "$DESKTOP\${APPNAME}.lnk"
  SetShellVarContext all

  DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}"
  DeleteRegKey HKLM "Software\${APPNAME}"

  ; 用户数据（%APPDATA%\TierHatch、%LOCALAPPDATA%\TierHatch\cache）刻意保留：
  ; 配置、日志和没领走的文件都不该在卸载时被连带删掉。
SectionEnd