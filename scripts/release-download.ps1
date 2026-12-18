#requires -Version 7.4
# Use short timeouts for each read, not for the entire archive. HttpClient
# strips Authorization on redirects, including redirects to signed blob URLs.
function Open-ReleaseResponse([uri]$Uri, [hashtable]$Headers, [long]$Offset) {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $Uri)
    try {
        $request.Headers.UserAgent.ParseAdd('WS-Nexus-Release/1.0')
        foreach ($name in $Headers.Keys) { $request.Headers.Add($name, [string]$Headers[$name]) }
        if ($Offset) { $request.Headers.Range = [Net.Http.Headers.RangeHeaderValue]::new($Offset, $null) }
        return $client.SendAsync($request, [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
    } finally { $request.Dispose() }
}

function Save-ReleaseDownload {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][uri]$Uri,
        [Parameter(Mandatory)][string]$File,
        [Parameter(Mandatory)][long]$Size,
        [Parameter(Mandatory)][string]$Digest,
        [hashtable]$Headers = @{}
    )
    $ErrorActionPreference = 'Stop'
    if ($Uri.Scheme -cne 'https' -or ($Headers.Count -and $Uri.Host -cne 'api.github.com') -or
        $Size -le 0 -or $Digest -cnotmatch '\Asha256:[a-f0-9]{64}\z') { throw '发布下载地址、长度或摘要不符。' }
    $name = [IO.Path]::GetFileName($File)
    if ([IO.File]::Exists($File)) { throw '下载目标已存在，不覆盖原文件。' }
    $partial = "$File.$([guid]::NewGuid().ToString('N')).partial"
    $handler = [Net.Http.SocketsHttpHandler]::new()
    $handler.ConnectTimeout = [timespan]::FromSeconds(20)
    $handler.UseCookies = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [timespan]::FromSeconds(40)
    $stream = $null
    try {
        $stream = [IO.File]::Open($partial, 'CreateNew', 'ReadWrite', 'None')
        $buffer = [byte[]]::new(128KB)
        $clock = [Diagnostics.Stopwatch]::StartNew()
        for ($attempt=1; $attempt -le 5; $attempt++) {
            $response = $null
            $status = 0
            $offset = $stream.Position
            Write-Host "下载 $name，第 $attempt 次，从 $offset / $Size 字节开始。"
            try {
                $response = Open-ReleaseResponse -Uri $Uri -Headers $Headers -Offset $offset
                $status = [int]$response.StatusCode
                if ($status -eq 206) {
                    $range = $response.Content.Headers.ContentRange
                    if (!$range -or $range.Unit -ne 'bytes' -or $range.From -ne $offset -or
                        $range.To -ne ($Size-1) -or $range.Length -ne $Size) { throw '下载范围与归档不符。' }
                } elseif ($status -eq 200) {
                    # Some redirect targets ignore Range. Never append a whole file to a prefix.
                    if ($offset) { $stream.SetLength(0); $stream.Position = 0 }
                } else { throw "HTTP $status" }
                $source = $response.Content.ReadAsStream()
                while ($stream.Position -lt $Size) {
                    $timeout = [Threading.CancellationTokenSource]::new(40000)
                    try {
                        $n = $source.ReadAsync($buffer,0,$buffer.Length,$timeout.Token).GetAwaiter().GetResult()
                    } finally { $timeout.Dispose() }
                    if (!$n) { throw '归档传输中断。' }
                    if ($stream.Position + $n -gt $Size) { throw '归档超过预期长度。' }
                    $stream.Write($buffer,0,$n)
                    if ($clock.Elapsed.TotalSeconds -ge 5 -or $stream.Position -eq $Size) {
                        Write-Host ('{0}  {1:P1}  {2:N1} / {3:N1} MiB' -f $name,($stream.Position/$Size),($stream.Position/1MB),($Size/1MB))
                        $clock.Restart()
                    }
                }
                break
            } catch {
                # Never echo signed redirect URLs, HTTP headers or credential errors.
                $reason = if ($status) { "HTTP $status" } else { '连接或响应超时' }
                if ($attempt -eq 5 -or $status -in 401,404) { throw "$name 下载失败（$reason），已收到 $($stream.Position) / $Size 字节。" }
                Write-Warning "$name 传输中断（$reason），将重新连接并核对下载范围。"
                Start-Sleep -Seconds $attempt
            } finally { if ($response) { $response.Dispose() } }
        }
        $stream.Position = 0
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
        if ($stream.Length -ne $Size -or "sha256:$hash" -ne $Digest) { throw "$name 的文件大小或 SHA-256 不符。" }
        $stream.Dispose()
        [IO.File]::Move($partial, $File)
        $stream = $null
        Write-Host "已核对 $name  SHA-256 $hash"
    } finally {
        if ($stream) { $stream.Dispose(); [IO.File]::Delete($partial) }
        $client.Dispose()
    }
}
