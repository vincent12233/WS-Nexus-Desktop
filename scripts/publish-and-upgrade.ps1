#requires -Version 7.4
# Run from a fresh main checkout on the original signing workstation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateRange(1,[long]::MaxValue)][long]$ArtifactId,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Commit,
    [switch]$PublishOnly
)

. "$PSScriptRoot/stable-release.ps1"
. "$PSScriptRoot/windows-release-tools.ps1"
if (!$PublishOnly) { . "$PSScriptRoot/install-verified.ps1" }

if (!$IsWindows -or ![Environment]::UserInteractive -or [Environment]::OSVersion.Version.Build -lt 22621 -or
    [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw '请在原 Windows 11 x64 签名电脑上使用 64 位 PowerShell 7.4 或更新版本。'
}
$lock = $null
$held = $false
$temp = $null
Push-Location -LiteralPath "$PSScriptRoot/.."
try {
    $version = Get-StableVersion
    if ($version -cnotin '0.2.32','0.2.33') { throw '当前版本不支持此发布入口。' }
    if ($version -cne '0.2.32' -and !$PublishOnly) { throw '请指定 -PublishOnly，仅发布并校验，不覆盖安装。' }
    $tag = "v$version"
    $stem = "WS-Nexus-$version-Windows-x64"
    $lock = [Threading.Mutex]::new($false, "Local\WSNexus-Release-$version")
    try { $held = $lock.WaitOne(0) } catch [Threading.AbandonedMutexException] { $held = $true }
    if (!$held) { throw '已有发布窗口在运行，请查看原窗口。' }
    if ((git rev-parse HEAD) -cne $Commit -or (git branch --show-current) -cne 'main' -or
        (git status --porcelain)) {
        throw '请核对本次构建对应的 main 提交、版本及工作目录。'
    }
    if (Get-Process -Name Nexus.Windows -ErrorAction SilentlyContinue) {
        throw '请先从托盘完全退出 WS Nexus。'
    }
    if (!$PublishOnly) {
        try {
            $state = Test-VerifiedUpgrade
            if ($state -eq 'Ready') { Write-Host '已核实本机安装。正式发布后将备份、安装并核对资料库。' }
        } catch {
            Write-Warning "本机尚不具备自动升级条件，签名发布可继续。$($_.Exception.Message)"
        }
    }
    $latest = Invoke-RestMethod "$api/releases/latest" -MaximumRetryCount 2 -ConnectionTimeoutSeconds 20 -OperationTimeoutSeconds 40
    $result = @{}
    if ($latest.tag_name -cne $tag) {
        Assert-NewVersion $version $latest.tag_name
        $cert = Get-Item "Cert:\CurrentUser\My\$($pin.Thumbprint)" -ErrorAction SilentlyContinue
        if (!$cert.HasPrivateKey -or $cert.NotBefore -gt (Get-Date) -or $cert.NotAfter -lt (Get-Date)) {
            throw '当前用户没有可用的原项目私钥，请换回上次签名的 Windows 用户。不要导出私钥。'
        }
        Write-Host '正在校验签名和打包工具。缺少的工具将下载到临时目录。'
        $temp = [IO.Directory]::CreateTempSubdirectory('ws-nexus-release-').FullName
        $tools = Get-PublishTools $temp
        Write-Host '将下载构建包，校验通过后签名、打包和验收。通过后将提交正式发布请求。'
        & "$PSScriptRoot/release-windows.ps1" -ArtifactId $ArtifactId @tools -Publish -Result $result
        if (!$result.DraftId -or !$result.Assets) { throw '未确认发布请求。请核对 GitHub 草稿与工作流。' }
        for ($attempt=0; $attempt -lt 40; $attempt++) {
            Start-Sleep -Seconds 15
            $latest = Invoke-RestMethod "$api/releases/latest" -MaximumRetryCount 2 -ConnectionTimeoutSeconds 20 -OperationTimeoutSeconds 40
            if ($latest.tag_name -ceq $tag) { break }
            Write-Host "正在等待 $tag 正式发布，请勿重复提交。"
        }
    } else {
        Write-Host '该版本已发布，直接校验公开附件，不重复发布。'
    }
    if ($latest.tag_name -cne $tag -or $latest.target_commitish -cne $Commit -or $latest.draft -or
        $latest.prerelease -or ($result.DraftId -and $latest.id -ne $result.DraftId)) {
        throw "未核实指定提交的正式版，请检查 https://github.com/$repo/actions/workflows/publish-stable.yml"
    }
    $ref = Invoke-RestMethod "$api/git/ref/tags/$tag" -MaximumRetryCount 2 -ConnectionTimeoutSeconds 20 -OperationTimeoutSeconds 40
    if ($ref.object.type -cne 'commit' -or $ref.object.sha -cne $Commit) { throw '正式版标签与源码提交不一致。' }
    $download = Join-Path $PWD "build/verify-$([guid]::NewGuid().ToString('N'))"
    [void][IO.Directory]::CreateDirectory($download)
    $setupHash = Get-VerifiedReleaseFiles $latest $result.Assets $download -Version $version
    Write-Host "正式发布与三个公开附件核对通过。$($latest.html_url)"
    if ($PublishOnly) { return }
    Install-VerifiedRelease -Setup (Join-Path $download "$stem-Setup.exe") -ExpectedHash $setupHash -Commit $Commit
} finally {
    if ($temp) { Remove-Item -LiteralPath $temp -Force -Recurse -ErrorAction SilentlyContinue }
    if ($held) { $lock.ReleaseMutex() }
    if ($lock) { $lock.Dispose() }
    Pop-Location
}
