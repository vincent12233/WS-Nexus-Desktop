#requires -Version 7.4
# Both the Windows build rehearsal and the signing workstation use the same NSIS recipe.
function Resolve-ReleaseTool([string]$Path, [string]$Name, [string[]]$Locations) {
    if ($Path) { return (Get-Command -Name $Path -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source }
    foreach ($candidate in $Locations) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) { return (Resolve-Path -LiteralPath $candidate).Path }
    }
    $command = Get-Command -Name $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$command) { throw "未找到 $Name，请指定工具的完整路径。" }
    return $command.Source
}

function Get-ReleaseNSIS([string]$Path, [string]$Work) {
    if ($Path) { return Resolve-ReleaseTool $Path 'makensis.exe' }
    foreach ($base in ${env:ProgramFiles(x86)},$env:ProgramFiles) {
        $installed = "$base/NSIS/makensis.exe"
        if (Test-Path -LiteralPath $installed -PathType Leaf) {
            if ((& $installed /VERSION) -match '^v?3[.]13($|\D)') { return $installed }
        }
    }
    # Same version and archive digest as the SignPath build. Never use an unverified download.
    $archive = Join-Path $Work 'nsis.zip'
    Invoke-WebRequest 'https://downloads.sourceforge.net/project/nsis/NSIS%203/3.13/nsis-3.13.zip' -UserAgent 'curl/8.10.1' -OutFile $archive -MaximumRetryCount 2
    if ((Get-FileHash -LiteralPath $archive).Hash -cne 'BA63DFFC4410EE89193E1CB5A41989991BD77C61068DA17E3156D136B7B0B3D8') {
        throw 'NSIS 3.13 checksum mismatch.'
    }
    Expand-Archive -LiteralPath $archive -DestinationPath "$Work/nsis"
    return (Resolve-Path -LiteralPath "$Work/nsis/nsis-3.13/Bin/makensis.exe").Path
}

function New-WindowsSetup([string]$MakeNsis, [string]$App, [string]$Setup, [string]$Version, [string]$Revision) {
    if ($Revision -cnotmatch '\A[0-9a-f]{40}\z' -or (Test-Path -LiteralPath $Setup)) { throw '提交号无效或输出文件已存在。' }
    & $MakeNsis /INPUTCHARSET UTF8 /V2 /WX "/DVERSION=$Version" "/DREVISION=$Revision" "/DPAYLOAD=$App" "/DOUTPUT=$Setup" "$PSScriptRoot/windows-setup.nsi"
    Assert-ProjectMetadata $Setup "$Version+$Revision"
}

function Assert-InstallerPayload([string]$SevenZip, [string]$Setup, [string]$Expected, [string]$Work) {
    & $SevenZip x $Setup "-o$Work/extracted" -y
    $extracted = Join-Path "$Work/extracted" '$PLUGINSDIR/WSNexus'
    function Get-PayloadHashes([string]$folder) {
        Get-ChildItem -LiteralPath $folder -Recurse -File -Force | ForEach-Object {
            "$([IO.Path]::GetRelativePath($folder, $_.FullName)) $((Get-FileHash -LiteralPath $_.FullName).Hash)"
        }
    }
    if (Compare-Object (Get-PayloadHashes $Expected) (Get-PayloadHashes $extracted) -CaseSensitive) {
        throw '安装器与 ZIP 内容不一致。'
    }
}

function Assert-LocalReleaseSigner($Signature, $Certificate) {
    # Trust is pinned to the existing project key. A self-signed chain is not publicly trusted.
    if ($Signature.SignatureType -ne 'Authenticode' -or !$Signature.SignerCertificate -or
        $Signature.SignerCertificate.Thumbprint -cne $Certificate.Thumbprint -or
        !$Signature.TimeStamperCertificate -or $Signature.Status -notin 'Valid','NotTrusted','UnknownError') {
        throw '项目签名、证书或时间戳不符。'
    }
}

function Set-LocalReleaseSignature([string]$File, [string]$Version, [string]$Revision, [string]$SignTool, $Certificate) {
    if ((Get-ReleaseArtifactName $Version) -cne 'Build-Windows-X64') { throw '此版本不允许使用原项目证书签名。' }
    Assert-ProjectMetadata $File "$Version+$Revision"
    if ((Get-AuthenticodeSignature -LiteralPath $File).Status -ne 'NotSigned') { throw "拒绝替换已有签名 $File" }
    & $SignTool sign /fd SHA256 /sha1 $Certificate.Thumbprint /d "WS Nexus $Version" /tr http://timestamp.digicert.com /td SHA256 $File
    if ($LASTEXITCODE -ne 0) { throw "项目签名失败 $File" }
    Assert-LocalReleaseSigner (Get-AuthenticodeSignature -LiteralPath $File) $Certificate
}
