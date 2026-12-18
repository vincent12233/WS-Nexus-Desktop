#requires -Version 7.4
# Dot-source only. The caller supplies the SHA-256 and commit verified by the publisher.
function Assert-UpgradePath([string]$Path) {
    if (![IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\') -or
        [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Path)).DriveType -eq 'Network') {
        throw '升级文件必须使用本机绝对路径。'
    }
    for ($part = [IO.Path]::GetFullPath($Path); $part; $part = [IO.Path]::GetDirectoryName($part)) {
        try {
            if ([IO.File]::GetAttributes($part).HasFlag([IO.FileAttributes]::ReparsePoint)) {
                throw '文件或目录是链接，已停止升级。'
            }
        } catch [IO.FileNotFoundException] {} catch [IO.DirectoryNotFoundException] {}
    }
}

function Assert-UpgradeHash([string]$Path, [string]$Hash) {
    Assert-UpgradePath $Path
    if (!$Hash -or (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Hash) {
        throw "文件 SHA-256 校验失败，请保留原文件并核对。$Path"
    }
}

function Get-UpgradeVersion([string]$Path) {
    $info = (Get-Item -LiteralPath $Path).VersionInfo
    $sig = Get-AuthenticodeSignature -LiteralPath $Path
    # The original project certificate is self-signed. Do not change the Windows trust store.
    if ($info.ProductName -cne 'WS Nexus' -or $sig.SignatureType -ne 'Authenticode' -or
        !$sig.TimeStamperCertificate -or !$sig.SignerCertificate -or
        $sig.Status -notin 'Valid','NotTrusted','UnknownError' -or
        $sig.SignerCertificate.GetCertHashString('SHA256') -cne '785E9E69FED514405D109048B4571CB609690F4E9561F0072212CFEAFC551057') {
        throw "项目签名、时间戳或产品名不符。$Path"
    }
    return $info.ProductVersion
}

function Get-UpgradePaths {
    if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64' -or
        [Environment]::OSVersion.Version.Build -lt 22621) { throw '请使用 Windows 11 x64（22621 或以上）和 64 位 PowerShell 7.4 或以上版本。' }
    $local = [Environment]::GetFolderPath('LocalApplicationData')
    $menu = [Environment]::GetFolderPath('Programs')
    return @{
        Root = Join-Path $local 'Programs/WSNexus-Next'
        Link = Join-Path $menu 'WS Nexus.lnk'
        Database = Join-Path $local 'WSNexus-Next/workspace.db'
        Copies = Join-Path $local 'WSNexus-Upgrade-Backups'
    }
}

# The ec52a24 desktop fix was signed on the workstation. Only four PE hashes
# change with its timestamp. Pin all paths and the other 529 hashes before use.
function Assert-LocalFix([string]$Folder) {
    $index = Join-Path $Folder 'Nexus.files.sha256'
    $files = [IO.File]::ReadAllLines($index)
    if ($files.Count -ne 533) { throw '修复版文件清单数量不符。' }
    $signed = 'Nexus.Windows.exe','Nexus.Windows.dll','Nexus.Core.dll','Nexus.Uninstall.exe'
    $lines = foreach ($line in $files) {
        if ($line -cnotmatch '\A[A-F0-9]{64}  .+\z') { throw '修复版文件清单格式错误。' }
        if ($line.Substring(66) -cin $signed) { ('0' * 64) + $line.Substring(64) } else { $line }
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes($lines -join "`n")
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -cne
        'C849DEA0163C1F102F9A6FDE2C6F6DEE7313EC0810E9A9BCCFA8737D13420677') {
        throw '文件清单与 ec52a24 修复版不符，停止升级。'
    }
}

