#requires -Version 7.4
# Offline fixtures only. No credentials, network, installed application or real database.
& {
    $ErrorActionPreference = 'Stop'
    . "$PSScriptRoot/install-verified.ps1"
    . "$PSScriptRoot/windows-release-tools.ps1"

    function Reject([scriptblock]$Action, [string]$Reason) {
        try { & $Action } catch {
            if ($_.Exception.Message -notmatch $Reason) { throw }
            return
        }
        throw "Unexpectedly accepted $Action"
    }
    function Save-ReleaseDownload { throw 'Unexpected network request' }
    function Get-UpgradeVersion([string]$Path) {
        if ($Path -eq $fake.WrongBinary) { return '0.2.31+' + ('f' * 40) }
        return $fake.Version
    }
    function Get-UpgradePaths { return $paths }
    function Get-Process { return $null }
    function Get-UpgradeInstallation { return $fake.Active }
    function Start-Process {
        if (!(Get-ChildItem -LiteralPath $paths.Copies -Recurse -Filter workspace.db)) { throw 'Missing backup' }
        $fake.Switches++
        $fake.Active = $after
        return @{ ExitCode=0 }
    }

    $tmp = [IO.Directory]::CreateTempSubdirectory('ws-upgrade-check-')
    try {
        $base = $tmp.FullName
        $paths = @{ Database="$base/workspace.db"; Copies="$base/backups" }
        $source = [IO.Directory]::CreateDirectory("$base/source").FullName
        $output = [IO.Directory]::CreateDirectory("$base/download").FullName
        [void][IO.Directory]::CreateDirectory("$source/Device")
        $files = 'Nexus.Windows.exe','Nexus.Windows.dll','Nexus.Core.dll','Nexus.Uninstall.exe',
            'WebView2Loader.dll','e_sqlcipher.dll','Device/login.mjs','Device/node.exe','Device/LICENSES.txt','Device/NODE-LICENSE.txt'
        $manifest = "$source/Nexus.files.sha256"
        $lines = foreach ($file in $files) {
            [IO.File]::WriteAllText("$source/$file", "synthetic $file")
            (Get-FileHash -LiteralPath "$source/$file").Hash + '  ' + $file
        }
        [IO.File]::WriteAllLines($manifest, [string[]]$lines)
        $digest = (Get-FileHash -LiteralPath $manifest).Hash
        $commit = 'a' * 40
        $record = @{ Version=''; Schema=13; Digest=$digest; Previous=$null }
        $fake = @{ Switches=0 }
        foreach ($patch in 30,31,32) {
            $record.Version = "0.2.$patch.0"
            $fake.Version = "0.2.$patch+$commit"
            Assert-UpgradeRecord $record $fake.Version $source
            foreach ($schema in 12,14,$true) {
                $bad = $record.Clone()
                $bad.Schema = $schema
                Reject { Assert-UpgradeRecord $bad $fake.Version $source } '安装记录'
            }
        }
        Reject { Assert-UpgradeRecord $record "0.2.31+$commit" $source } '安装记录'
        Reject { Assert-UpgradeRecord $record '0.2.32+short' $source } '安装记录'
        $fake.WrongBinary = Join-Path $source 'Nexus.Core.dll'
        Reject { Assert-UpgradeRecord $record $fake.Version $source } '版本不一致'
        $fake.WrongBinary = $null
        foreach ($extra in 'Nexus.Windows.EXE','../outside.dll','Device//node.exe','c:/external.exe') {
            [IO.File]::WriteAllLines($manifest, [string[]]($lines + "$digest  $extra"))
            $record.Digest = (Get-FileHash -LiteralPath $manifest).Hash
            Reject { Assert-UpgradeRecord $record $fake.Version $source } '不安全的路径'
        }
        [IO.File]::WriteAllLines($manifest, [string[]]$lines)
        $record.Digest = $digest
        [IO.File]::WriteAllText("$source/Device/login.mjs", 'tampered')
        Reject { Assert-UpgradeRecord $record $fake.Version $source } 'SHA-256'
        [IO.File]::WriteAllText("$source/Device/login.mjs", 'synthetic Device/login.mjs')

        $stem = 'WS-Nexus-0.2.32-Windows-x64'
        $setup = "$base/$stem-Setup.exe"
        $zip = "$base/$stem.zip"
        [IO.File]::WriteAllText($setup,'synthetic setup')
        [IO.Compression.ZipFile]::CreateFromDirectory($source,$zip)
        $setupHash = (Get-FileHash -LiteralPath $setup).Hash.ToLowerInvariant()
        $zipHash = (Get-FileHash -LiteralPath $zip).Hash.ToLowerInvariant()
        [IO.File]::WriteAllLines("$base/SHA256SUMS.txt", @("$setupHash  $stem-Setup.exe","$zipHash  $stem.zip"))
        $assets = foreach ($name in "$stem-Setup.exe","$stem.zip",'SHA256SUMS.txt') {
            @{ name=$name; state='uploaded'; digest='sha256:' + (Get-FileHash -LiteralPath "$base/$name").Hash.ToLowerInvariant()
               browser_download_url="https://github.com/vincent12233/WS-Nexus-Desktop/releases/download/v0.2.32/$name" }
        }
        $release = @{ tag_name='v0.2.32'; draft=$false; prerelease=$false; assets=$assets }
        $hash = Get-VerifiedReleaseFiles $release '' $output -Cache @($base) 6>$null
        if ($hash -cne $setupHash) { throw 'Unexpected setup hash' }
        Reject { Get-VerifiedReleaseFiles $release '' $output -Version '0.2.33' } '正式版类型'
        $release33 = @{ tag_name='v0.2.33'; draft=$false; prerelease=$false; assets=$assets }
        Reject { Get-VerifiedReleaseFiles $release33 '' $output -Version '0.2.33' } '公开附件元数据'
        $assets33 = foreach ($asset in $assets) {
            $entry = $asset.Clone()
            $entry.name = $asset.name.Replace('0.2.32','0.2.33')
            $entry.browser_download_url = $asset.browser_download_url.Replace('0.2.32','0.2.33')
            if ($entry.name -cne $asset.name) { [IO.File]::Copy("$base/$($asset.name)", "$base/$($entry.name)") }
            $entry
        }
        $release33.assets = $assets33
        $output33 = [IO.Directory]::CreateDirectory("$base/download33").FullName
        $verified33 = Get-VerifiedReleaseFiles $release33 $base $output33 -Version '0.2.33' -Cache @($base) 6>$null
        if ($verified33 -cne $setupHash) { throw 'Unexpected 0.2.33 setup hash' }
        $release.tag_name = 'v0.2.30'
        Reject { Get-VerifiedReleaseFiles $release '' $output -Cache @($base) } '正式版类型'
        $oldStamp = "$source/installed.json"
        [IO.File]::WriteAllText($oldStamp, 'synthetic old stamp')
        $fake.Active = @{ Id='b' * 32; Version="0.2.31+$commit"; Digest=$digest; Target="$source/Nexus.Windows.exe"
            Stamp=$oldStamp; StampHash=(Get-FileHash -LiteralPath $oldStamp).Hash }
        $after = @{ Id='c' * 32; Previous=$fake.Active.Id; Version=$fake.Version; Digest=$digest; Target="$source/Nexus.Windows.exe" }
        [IO.File]::WriteAllBytes($paths.Database, [Security.Cryptography.RandomNumberGenerator]::GetBytes(1024))
        $original = (Get-FileHash -LiteralPath $paths.Database).Hash
        $request = @{ Setup="$output/$stem-Setup.exe"; ExpectedHash=$hash; Commit=$commit }
        if ((Test-VerifiedUpgrade) -ne 'Ready') { throw 'Prior version not recognized' }
        $badSetup = $request.Clone()
        $badSetup.ExpectedHash = '0' * 64
        Reject { Install-VerifiedRelease @badSetup } 'SHA-256'
        $downloaded = Join-Path $output "$stem.zip"
        [IO.File]::AppendAllText($downloaded, 'tampered')
        Reject { Install-VerifiedRelease @request } 'SHA-256'
        [IO.File]::Copy($zip, $downloaded, $true)
        [IO.File]::WriteAllText(($paths.Database+'-wal'), 'busy')
        Reject { Install-VerifiedRelease @request } '数据库日志'
        [IO.File]::Delete(($paths.Database+'-wal'))
        Install-VerifiedRelease @request 6>$null
        Install-VerifiedRelease @request 6>$null
        if ((Test-VerifiedUpgrade) -ne 'Installed' -or $fake.Switches -ne 1) { throw 'Expected exactly one upgrade' }
        $backups = @(Get-ChildItem -LiteralPath $paths.Copies -Recurse -Filter workspace.db)
        if ($backups.Count -ne 1) { throw 'Expected one backup' }
        Assert-UpgradeHash $backups[0].FullName $original
        Assert-UpgradeHash $paths.Database $original
        Write-Host 'Offline v13 installation, manifest, backup, upgrade and idempotency checks passed.'
    } finally { $tmp.Delete($true) }
}
