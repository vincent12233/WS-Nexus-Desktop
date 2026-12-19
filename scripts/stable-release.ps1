#requires -Version 7.4
# Shared by the signing workstation and the main-only GitHub publisher.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$ProgressPreference = 'SilentlyContinue'
$repo = 'vincent12233/WS-Nexus-Desktop'
$api = "https://api.github.com/repos/$repo"
$pin = [Security.Cryptography.X509Certificates.X509Certificate2]::new(
    (Resolve-Path "$PSScriptRoot/../Assets/ReleaseSigner.cer").Path)
$number = '(0|[1-9][0-9]{0,4})'
$stablePattern = "\A$number\.$number\.$number\z"

function Get-StableVersion {
    [xml]$props = Get-Content next/Directory.Build.props -Raw
    $version = $props.Project.PropertyGroup.Version
    $lock = Get-Content next/ui/package-lock.json -Raw | ConvertFrom-Json -AsHashtable
    $plist = [xml](Get-Content next/Mac/Info.plist -Raw)
    $mac = $plist.SelectSingleNode("//key[text()='CFBundleShortVersionString']/following-sibling::string[1]").InnerText
    $versions = @($mac, $lock.version, $lock.packages[''].version,
        (Get-Content next/ui/package.json -Raw | ConvertFrom-Json).version)
    if ($version -cnotmatch $stablePattern -or @($versions -cne $version).Count) {
        throw '请统一 Windows、界面、锁文件和 Mac 的三段式正式版本号。'
    }
    return $version
}

function Assert-NewVersion([string]$version, [string]$latest) {
    if ($version -cnotmatch $stablePattern -or !$latest.StartsWith('v') -or
        $latest.Substring(1) -cnotmatch $stablePattern -or
        [version]$version -le [version]$latest.Substring(1)) {
        throw "只能发布高于 $latest 的新正式版。"
    }
}

# Only these exact versions use the original Windows signing workstation. All other releases
# must still supply a SignPath-signed archive and the matching release proof.
function Get-ReleaseArtifactName([string]$Version) {
    if (@('0.2.29','0.2.30','0.2.32','0.2.33').Contains($Version)) { return 'Build-Windows-X64' }
    return 'Signed-Windows-X64'
}

function Get-ReleaseDescription([string]$version, [string]$commit) {
    $stem = "WS-Nexus-$version-Windows-x64"
    if ((Get-ReleaseArtifactName $version) -ceq 'Build-Windows-X64') {
        if ($version -ceq '0.2.33') {
            $changes = @(
                '消息工作台按助理独立显示多个 WhatsApp 账号，切换时其他网页保持打开。解锁后分批恢复网页和已授权的后台接收。断线后自动尝试重连和补收，可用历史取决于手机和授权范围。'
                '未匹配号码仍可收发私聊，不单独建档。后续匹配客户中心已有档案后，自动关联会话并按授权补齐空白资料。'
                '「待回复」汇总已核对账号近 24 小时采集的未答私聊，等待满 15 分钟突出显示。点选可打开对应助理的聊天记录。'
                '快捷回复可填入空白草稿。工作台在线发送前再次核对发件账号和收件号码。同一账号在 5 分钟内向同一号码发送相同内容时，需额外确认。此保护不适用于直接在 WhatsApp 网页或手机上的发送操作。'
                '适用于 Windows 11 x64（22621 或以上），需要 Microsoft Edge WebView2。安装前请先保存加密备份并从托盘完全退出旧版。已有 v13 资料库无需迁移。首次解锁旧库时将先保存加密副本，再升级至 v13。0.2.30 正式版和更早版本无法打开升级后的资料库。'
            ) -join "`n`n"
        } elseif ($version -ceq '0.2.32') {
            $changes = @(
                '消息工作台支持双通道。可在内嵌 WhatsApp 网页版切换助理账号并正常聊天。要同步会话，请用同一号码单独开启后台采集。选择「全部可用私聊」可同时接收未匹配号码的消息。'
                '授权后可自动采集私聊头像。未匹配的头像随会话加密保存，不单独建档。后续匹配客户中心时只补空头像。群组监控可补查已核实成员的姓名和头像，按各群设置的渠道建档，也可为渠道为空的群指定默认值。头像和姓名受对方隐私设置限制。'
                '自动化中心可授权 AI 分析来信、建议回复、安排跟进及多语言补档。建议回复由你核对后发送。使用在线模型会向所选服务商提交授权范围内的原文，可能产生费用。'
                '适用于 Windows 11 x64（22621 或以上），需要 Microsoft Edge WebView2。升级前请先做加密备份并从托盘完全退出旧版。已有 v13 资料库无需迁移。首次解锁 v12 或更早的资料库时会先保存加密副本，再升级至 v13。0.2.30 正式版和更早版本无法打开升级后的资料库，请保留升级前的副本。'
            ) -join "`n`n"
        } elseif ($version -ceq '0.2.30') {
            $changes = "助理已授权接收包含归档会话的 WhatsApp 私聊时，即使归档列表暂时无法核对，仍可接收授权范围内、号码明确的普通私聊，并按授权逐条回复。已标记为归档的会话、通讯录和头像仍需等待核对。`n`n「账号管理」支持删除账号。删除后停止收发，程序会尝试清理本机配对。客户资料和历史消息保留，已删除账号的会话仅供查看。`n`n适用于 Windows 11 x64（22621 或以上），需要 Microsoft Edge WebView2。请先做加密备份并从托盘完全退出旧版。0.2.30 沿用 0.2.29 的 v12 资料库格式。从 0.2.28 或更早版本升级时，首次解锁会将旧库升级至 v12，升级后这些旧版无法打开资料库。"
        } else {
            $changes = "消息工作台支持登录 WhatsApp 后边同步边回复。未匹配的私聊可收发消息和附件，匹配后关联客户中心已有档案，并按授权补空。适用于 Windows 11 x64（22621 或以上），需要 Microsoft Edge WebView2。请先备份资料并从托盘完全退出旧版。首次解锁会升级至 v12，旧版无法打开升级后的资料库。"
        }
        return "$changes`n`n下载 $stem-Setup.exe，核对 SHA256SUMS.txt 和数字签名后安装。也可完整解压 ZIP，运行 Install.cmd。本版使用原项目自签名证书并附时间戳，Windows 可能提示未知发布者。请保留系统保护设置，无需导入证书。`n`n[签名说明](https://github.com/$repo/blob/$commit/docs/CODE_SIGNING.md) · [隐私政策](https://github.com/$repo/blob/$commit/docs/PRIVACY.md)"
    }
    return "WS Nexus 客户工作台支持消息、群组和客户资料管理。适用于 Windows 11 x64（22621 或以上），需要 Microsoft Edge WebView2。请备份资料并完全退出旧版，下载 $stem-Setup.exe，核对 SHA256SUMS.txt 和数字签名后安装。也可完整解压 ZIP，运行 Install.cmd。`n`n[Code signing policy](https://github.com/$repo/blob/$commit/docs/CODE_SIGNING.md) · [隐私政策](https://github.com/$repo/blob/$commit/docs/PRIVACY.md)`n`nFree code signing provided by [SignPath.io](https://about.signpath.io/), certificate by [SignPath Foundation](https://signpath.org/)"
}

