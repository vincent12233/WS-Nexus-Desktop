; Manual Windows release. The native x64 client owns confirmation, validation and rollback.
Target x86-unicode
RequestExecutionLevel user
ManifestDPIAware true
Name "WS Nexus"
Caption "WS Nexus ${VERSION} 安装程序"
OutFile "${OUTPUT}"
Icon "../Assets/WSNexus.ico"
SetCompressor zlib
CRCCheck force
AutoCloseWindow true
LoadLanguageFile "${NSISDIR}\Contrib\Language files\SimpChinese.nlf"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductVersion" "${VERSION}+${REVISION}"
VIAddVersionKey "ProductName" "WS Nexus"
VIAddVersionKey "FileDescription" "WS Nexus Windows x64 安装程序"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "WS Nexus"
BrandingText "WS Nexus · Windows 11 x64"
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
