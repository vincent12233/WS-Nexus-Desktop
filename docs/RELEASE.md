# 正式版发布

GitHub Releases 仅发布正式版，标签固定为 `v主版本.次版本.修订号`。禁止发布候选版、预发布版、测试版或开发包。版本必须高于当前 Latest，已有标签及已发布附件不得覆盖。失败时停止，修复后再发布。

## Windows x64 发布准备

在同一个提交中同步 `next/Directory.Build.props`、`next/ui/package.json`、`next/ui/package-lock.json`（根版本及空包名的版本）和 `next/Mac/Info.plist` 的产品版本号。合入 main 后，不要预先创建标签。仅接受本仓库 [内部构建](https://github.com/vincent12233/WS-Nexus-Desktop/actions/workflows/packages.yml) 在 main 最新提交上成功生成的归档，保留期为 7 天。记录对应的数字归档 ID，工作流运行 ID 与归档 ID 不同。

使用 Windows 11 x64 发布机，准备 PowerShell 7.4+、Python 3.11+、Windows SDK SignTool、7-Zip 和 WebView2。当前用户的个人证书库必须有与 `Assets/ReleaseSigner.cer` 配对的有效证书和私钥。通过 Git Credential Manager 登录，或在当前进程提供具有仓库内容和 Actions 写入权限的 `GH_TOKEN`。密钥保留在发布机上，不要上传私钥或提交凭据。

### 仅发布 v0.2.33

在原 Windows 11 x64 签名电脑上完全退出 WS Nexus，然后在本次构建对应的干净 main 目录中运行以下命令。它会准备工具、校验构建、执行安装与回退验收，并提交正式发布请求。核对 Latest、标签、提交和三个公开附件后结束，不升级签名电脑上的应用，不读取日常资料库。不要再重复执行其他发布命令。

```powershell
pwsh -NoProfile -File ./scripts/publish-and-upgrade.ps1 -PublishOnly -ArtifactId <数字归档ID> -Commit <40位提交号>
```

### v0.2.29、v0.2.30、v0.2.32 和 v0.2.33 使用原项目证书

1. 在内部构建选择 `main` 和 `Windows`，关闭 `signpath`。记录成功任务的 `Build-Windows-X64` 归档 ID。保持归档内的原始 ZIP 不变。内部归档不能直接作为正式发布附件。
2. 在原 Windows 签名机上使用与构建提交一致、没有未提交改动的 main 工作目录。脚本使用本机项目证书为主程序、Windows 和 Core 程序集及卸载程序签名，更新 `Nexus.files.sha256`，重打 ZIP，再封装并签名 Setup.exe。每份签名都需 DigiCert RFC 3161 时间戳。证书、私钥或时间戳不可用时停止发布。
3. 按下方「签名机验收与发布」执行。发布说明须注明使用项目自签名证书，Windows 可能提示未知发布者。请提醒用户先备份并完全退出。v0.2.29、v0.2.30 正式版使用 v12。v0.2.32 和 v0.2.33 直接沿用 v13 资料库。首次解锁旧库时会先保存加密副本，再升级至 v13。v0.2.30 正式版及更早版本无法打开升级后的资料库。

#### 发布 v0.2.32 后升级签名电脑

如果签名电脑已安装旧版本，请先保存加密备份，从托盘完全退出 WS Nexus。已是 v13 的工作区无需降级或重新迁移。在干净的 main 目录中，用本次 Windows 归档 ID 和完整提交号运行以下命令。它会发起正式发布，和下文的手动发布命令只需选一种。

```powershell
pwsh -NoProfile -File ./scripts/publish-and-upgrade.ps1 -ArtifactId <数字归档ID> -Commit <40位提交号>
```

脚本会校验所需工具，缺少时下载并核对摘要。构建包和发布附件下载显示进度，单次读取 40 秒无数据时自动重试。续传时会核对字节范围，全部接收后检查长度和 SHA-256。签名、验收和发布通过后，会回下载三个公开附件，核对 Latest、提交号和摘要。再次运行遇到相同的正式版时只核验并尝试升级。若已有草稿，请检查发布任务，勿重复提交。

升级在当前用户的电脑上进行。脚本会将加密主库副本保存至 `%LOCALAPPDATA%\WSNexus-Upgrade-Backups`，不复制配对文件。请在安装器中确认升级，等脚本核对程序、回退记录及升级前后的主库摘要后再打开软件。取消安装不会撤销已完成的公开发布。

#### v0.2.32 发布后单独升级

如果发布已成功但本机尚未升级，请从托盘完全退出，使用 `pwsh -NoProfile -File ./scripts/upgrade-0.2.32.ps1 -Commit <正式版40位提交号>`。可附加 `-PreviousCheckout <原签名目录>`，复用已通过公开摘要核对的附件。脚本只安装指向指定提交的最新正式版，不发起签名或发布。它核对旧版的项目签名、时间戳、文件清单与程序版本，在本机保存加密库副本后启动安装器。

### 除 v0.2.32 和 v0.2.33 外，v0.2.30 以后的版本使用 SignPath

免费签名申请须经 SignPath Foundation 审核。未获批或无法验证签名时停止发布，不回退到项目自签名。保留已发布的历史附件。[Code signing policy](CODE_SIGNING.md) · [隐私政策](PRIVACY.md)

1. 获批后，维护者在 GitHub 和 SignPath 启用多因素认证。按 [GitHub 集成说明](https://docs.signpath.io/trusted-build-systems/github) 为本仓库配置来源验证，限制为 main 上的 `.github/workflows/packages.yml` 和 GitHub 托管的 Windows 构建。签名策略必须要求人工批准。
2. 与基金会核对并导入 [windows-binaries](../scripts/signpath/windows-binaries.xml) 和 [windows-setup](../scripts/signpath/windows-setup.xml) 两份配置，名称分别用文件名去掉扩展名。两次请求都传入同一 `version` 参数，格式为三段正式版号加 `+` 和完整提交哈希。仅签自有文件，保留上游文件原状。
3. 设置 GitHub Actions 变量 `SIGNPATH_ORGANIZATION_ID`、`SIGNPATH_PROJECT_SLUG`、`SIGNPATH_POLICY_SLUG`。将仅能提交请求的令牌存入 Actions Secret `SIGNPATH_API_TOKEN`。切勿给令牌审批权，切勿将令牌写入仓库或日志。使用正式策略，不能用测试证书。
4. 在内部构建选择 `main` 和 `Windows`，启用 `signpath`。先核对并批准四个程序文件，再批准使用这些文件封装的 Setup.exe。每次审批等待上限为一小时。记录成功任务的 `Signed-Windows-X64` 数字归档 ID。本机项目私钥仅用于授权发布摘要。

### 签名机验收与发布

从干净的 main 仓库根目录运行下列命令，将 `<数字归档ID>` 替换为上一步的数字。省略 `-Publish` 可只在本机完成该版本的签名、打包和验收，不创建 GitHub 草稿。

```powershell
pwsh -NoProfile -File ./scripts/release-windows.ps1 -ArtifactId <数字归档ID> -Publish
```

脚本自动查找所需工具，默认使用 `python`。v0.2.29、v0.2.30、v0.2.32 和 v0.2.33 封装安装器时会查找本机的 NSIS 3.13，如未找到，会下载指定版本并校验压缩包的 SHA-256。必要时可用 `-SignTool`、`-MakeNsis`（仅 v0.2.29、v0.2.30、v0.2.32 和 v0.2.33）、`-SevenZip` 和 `-Python` 指定可执行文件的完整路径。

1. 核对构建来源、提交、版本、摘要、发布者和时间戳。v0.2.29、v0.2.30、v0.2.32 和 v0.2.33 核对原项目证书，后续版本核对 SignPath Foundation 和 Windows 信任链。脚本比较安装器与 ZIP 的内容，用临时资料检查安装、启动、同版切换与回退。
2. 指定 `-Publish` 后，脚本新建非公开草稿，上传安装器、完整 ZIP 和 SHA256SUMS.txt，回下载校验，并在本机为提交、草稿 ID 和三个附件摘要签名。它自动触发 [正式发布](https://github.com/vincent12233/WS-Nexus-Desktop/actions/workflows/publish-stable.yml)。如果上传失败，检查并处理遗留草稿，切勿从网页直接发布。
3. 等待发布任务成功，再核对 [Latest](https://github.com/vincent12233/WS-Nexus-Desktop/releases/latest)、下载链接和文件摘要。云端只验证签名和元数据，不执行草稿程序。仅当 main 未变、附件与签名一致且版本仍可用时，才设置 `draft=false`、`prerelease=false` 和 `make_latest=true`。普通推送仅检查发布规则，不会发布软件。

[标签保护规则](https://github.com/vincent12233/WS-Nexus-Desktop/rules/29840381) 拦截常见非正式标签。GitHub 网页仍允许有写权限的人手动设置发布类型，请统一使用以上流程。可在仓库根目录执行 `./scripts/check-release-policy.ps1` 离线检查规则。

## 其他分发方式

本流程仅适用于 Windows x64 手动安装版。应用内更新和 macOS 公证需要各自的签名条件，不在此流程中发布。

## 独立更新工具和其他平台（不用于 GitHub 正式发布）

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
