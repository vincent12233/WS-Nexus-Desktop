param([Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference='Stop'
$hostPath=(Get-Item -LiteralPath $Executable).FullName
$manifestPath=Join-Path (Split-Path $hostPath) 'com.wsnexus.groupcatalog.json'
$manifest=[ordered]@{
    name='com.wsnexus.groupcatalog'
    description='WS Nexus local test group catalog'
    path=$hostPath
    type='stdio'
    allowed_origins=@('chrome-extension://fdekpdccnepdjckffhgilmnlldookhlb/')
}
[IO.File]::WriteAllText($manifestPath,($manifest | ConvertTo-Json),[Text.UTF8Encoding]::new($false))
$key=[Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\Google\Chrome\NativeMessagingHosts\com.wsnexus.groupcatalog')
try {$key.SetValue('',$manifestPath)} finally {$key.Dispose()}
