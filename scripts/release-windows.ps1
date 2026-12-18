#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][long]$ArtifactId,
    [string]$SignTool,
    [string]$MakeNsis,
    [string]$SevenZip,
    [string]$Python = 'python',
    [switch]$Publish,
    [hashtable]$Result
)
. "$PSScriptRoot/stable-release.ps1"
if (!$IsWindows) { throw '需要 Windows 发布电脑。' }
. "$PSScriptRoot/windows-installer.ps1"
. "$PSScriptRoot/release-download.ps1"
if (!$SignTool) {
    $sdk = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' -ErrorAction SilentlyContinue).KitsRoot10
    if ($sdk) {
        $SignTool = Get-ChildItem "$sdk/bin/10.*/x64/signtool.exe" -File -ErrorAction SilentlyContinue |
            Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
}
$SignTool = Resolve-ReleaseTool $SignTool 'signtool.exe'
$SevenZip = Resolve-ReleaseTool $SevenZip '7z.exe' @("$env:ProgramFiles/7-Zip/7z.exe")
$Python = Resolve-ReleaseTool $Python 'python.exe'

. "$PSScriptRoot/signpath/verify.ps1"

Push-Location "$PSScriptRoot/.."
try {
    if ((git status --porcelain) -or (git branch --show-current) -cne 'main') { throw '请使用干净的 main 工作目录。' }
    $commit = git rev-parse HEAD
    Write-Host '正在核对 GitHub 登录、main 和构建归档。'
    $token = $env:GH_TOKEN
    if (!$token) {
        $account = "protocol=https`nhost=github.com`nusername=vincent12233`n`n" | git credential fill | ConvertFrom-StringData
        $token = $account.password
    }
    if (!$token) { throw '请先登录 GitHub。' }
    $headers = @{ Authorization = "Bearer $token" }
    $plan = Get-ReleasePlan $commit
    $version = $plan.tag_name.Substring(1)
    if ($Publish) {
        $drafts = Invoke-RestMethod "$api/releases?per_page=100" -Headers $headers
        if ($drafts | Where-Object { $_.tag_name -ceq $plan.tag_name }) {
            throw '该版本已有草稿或正式版，请核对发布状态，勿重复提交。'
        }
    }
    $stem = "WS-Nexus-$version-Windows-x64"
    $expectedArtifact = Get-ReleaseArtifactName $version
    $localSigning = $expectedArtifact -ceq 'Build-Windows-X64'
    if ($MakeNsis -and !$localSigning) { throw '此版本必须使用 SignPath 已签名的安装器。' }
    $cert = Get-Item "Cert:\CurrentUser\My\$($pin.Thumbprint)"
    if (!$cert.HasPrivateKey -or $cert.NotAfter -lt (Get-Date) -or $cert.NotBefore -gt (Get-Date)) {
        throw '请核对本机项目证书及私钥。'
    }

    $artifact = Invoke-RestMethod "$api/actions/artifacts/$ArtifactId" -Headers $headers
    $run = Invoke-RestMethod "$api/actions/runs/$($artifact.workflow_run.id)" -Headers $headers
    if ($artifact.expired -or $artifact.name -cne $expectedArtifact -or
        $run.head_repository.full_name -cne $repo -or $run.path -cne '.github/workflows/packages.yml' -or
        $run.head_sha -cne $commit -or $run.head_branch -cne 'main' -or
        $run.event -cne 'workflow_dispatch' -or $run.conclusion -cne 'success') {
        throw '只接受当前 main 成功构建的 Windows x64 归档。'
    }
    $work = (New-Item -Type Directory "build/release-$version-$([guid]::NewGuid().ToString('N'))" -Force).FullName
    $app = "$work/expanded"
    $output = (New-Item -Type Directory "$work/assets").FullName
    $setup = "$output/$stem-Setup.exe"
    $zip = "$output/$stem.zip"
    Save-ReleaseDownload -Uri "$api/actions/artifacts/$ArtifactId/zip" -Headers $headers -File "$work/build.zip" `
        -Size $artifact.size_in_bytes -Digest $artifact.digest
    if ("sha256:$((Get-FileHash "$work/build.zip").Hash)" -ne $artifact.digest) { throw '构建归档摘要错误。' }
    $archive = [IO.Compression.ZipFile]::OpenRead("$work/build.zip")
    try {
        if ($localSigning) {
            if ($archive.Entries.Count -ne 1 -or $archive.Entries[0].FullName -cne "$stem.zip") { throw '构建归档必须只包含对应版本的 ZIP。' }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.Entries[0], "$work/input.zip")
        } else {
            if ($archive.Entries.Count -ne 2) { throw '签名归档必须包含安装器和 ZIP。' }
            foreach ($file in $setup,$zip) {
                $entry = $archive.GetEntry([IO.Path]::GetFileName($file))
                if (!$entry) { throw '签名归档文件名错误。' }
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $file)
            }
        }
    } finally { $archive.Dispose() }
    if ($localSigning) {
        Write-Host '正在检查 NSIS 3.13 和应用文件。'
        $MakeNsis = Get-ReleaseNSIS $MakeNsis $work
        & $Python -X utf8 next/tests/windows_package.py "$work/input.zip"
        $payload = "$work/app"
        [IO.Compression.ZipFile]::ExtractToDirectory("$work/input.zip", $payload)
        if ((Get-AuthenticodeSignature "$payload/Device/node.exe").Status -ne 'Valid') { throw 'Node.js 签名无效。' }
        $changed = @{}
        foreach ($name in $projectBinaries) {
            Set-LocalReleaseSignature "$payload/$name" $version $commit $SignTool $pin
            $changed[$name] = (Get-FileHash -LiteralPath "$payload/$name").Hash
        }
        $index = "$payload/Nexus.files.sha256"
        $rows = Get-Content -LiteralPath $index | ForEach-Object {
            $name = $_.Substring(66)
            if ($changed.ContainsKey($name)) { "$($changed[$name])  $name" } else { $_ }
        }
        [IO.File]::WriteAllLines($index, [string[]]$rows, [Text.UTF8Encoding]::new($true))
        [IO.Compression.ZipFile]::CreateFromDirectory($payload, $zip)
        New-WindowsSetup $MakeNsis $payload $setup $version $commit
        Set-LocalReleaseSignature $setup $version $commit $SignTool $pin
    } else {
        Assert-SignedProjectFile $setup "$version+$commit" $SignTool
    }
    & $Python -X utf8 next/tests/windows_package.py $zip
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $app)
    if ((Get-AuthenticodeSignature "$app/Device/node.exe").Status -ne 'Valid') { throw 'Node.js 签名无效。' }
    foreach ($name in $projectBinaries) {
        if ($localSigning) {
            Assert-ProjectMetadata "$app/$name" "$version+$commit"
            Assert-LocalReleaseSigner (Get-AuthenticodeSignature -LiteralPath "$app/$name") $pin
        } else {
            Assert-SignedProjectFile "$app/$name" "$version+$commit" $SignTool
        }
    }
    foreach ($notice in 'LICENSE.txt','third-party.txt','Fluent-System-Icons-LICENSE.txt','PRIVACY.md') {
        if (!(Test-Path -LiteralPath "$app/Notices/$notice" -PathType Leaf)) { throw "缺少声明 $notice" }
    }
    Assert-InstallerPayload $SevenZip $setup $app $work
    $sums = foreach ($file in $setup,$zip) {
        "$((Get-FileHash $file).Hash.ToLowerInvariant())  $([IO.Path]::GetFileName($file))"
    }
    [IO.File]::WriteAllText("$output/SHA256SUMS.txt", ($sums -join "`n") + "`n")
    Write-Host '正在进行 Windows 安装、启动和回退检查。请等验收窗口自行关闭。'
    & ./scripts/check-windows-install.ps1 "$work/expanded"
    Write-Host "正式安装文件 $output"
    if (!$Publish) { return }

    $plan = Get-ReleasePlan $commit
    $existing = Invoke-RestMethod "$api/releases?per_page=100" -Headers $headers
    if ($existing | Where-Object { $_.tag_name -ceq $plan.tag_name }) {
        throw "该版本已有草稿或正式版，请核对发布状态，勿重复提交。"
    }
    $draft = Invoke-RestMethod "$api/releases" -Method Post -Headers $headers -ContentType 'application/json; charset=utf-8' -Body ($plan | ConvertTo-Json)
    Write-Host "待发布草稿 $($draft.id)"
    foreach ($file in (Get-Item $setup,$zip,"$output/SHA256SUMS.txt")) {
        $url = "https://uploads.github.com/repos/$repo/releases/$($draft.id)/assets?name=$($file.Name)"
        $mime = switch ($file.Extension) { '.zip' {'application/zip'} '.txt' {'text/plain'} '.exe' {'application/octet-stream'} }
        Write-Host "上传草稿附件 $($file.Name)，共 $($file.Length) 字节。"
        $asset = Invoke-RestMethod $url -Headers $headers -Method Post -ContentType $mime -InFile $file.FullName
        if ($asset.digest -ne "sha256:$((Get-FileHash $file.FullName).Hash)") { throw '上传摘要不符。' }
    }
    $draft = Invoke-RestMethod "$api/releases/$($draft.id)" -Headers $headers
    $proof = Get-ReleaseProof $plan $draft
    foreach ($asset in $draft.assets) {
        $copy = "$work/download-$($asset.name)"
        Save-ReleaseDownload -Uri "$api/releases/assets/$($asset.id)" -Headers ($headers + @{Accept='application/octet-stream'}) `
            -File $copy -Size $asset.size -Digest $asset.digest
        if ("sha256:$((Get-FileHash $copy).Hash)" -ne $asset.digest -or
            (Get-FileHash $copy).Hash -ne (Get-FileHash "$output/$($asset.name)").Hash) { throw '下载校验失败。' }
    }
    $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
    try {
        $approval = [Convert]::ToBase64String($key.SignData($proof, 'SHA256', [Security.Cryptography.RSASignaturePadding]::Pss))
    } finally { $key.Dispose() }
    Assert-ReleaseSignature $pin $proof $approval
    $request = @{ ref = 'main'; inputs = @{ draft = "$($draft.id)"; approval = $approval } }
    Invoke-RestMethod "$api/actions/workflows/publish-stable.yml/dispatches" -Headers $headers -Method Post -ContentType 'application/json' -Body ($request | ConvertTo-Json)
    if ($null -ne $Result) {
        $Result.DraftId = $draft.id
        $Result.Assets = $output
    }
    Write-Host "已提交正式发布请求，请查看 https://github.com/$repo/actions/workflows/publish-stable.yml"
} finally { Pop-Location }
