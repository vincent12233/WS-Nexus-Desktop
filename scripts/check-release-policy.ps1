#requires -Version 7.4
# Offline checks only. No token, persisted key, tag or release.
. "$PSScriptRoot/stable-release.ps1"

function Assert-Blocked([scriptblock]$action) {
    try { & $action } catch { return }
    throw "未拦截 $action"
}

. "$PSScriptRoot/signpath/verify.ps1"
foreach ($config in 'windows-binaries','windows-setup') {
    $expected = if ($config -eq 'windows-binaries') { $projectBinaries } else { 'Setup.exe' }
    [xml]$xml = Get-Content "$PSScriptRoot/signpath/$config.xml" -Raw
    $set = $xml.'artifact-configuration'.'zip-file'.'pe-file-set'
    if ($set.'product-name' -cne 'WS Nexus' -or $set.'product-version' -cne '${version}' -or
        (Compare-Object @($expected) @($set.include.path) -CaseSensitive) -or
        $null -eq $set.'for-each'.'authenticode-sign') {
        throw "Invalid signing configuration: $config"
    }
}
function New-SignerExample {
    $signer = [pscustomobject]@{ Subject='CN=SignPath Foundation'; Issuer='CN=Issuer' }
    $signer | Add-Member -MemberType ScriptMethod -Name GetNameInfo -Value { $this.Subject.Substring(3) }
    return @{ Status='Valid'; SignatureType='Authenticode'; TimeStamperCertificate=$true; SignerCertificate=$signer }
}
Assert-FoundationSigner (New-SignerExample)
foreach ($status in 'NotSigned','NotTrusted','UnknownError','HashMismatch') {
    $example = New-SignerExample
    $example.Status = $status
    Assert-Blocked { Assert-FoundationSigner $example }
}
$example = New-SignerExample
$example.TimeStamperCertificate = $null
Assert-Blocked { Assert-FoundationSigner $example }
$example = New-SignerExample
$example.SignerCertificate.Subject = 'CN=Another publisher'
Assert-Blocked { Assert-FoundationSigner $example }
$example = New-SignerExample
$example.SignerCertificate.Issuer = $example.SignerCertificate.Subject
Assert-Blocked { Assert-FoundationSigner $example }

. "$PSScriptRoot/windows-installer.ps1"
foreach ($allowed in '0.2.29','0.2.30') {
    if ((Get-ReleaseArtifactName $allowed) -cne 'Build-Windows-X64') { throw "项目证书构建来源错误 $allowed" }
}
foreach ($other in '0.2.28','0.2.31','0.2.29-rc','0.2.290','0.2.300','0.2.030','v0.2.30','0.2.30-rc','0.2.30+build',"0.2.30`n",'1.0.0') {
    if ((Get-ReleaseArtifactName $other) -cne 'Signed-Windows-X64') { throw "错误允许项目签名 $other" }
}
$local = @{ Status='NotTrusted'; SignatureType='Authenticode'; SignerCertificate=$pin; TimeStamperCertificate=$true }
Assert-LocalReleaseSigner $local $pin
foreach ($status in 'HashMismatch','NotSigned','NotSupportedFileFormat') {
    $badLocal = $local.Clone()
    $badLocal.Status = $status
    Assert-Blocked { Assert-LocalReleaseSigner $badLocal $pin }
}
$badLocal = $local.Clone()
$badLocal.SignerCertificate = @{ Thumbprint='0000' }
Assert-Blocked { Assert-LocalReleaseSigner $badLocal $pin }
$badLocal = $local.Clone()
$badLocal.TimeStamperCertificate = $null
Assert-Blocked { Assert-LocalReleaseSigner $badLocal $pin }
try {
    Set-LocalReleaseSignature 'missing' '0.2.31' ('a'*40) 'missing' $pin
    throw '未拦截后续版本的项目签名。'
} catch {
    if ($_.Exception.Message -cne '此版本不允许使用原项目证书签名。') { throw }
}

$notes = Get-ReleaseDescription '0.2.30' ('a'*40)
foreach ($required in '归档列表','删除账号','历史消息保留','加密备份','升级至 v13','0.2.29 和更早版本无法打开','未知发布者','WS-Nexus-0.2.30-Windows-x64-Setup.exe') {
    if (!$notes.Contains($required)) { throw "0.2.30 发布说明缺失 $required" }
}
if ($notes.Contains('SignPath') -or !(Get-ReleaseDescription '0.2.29' ('a'*40)).Contains('边同步边回复') -or
    !(Get-ReleaseDescription '0.2.31' ('a'*40)).Contains('SignPath Foundation')) {
    throw '发布说明与版本或签名策略不符。'
}

$version = Get-StableVersion
Assert-NewVersion '0.10.0' 'v0.9.10'
Assert-NewVersion '0.2.30' 'v0.2.29'
Assert-Blocked { Assert-NewVersion '0.2.30' 'v0.2.30' }
foreach ($bad in '0.2.27','0.2.26','0.2.28-rc.1','0.2.28-alpha','0.2.28-beta','0.2.28-test',
    '0.2.28-preview','0.2.28+build','0.2.28测试版','0.2.028','0.2.28.1','v0.2.28',"0.2.28`n") {
    Assert-Blocked { Assert-NewVersion $bad 'v0.2.27' }
}

foreach ($sample in '0.2.29','0.2.30','0.2.31',$version) {
    $plan = @{tag_name="v$sample"; name='WS Nexus'; target_commitish='a'*40; draft=$true; prerelease=$false}
    $draft = $plan.Clone()
    $draft.id = 123
    $stem = "WS-Nexus-$sample-Windows-x64"
    $draft.assets = foreach ($file in "$stem-Setup.exe","$stem.zip",'SHA256SUMS.txt') {
        @{ name=$file; size=10; state='uploaded'; digest='sha256:'+('a'*64) }
    }
    $proof = Get-ReleaseProof $plan $draft
    $expectedDomain = if ($sample -cin '0.2.29','0.2.30') { 'WS-Nexus-Desktop/stable/v1' } else { 'WS-Nexus-Desktop/stable/signpath/v2' }
    if ([Text.Encoding]::UTF8.GetString($proof).Split("`n")[0] -cne $expectedDomain) { throw "发布签名版本错误 $sample" }
}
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
& "$PSScriptRoot/check-release-download.ps1"
Write-Host "正式版发布规则检查通过，源码版本 $version。"
