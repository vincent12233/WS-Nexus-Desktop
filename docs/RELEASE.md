# 正式版发布

GitHub Releases 仅发布正式版，标签固定为 `v主版本.次版本.修订号`。禁止发布候选版、预发布版、测试版或开发包。版本必须高于当前 Latest，已有标签及已发布附件不得覆盖。失败时停止，修复后再发布。

## 发布 Windows x64 更新

1. 在同一个提交中同步 `next/Directory.Build.props`、`next/ui/package.json`、`next/ui/package-lock.json`（根版本及空包名的版本）和 `next/Mac/Info.plist` 的产品版本号，例如 `0.2.28`。合入 main 后，不要预先创建标签。
2. 在 [内部构建](https://github.com/vincent12233/WS-Nexus-Desktop/actions/workflows/packages.yml) 选择 main、Windows。等构建成功，记录 `Build-Windows-X64` 的数字归档 ID。构建任务仅有源码读取权限。归档保留 7 天，不会出现在 Releases。
3. 在 Windows 11 x64 签名机的干净 main 目录执行下方命令。使用 PowerShell 7.4+、Python 3.11+、Windows SDK SignTool、NSIS 3.13、7-Zip 和 WebView2。当前用户个人证书库需有与 `Assets/ReleaseSigner.cer` 匹配的项目证书和私钥。通过 Git Credential Manager 登录，或在进程中提供具有仓库内容和 Actions 写入权限的 `GH_TOKEN`。不要上传私钥或提交凭据。

```powershell
./scripts/release-windows.ps1 -ArtifactId $ArtifactId -SignTool $SignTool -MakeNsis $MakeNsis -SevenZip $SevenZip -Python $Python -Publish
```

省略 `-Publish` 时只在本机生成正式安装文件，不创建草稿或发布。各工具变量使用可执行文件的完整路径。签名脚本核对构建来源、提交、版本和摘要，签名并申请时间戳，比较安装器与 ZIP 的内容，然后以临时资料检查安装、启动、同版切换与回退。

4. 指定 `-Publish` 后，脚本新建非公开草稿，上传安装器、完整 ZIP 和 SHA256SUMS.txt，回下载校验，并在本机为提交、草稿 ID 和三个附件摘要签名。它自动触发 [正式发布](https://github.com/vincent12233/WS-Nexus-Desktop/actions/workflows/publish-stable.yml)。如果上传失败，检查并处理遗留草稿，切勿从网页直接发布。
5. 等待发布任务成功，再核对 [Latest](https://github.com/vincent12233/WS-Nexus-Desktop/releases/latest)。云端只验证签名和元数据，不执行草稿程序。仅当 main 未变、附件与签名一致且版本仍可用时，才设置 `draft=false`、`prerelease=false` 和 `make_latest=true`。普通推送仅检查发布规则，不会发布软件。

[标签保护规则](https://github.com/vincent12233/WS-Nexus-Desktop/rules/29840381) 拦截常见非正式标签。GitHub 网页仍允许有写权限的人手动设置发布类型，请统一使用以上流程。可在仓库根目录执行 `./scripts/check-release-policy.ps1` 离线检查规则。

## 其他分发方式

本流程仅适用于 Windows x64 手动安装版。应用内更新和 macOS 公证需要各自的签名条件，不在此流程中发布。

## 在受控电脑生成正式包

使用同一份经过审查的提交，核对 `next/Directory.Build.props`、`next/ui/package.json` 和 `next/Mac/Info.plist` 的产品版本。Windows 更新验证地址为 `vincent12233/WS-Nexus-Next`。原仓库发出的旧版本仍指向原仓库，首次切换需要备份后手动升级。

### Windows

准备 Windows 11 x64、Windows SDK、WebView2、.NET 10 SDK、Node.js 24、Python 3.11 或更高和 PowerShell 7.4 或更高版本。原生 Windows 打包使用 [windows-package.ps1](../scripts/windows-package.ps1)。不带签名参数时仅构建开发包，保留 `build/windows` 作为解压目录。在全新目录使用带参数命令进行正式签名。

1. 按[签名工具说明](../next/release/README.md)核对 Windows 个人证书库的代码签名证书、对应更新公钥的 RSA 私钥和 SignTool。不要把密钥、令牌或密码写进脚本和仓库。
2. 在签名机上使用受信任的代码签名证书和由证书服务商指定的 RFC 3161 地址。以下变量分别为 SDK SignTool 完整路径、公开的证书指纹和时间戳网址。
3. 将签名后的 ZIP 复制到单独的 Windows 11 验收机，完整解压并执行 `Check-Install.cmd`，保留返回码和报告。另行验证真实升级、开始菜单、WebView2、托盘和回退。新旧包的报告不可混用。

```powershell
./scripts/windows-package.ps1 -SignTool $SignTool -CodeThumbprint $CodeThumbprint -TimestampUrl $TimestampUrl
dotnet run --project next/release -c Release -- verify ./dist $ReportPath
```

检查报告和程序摘要相符后保留 `dist/WS-Nexus-<版本>-Windows-x64.zip` 与 `dist/update-next.json`。安装报告仅供内部验收，不放进面向用户的下载清单。

### macOS

使用两种架构的 Mac，安装 Xcode 命令行工具、.NET 10 SDK 和 Node.js 24。准备加入 Apple 开发者计划的发布者身份、Developer ID Application 证书与对应私钥，并按[Mac 发布说明](../next/Mac/README.md)在钥匙串中配置 notarytool。

```sh
bash scripts/macos-package.sh --official
```

脚本通过 `MAC_SIGN_IDENTITY` 和 `MAC_NOTARY_PROFILE` 指定钥匙串里的身份和配置名称。它为应用和 DMG 签名、请求 Apple 公证并装订票据，检查签名、挂载镜像和演示工作区。确认 Apple 芯片版与 Intel 版分别通过真正安装、启动、旧库读取、系统权限和退出测试。

## Windows 手动安装版 0.2.27

[正式版](https://github.com/vincent12233/WS-Nexus-Desktop/releases/tag/v0.2.27) 使用 [Windows 原生构建](https://github.com/vincent12233/WS-Nexus-Desktop/actions/runs/50123370456) 的 Release 输出。应用源码提交为 `be3722788fac88609fee4c8f87ad3b8da8a1ddb0`，GitHub 构建归档 SHA-256 为 `4b9ab5eb643ff75d18183f77430ccb38f8d744e1d20681ce4842c94f797bb099`。

主程序、Nexus.Windows.dll 和 Nexus.Core.dll 使用与仓库 `Assets/ReleaseSigner.cer` 匹配的项目自签名证书签名，使用 DigiCert RFC 3161 时间戳。签名后重新计算 `Nexus.files.sha256`，用 [NSIS 安装脚本](../scripts/windows-setup.nsi) 封装同一份目录并为安装器签名。安装器和 ZIP 解出的 533 个文件逐字节一致。签名后在 Windows 11 x64 上完成隔离安装、启动、同版切换与回退，清单 SHA-256 为 `A7C3D14B413AF7A286225E6CE992994D66B3B6A09A13E02A84CE6AD10602C13E`。

此版仅供 GitHub 手动下载安装。证书不具备公共信任链，时间戳不改变发布者信任状态。未生成 `update-next.json`，未变更客户端的更新源、签名验证或系统信任设置。
