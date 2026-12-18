#requires -Version 7.4
param([Parameter(Mandatory)][ValidateSet('Prepare','Installer','Finish')][string]$Stage)
. "$PSScriptRoot/../stable-release.ps1"
. "$PSScriptRoot/verify.ps1"
if (!$IsWindows -or $env:GITHUB_REPOSITORY -cne $repo -or $env:GITHUB_REF -cne 'refs/heads/main' -or
    $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or (git rev-parse HEAD) -cne $env:GITHUB_SHA) {
    throw 'Expected a manual build of main.'
}
$version = Get-StableVersion
$revision = $env:GITHUB_SHA
$productVersion = "$version+$revision"
$stem = "WS-Nexus-$version-Windows-x64"
$app = (Resolve-Path build/windows).Path
$output = "$PWD/build/final"
if ($Stage -eq 'Prepare') {
    $headers = @{Authorization="Bearer $env:GH_TOKEN"}
    $null = Get-ReleasePlan $revision
    foreach ($name in $projectBinaries) {
        Assert-ProjectMetadata "$app/$name" $productVersion
        if ((Get-AuthenticodeSignature -LiteralPath "$app/$name").Status -ne 'NotSigned') {
            throw "Refusing to sign an already signed file: $name"
        }
    }
    "version=$productVersion" >> $env:GITHUB_OUTPUT
    return
}

$sdk = Join-Path (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots').KitsRoot10 'bin'
$tool = Get-ChildItem "$sdk/10.*/x64/signtool.exe" -File | Sort-Object FullName -Descending | Select-Object -First 1
if (!$tool) { throw 'Missing Windows SDK SignTool.' }
if ($Stage -eq 'Installer') {
    $changed = @{}
    foreach ($name in $projectBinaries) {
        $file = "build/signed-app/$name"
        Assert-SignedProjectFile $file $productVersion $tool.FullName
        Copy-Item -LiteralPath $file -Destination "$app/$name" -Force
        $changed[$name] = (Get-FileHash -LiteralPath $file).Hash
    }
    $index = "$app/Nexus.files.sha256"
    $rows = Get-Content $index | ForEach-Object {
        $name = $_.Substring(66)
        if ($changed.ContainsKey($name)) { "$($changed[$name])  $name" } else { $_ }
    }
    [IO.File]::WriteAllLines($index, [string[]]$rows, [Text.UTF8Encoding]::new($true))
    New-Item -ItemType Directory $output | Out-Null
    [IO.Compression.ZipFile]::CreateFromDirectory($app, "$output/$stem.zip")
    python -X utf8 next/tests/windows_package.py "$output/$stem.zip"
    $nsis = 'build/nsis.zip'
    Invoke-WebRequest 'https://downloads.sourceforge.net/project/nsis/NSIS%203/3.13/nsis-3.13.zip' -UserAgent 'curl/8.10.1' -OutFile $nsis
    if ((Get-FileHash $nsis).Hash -ne 'BA63DFFC4410EE89193E1CB5A41989991BD77C61068DA17E3156D136B7B0B3D8') {
        throw 'NSIS 3.13 checksum mismatch.'
    }
    Expand-Archive $nsis build/nsis
    & ./build/nsis/nsis-3.13/Bin/makensis.exe /INPUTCHARSET UTF8 /V2 /WX "/DVERSION=$version" "/DREVISION=$revision" "/DPAYLOAD=$app" "/DOUTPUT=$PWD/build/Setup.exe" scripts/windows-setup.nsi
    Assert-ProjectMetadata build/Setup.exe $productVersion
    return
}
Assert-SignedProjectFile build/signed-setup/Setup.exe $productVersion $tool.FullName
Copy-Item build/signed-setup/Setup.exe "$output/$stem-Setup.exe"
