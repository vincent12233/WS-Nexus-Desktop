# WS Nexus 隐私政策 / Privacy policy

WS Nexus 是本机客户工作台。客户档案、手机号、聊天和群组内容可能包含他人个人信息。请只导入、连接和处理你有权使用的数据。工作区使用 SQLCipher 加密。导出文件、备份、设备登录状态和第三方服务的记录需分别管理。卸载应用后请另行检查并按需清理工作区和备份。

## 网络连接和控制

- **消息同步**　在你关联设备或设置消息桥接后，直连组件通过 Baileys 与 [WhatsApp](https://www.whatsapp.com/legal/privacy-policy) 通信。配置 WAHA 等桥接服务时，相应实例可接触会话和消息。请核对实例运营者的数据政策。锁定界面或关闭到托盘时，已授权的后台接收可继续。完全退出可停止本机连接，解除设备关联可撤销授权。Windows 助理直连若选择自动恢复接收，本机配对目录会加密保存接收设置，下次解锁后按原范围恢复，不包含代发权限。停止连接可取消自动恢复。
- **网页版与头像**　内嵌 WhatsApp 网页版按账号保留本机登录会话，解锁后自动打开仍获授权的已保存网页。工作台检测登录状态和网页标题中的未读数，打开客户资料或翻译面板时可用当前可见聊天标题中的完整号码查询本机客户资料。已打开的网页在切换助理、离开消息工作台或收起到托盘时仍可连接 WhatsApp。可单独关闭网页，锁定工作区或完全退出会关闭全部网页。后台采集需单独授权。开启头像采集或群成员资料补查后，设备或本机桥接服务会按范围查询可用资料。已保存的头像随工作区加密保存。未匹配号码的头像先保留在对应助理的会话中，授权有效时再随匹配补入客户中心。停止采集会保留已保存的资料。
- **在线模型**　启用在线分析或授权智能补档时，相关问题、聊天原文和上下文可能随认证请求发往所选服务。自动处理会在授权范围内继续。可暂停处理或不启用在线功能。请先核对 [TeamoRouter](https://teamorouter.com/) 及其上游模型服务的数据使用约定，或对应服务的隐私政策，包括 [OpenAI](https://openai.com/policies/privacy-policy/)、[DeepSeek](https://cdn.deepseek.com/policies/en-US/deepseek-privacy-policy.html)、[Groq](https://groq.com/privacy-policy/) 和 [Google](https://policies.google.com/privacy)。无法确认数据处理条件时请勿提交客户信息。
- **下载与更新**　访问发布页、手动检查更新或下载时，[GitHub](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement) 及下载服务会收到 IP、请求路径和客户端信息。配置的 GitHub 凭据用于认证。应用内检查使用独立的更新源，本站手动安装版请以 GitHub Releases 为准。
- **系统组件**　Windows 通知可能显示消息预览。可在系统设置管理通知。WebView2 和其他系统组件受 [Microsoft 隐私声明](https://privacy.microsoft.com/privacystatement) 及本机设置影响。

如需说明或反馈，请在 [项目问题页](https://github.com/vincent12233/WS-Nexus-Desktop/issues) 描述现象。该页面公开，请勿上传真实聊天、手机号、密钥、登录二维码或备份。
