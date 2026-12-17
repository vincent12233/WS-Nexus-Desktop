; Test builds only. The native client owns confirmation, validation and rollback.
Target amd64-unicode
RequestExecutionLevel user
ManifestDPIAware true
Name "WS Nexus"
Caption "WS Nexus ${VERSION}-rc.${RC} · 自签名预发布"
OutFile "${OUTPUT}"
Icon "../Assets/WSNexus.ico"
SetCompressor zlib
CRCCheck force
AutoCloseWindow true
LoadLanguageFile "${NSISDIR}\Contrib\Language files\SimpChinese.nlf"
VIProductVersion "${VERSION}.${RC}"
VIAddVersionKey "ProductName" "WS Nexus"
VIAddVersionKey "FileDescription" "WS Nexus · 自签名预发布安装包"
VIAddVersionKey "FileVersion" "${VERSION}-rc.${RC}"
VIAddVersionKey "LegalCopyright" "WS Nexus"
BrandingText "仅供测试 · Windows 11 x64"
Page instfiles

Section
    InitPluginsDir
    SetOutPath "$PLUGINSDIR\WSNexus"
    SetDetailsPrint textonly
    DetailPrint "正在解压，请稍候。请备份资料并退出托盘中的 WS Nexus。"
    SetDetailsPrint none
    File /r "${PAYLOAD}\*"
    HideWindow
    ClearErrors
    ExecWait '"$OUTDIR\Nexus.Windows.exe" --install-local' $0
    IfErrors 0 done
        MessageBox MB_ICONSTOP "无法启动 WS Nexus 安装程序，请检查系统版本和文件完整性。"
        StrCpy $0 1
    done:
    SetOutPath "$TEMP"
    SetErrorLevel $0
SectionEnd
