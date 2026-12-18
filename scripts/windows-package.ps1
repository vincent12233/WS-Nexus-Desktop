#requires -Version 7.4
# From a clean checkout on Windows x64. Signing is opt-in on the publisher's machine.
[CmdletBinding(DefaultParameterSetName = 'Development')]
param(
    [string]$NodeArchive,
    [Parameter(Mandatory, ParameterSetName = 'Signed')][string]$SignTool,
    [Parameter(Mandatory, ParameterSetName = 'Signed')][string]$CodeThumbprint,
    [Parameter(Mandatory, ParameterSetName = 'Signed')][string]$TimestampUrl
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (-not $IsWindows) { throw 'Use a Windows x64 runner with .NET 10, Windows SDK, Node.js 24 and Python 3.9+.' }
if ($NodeArchive) { $NodeArchive = (Resolve-Path -LiteralPath $NodeArchive).Path }

$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
try {
    $build = Join-Path $root 'build'
    $publish = Join-Path $build 'windows'
    $dist = Join-Path $root 'dist'
    $device = Join-Path $build 'device'
    $node = Join-Path $build 'node'
    if (Test-Path -LiteralPath $publish) { throw 'Move build/windows aside first to avoid mixing releases.' }
    [void][IO.Directory]::CreateDirectory($build)

    npm.cmd --prefix next/ui ci --no-audit --no-fund
    npm.cmd --prefix next/ui run build
    node next/Device/prepare.mjs $device
    if (-not $NodeArchive) {
        $NodeArchive = Join-Path $build 'node-v24.24.0-win-x64.zip'
        Invoke-WebRequest 'https://nodejs.org/dist/v24.24.0/node-v24.24.0-win-x64.zip' -OutFile $NodeArchive -MaximumRetryCount 2
    }
    # Verify the official archive before extraction. Device.targets pins both extracted files.
    python -X utf8 next/Device/prepare-node.py $NodeArchive $node
    $uninstaller = Join-Path $build 'Nexus.Uninstall.exe'
    $version = ([xml](Get-Content next/Directory.Build.props -Raw)).Project.PropertyGroup.Version
    $revision = git rev-parse HEAD
    @"
using System.Reflection;
[assembly: AssemblyTitle("WS Nexus Uninstaller")]
[assembly: AssemblyProduct("WS Nexus")]
[assembly: AssemblyVersion("$version.0")]
[assembly: AssemblyInformationalVersion("$version+$revision")]
"@ | Set-Content "$build\UninstallVersion.cs" -Encoding utf8
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ /win32icon:Assets\WSNexus.ico "/out:$uninstaller" scripts\WindowsUninstall.cs "$build\UninstallVersion.cs"
    dotnet publish next/Windows/Nexus.Windows.csproj -c Release -r win-x64 --self-contained true `
        -p:WindowsAppSDKSelfContained=true -p:DebugType=None "-p:Uninstaller=$uninstaller" "-p:DeviceRuntime=$device" "-p:DeviceNode=$node" -o $publish

    foreach ($item in 'Nexus.Uninstall.exe','Check-Install.cmd','Device/login.mjs','Device/LICENSES.txt','Device/node.exe','Device/NODE-LICENSE.txt') {
        if (-not (Test-Path -LiteralPath (Join-Path $publish $item) -PathType Leaf)) { throw "Missing $item" }
    }
    [void][IO.Directory]::CreateDirectory("$publish/Notices")
    Copy-Item LICENSE "$publish/Notices/LICENSE.txt"
    Copy-Item Assets/Fluent-System-Icons-LICENSE.txt,next/ui/third-party.txt,docs/PRIVACY.md "$publish/Notices/"
    python -X utf8 next/tests/windows_package.py $publish
    $version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $publish 'Nexus.Windows.dll')).Version.ToString(3)
    $name = "WS-Nexus-$version-Windows-x64.zip"
    $signed = $PSCmdlet.ParameterSetName -eq 'Signed'
    $stage = Join-Path $build 'windows-assets'
    if ($signed) {
        dotnet run --project next/release/Nexus.Release.csproj -c Release -- sign $publish $stage $SignTool $CodeThumbprint $TimestampUrl
    } else {
        [void][IO.Directory]::CreateDirectory($stage)
        [IO.Compression.ZipFile]::CreateFromDirectory($publish, (Join-Path $stage $name))
    }

    $zip = Join-Path $stage $name
    python -X utf8 next/tests/windows_package.py $zip
    [void][IO.Directory]::CreateDirectory($dist)
    # Rehearse the NSIS step on a Windows runner before handing the ZIP to the
    # original workstation. The unsigned rehearsal executable never enters dist or a release.
    $rehearseInstaller = $false
    if (!$signed -and $env:GITHUB_ACTIONS -ceq 'true') {
        . "$PSScriptRoot/stable-release.ps1"
        $rehearseInstaller = (Get-ReleaseArtifactName $version) -ceq 'Build-Windows-X64'
    }
    if ($rehearseInstaller) {
        . "$PSScriptRoot/signpath/verify.ps1"
        . "$PSScriptRoot/windows-installer.ps1"
        try {
            $qa = (New-Item -ItemType Directory "$build/installer-check").FullName
            $compiler = Get-ReleaseNSIS '' $qa
            $extractor = Resolve-ReleaseTool '' '7z.exe' @("$env:ProgramFiles/7-Zip/7z.exe")
            foreach ($file in $projectBinaries) { Assert-ProjectMetadata "$publish/$file" "$version+$revision" }
            New-WindowsSetup $compiler $publish "$qa/Setup.exe" $version $revision
            [IO.Compression.ZipFile]::ExtractToDirectory($zip, "$qa/expanded")
            Assert-InstallerPayload $extractor "$qa/Setup.exe" "$qa/expanded" $qa
            dotnet run --project next/tests/WindowsSetup -c Release -- "$qa/expanded"
        } catch {
            Write-Host "::error title=Windows installer check::$($_.InvocationInfo.PositionMessage.Split([Environment]::NewLine)[0]) $($_.Exception.Message.Split([Environment]::NewLine)[0])"
            throw
        }
    }
    [IO.File]::Copy($zip, (Join-Path $dist $name))
    if ($signed) {
        [IO.File]::Copy((Join-Path $stage 'update-next.json'), (Join-Path $dist 'update-next.json'))
    }
    Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $dist $name)
    Write-Host 'Static package checks passed. Run Check-Install.cmd separately on an interactive Windows 11 x64 desktop.'
}
finally {
    Pop-Location
}
