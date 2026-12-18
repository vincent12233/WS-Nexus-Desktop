#requires -Version 7.4
# Install only. No draft, publication, credentials or signing key.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Commit,
    [string]$PreviousCheckout
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. "$PSScriptRoot/install-verified.ps1"
. "$PSScriptRoot/windows-release-tools.ps1"

$api = 'https://api.github.com/repos/vincent12233/WS-Nexus-Desktop'
$tag = 'v0.2.32'
$stem = 'WS-Nexus-0.2.32-Windows-x64'
$latest = Invoke-RestMethod "$api/releases/latest" -MaximumRetryCount 2 -ConnectionTimeoutSeconds 20 -OperationTimeoutSeconds 40
if ($latest.tag_name -cne $tag -or $latest.target_commitish -cne $commit -or $latest.draft -or $latest.prerelease) {
    throw '尚未确认指定的 v0.2.32 为最新正式版。没有执行安装或发起发布请求。'
}
$ref = Invoke-RestMethod "$api/git/ref/tags/$tag" -MaximumRetryCount 2 -ConnectionTimeoutSeconds 20 -OperationTimeoutSeconds 40
if ($ref.object.type -cne 'commit' -or $ref.object.sha -cne $commit) { throw '版本标签未指向已核实的提交。' }
$null = Test-VerifiedUpgrade
$cache = @()
if ($PreviousCheckout) {
    $build = Join-Path $PreviousCheckout 'build'
    Assert-UpgradePath $build
    if ([IO.Directory]::Exists($build)) {
        foreach ($dir in Get-ChildItem -LiteralPath $build -Directory) {
            if ($dir.Name -cmatch '^verify-[a-f0-9]{32}$') { $cache += $dir.FullName }
            if ($dir.Name -cmatch '^release-0\.2\.32-[a-f0-9]{32}$') { $cache += Join-Path $dir.FullName 'assets' }
        }
    }
}
$temp = [IO.Directory]::CreateTempSubdirectory('ws-032-upgrade-').FullName
try {
    $hash = Get-VerifiedReleaseFiles $latest '' $temp -Cache $cache
    Install-VerifiedRelease -Setup (Join-Path $temp "$stem-Setup.exe") -ExpectedHash $hash -Commit $commit
} finally {
    Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
}
