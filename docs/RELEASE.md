# 桌面版打包和发布

## Windows 手动安装版 0.2.27

[正式版](https://github.com/vincent12233/WS-Nexus-Desktop/releases/tag/v0.2.27) 使用 [Windows 原生构建](https://github.com/vincent12233/WS-Nexus-Desktop/actions/runs/50123370456) 的 Release 输出。应用源码提交为 `be3722788fac88609fee4c8f87ad3b8da8a1ddb0`，GitHub 构建归档 SHA-256 为 `4b9ab5eb643ff75d18183f77430ccb38f8d744e1d20681ce4842c94f797bb099`。

主程序、Nexus.Windows.dll 和 Nexus.Core.dll 使用与仓库 `Assets/ReleaseSigner.cer` 匹配的项目自签名证书签名，使用 DigiCert RFC 3161 时间戳。签名后重新计算 `Nexus.files.sha256`，用 [NSIS 安装脚本](../scripts/windows-setup.nsi) 封装同一份目录并为安装器签名。安装器和 ZIP 解出的 533 个文件逐字节一致。签名后在 Windows 11 x64 上完成隔离安装、启动、同版切换与回退，清单 SHA-256 为 `A7C3D14B413AF7A286225E6CE992994D66B3B6A09A13E02A84CE6AD10602C13E`。

此版仅供 GitHub 手动下载安装。证书不具备公共信任链，时间戳不改变发布者信任状态。未生成 `update-next.json`，未变更客户端的更新源、签名验证或系统信任设置。下文保留历史构建方式和受信任签名的发布流程。

## Windows 自签名测试包

本仓库的 `v0.2.27-rc.2` 使用独立的测试证书。客户端仍按原有公钥和地址核验正式更新。预发布不生成 `update-next.json`，也不修改系统证书库。

### 在 GitHub Actions 中打包

1. 先用下方的 **Build desktop installers** 在 main 上选择 Windows 构建。记录成功运行的提交 SHA 和 Windows 产物 ID。
2. 为这个提交创建 `v<版本>-rc.<正整数>` 标签。新建空的预发布草稿，目标指定相同的完整提交 SHA。
3. 在 main 上运行 [Stage self-signed Windows preview](https://github.com/vincent12233/WS-Nexus-Desktop/actions/workflows/windows-preview.yml)，输入草稿 ID 与 Windows 产物 ID。脚本校验来源、提交、版本、工作流结果和文件摘要，上传安装器、完整 ZIP 和 SHA256SUMS.txt。它只写草稿，并从草稿重新下载签名 ZIP，在 Windows 上校验摘要和运行三次隔离启动。安装、切换或回退失败时请保留草稿排查。
4. 重新下载核对签名、摘要和安装内容。每次打包生成的证书不同，发布说明应使用这次成品的指纹。保留预发布标志，避免把测试包设为正式更新。

### 在本机打包

在 Linux 准备 Python 3.11 或更高版本、OpenSSL 3、osslsigncode 2.9 和支持 amd64 Unicode 的 NSIS 3.11。使用下文 Windows 流程生成的原始未签名 ZIP，在仓库根目录执行下列命令。输出目录必须为新目录。

```sh
python3 scripts/windows-preview.py dist/WS-Nexus-0.2.27-Windows-x64.zip preview --rc 2
(cd preview && sha256sum -c SHA256SUMS.txt)
```

每次构建生成一张有效期 90 天的自签名测试证书。脚本给三个应用文件签名，刷新安装清单，再生成并签名当前用户安装器。安装器只解压程序并等待 `Nexus.Windows.exe --install-local` 返回。取消与完成均可能返回 0，应以客户端提示为准。退出构建时清理临时私钥。重新构建后必须使用新的预发布序号并重新校验和验收。

## 开发验收包

进入仓库的 [Actions → Build desktop installers](https://github.com/vincent12233/WS-Nexus-Desktop/actions/workflows/packages.yml)，点「Run workflow」，选择已核对的分支。可选全部、Windows、两种 macOS，或仅 Apple 芯片、仅 Intel。任务按需启动 Windows x64、Apple 芯片和 Intel Mac 三个原生构建环境。各项通过后可从任务下方下载对应的开发包。构建归档保留 7 天，外层 Actions 压缩包须先解压一次。

工作流只读源码，使用固定版本的 GitHub 官方动作。它不访问签名私钥或提交公证。Windows 开发包无正式签名，Mac 开发包使用本机临时签名。请在独立环境用虚构资料检查，系统拦截时保留原有保护设置。不要把开发包当作正式更新推送。

### 把开发包放入私有草稿

此旧流程仅在私有仓库执行，公开仓库会跳过。它需要版本匹配的图解和三份开发包。使用本版标签，例如 `v0.2.18-preview.1`，把目标设置为当前 main 的完整提交号。在 [Actions → Attach development packages to a private draft](https://github.com/vincent12233/WS-Nexus-Desktop/actions/workflows/stage-preview.yml) 填入草稿数字 ID 与三个原生构建的产物 ID。

脚本核对构建来自本仓库、所用源码与当前提交一致、文件名及 GitHub 摘要匹配，才会上传 ZIP、两个 DMG、图解和摘要。重复执行会跳过相同文件，遇到同名内容变化则停止。工作流不会发布草稿，也不会替换已发布的附件。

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

## 核对 GitHub Release

- 先建草稿。开发包的标签单独使用 `v<版本>-preview.<序号>`，勾选预发布，不附带正式更新清单。草稿不会被桌面自动检查选中。
- 准备正式版时使用独立草稿和准确标签 `v<版本>`，目标为已验收源码的提交。附上签名后的 Windows ZIP、对应的 `update-next.json`、两个已公证的 DMG、操作指南 PDF 与同批文件的 `SHA256.txt`。不要替换同名已发布文件。
- 用受控电脑重新下载草稿附件，校验 SHA-256 和签名，复核应用版本、操作指南及下载权限。确认正式验收通过后再发布，取消预发布标志。私有仓库的附件需使用有权限的账号访问。Windows 内的版本检查只需具备该仓库内容读取权限的凭据。
- 发布后用上一版核对版本发现、更新签名、确认下载和取消。停止分发时撤回异常发布，保留已知正常包及加密备份。应用不会自动安装或回退资料库。
