#requires -Version 7.4
# Offline checks only. No token, persisted key, tag or release.
. "$PSScriptRoot/stable-release.ps1"

function Assert-Blocked([scriptblock]$action) {
    try { & $action } catch { return }
    throw "未拦截 $action"
}

$version = Get-StableVersion
Assert-NewVersion '0.10.0' 'v0.9.10'
foreach ($bad in '0.2.27','0.2.26','0.2.28-rc.1','0.2.28-alpha','0.2.28-beta','0.2.28-test',
    '0.2.28-preview','0.2.28+build','0.2.28测试版','0.2.028','0.2.28.1','v0.2.28',"0.2.28`n") {
    Assert-Blocked { Assert-NewVersion $bad 'v0.2.27' }
}

$plan = @{tag_name="v$version"; name='WS Nexus'; target_commitish='a'*40; draft=$true; prerelease=$false}
$draft = $plan.Clone()
$draft.id = 123
$stem = "WS-Nexus-$version-Windows-x64"
$draft.assets = foreach ($file in "$stem-Setup.exe","$stem.zip",'SHA256SUMS.txt') {
    @{ name=$file; size=10; state='uploaded'; digest='sha256:'+('a'*64) }
}
$proof = Get-ReleaseProof $plan $draft
$key = [Security.Cryptography.RSA]::Create(2048)
$padding = [Security.Cryptography.RSASignaturePadding]::Pss
$request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=Memory', $key, 'SHA256', $padding)
$now = [DateTimeOffset]::UtcNow
$certificate = $request.CreateSelfSigned($now.AddMinutes(-1), $now.AddMinutes(5))
try {
    $sig = [Convert]::ToBase64String($key.SignData($proof, 'SHA256', $padding))
    Assert-ReleaseSignature $certificate $proof $sig
    Assert-Blocked { Assert-ReleaseSignature $pin $proof $sig }
    $draft.assets[0].digest = 'sha256:'+('b'*64)
    Assert-Blocked { Assert-ReleaseSignature $certificate (Get-ReleaseProof $plan $draft) $sig }
    $draft.prerelease = $true
    Assert-Blocked { Get-ReleaseProof $plan $draft }
    $draft.prerelease = $false
    $draft.assets[0].name = "$stem-test.exe"
    Assert-Blocked { Get-ReleaseProof $plan $draft }
    $draft.assets = $draft.assets[1..2]
    Assert-Blocked { Get-ReleaseProof $plan $draft }
} finally {
    $certificate.Dispose()
    $key.Dispose()
}
Write-Host "正式版发布规则检查通过，源码版本 $version。"
