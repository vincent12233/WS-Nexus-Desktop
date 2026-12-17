#requires -Version 7.4
# This job reads metadata only. Never run code or unpack assets from a draft here.
. "$PSScriptRoot/stable-release.ps1"
if ($env:GITHUB_REPOSITORY -cne $repo -or $env:GITHUB_REF -cne 'refs/heads/main' -or
    $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or $env:DRAFT_ID -cnotmatch '\A[1-9][0-9]*\z' -or
    !$env:GH_TOKEN -or !$env:APPROVAL) { throw '仅允许 main 上的签名正式发布请求。' }

$headers = @{ Authorization = "Bearer $env:GH_TOKEN" }
$plan = Get-ReleasePlan $env:GITHUB_SHA
$url = "$api/releases/$env:DRAFT_ID"
$draft = Invoke-RestMethod $url -Headers $headers
Assert-ReleaseSignature $pin (Get-ReleaseProof $plan $draft) $env:APPROVAL

$plan.draft = $false
$plan.prerelease = $false
$plan.make_latest = 'true'
$published = Invoke-RestMethod $url -Method Patch -Headers $headers -ContentType 'application/json; charset=utf-8' -Body ($plan | ConvertTo-Json)
$latest = Invoke-RestMethod "$api/releases/latest" -Headers $headers
if ($published.id -ne $draft.id -or $latest.id -ne $draft.id -or $latest.draft -or
    $latest.prerelease -or $latest.tag_name -cne $plan.tag_name) { throw '发布结果或 Latest 不符，请核对 GitHub。' }
$plan.Remove('make_latest')
Assert-ReleaseSignature $pin (Get-ReleaseProof $plan $latest) $env:APPROVAL
Write-Host $latest.html_url
