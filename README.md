# WS Nexus

WS Nexus 是 Windows 和 macOS 上的客户工作台。可在同一窗口查看助理会话、群组动态和客户档案，核对聊天原文后再更新资料。工作区保存在本机，使用 SQLCipher 加密。

**[下载 Windows 正式版](https://github.com/vincent12233/WS-Nexus-Desktop/releases/latest)**　·　[首次使用](docs/guide/README.md)　·　[操作手册](next/README.md)　·　[0.2.27 回归记录](docs/next/recovery-0.2.27.md)

![消息工作台，左侧按业务状态筛选会话，右侧对照聊天原文核对客户资料](docs/guide/workbench-0.2.27.png)

上图与[运行总览](docs/guide/overview-0.2.27.png)均为 0.2.27 桌面前端的示例工作区，使用虚构资料在 Chromium 中截取。

## 0.2.33 源码变更

- 消息工作台按助理独立显示账号，解锁后分批恢复网页和已授权的后台接收。核对本人号码后可联动客户资料，断线恢复时自动尝试补收。
- 未匹配私聊仍可收发，不单独建档。后续匹配客户中心已有档案后，关联会话并按授权补齐空白资料。
- 「待回复」汇总已核对账号近 24 小时的已采集私聊，按等待时长排序。点击可定位到相应助理的聊天记录。
- 快捷回复可填入空白草稿。工作台在线发送前复核收发号码，提示同一助理近 5 分钟内向同一号码发送的重复内容。直接在 WhatsApp 网页或手机发送时不受此限制。
- 沿用 v13 资料库。升级前请先保存加密备份并从托盘完全退出旧版。

## 0.2.32 源码变更

- 消息工作台支持切换多个 WhatsApp 网页账号。网页版聊天和设备后台采集各自登录、授权，可同时使用。
- 自动化中心可按授权调用 AI 模型分析来信、提出跟进建议并补齐空白资料。
- 消息工作台持续接收私聊时，可授权后台采集头像。未匹配号码的头像随会话加密保存，匹配后自动补入客户中心的空头像。已有头像、手动移除的头像和锁定档案保持不变。
- 群组监控可为已核实的在群成员补查姓名和头像，按各群设置的渠道建档。未填渠道的群可指定默认值。可获得的姓名和头像受对方隐私设置和连接方式限制。
- 已使用 v13 的工作区保留原格式。首次解锁 v12 或更早的资料库时，会先保存加密副本再升级至 v13。请先备份并从托盘完全退出。0.2.30 正式版及更早版本无法打开升级后的资料库。

## 0.2.30 源码变更

- 助理授权接收包含归档会话的私聊后，归档列表暂时无法核对时，仍可接收授权范围内、号码明确的普通私聊，并按授权逐条回复。已标记为归档的会话、通讯录和头像仍需等待后台核对。
- 想接收客户中心以外的号码，可在消息工作台点「切换到全部私聊」，重新核对账号并授权。待关联会话支持收发，匹配后再关联已有客户，不会单独建档。
- 在「账号管理」中删除账号后，该账号会停止收发，程序会尝试清理本机配对。客户资料和历史消息保留，已删除账号的会话仅供查看。
- 0.2.30 正式版沿用 0.2.29 的 v12 资料库格式。

## 0.2.29 源码变更

- 在「消息工作台」登录 WhatsApp，选择全部可用私聊或指定号码，保持在线即可同步会话。未匹配客户中心的号码也能授权回复、引用文字和收发附件，私聊不会新建客户档案。
- 客户中心出现完整号码相同的有效档案后，历史消息、回执、未读和草稿会按助理自动关联。工作台登录默认勾选「匹配后自动补空」，可在确认接收前关闭。仅从授权范围内的明确问答补空，冲突和已有值留给人工核对。
- 首次打开旧工作区会先生成加密副本，再升级至 v12。升级前请另存备份，0.2.28 及更早版本无法打开升级后的资料库。[使用说明](docs/guide/README.md)

## Windows 11 x64 正式版

**[下载最新正式版](https://github.com/vincent12233/WS-Nexus-Desktop/releases/latest)**　·　[安装与回退说明](next/Windows/README.md)

需要 Windows 11 x64（内部版本 22621 或更高）和 Microsoft Edge WebView2。安装包已包含 .NET、Windows App SDK、设备直连组件和 Node.js。

1. 已有工作区请先在「数据中心」做加密备份，保存密码并从托盘完全退出。
2. 从最新发布页下载 Setup.exe 和 SHA256SUMS.txt，在下载目录用下方命令核对对应的文件摘要，运行安装器。安装完成后从开始菜单打开 WS Nexus。选择 ZIP 时，请完整解压到新文件夹，运行 `Install.cmd`。
3. 旧版安装遇到错误 70 或 85 时，请使用最新正式版完整包，无需卸载旧版或清空资料。[安装与回退说明](next/Windows/README.md)

```powershell
Get-ChildItem -File | Where-Object Name -Match '^WS-Nexus-[0-9]+[.][0-9]+[.][0-9]+-Windows-x64-Setup[.]exe$' | Get-FileHash -Algorithm SHA256
```

v0.2.29、v0.2.30、v0.2.32 和 v0.2.33 沿用 v0.2.28 的项目自签名证书和 DigiCert 时间戳。Windows 默认不信任该证书，可能提示未知发布者。请保留系统保护设置，不要把项目证书安装为受信任的根证书。可下载的版本以 [GitHub 最新正式版](https://github.com/vincent12233/WS-Nexus-Desktop/releases/latest) 为准。

v0.2.29、v0.2.30、v0.2.32 和 v0.2.33 的发布范围仅限 Windows x64 手动安装包。[macOS 源码与打包说明](next/Mac/README.md)

## Code signing policy

[Windows 代码签名政策](docs/CODE_SIGNING.md) · [隐私政策 / Privacy policy](docs/PRIVACY.md)

v0.2.29、v0.2.30、v0.2.32 和 v0.2.33 沿用原发布机的本机签名流程。此后的 Windows 正式版须经 SignPath Foundation 批准并通过签名校验。请对照各版说明核验安装器。

## 许可证

WS Nexus 项目自有源代码按 [MIT 许可证](LICENSE) 提供。第三方代码、运行库、字体、图片和图标沿用各自的许可和版权声明。参见 [Fluent 图标](Assets/Fluent-System-Icons-LICENSE.txt)、[界面组件](next/ui/third-party.txt)、依赖包的许可证及安装目录中的 `Notices`、`Device/LICENSES.txt` 和 `Device/NODE-LICENSE.txt`。项目名称、标识和截图中的素材不因本次代码授权而另行授予商标或素材使用权。

## 常用入口

- **手机号登记**支持文本、文件和表格的批量识别、预览、查重及撤销。记录与客户主档独立，两处可以有相同号码。
- **客户中心和四项业务登记**保留跟票、报名、开户、入金的独立记录。会话里的意向或金额需要人工核实。
- **消息工作台和群组监控**保留不同账号的接收边界。锁定后已授权的后台接收可继续，完全退出断开。[账号和设备说明](next/Device/README.md)
- **多语言补档**允许按助理授权处理历史和新私聊。默认只生成建议，自动填空须另行确认。可查看原文、暂停和整批撤销。在线模式会向 TeamoRouter 提交问答原文并可能产生费用。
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