function Get-ReleasePlan([string]$commit) {
    $version = Get-StableVersion
    $main = Invoke-RestMethod "$api/branches/main" -Headers $headers
    if ($commit -cnotmatch '\A[0-9a-f]{40}\z' -or $main.commit.sha -cne $commit) { throw '请使用最新 main。' }
    $latest = Invoke-RestMethod "$api/releases/latest" -Headers $headers
    Assert-NewVersion $version $latest.tag_name
    $tag = "v$version"
    $existing = Invoke-WebRequest "$api/git/ref/tags/$tag" -Headers $headers -SkipHttpErrorCheck
    if ($existing.StatusCode -ne 404) { throw "标签 $tag 已存在或无法核实，禁止覆盖。" }
    return @{
        tag_name = $tag
        target_commitish = $commit
        name = "WS Nexus $version 正式版 · Windows x64"
        body = Get-ReleaseDescription $version $commit
        draft = $true
        prerelease = $false
    }
}

function Get-ReleaseProof($plan, $draft) {
    foreach ($key in $plan.Keys) {
        if ($draft.$key -cne $plan[$key]) { throw "草稿字段不符 $key" }
    }
    $stem = 'WS-Nexus-' + $plan.tag_name.Substring(1) + '-Windows-x64'
    $names = @("$stem-Setup.exe", "$stem.zip", 'SHA256SUMS.txt')
    if ($draft.assets.Count -ne $names.Count) { throw '发布附件数量错误。' }
    $domain = if ((Get-ReleaseArtifactName $plan.tag_name.Substring(1)) -ceq 'Build-Windows-X64') {
        'WS-Nexus-Desktop/stable/v1'
    } else { 'WS-Nexus-Desktop/stable/signpath/v2' }
    $lines = @($domain, $repo, $draft.id, $plan.tag_name, $plan.target_commitish)
    foreach ($name in $names) {
        $items = @($draft.assets | Where-Object { $_.name -ceq $name })
        if ($items.Count -ne 1 -or $items[0].state -cne 'uploaded' -or
            $items[0].digest -cnotmatch '\Asha256:[0-9a-f]{64}\z' -or $items[0].size -le 0) {
            throw "正式版附件缺失或异常 $name"
        }
        $lines += "$name $($items[0].digest)"
    }
    return ,([Text.Encoding]::UTF8.GetBytes($lines -join "`n"))
}

function Assert-ReleaseSignature($certificate, [byte[]]$proof, [string]$signature) {
    $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($certificate)
    try {
        if (!$key.VerifyData($proof, [Convert]::FromBase64String($signature), 'SHA256',
                [Security.Cryptography.RSASignaturePadding]::Pss)) { throw '发布授权签名无效。' }
    } finally { $key.Dispose() }
}
