# Windows 安装验收与更新签名

## 双击检查签名条件

在 Windows 签名机上完整解压独立工具包，双击 `Check-Signing.cmd`。它只检查三个条件，不会给软件签名。无需输入证书密码或发送文件。Windows 如果拦截，请保留提示，不要关闭系统保护。开发工具自身尚未正式签名。

独立工具包已包含运行时。维护人员在解压目录中可以把下文的 `dotnet run --project next/release -c Release --` 替换成 `.\Nexus.Release.exe`。原生安装验收入口在应用程序包中。

## 安装验收

使用 Windows 11 x64 22621 或更高版本，确保已安装 WebView2。关闭应用和托盘，完整解压待验收的 ZIP，双击 `Check-Install.cmd`。请保留它提示的 JSON 报告和返回码。检查在临时目录内进行，包含同版本切换和回退。跨版本升级还需单独验证。

开发包与签名包的文件摘要不同，签名后要重新验收。以下命令供维护人员在仓库根目录用 .NET 10 SDK 执行。目录与报告参数换成实际路径。

```powershell
dotnet run --project next/release -c Release -- report $Unpacked $Report
```

`report` 核对安装文件、主程序和核心组件版本、库结构、工作台更新公钥、系统版本、WebView2 版本、检查结果及清单摘要。报告由本地程序生成，需同时保留可信测试机的执行记录。仅凭这份 JSON 无法证明机器身份或完成公开签名。

## 在签名电脑上核对条件

签名工具单独运行。可双击随工具提供的检查入口，或在签名工具目录执行下方命令。

```powershell
.\Nexus.Release.exe readiness
```

该命令只在 Windows 本机查看当前用户「个人」证书库的公开信息、私钥存在标志和 Windows SDK 的常规 x64 SignTool 位置。它检查代码签名用途、有效期、更新公钥是否匹配，不读取私钥，不联网，也不显示证书名称、指纹或目录。返回 0 表示三项均已找到，1 表示缺少条件，2 表示无法检查。自定义安装位置可能不会被找到。

即使全部找到，仍需在实际签名时验证证书信任链、密钥可用性、时间戳及签名结果。

## 正式签名

签名在发布方的 Windows 签名机上执行。请不要将私钥、证书密码、登录资料或工作区放入构建目录、仓库或聊天。

- **Windows 代码签名**需要当前用户「个人」证书库内有效、能通过 Windows 信任链验证的代码签名证书和私钥。请使用发布方指定的受信任证书、Windows SDK 的 SignTool 和证书服务商提供的 RFC 3161 时间戳地址。指纹用于选择证书。文件签名及时间戳的摘要算法均为 SHA-256。
- **更新清单签名**需要当前用户「个人」证书库内与 [ReleaseSigner.cer](../../Assets/ReleaseSigner.cer) 对应的 RSA 私钥，支持 RSA-PSS SHA-256。仓库中只有公开证书，当前证书为本地自签。更换更新公钥将导致已安装的旧版无法验证新清单，需另做信任迁移。
- 使用从干净源码和受控构建环境生成的[自包含发布目录](../Windows/README.md)，需要设备直连时按[设备组件说明](../Device/README.md)构建。签名机不运行待签应用。签名会访问时间戳服务，证书链验证也可能联网。工具不发布文件。

```powershell
dotnet run --project next/release -c Release -- sign $Publish $NewFolder $SignTool $CodeThumbprint $TimestampUrl
```

签名前可运行 `python next/tests/windows_package.py $Publish` 核对发布依赖、设备组件和启动资源。签名输出需选在原目录之外的新路径。工具在隔离副本核实原始清单和内置公钥，验证随包 Node 的原签名，再为 `Nexus.Windows.exe`、`Nexus.Windows.dll` 和 `Nexus.Core.dll` 签名。签名身份、信任链和时间戳检查失败会中止。程序只刷新这三个文件的清单摘要，保留其他组件的原始摘要。打包后用工作台的[更新读取程序](../Core/PackageFeed.cs)离线验签、回读 ZIP 并复核安装文件。检查通过才保留输出目录。

输出目录含 `WS-Nexus-<版本>-Windows-x64.zip`、`update-next.json` 及供人工核对的 `SHA256.txt`。更新清单与旧版 `update.json` 不通用。交付前在真实 Windows 测试机上使用签名后的 ZIP 执行原生验收，再核对报告。

```powershell
dotnet run --project next/release -c Release -- verify $NewFolder $Report
```

`verify` 可在离线环境核对更新签名、ZIP 内容和报告。省略报告时仅核对签名清单和安装内容。Windows 证书信任与时间戳检查由 `sign` 阶段的 SignTool 执行。若另行授权发布，正式版标签和资产名称须与[工作台更新约定](../../docs/next/online-0.2.16.md#模型和版本检查)一致。

## 云端自检

```powershell
dotnet run --project next/release -c Release -- self-test $Publish
```

使用临时 RSA 密钥和模拟报告，覆盖原始清单复制、摘要重建、清单签名、离线下载、验签和篡改拒绝。测试目录退出时清理。自检不访问证书库，不生成可发布的签名包，也不启动 Windows 桌面程序。
