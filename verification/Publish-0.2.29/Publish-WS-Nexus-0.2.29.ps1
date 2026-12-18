#requires -Version 7.4
# WS Nexus v0.2.29. Run on the original Windows signing PC.
# This invokes the pinned repository script with -Publish. Private keys stay on this PC.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw '请在原 Windows 11 x64 签名发布机运行。' }
. "$PSScriptRoot/PublishTools.ps1"
$repo = 'vincent12233/WS-Nexus-Desktop'
$commit = 'c0a994401d376fc5ebf6b69da3ab8a0a829043d0'
$artifact = [long]'17207196096'
$folder = Join-Path $env:USERPROFILE ('ws029-' + [guid]::NewGuid().ToString('N').Substring(0,8))
$tag = 'v0.2.29'
$stem = 'WS-Nexus-0.2.29-Windows-x64'
$expected = @("$stem-Setup.exe","$stem.zip",'SHA256SUMS.txt')
# Prevent accidental parallel runs. No private key is exported or uploaded.
$lock = [Threading.Mutex]::new($false, 'Local\WSNexus-Release-0.2.29')
$held = $false
try {
try { $held = $lock.WaitOne(0) } catch [Threading.AbandonedMutexException] { $held = $true }
if (!$held) { throw '已有发布窗口在运行，请查看原窗口，勿重复提交。' }
Write-Host '[1/5] 正在检查本机环境与原项目证书。'
if (![Environment]::UserInteractive -or [Environment]::OSVersion.Version.Build -lt 22621 -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw '请在 Windows 11 x64（22621 或以上）桌面上启动。'
}
if (Get-Process -Name Nexus.Windows -ErrorAction SilentlyContinue) {
    throw '请在系统托盘中退出 WS Nexus 后再开始签名验收。'
}
if (!(Get-Command git.exe -CommandType Application -ErrorAction SilentlyContinue)) { throw '请先安装 Git for Windows。' }
$cert = Get-Item 'Cert:\CurrentUser\My\47048BB9933E4D58DCF1555D61417AA4B20528AD' -ErrorAction SilentlyContinue
if (!$cert -or !$cert.HasPrivateKey) { throw '当前 Windows 用户没有原签名私钥。请使用签发 v0.2.28 的电脑和原 Windows 用户。请勿上传私钥。' }
if ($cert.NotAfter -lt (Get-Date) -or $cert.NotBefore -gt (Get-Date)) { throw '项目证书不在有效期内，请检查电脑时间和证书有效期。' }
Write-Host '[2/5] 正在查找签名和验收工具。缺少的工具将下载到本次运行的临时目录。'
$tools = Get-PublishTools
Write-Host "[3/5] 将在新目录 $folder 核对源码、签名、验收并发布 $tag。"
git clone --single-branch --branch main --depth 1 "https://github.com/$repo.git" $folder
Push-Location -LiteralPath $folder
try {
    if ((git rev-parse HEAD) -cne $commit -or (git status --porcelain)) { throw '源码有变化，未运行签名脚本。请核对 main 和构建来源。' }
    Write-Host '[4/5] 正在执行原签名机发布流程。请等待应用验收窗口自行结束。'
    & ./scripts/release-windows.ps1 -ArtifactId $artifact @tools -Publish
    $output = @(Get-ChildItem -LiteralPath ./build -Directory -Filter 'release-0.2.29-*')
    if ($output.Count -ne 1) { throw '请核对本机生成的安装文件。' }
    $assets = Join-Path $output[0].FullName 'assets'
    Write-Host '[5/5] 等待正式发布并核对三个公开附件。如网络中断，请先检查 GitHub，勿重复提交。'
    $latest = $null
    for ($i=0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 15
        $latest = Invoke-RestMethod "https://api.github.com/repos/$repo/releases/latest"
        if ($latest.tag_name -ceq $tag) { break }
        Write-Host "等待 GitHub 正式发布，当前 Latest 为 $($latest.tag_name)…"
    }
    if ($latest.tag_name -cne $tag -or $latest.target_commitish -cne $commit -or $latest.draft -or $latest.prerelease -or $latest.assets.Count -ne 3) {
        throw "尚未核实发布结果，请查看 https://github.com/$repo/actions/workflows/publish-stable.yml 。请勿重复上传或手动发布草稿。"
    }
    foreach ($name in $expected) {
        $file = $latest.assets | Where-Object { $_.name -ceq $name }
        $url = "https://github.com/$repo/releases/download/$tag/$name"
        $sha = (Get-FileHash -LiteralPath (Join-Path $assets $name) -Algorithm SHA256).Hash
        if ($file.browser_download_url -cne $url -or $file.digest -ne "sha256:$sha") { throw "公开附件元数据与本机不符 $name" }
        $download = Join-Path $folder "verify-$name"
        Invoke-WebRequest -Uri $url -OutFile $download
        if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -cne $sha) { throw "公开附件下载校验失败 $name" }
        Write-Host "$name  SHA-256 $sha"
    }
    Write-Host "已核实正式版和三个公开附件 $($latest.html_url)"
} finally { Pop-Location }
} finally {
    if ($held) { $lock.ReleaseMutex() }
    $lock.Dispose()
}
