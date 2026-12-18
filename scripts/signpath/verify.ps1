#requires -Version 7.4
$projectBinaries = 'Nexus.Windows.exe','Nexus.Windows.dll','Nexus.Core.dll','Nexus.Uninstall.exe'

function Assert-ProjectMetadata([string]$File, [string]$BuildVersion) {
    $info = (Get-Item -LiteralPath $File -ErrorAction Stop).VersionInfo
    if ($info.ProductName -cne 'WS Nexus' -or $info.ProductVersion -cne $BuildVersion) {
        throw "Unexpected product or revision: $File"
    }
}

function Assert-FoundationSigner($Signature) {
    if ($Signature.Status -ne 'Valid' -or $Signature.SignatureType -ne 'Authenticode' -or
        !$Signature.TimeStamperCertificate -or !$Signature.SignerCertificate -or
        $Signature.SignerCertificate.Subject -eq $Signature.SignerCertificate.Issuer -or
        $Signature.SignerCertificate.GetNameInfo('SimpleName', $false) -cne 'SignPath Foundation') {
        throw 'Expected a valid, timestamped SignPath Foundation Authenticode signature.'
    }
}

function Assert-SignedProjectFile([string]$File, [string]$BuildVersion, [string]$SignTool) {
    Assert-ProjectMetadata $File $BuildVersion
    Assert-FoundationSigner (Get-AuthenticodeSignature -LiteralPath $File)
    & $SignTool verify /pa /all /tw /q $File
    if ($LASTEXITCODE -ne 0) { throw "SignTool verification failed: $File" }
}
