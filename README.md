# WS Nexus

WS Nexus 是 Windows 和 macOS 上的客户工作台。可在同一窗口查看助理会话、群组动态和客户档案，核对聊天原文后再更新资料。工作区保存在本机，使用 SQLCipher 加密。

**[下载 Windows 预发布版](https://github.com/vincent12233/WS-Nexus-Desktop/releases/tag/v0.2.27-rc.2)**　·　[首次使用](docs/guide/README.md)　·　[操作手册](next/README.md)　·　[本版回归记录](docs/next/recovery-0.2.27.md)

![消息工作台，左侧按业务状态筛选会话，右侧对照聊天原文核对客户资料](docs/guide/workbench-0.2.27.png)

上图与[运行总览](docs/guide/overview-0.2.27.png)均为 0.2.27 桌面前端的示例工作区，使用虚构资料在 Chromium 中截取。

## Windows 预发布版 0.2.27-rc.2

遇到旧版安装错误 `70` 时，请下载本页新版完整包。无需卸载旧版或清空资料。详见[修复和诊断说明](next/Windows/README.md)。

本次提供 Windows 11 x64 测试包。系统需为 22621 或更高版本，并安装 Microsoft Edge WebView2。程序已包含 .NET、Windows App SDK、设备直连组件和 Node.js。

> **仅供测试。** 安装器、主程序和核心组件使用临时自签名证书，Windows 不会默认信任。已在 [Windows 构建机](https://github.com/vincent12233/WS-Nexus-Desktop/actions/runs/50123956349)验证安装、启动、切换和回退，并[实测开始菜单启动](https://github.com/vincent12233/WS-Nexus-Desktop/actions/runs/50126287128)。尚未覆盖用户电脑和真实账号。请使用示例工作区，保留系统安全设置，无需导入证书。

| 选择 | 下载及使用 |
| --- | --- |
| 直接安装 | [下载 Setup.exe](https://github.com/vincent12233/WS-Nexus-Desktop/releases/download/v0.2.27-rc.2/WS-Nexus-0.2.27-rc.2-Windows-x64-Setup.exe)。备份资料并退出托盘中的旧程序，核对摘要后运行。安装确认和启动检查通过后，从开始菜单打开 WS Nexus。 |
| 先做隔离检查 | [下载完整 ZIP](https://github.com/vincent12233/WS-Nexus-Desktop/releases/download/v0.2.27-rc.2/WS-Nexus-0.2.27-rc.2-Windows-x64.zip)。解压到新文件夹，先运行 `Check-Install.cmd`，通过后再运行 `Install.cmd`。详见[安装与回退](next/Windows/README.md)。 |
| 校验文件 | 将下方命令输出与 [SHA256SUMS.txt](https://github.com/vincent12233/WS-Nexus-Desktop/releases/download/v0.2.27-rc.2/SHA256SUMS.txt) 中对应文件的摘要逐字核对。 |

```powershell
Get-FileHash .\WS-Nexus-0.2.27-rc.2-Windows-x64-Setup.exe -Algorithm SHA256
```

本次预发布不进入客户端的正式更新通道。GitHub 自动生成的 Source code 供开发者使用。仓库保留 [macOS 源码与打包说明](next/Mac/README.md)，本次未发布 Mac 安装包。

## 常用入口

- **手机号登记**支持文本、文件和表格的批量识别、预览、查重及撤销。记录与客户主档独立，两处可以有相同号码。
- **客户中心和四项业务登记**保留跟票、报名、开户、入金的独立记录。会话里的意向或金额需要人工核实。
- **消息工作台和群组监控**保留不同账号的接收边界。锁定后已授权的后台接收可继续，完全退出断开。[账号和设备说明](next/Device/README.md)
- **智能补档**允许按助理授权处理历史和新私聊。默认只生成建议，自动填空须另行确认。可查看原文、暂停和整批撤销。在线模式会向 TeamoRouter 提交问答原文并可能产生费用。
- **数据中心**提供加密备份、校验和恢复。旧工作区迁移前，请先保留独立副本。[迁移与操作指南](docs/guide/README.md#迁移旧资料)

## 项目结构

| 路径 | 内容 |
| --- | --- |
| [next/Core](next/Core) · [next/ui](next/ui) | 客户、消息、加密存储和两端共用界面 |
| [next/Windows](next/Windows) · [next/Mac](next/Mac) | Windows 和 macOS 原生应用入口 |
| [next/Device](next/Device) · [tools](tools) | 设备直连、登录、消息同步和群组桥接 |
| [next/Checks](next/Checks) · [next/tests](next/tests) | 核心检查、集成测试、隔离工作区和安装检查 |
| [scripts](scripts) · [next/release](next/release) | 打包、签名和发布验证 |

## 从源码运行

使用 .NET 10 SDK 和 Node.js 24。在仓库根目录运行以下命令，使用浏览器打开 `http://127.0.0.1:7301/try` 可体验内存示例。浏览器示例不连接真实账号，数据不会写入桌面工作区。

```sh
npm --prefix next/ui ci
npm --prefix next/ui run build
dotnet run --project next/Trial -c Release -- --urls http://127.0.0.1:7301
```

- [Windows 构建与隔离验收](next/Windows/README.md) · [Mac 构建与签名公证](next/Mac/README.md) · [打包和发布](docs/RELEASE.md)
- [自动化检查](next/README.md#运行与复验) · [功能合并与验收表](docs/next/FEATURE-PARITY.md) · [历次开发记录](docs/next/README.md)

桌面应用使用本机 SQLCipher 加密工作区。请勿向仓库提交客户资料、设备会话、密码、私钥、真实模型密钥或未经脱敏的诊断文件。
