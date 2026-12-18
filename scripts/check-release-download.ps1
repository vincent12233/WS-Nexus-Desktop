#requires -Version 7.4
# Keep the fake transport and sleep command local even when this check is dot-sourced.
& {
    $ErrorActionPreference = 'Stop'
    . "$PSScriptRoot/release-download.ps1"

    function Start-Sleep([int]$Seconds) {}
    function Open-ReleaseResponse([uri]$Uri, [hashtable]$Headers, [long]$Offset) {
        $probe.Offsets.Add($Offset)
        if ($Uri.AbsoluteUri -cne $probe.Url -or $Headers.Authorization -cne $probe.Authorization) {
            $probe.UnexpectedRequest = $true
            throw 'Unexpected request'
        }
        $response = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]::OK)
        $bytes = $probe.Payload
        $last = $bytes.Length - 1
        if ($probe.Mode -in 'resume','restart','bad-range' -and $probe.Offsets.Count -eq 1) {
            # Simulate an early EOF on a response that advertised the entire file.
            $response.Content = [Net.Http.ByteArrayContent]::new([byte[]]$bytes[0..5])
            $response.Content.Headers.ContentLength = $bytes.Length
        } elseif ($probe.Mode -in 'resume','bad-range') {
            $response.StatusCode = [Net.HttpStatusCode]::PartialContent
            $response.Content = [Net.Http.ByteArrayContent]::new([byte[]]$bytes[6..$last])
            # Keep the bytes correct. Only checking SHA-256 would accept the shifted range.
            $start = if ($probe.Mode -eq 'bad-range') { 5 } else { 6 }
            $response.Content.Headers.ContentRange = [Net.Http.Headers.ContentRangeHeaderValue]::new(
                $start, $start + $response.Content.Headers.ContentLength - 1, $bytes.Length)
        } else {
            # A server ignoring Range returns the entire file with a 200 response.
            $response.Content = [Net.Http.ByteArrayContent]::new($bytes)
        }
        return $response
    }

    function Test-Download([string]$Mode, [string]$ExpectedOffsets, [switch]$Reject) {
        $probe = @{
            Mode = $Mode
            Payload = [byte[]](0,255,10,13,32,128,1,2,3,4,5,6,7,8,9,10)
            Url = 'https://api.github.com/repos/example/sample/actions/artifacts/123/zip'
            Authorization = $null
            Offsets = [Collections.Generic.List[long]]::new()
            UnexpectedRequest = $false
        }
        $scratch = [IO.Directory]::CreateTempSubdirectory('ws-nexus-download-')
        try {
            $target = Join-Path $scratch.FullName 'package.zip'
            $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($probe.Payload)).ToLowerInvariant()
            $request = @{Uri=$probe.Url; File=$target; Size=$probe.Payload.Length; Digest="sha256:$hash"}
            if ($Mode -ne 'success') {
                $probe.Authorization = 'Bearer sample'
                $request.Headers = @{Authorization=$probe.Authorization}
            }
            if ($Mode -eq 'bad-hash') { $request.Digest = 'sha256:' + ('0' * 64) }
            if ($Mode -eq 'existing') { [IO.File]::WriteAllText($target, 'original') }
            if ($Mode -eq 'wrong-host') { $request.Uri = 'https://api.github.com.invalid/archive' }

            $failure = $null
            try { Save-ReleaseDownload @request 3>$null 6>$null }
            catch { $failure = $_ }
            if ($failure -and !$Reject) { throw $failure }
            if (!$failure -and $Reject) { throw "$Mode should have failed" }
            $offsets = $probe.Offsets -join ','
            if ($probe.UnexpectedRequest -or $offsets -notmatch $ExpectedOffsets) {
                throw "$Mode made unexpected requests (offsets: $offsets)"
            }
            if ($Mode -eq 'existing') {
                if ([IO.File]::ReadAllText($target) -cne 'original') { throw 'Overwrote an existing file' }
            } elseif ($Reject) {
                if ([IO.File]::Exists($target)) { throw "$Mode exposed an unverified download" }
            } elseif ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hash) {
                throw "$Mode returned incorrect bytes"
            }
            if (@($scratch.GetFileSystemInfos() | Where-Object FullName -ne $target).Count) {
                throw "$Mode left temporary files behind"
            }
        } finally {
            $scratch.Delete($true)
        }
    }

    Test-Download 'success' '^0$'
    Test-Download 'resume' '^0,6$'
    Test-Download 'restart' '^0,6$'
    Test-Download 'bad-range' '^0,6(,6)*$' -Reject
    Test-Download 'bad-hash' '^0$' -Reject
    Test-Download 'existing' '^$' -Reject
    Test-Download 'wrong-host' '^$' -Reject
    Write-Host 'Offline release download checks passed.'
}
