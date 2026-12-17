#requires -Version 7.4
# Exercise the published app in its own temporary workspace, never the user's installation.
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Directory).Path
$exe = Join-Path $root 'Nexus.Windows.exe'
$id = [DateTime]::UtcNow.Ticks
$qa = @{ WSNEXUS_QA_ONLY = '1'; WSNEXUS_CHECK_ID = "$id"; TMP = $env:TEMP }
$app = Start-Process $exe -ArgumentList '--check-install' -WorkingDirectory $root -Environment $qa -PassThru
if (!$app.WaitForExit(510000)) { throw 'Windows install check timed out' }
$report = Get-Content -Raw -LiteralPath "$env:TEMP/WS-Nexus-install-$id.json" | ConvertFrom-Json
$hash = (Get-FileHash -LiteralPath (Join-Path $root 'Nexus.files.sha256')).Hash
$summary = "Windows $($report.windowsBuild), WebView2 $($report.webView2), $($report.phase), exit $($app.ExitCode) $($report.launchError)"
if ($app.ExitCode -ne 0 -or !$report.passed -or $report.phase -ne 'complete' -or $report.manifestSha256 -ne $hash) {
    Write-Host "::error::$summary"
    throw 'Installation, switch or rollback failed'
}
Write-Host "::notice::$summary manifest SHA256 $hash"