# The local v13 builds have no published manifest to pin. Verify each file
# against the installed index and all four signed binaries against one commit.
function Assert-LocalUpgradeFiles([string]$Folder,[string]$Version,[string]$Digest) {
    $index = Join-Path $Folder 'Nexus.files.sha256'
    if ((Get-Item -LiteralPath $index).Length -gt 2MB) { throw '已安装的文件清单过大。' }
    $signed = 'Nexus.Windows.exe','Nexus.Windows.dll','Nexus.Core.dll','Nexus.Uninstall.exe'
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    # Close the bounded manifest before validation. Early throws inside a PowerShell
    # foreach can otherwise leave a lazy ReadLines iterator holding a Windows file lock.
    foreach ($line in [IO.File]::ReadAllLines($index)) {
        if ($line -cnotmatch '\A([A-F0-9]{64})  (.+)\z') { throw '安装清单格式不符。' }
        $hash = $Matches[1]
        $name = $Matches[2].Replace('\','/')
        if (!$seen.Add($name) -or $name -match '[:*?"<>|\x00-\x1f]' -or
            $name -match '(^|/)([^/]*[ .])?(/|$)' -or $name -in 'installed.json','Nexus.files.sha256') {
            throw '安装清单包含重复项或不安全的路径。'
        }
        $file = Join-Path $Folder $name
        Assert-UpgradeHash $file $hash
        if ($name -in $signed -and (Get-UpgradeVersion $file) -cne $Version) {
            throw "本机程序签名或版本不一致。$name"
        }
    }
    foreach ($name in $signed + @('WebView2Loader.dll','e_sqlcipher.dll','Device/login.mjs','Device/node.exe','Device/LICENSES.txt','Device/NODE-LICENSE.txt')) {
        if (!$seen.Contains($name)) { throw "当前安装的文件清单缺少 $name" }
    }
    foreach ($file in [IO.Directory]::GetFiles($Folder)) {
        if ([IO.Path]::GetExtension($file) -in '.exe','.dll' -and !$seen.Contains([IO.Path]::GetFileName($file))) {
            throw '安装目录中存在未列入清单的程序文件。'
        }
    }
    Assert-UpgradeHash $index $Digest
}

function Assert-UpgradeRecord($Record,[string]$Version,[string]$Folder) {
    if ($Record.Version -isnot [string] -or ($Record.Schema -isnot [int] -and $Record.Schema -isnot [long]) -or
        $Record.Digest -isnot [string] -or $Record.Digest -cnotmatch '\A[0-9A-F]{64}\z' -or
        ($null -ne $Record.Previous -and ($Record.Previous -isnot [string] -or $Record.Previous -cnotmatch '\A[0-9a-f]{32}\z')) -or
        $Version -cnotmatch '\A(0\.2\.(29|30|31|32))\+[0-9a-f]{40}\z' -or $Record.Version -cne "$($Matches[1]).0") {
        throw '当前程序版本与安装记录不一致，请核对原安装。'
    }
    Assert-UpgradeHash (Join-Path $Folder 'Nexus.files.sha256') $Record.Digest
    $target = Join-Path $Folder 'Nexus.Windows.exe'
    if ($Record.Version -eq '0.2.29.0' -and $Record.Schema -eq 12) {
        if ($Version -ceq '0.2.29+ec52a245f5324fd98eaa800e7d9742fe39342a76') {
            Assert-LocalFix $Folder
            Assert-LocalUpgradeFiles $Folder $Version $Record.Digest
        } else {
            if ($Record.Digest -cne 'DD34DFD8325E987C7ABDD2B6118BB4AF9F86D0819F4482BE02AD9B252ADB7DB2' -or
                $Version -cne '0.2.29+c0a994401d376fc5ebf6b69da3ab8a0a829043d0') { throw '当前安装与 0.2.29 正式版不符。' }
            Assert-UpgradeHash $target 'D28267CFFFE35C4C607E6F03C75504EE30FC45D38C41A44B0BDD1CBE63865EA3'
        }
    } elseif ($Version -ceq '0.2.30+66ac38e02aede9e518ec542f3dbaddd0fe503b22') {
        # The published v0.2.30 release predates the v13 schema change on main.
        if ($Record.Schema -ne 12 -or $Record.Digest -cne '089D84AD0DB6DE3B980522B03419CA8961B2D40E94AF1BF540498596A7497D13') {
            throw '当前安装与 0.2.30 正式版不符。'
        }
        Assert-UpgradeHash $target 'CFFA663784BCFC3B88AF2981F56910F96FDF73B52C2108BC1CBF78B89DD59028'
    } elseif ($Record.Schema -eq 13 -and $Record.Version -in '0.2.30.0','0.2.31.0','0.2.32.0') {
        Assert-LocalUpgradeFiles $Folder $Version $Record.Digest
    } else {
        throw '请核对本机项目签名和安装记录。升级仅支持 0.2.29 或 0.2.30 的 v12 安装，以及 0.2.30 至 0.2.32 的 v13 安装。'
    }
}

function Get-UpgradeInstallation($Paths) {
    Assert-UpgradePath $Paths.Link
    if (![IO.File]::Exists($Paths.Link)) { throw '找不到开始菜单的 WS Nexus 快捷方式，请核对原安装用户。' }
    $shell = New-Object -ComObject WScript.Shell
    $target = $shell.CreateShortcut($Paths.Link).TargetPath
    $folder = [IO.Path]::GetDirectoryName($target)
    $id = [IO.Path]::GetFileName($folder)
    if ($id -notmatch '\A[0-9a-f]{32}\z' -or $target -ine (Join-Path $Paths.Root "$id/Nexus.Windows.exe")) {
        throw '开始菜单未指向标准安装目录。'
    }
    Assert-UpgradePath $target
    $stamp = Join-Path $folder 'installed.json'
    Assert-UpgradePath $stamp
    $record = [IO.File]::ReadAllText($stamp) | ConvertFrom-Json
    Assert-UpgradePath (Join-Path $folder 'Nexus.files.sha256')
    $version = Get-UpgradeVersion $target
    Assert-UpgradeRecord $record $version $folder
    return @{ Id=$id; Target=$target; Digest=$record.Digest; Previous=$record.Previous; Version=$version
        Stamp=$stamp; StampHash=(Get-FileHash -LiteralPath $stamp).Hash }
}

function Assert-UpgradeWorkspace([string]$File) {
    if (Get-Process -Name Nexus.Windows -ErrorAction SilentlyContinue) {
        throw '请在 WS Nexus 托盘菜单选择「完全退出」，稍后重试。'
    }
    Assert-UpgradePath $File
    if (![IO.File]::Exists($File)) { throw '未找到当前用户的正式工作区，已停止升级。' }
    foreach ($suffix in '-wal','-shm','-journal') {
        if (Test-Path -LiteralPath ($File+$suffix)) { throw '存在数据库日志，请用原程序正常打开并完全退出，切勿手动删除日志。' }
    }
}

function Test-VerifiedUpgrade {
    $ErrorActionPreference = 'Stop'
    $paths = Get-UpgradePaths
    $existing = Get-UpgradeInstallation $paths
    if ($existing.Version.StartsWith('0.2.32+')) { return 'Installed' }
    Assert-UpgradeWorkspace $paths.Database
    Assert-UpgradePath $paths.Copies
    return 'Ready'
}

function Backup-UpgradeWorkspace([IO.FileStream]$Source,[string]$Destination) {
    Assert-UpgradePath $Destination
    if ($Source.Length -lt 512) { throw '工作区文件为空或太小，已停止。' }
    $header = [byte[]]::new(16)
    $Source.ReadExactly($header,0,$header.Length)
    if ([Text.Encoding]::ASCII.GetString($header).StartsWith('SQLite format 3')) { throw '检测到未加密的数据库，已停止。' }
    $Source.Position = 0
    $folder = Join-Path $Destination ((Get-Date -Format 'yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($folder)
    Assert-UpgradePath $folder
    $path = Join-Path $folder 'workspace.db'
    $temp = $path+'.partial'
    $stream = [IO.File]::Open($temp,'CreateNew','Write','None')
    try { $Source.CopyTo($stream); $stream.Flush($true) } finally { $stream.Dispose() }
    $Source.Position = 0
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Source))
    Assert-UpgradeHash $temp $hash
    [IO.File]::Move($temp,$path)
    [IO.File]::WriteAllText((Join-Path $folder 'SHA256SUMS.txt'),"$hash  workspace.db"+[Environment]::NewLine)
    Write-Host "已保存并核对本机加密库副本，位置为 $path"
    return @{File=$path; Hash=$hash}
}

function Get-UpgradePayload([string]$Setup,[string]$ExpectedHash,[string]$Version) {
    Assert-UpgradeHash $Setup $ExpectedHash
    if ((Get-UpgradeVersion $Setup) -cne $Version) { throw '安装器版本号与正式版提交不符。' }
    $folder = [IO.Path]::GetDirectoryName($Setup)
    $zipName = 'WS-Nexus-0.2.32-Windows-x64.zip'
    $zip = Join-Path $folder $zipName
    $sums = Join-Path $folder 'SHA256SUMS.txt'
    Assert-UpgradePath $zip
    Assert-UpgradePath $sums
    $rows = [IO.File]::ReadAllLines($sums)
    if ($rows.Count -ne 2 -or $rows[0] -cne "$($ExpectedHash.ToLowerInvariant())  $([IO.Path]::GetFileName($Setup))" -or
        $rows[1] -cnotmatch '\A([a-f0-9]{64})  WS-Nexus-0\.2\.32-Windows-x64\.zip\z') { throw '发布摘要清单无效。' }
    $zipHash = $Matches[1]
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        Assert-UpgradeHash $zip $zipHash
        $index = @($archive.Entries | Where-Object FullName -eq 'Nexus.files.sha256')
        $app = @($archive.Entries | Where-Object FullName -eq 'Nexus.Windows.exe')
        if ($index.Count -ne 1 -or $app.Count -ne 1 -or $index[0].Length -gt 2MB) { throw 'ZIP 中缺少唯一的发布清单或主程序。' }
        $entry = $index[0].Open()
        try { $manifest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($entry)) } finally { $entry.Dispose() }
        $reader = [IO.StreamReader]::new($index[0].Open())
        try { $items = [regex]::Matches($reader.ReadToEnd(),'(?m)^([A-F0-9]{64})  Nexus\.Windows\.exe\r?$') } finally { $reader.Dispose() }
        $entry = $app[0].Open()
        try { $appHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($entry)) } finally { $entry.Dispose() }
        if ($items.Count -ne 1 -or $items[0].Groups[1].Value -cne $appHash) { throw 'ZIP 中的主程序与发布清单不符。' }
        return @{Manifest=$manifest; AppHash=$appHash}
    } finally { $archive.Dispose() }
}

function Assert-UpgradeResult($Install,$Payload,[string]$Version) {
    if ($Install.Version -cne $Version -or $Install.Digest -cne $Payload.Manifest) {
        throw '当前版本或程序清单与本次发布不符，请核对安装记录，勿重复安装。'
    }
    Assert-UpgradeHash $Install.Target $Payload.AppHash
}

function Install-VerifiedRelease {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Setup,
        [Parameter(Mandatory)][string]$ExpectedHash,
        [Parameter(Mandatory)][string]$Commit
    )
    $ErrorActionPreference = 'Stop'
    if ($ExpectedHash -cnotmatch '\A[0-9a-fA-F]{64}\z' -or $Commit -cnotmatch '\A[0-9a-f]{40}\z' -or
        [IO.Path]::GetFileName($Setup) -cne 'WS-Nexus-0.2.32-Windows-x64-Setup.exe') { throw '请核对正式安装器路径、SHA-256 和提交号。' }
    $paths = Get-UpgradePaths
    Assert-UpgradePath $Setup
    $Setup = [IO.Path]::GetFullPath($Setup)
    $version = "0.2.32+$Commit"
    $gate = $lease = $db = $null
    # Keep the verified executable open without write/delete sharing through process exit.
    $lockedSetup = [IO.File]::Open($Setup,'Open','Read','Read')
    try {
        $payload = Get-UpgradePayload $Setup $ExpectedHash $version
        $before = Get-UpgradeInstallation $paths
        if ($before.Version.StartsWith('0.2.32+')) {
            Assert-UpgradeResult $before $payload $version
            Write-Host '已安装并核对相同的 0.2.32 正式版，未重复安装。'
            return
        }
        $workspace = $paths.Database
        Assert-UpgradeWorkspace $workspace
        foreach ($suffix in '.session.gate','.session') { Assert-UpgradePath ($workspace+$suffix) }
        $gate = [IO.File]::Open(($workspace+'.session.gate'),'OpenOrCreate','ReadWrite','None')
        $lease = [IO.File]::Open(($workspace+'.session'),'OpenOrCreate','ReadWrite','None')
        $db = [IO.File]::Open($workspace,'Open','Read','None')
        Assert-UpgradeWorkspace $workspace
        $saved = Backup-UpgradeWorkspace $db $paths.Copies
        Assert-UpgradeWorkspace $workspace
        $current = Get-UpgradeInstallation $paths
        if ($current.Id -ine $before.Id -or $current.StampHash -cne $before.StampHash) {
            throw '开始菜单或原安装记录已变化，请重新核对。'
        }
        Assert-UpgradeHash $Setup $ExpectedHash
        Write-Host "请确认安装 $($before.Version.Split('+')[0]) → 0.2.32。安装后请先等待核对完成再打开 WS Nexus。"
        $process = Start-Process -FilePath $Setup -WorkingDirectory ([IO.Path]::GetDirectoryName($Setup)) -Wait -PassThru
        $db.Position = 0
        if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($db)) -cne $saved.Hash) {
            throw '主库文件摘要发生变化，请保留副本并核对。'
        }
        Assert-UpgradeHash $saved.File $saved.Hash
        Assert-UpgradeHash $before.Stamp $before.StampHash
        Assert-UpgradeHash ([IO.Path]::Combine([IO.Path]::GetDirectoryName($before.Target),'Nexus.files.sha256')) $before.Digest
        $after = Get-UpgradeInstallation $paths
        if ($after.Id -ieq $before.Id) {
            if ($process.ExitCode -eq 0) { throw '安装已取消或未切换，原版仍在使用，备份已保留。' }
            throw "安装失败，原版仍在使用，备份已保留。退出码 $($process.ExitCode)。"
        }
        if ($after.Previous -ine $before.Id) { throw '旧版回退记录不符，请保留备份并核对，勿重复安装。' }
        Assert-UpgradeResult $after $payload $version
        if ($process.ExitCode -ne 0) { throw "程序已切换，但安装器返回 $($process.ExitCode)。请核对安装提示，勿重复安装。" }
    } finally {
        if ($db) { $db.Dispose() }
        if ($lease) { $lease.Dispose() }
        if ($gate) { $gate.Dispose() }
        $lockedSetup.Dispose()
    }
    Write-Host '已升级至 0.2.32。已核对主程序、上版记录、工作区和备份。请保留加密副本，不能跨资料库版本回退。可从开始菜单打开 WS Nexus。' -ForegroundColor Green
}
