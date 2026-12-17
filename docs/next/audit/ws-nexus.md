# WS Nexus 1.0.22 功能与入口清单

基线为 `53eb2f5`，以下各行均为**静态核对，未做运行验收**。路径相对仓库根目录。实际操作及结果记载当前源码行为，最后两列分别给出新版承接模块和旧版核查入口。模拟、设备在线、模型调用、安装和维护均未实际执行。

## 追踪规则

- W001–W053 按 `CenterPages.cs` 的 `All` 顺序编号。原入口列写出中心、菜单和内部路由及页签。53 个地址里 W021、W029、W047、W048 复用其他目标，合计 49 个目标。菜单分派见 `AppShellPages.cs` 的 `VisitPage` 和 `OperationsPage.xaml.cs` 的 `Render`。
- W054 以后记录主窗直达、独立窗口、动态菜单、上下文操作及其数据边界。记录数量不等于页面数量。后续调整入口保留编号。
- 迁移时用同一客户、账号、群、原单和来源工作区追查上下文，特别核对取消、无结果、保存失败、并发变更和跨账号返回。

## 中心菜单与路由

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
| --- | --- | --- | --- | --- |
| W001 | 运营总览 → 待办（今日工作台 / 待办总览） | 筛选到期跟进、补档审核、群组提醒和接收失败四张卡。按相同范围进入队列并返回原卡。 | 运行总览 | OperationsOverview.cs · OpenOverviewQueue、FocusOverviewCard |
| W002 | 运营总览 → 摘要（今日工作台 / 工作摘要） | 汇总在用主档、待跟进、待审核、在群关系数。打开对应工作区，支持快速建档及登记。 | 运行总览 | OperationsPage.xaml.cs · Render |
| W003 | 运营总览 → 近期跟进（今日工作台 / 近期跟进） | 按日查看近期跟进，单列逾期项，从日期行进入该日任务。 | 运行总览 | OperationsQueues.cs · TaskAgenda |
| W004 | 消息工作台 → 对话（普通 WS / 私聊记录） | 按记录账号、联系人读本地消息，查看来源、译文和草稿。切换联系人刷新阅读区。 | 消息工作台 | OperationsPage.xaml.cs · Messages、OperationsReader.cs · ShowReader |
| W005 | 消息工作台 → 会话（普通 WS / 会话总览） | 按助理分页筛选会话，打开会话或补档建议，查看接收批次。 | 消息工作台 | OperationsQueues.cs · ConversationOverview |
| W006 | 消息工作台 → 身份待关联（普通 WS / 待关联） | 列出尚未关联主档的消息，可查原文及来源。收件本身不构成建档依据。 | 智能补档 | OperationsPage.xaml.cs · Messages、CrmInbox.cs |
| W007 | 群组监控 → 群组列表（专用 WS / 群目录） | 定位专用账号的群列表，搜索群名或编号，选择后载入对应名册。 | 群组监控 | AppShellPages.cs · VisitPage、GroupWorkspace.xaml.cs · FocusCatalog |
| W008 | 群组监控 → 成员名册（专用 WS / 成员关系） | 按在群状态、身份和 VIP 筛选成员，排序、翻页，进入成员记录或主档。 | 群组监控 | GroupWorkspace.xaml.cs · LoadDetails、CrmGroups.cs · ReadRoster |
| W009 | 群组监控 → 进退群（专用 WS / 进退动态） | 按事件、时间范围、关键词筛选进退群流水，逐页处理提醒、失败及待核对项。 | 群组监控 | GroupWorkspace.xaml.cs · ApplyFilter、CrmGroups.cs · ReadGroupEvents |
| W010 | 群组监控 → 指定阅读（专用 WS / 阅读统计） | 选定追踪消息，按阅读状态查看目标成员与回执，再返回追踪列表。 | 群组监控 | GroupWorkspace.xaml.cs · OpenTargets、BackToTracking |
| W011 | 群组监控 → 群发言（专用 WS / 群发言） | 只展示范围内已匹配且未排除的客户发言，按账号、群、来源消息去重。这是源码已实现的正文路径。 | 群组监控 | CrmGroupSpeech.cs · ReceiveGroupSpeech、ReadGroupSpeech |
| W012 | 群组监控 → 身份核对（专用 WS / 身份核对） | 显示当前专用号下待核实身份、已关联号码和冲突。核对改变待处理事件，历史归属保留。 | 群组监控 | OperationsMonitoring.cs · IdentityRows、GroupRegistration.cs · VerifyIdentity |
| W013 | 业务管理 → 跟进任务（跟进任务 / 待跟进） | 筛选和分页未完成任务，安排跟进、登记回访、改期、完成，按客户或原单追溯。 | 跟进中心 | OperationsTaskDesk.cs · RenderTaskDesk、OperationsPage.xaml.cs · TaskCommands |
| W014 | 业务管理 → 到期队列（跟进任务 / 已到期） | 按本地日期查到期及逾期任务。打开客户时携带任务，提交回访后刷新原范围。 | 跟进中心 | OperationsQueues.cs · OpenTaskProfile、CrmWorkQueues.cs |
| W015 | 业务管理 → 已完成（跟进任务 / 已完成） | 查已完成任务、关联客户或原单。重新打开任务后更新列表。 | 跟进中心 | OperationsPage.xaml.cs · TaskCommands |
| W016 | AI 与翻译 → 建议审核（AI 智能中心 / 待审核） | 筛选建议，查看提问与回答、原私聊和客户。可采纳、修订后采纳或拒绝。 | 智能补档 | OperationsReview.cs · ReviewSuggestions、AcceptReview |
| W017 | AI 与翻译 → 审核历史（AI 智能中心 / 审核历史） | 查看既有审核结果，回查来源私聊或主档，可为已关联客户安排人工跟进。 | 智能补档 | OperationsReview.cs · OpenReviewSource、OpenReviewProfile |
| W018 | 数据分析 → 业务走势（数据分析 / 业务走势） | 按业务类型、近 4 / 8 / 12 周展示每日笔数形成的周 K 线，打开该周转化或入金数据。 | 数据分析 | BusinessTrendView.xaml、OperationsLedgerAnalysis.cs · VisitWeeklyReport |
| W019 | 数据分析 → 客户分布（数据分析 / 客户分布） | 按城市汇总，含未登记组。下钻查看本市客户，返回原统计行并可导出。 | 数据分析 | OperationsReports.cs · Analytics、ShowReportDirectory |
| W020 | 数据分析 → 群组覆盖（数据分析 / 群组覆盖） | 同一账号同一群内按客户去重，按现有关系统计退出，打开对应群成员。 | 数据分析 | OperationsReports.cs · Analytics |
| W021 | 数据分析 → 首次来源（数据分析 / 首次来源） | 旧入口转到 W026，以首次建档来源统计，与当前渠道分开。 | 数据分析 | CenterPages.cs · Destination |
| W022 | 数据分析 → 业务转化（数据分析 / 业务转化） | 筛选业务转化统计，按指标下钻客户及原单、导出或返回所选周。 | 数据分析 | OperationsLedgerAnalysis.cs · RenderAnalysis、CrmLedgerAnalysis.cs |
| W023 | 数据分析 → 群组入金明细（数据分析 / 群组入金明细） | 按群、日期查看人数和金额，编辑群分层。可追至客户与原单，同一原单只归因一次。 | 数据分析 | OperationsGroupDepositReport.cs · ReadGroupReport、CrmGroupDepositReport.cs |
| W024 | 数据分析 → 入金汇总（数据分析 / 入金汇总） | 按币种汇总已核实金额、人数和笔数。查看相关客户和原单，按当前范围导出。 | 数据分析 | OperationsLedgerAnalysis.cs · OpenAnalysisDetail、CrmLedgerAnalysis.cs |
| W025 | 数据分析 → 跟进进度（数据分析 / 跟进进度） | 按逾期、今日、后续、已完成分组，打开对应任务队列或导出统计。 | 数据分析 | OperationsReports.cs · Analytics、OperationsQueues.cs · TaskPeriods |
| W026 | 客户运营 → 来源分析（来源管理 / 首次来源） | 按首次来源计数，选择来源后进入同一范围的名单。 | 数据分析 | OperationsReports.cs · Analytics |
| W027 | 客户运营 → 来源名单（来源管理 / 来源明细） | 查看全部或所选来源的客户，打开主档、安排跟进、跨页导出全名单。 | 客户中心 | OperationsReports.cs · ShowReportDirectory |
| W028 | 系统管理 → 手机号登记（手机号登记 / 号码台账） | 搜索、增改、删除、导入预览和导出独立号码登记。不写入客户及业务。 | 手机号登记 | PhoneRegistry.xaml.cs、CrmPhoneRegistry.cs |
| W029 | 系统管理 → 账号（账号管理 / 账号管理） | 账号管理旧地址转到 W036，复用同一账号列表。 | 系统设置 | CenterPages.cs · Destination |
| W030 | 客户运营 → 资料治理（数据中心 / 客户资料） | 分页查看客户资料，打开主档、导入客户、导出主档，按原因封存。 | 数据中心 | OperationsReports.cs · DataCenter、ImportProfiles |
| W031 | 业务管理 → 业务流水（数据中心 / 业务流水） | 按类型、日期和关键词筛选业务流水，新增、更新、看历程与本单待办，导出全部匹配记录。 | 业务管理 | OperationsReports.cs · LedgerJournal、CrmLedgerJournal.cs |
| W032 | 客户运营 → 封存档案（数据中心 / 封存档案） | 查看已封存客户及原因，按原客户编号恢复主档。 | 数据中心 | OperationsReports.cs · DataCenter、CrmGovernance.cs · ArchiveCustomer |
| W033 | 系统管理 → 备份恢复（数据中心 / 加密备份） | 创建并校验本地加密备份，选择恢复，另有换机包与受限维护入口。 | 数据中心 | OperationsReports.cs · DataCenter、OperationsGovernance.cs |
| W034 | 系统管理 → 数据保留（数据中心 / 私聊保留） | 按普通账号预览 UTC 截止日前可清理及受保护正文，确认才清理相关正文和派生输出。 | 数据中心 | OperationsGovernance.cs · PreviewRetention、CrmRetention.cs |
| W035 | 系统管理 → 工作区（系统管理 / 工作区设置） | 调整导航、外观、启动页、规则开关、模型与账号接入，进入相应维护操作。 | 系统设置 | WorkspaceSettings.xaml、WorkspaceSettings.xaml.cs |
| W036 | 系统管理 → 账号（系统管理 / 账号管理） | 按账号类别、状态及名称查找，新增普通或专用账号、停用或启用，查看接收和日志。 | 系统设置 | OperationsAccounts.cs · ManagedAccountList、OperationsReports.cs · Settings |
| W037 | 系统管理 → 排除范围（系统管理 / 排除号码） | 按号码排除或解除，控制后续私聊正文和成员事件处理。与专用号建档白名单分开。 | 系统设置 | OperationsReports.cs · Settings、CrmOperations.cs · SetExcluded |
| W038 | 系统管理 → 日志与诊断（系统管理 / 操作记录） | 读取操作记录。从账号管理带入所选账号时可返回该账号。 | 系统设置 | OperationsAccounts.cs · ShowAccountLog、ReturnToAccount |
| W039 | 客户运营 → 分类视图（分类视图 / 运营阶段） | 按主档运营阶段统计并查看名单，空值归未登记。此入口是分类汇总。 | 客户中心 | OperationsSidebar.cs · SegmentRows、CrmDirectoryPage.cs · DirectoryScope |
| W040 | 客户运营 → 自定义分类名单（分类视图 / 自定义名单） | 按用户建立的分类名单展示人数，进入关联客户列表。 | 客户中心 | CrmDirectoryPage.cs · DirectoryScope、OperationsSidebar.cs · SegmentRows |
| W041 | 客户运营 → 分类/渠道（分类视图 / 渠道） | 按客户渠道分组，下钻名单，筛选开档后可回原组。 | 客户中心 | CrmDirectoryPage.cs · DirectoryScope、OperationsReports.cs · ShowReportDirectory |
| W042 | 客户运营 → 分类/城市（分类视图 / 城市） | 按城市和未登记组汇总，下钻后安排跟进或打开主档。 | 客户中心 | CrmDirectoryPage.cs · DirectoryScope、OperationsReports.cs · ShowReportDirectory |
| W043 | 客户运营 → 分类/标签（分类视图 / 身份标签） | 按身份标签汇总。同一客户可同时计入 VIP 和热聊。 | 客户中心 | OperationsSidebar.cs · SegmentRows |
| W044 | AI 与翻译 → GPT 运营助手（GPT 助手 / 运营问答） | 选简报、优先级或业务问题，基于工作区汇总作答。可选模型、查近期问答及复制。 | AI 助手与翻译 | OperationsSidebar.cs · AnswerQuestion、RecallAnswer |
| W045 | 自动化 → 规则管理（本地自动化 / 规则） | 新建本地规则、预览命中、启用、暂停、立即执行，查看本规则执行记录。 | 自动化中心 | OperationsAutomation.cs · AutomationRows、CrmAutomation.cs |
| W046 | 自动化 → 执行历史（本地自动化 / 执行记录） | 按条件筛选执行历史，追踪规则、客户、任务，关联并查看原单。 | 自动化中心 | OperationsAutomation.cs · RunHistoryRows、LinkRunEntry |
| W047 | 自动化 → 本地接收（本地自动化 / 接收范围） | 本地自动化下的旧接收范围转到 W049。 | 自动化中心 | CenterPages.cs · Destination |
| W048 | 系统管理 → 工作区（系统设置 / 工作区设置） | 旧工作区设置转到 W035，使用系统管理内的同一设置面板。 | 系统设置 | CenterPages.cs · Destination |
| W049 | 自动化 → 本地接收（采集任务 / 接收范围） | 按账号管理接收目录、暂停及恢复，查看该账号接收批次。 | 自动化中心 | OperationsMonitoring.cs · FeedJobs、OperationsAccounts.cs |
| W050 | 自动化 → 接收批次（采集任务 / 处理批次） | 按账号、批次摘要及时间查看接收、新增或更新、跳过数和数据覆盖区间。 | 自动化中心 | OperationsMonitoring.cs · FeedJobs、CrmFeed.cs |
| W051 | 自动化 → 接收失败（采集任务 / 接收失败） | 核查失败来源和原因，恢复或重试，回到原账号或总览。 | 自动化中心 | OperationsAccounts.cs · ShowFailedBatches、OperationsMonitoring.cs · FeedJobs |
| W052 | 群组监控 → 进退群/待处理提醒（通知 / 待处理） | 筛选待处理群提醒，标记单条或确认列表内全部，定位原事件或成员主档。 | 群组监控 | OperationsMonitoring.cs · Notices |
| W053 | 群组监控 → 进退群/已处理提醒（通知 / 已处理） | 查看已确认提醒，跳回事件再返回时按实际处理状态选中原提醒。 | 群组监控 | OperationsMonitoring.cs · ReturnToNotices |

## 工作区

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
| --- | --- | --- | --- | --- |
| W054 | 启动 → 打开工作区 | 显示本地数据位置说明，选主题并异步打开，出错时保留入口。演示和 QA 使用独立目录。 | 工作区 | LocalWorkspaceEntry.xaml.cs · OpenClicked、CrmQaWorkspace.cs |
| W055 | 启动 → 再次打开 | 同工作区被占用时转交激活参数，可由通知冷启动并恢复业务目标。 | 工作区 | App.xaml.cs · FindOrRegisterForKey、RedirectActivationToAsync |
| W056 | 主窗 → 切换布局 | 顶部、左侧、紧凑图标共用中心，侧栏可收起。切换保留当前目的地。 | 工作区 | AppShell.xaml、AppShellRail.cs |
| W057 | 主窗 → 主题 | 可选 Fluent Aurora、Chromatic Pro、Gradient Theme。深色版属于 Gradient Theme。 | 工作区 | WorkspaceAppearance.cs、AppShell.xaml · ToggleDark |
| W058 | 主窗 → Ctrl+K | 检索客户或功能，选择后打开客户主档或中心目标，兼容旧路由名。 | 工作区 | AppShell.xaml.cs · SearchChanged、SearchSubmitted |
| W059 | 主窗 → 快速录入 | 从任何中心建档，提交成功后打开新增客户。弹窗未关时阻止重复打开。 | 客户中心 | AppShell.xaml.cs · QuickIntakeClick、WorkspaceForms.cs |
| W060 | 主窗 → 返回来源 | 从名单、群事件、待办进入同一主档，保留原入口和任务。返回恢复原范围。 | 工作区 | AppShell.xaml.cs · OpenProfileWithReturn、ReturnToGroupClick |
| W061 | 系统托盘 → 关闭或退出 | 关闭窗口可隐藏至托盘，单击恢复。完全退出先保存会话草稿，停止进程。 | 工作区 | WorkspaceTray.cs · Closing、ShowMenu、App.xaml.cs |
| W062 | 系统通知 → 消息与群提醒 | 按工作区、账号、会话或事件定位。恢复窗口，允许返回通知前页面，读完撤下相应提醒。 | 工作区 | WindowsNotices.cs · OpenWindowsNotice、RemoveReadChats |
| W063 | 主窗 → 数据维护 | 普通库从主界面确认进入维护。入口页显示目标、要求输入确认语，可选备份，原备份与导出文件保留。 | 数据中心 | App.xaml.cs · EnterDataMaintenance、LocalWorkspaceEntry.xaml.cs · ConfirmWorkspaceReset |
| W064 | 入口或设置 → 更新 | 独立窗口检查桌面版本，可断开 GitHub 更新源、取消下载。新包须校验，未触发安装。 | 系统设置 | DesktopUpdateDialog.cs、DesktopReleaseFeed.cs |

## 账号与聊天

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
| --- | --- | --- | --- | --- |
| W065 | 消息工作台 → 默认收件箱 | 打开多账号收件箱。Alt+1 至 Alt+4 对应助理私聊、客服群聊、VIP 群聊、三方私聊。 | 消息工作台 | PrivateDesk.xaml、PrivateDesk.xaml.cs · InboxTitle |
| W066 | 账号菜单 → 助理或三方 | 新增、改名、选择或移除。两类账号分开记忆，停用保留历史，显示名不替换账号身份。 | 消息工作台 | PrivateDesk.xaml.cs · LoadAssistants、EditAssistant、RemoveAssistant |
| W067 | 账号菜单 → 扫码 | 扫码登录、恢复连接、断开。提示设备占用、授权撤销、身份无法核实及号码冲突。 | 消息工作台 | PrivateDesk.xaml.cs · StartLogin、RenderControls、CrmInboxIdentity.cs |
| W068 | 账号菜单 → 自动同步 | 按助理明确启用一对一目录与可用历史同步，另控新私聊收录、附件接收。界面反馈同步状态。 | 消息工作台 | PrivateDesk.xaml.cs · SyncAccount、DiscoveryClick |
| W069 | 账号接入 → 设备会话 | 使用加密登录状态。重连后恢复接收，登记密钥与工作区绑定，撤销后不可继续使用旧登录。 | 系统设置 | WsDeviceSession.cs、tools/WsLogin/auth.mjs、tools/WsLogin/test-auth.mjs |
| W070 | 设备同步 → 归档判定 | 现有设备适配器过滤已归档会话、历史和附件。新版授权私聊采集范围另见下文。 | 消息工作台 | tools/WsLogin/archive.mjs、tools/WsLogin/test-archive-media.mjs |
| W071 | 私聊 → 新建会话 | 填写含区号的号码打开联系人。未选中会话时还可选收件人发送文档，邀请好友只复制邀请文案。 | 消息工作台 | PrivateDesk.xaml.cs · StartContact、InviteFriend、PrivateDeskMedia.cs · StartDocument |
| W072 | 会话列表 → 搜索和分类 | 按账号、号码、姓名搜索，叠加待回复、草稿和客户分类。同一会话可属于多个分类。 | 消息工作台 | PrivateDesk.xaml.cs · ApplyThreads、CrmPrivateDesk.cs |
| W073 | 会话列表 → 头像 | 按可见行请求缩略图，按账号和联系人缓存。打开原图时与当前联系人核对。 | 消息工作台 | PrivateDeskRowPortraits.cs、PrivateDeskProfile.cs · ShowDeskPortrait |
| W074 | 聊天 → 调整布局 | 拖动或用方向键调整名单、资料和输入区尺寸，收起资料栏，记忆分栏偏好。 | 消息工作台 | PrivateDeskLayout.cs · ResizeDeskPane、DividerKey、SaveDeskLayout |
| W075 | 聊天 → 切换和退出 | 按账号、联系人保存草稿。Esc 退出当前会话，保留收件箱和可恢复草稿。 | 消息工作台 | PrivateDesk.xaml.cs · EscapeChat、RememberDraft、FlushDrafts |
| W076 | 聊天 → 历史和查找 | 查看更早记录、向设备请求历史或查本机消息，指定范围，历史数量取决于设备回传。 | 消息工作台 | PrivateDesk.xaml.cs · OlderClick、HistoryClick、ApplyFind |
| W077 | 聊天 → 未读 | 新消息去重后累计。前台可见且读到底才更新，搜索或旧页保留未读。已读回执按队列处理。 | 消息工作台 | CrmUnread.cs · ReadThrough、DrainReadQueue、InboxReadViewport.cs |
| W078 | 聊天 → 发文字 | 选中原会话身份，Enter 或 Ctrl+Enter 发送，Shift+Enter 换行。可开启中文发送拦截。 | 消息工作台 | ChatComposerKeys.cs、PrivateDesk.xaml.cs · SendDraft、PrivateDeskChatTools.cs |
| W079 | 聊天 → 发送状态 | 先显示发送中，再区分已发送、已送达、已读或失败。重试失败文字复用原气泡，不能从提交推断已读。 | 消息工作台 | CrmChatStatus.cs · BeginOutgoingText、PrivateDesk.xaml.cs · RetryBubble |
| W080 | 聊天 → 消息菜单 | 回复、转发文字、复制、表情回应、星标、本机删除。本人消息的编辑和撤回受本地模拟通道限制。 | 消息工作台 | PrivateDesk.xaml.cs · PopulateBubbleMenu、CrmChatActions.cs |
| W081 | 聊天 → 多选 | 选择多条后复制、转发、删除，取消退出。无可用文字时不作为文字转发。 | 消息工作台 | PrivateDesk.xaml.cs · CopySelected、DeleteSelected、ForwardSelected |
| W082 | 聊天 → 置顶与常用回复 | 会话和消息分别置顶，可切换置顶记录。按账号维护短语，插入草稿等发送。 | 消息工作台 | PrivateDeskChatTools.cs · PinThread、PinBubble、PrivateDesk.xaml.cs · PhrasesClick |
| W083 | 聊天 → 附件与录音 | 选图片、语音、文件或录音，核对账号和收件人后发送。接收需单独开启，单件上限 8 MiB。 | 消息工作台 | PrivateDeskMedia.cs · ConfirmAttachment、RecordVoiceClick、ReceiveMediaClick |
| W084 | 聊天 → 附件查看 | 显示图片、播放音频或打开文件，本机附件随消息保存在加密库，按账号与消息归属读取。 | 消息工作台 | ChatAttachmentView.cs、CrmPrivateMedia.cs |
| W085 | 聊天 → 客户资料 360° | 显示主档摘要、最近群关系、业务和待办。已关联可打开主档后返回，未关联呈明确状态。 | 客户中心 | PrivateDeskProfile.cs · RefreshProfile、OpenConversationProfile |
| W086 | 客服及 VIP 群聊 → 账号 | 切换账号，配对设备，刷新和过滤群目录。与专用监控号的群名册处理分开。 | 消息工作台 | GroupInboxDesk.xaml.cs · SwitchSeat、PairClick、RefreshRooms |
| W087 | 客服及 VIP 群聊 → 会话 | 按账号、群保存草稿与阅读范围，查找、翻看历史、返回最新，显示发送失败与重试。 | 消息工作台 | GroupInboxDesk.xaml.cs · SearchHistory、SendDraft、RetryGroupSend、CrmGroupInbox.cs |
| W088 | 消息记录 → 录入历史 | 指定收发方向、对方、编号和时间，手工或表格导入到原账号，同会话同编号去重。 | 消息工作台 | OperationsPage.xaml.cs · MessageForm、ImportMessages |
| W089 | 消息记录 → 客户与跟进 | 切换窄窗资料卡，查看关联客户或该客户的待办，返回原账号、联系人、消息。 | 跟进中心 | OperationsReader.cs · LayoutReader、OperationsChatFlow.cs · VisitChatTasks、RestoreChat |

## 智能补档与翻译

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
| --- | --- | --- | --- | --- |
| W090 | 私聊 → 翻译原文 | 在会话列表翻译最新消息，或在原文下查看翻译、错误及重试入口，译文可复制。 | AI 助手与翻译 | InlineChatTranslation.xaml.cs、PrivateDeskSendState.cs · TranslateRow |
| W091 | 私聊 → 草稿翻译 | 选择模型与语言，翻译后仍可编辑或恢复原文，需人工发送。 | AI 助手与翻译 | PrivateDeskChatTools.cs · TranslateComposer、RestoreDraftClick |
| W092 | 消息记录 → 辅助处理 | 请求翻译、摘要、回复建议或资料提取，可取消。提取限定客户来信，保存结果与来源。 | AI 助手与翻译 | OperationsPage.xaml.cs · ModelAction、OperationsReader.cs · UseReply |
| W093 | 聊天 → 自动分析与重试 | 扫描会话未处理片段，打开会话或新消息触发分析。失败可重新分析，按原账号联系人处理。 | 智能补档 | PrivateDeskReview.cs · AnalyzeDialogueTail、SweepCollectedDialogues |
| W094 | 聊天 → 自动补空 | 旧版对已关联客户的城市、职业、年龄、投资年限只补空值，写历史。已有值或不同答案待核对，缺主档不自动新建。 | 智能补档 | CrmDialogueProfile.cs · AutoApplyDialogue |
| W095 | 聊天 → 建议弹窗 | 并列显示本账号提问和客户回答，采纳或拒绝。旧版无主档时有手动建档入口。 | 智能补档 | PrivateDeskReview.cs · ShowProfileSuggestions、OperationsReview.cs |
| W096 | 设置 → 模型服务 | 旧版有本机模型及 OpenAI、DeepSeek、Groq、Gemini 服务选择。会话密钥按工作区和服务隔离。 | 系统设置 | CloudModels.cs · Providers、SessionKey、ModelProviderDialog.cs |
| W097 | 运营问答 → 外发预览 | 本地查询可给出当日简报、任务、业务。选云端时预览问题及工作区汇总，确认后才提交。 | AI 助手与翻译 | OperationsSidebar.cs · AnswerQuestion |

## 群组监控

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
| --- | --- | --- | --- | --- |
| W098 | 监控 → 当前登录 | 只读显示当前专用号。更换监控号暂停旧登录，扫码、重连、撤权和身份冲突单独提示。 | 群组监控 | GroupWorkspace.Login.cs · SwitchMonitorClicked、ShowDeviceLogin |
| W099 | 监控 → 目录同步 | 主动刷新或配置同步范围。旧版能勾选监控群，以账号和群 JID 保存选择，拒绝过期订阅返回。 | 群组监控 | GroupWorkspace.Login.cs · ConfigureDirectory、ToggleWatch、CrmDeviceRoster.cs · WatchStillActive |
| W100 | 监控 → 渠道与群设置 | 按群设置建档渠道、群名和进退群提醒开关。首次建档继承群来源。 | 群组监控 | GroupWorkspace.Login.cs · EditGroupChannel、CrmDeviceRoster.cs · FirstGroupSource、GroupRegistration.cs |
| W101 | 监控 → 群列表 | 展示人数、近期活动和待处理数。可限待处理、按四种顺序排序，按账号保留原群和筛选。 | 群组监控 | GroupWorkspace.xaml.cs · SortGroupList、RememberView、ApplyView |
| W102 | 监控 → 画像和布局 | 显示今日进退群、待确认提醒、在群关系。可缩放或收起群列表、切换中英文控件，宽窗显示详情。 | 群组监控 | GroupWorkspace.xaml.cs · RefreshPulse、ChangeLanguage、AdjustLayout |
| W103 | 名册 → 同步成员 | 按稳定群标识和账号处理。可靠号码建档或关联，缺失和冲突身份待核对，首次名册不虚构进群事件。 | 群组监控 | CrmDeviceRoster.cs · ReceiveDeviceRoster、FileObservedPhone |
| W104 | 名册 → 观察与事件 | 按时间和来源优先级处理重复及乱序。部分快照缺人不记退群，明确离群只改对应账号的该群关系。 | 群组监控 | CrmDeviceRoster.cs · SaveObservation、ReceiveDeviceMember、CrmEvents.cs |
| W105 | 名册 → 建档白名单 | 按专用账号维护号码，批量预览重复和无效项。白名单跳过建档，事件单独留存。 | 群组监控 | GroupWorkspace.Exclusions.cs · ManageExclusions、CrmGroupExclusions.cs |
| W106 | 名册 → 成员详情 | 选择成员后打开已有主档、为合格成员建档或核对号码。在名册与该成员事件间切换。 | 群组监控 | GroupWorkspace.xaml.cs · FileMemberProfile、OpenRelated、OpenProfile |
| W107 | 事件 → 人工登记 | 选原账号与群组，登记明确进群或退群，核对来源身份。合成模拟单列，不能当作真实采集。 | 群组监控 | GroupRegistration.cs、GroupWorkspace.xaml.cs · RunRegistration、SimulateGroup |
| W108 | 事件 → 分类与提醒 | 区分再次进群、退群和有证据的移除。跨群提醒只取同专用号当时仍在的其他已知群。 | 群组监控 | CrmGroups.cs · ReadGroupEvents、CrmCrossJoin.cs |
| W109 | 事件 → 处理队列 | 确认单条或批量确认提醒，重试选中或全部异常。从提醒打开旧事件时跳到其所在页。 | 群组监控 | GroupWorkspace.xaml.cs · OpenNotice、ConfirmAllNotices_Click、RetryAllFailures_Click |
| W110 | 事件 → 导出 | 每页 50 条，事件导出按筛选跨页取全量，保留 CSV 字段转义。 | 群组监控 | GroupWorkspace.xaml.cs · ExportRows、WriteCsv |
| W111 | 指定阅读 → 登记回执 | 指定群消息编号和目标成员，录入阅读回执。未收到回执保留未知，能返回原追踪项。 | 群组监控 | GroupRegistration.cs · Track、GroupWorkspace.xaml.cs · UpdateReadBack |

## 客户资料与名单

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
| --- | --- | --- | --- | --- |
| W112 | 客户运营中心 → 七个分区 | 主档、热聊、VIP、跟票、报名、开户、入金共享客户 ID。热聊和 VIP 可重叠。 | 客户中心 | CustomerDirectory.cs · Section、CustomerCenter.xaml.cs · Navigate |
| W113 | 空名单 → 第一位客户 | 区分未建档、分类空白、筛选无结果和读取失败。可新建、重置筛选或重试。 | 客户中心 | CustomerViews.cs · UpdateEmptyDirectory、CustomerCenter.xaml.cs · RetryDirectory |
| W114 | 新建 → 号码核对 | 保留原始号码，标准号码查重。旧版要求带国际区号，已有主档可选择打开，不创建重复客户。 | 客户中心 | CrmStore.cs · Normalize、CustomerByPhone、WorkspaceForms.cs · NewCustomer |
| W115 | 主档 → 编辑资料 | 维护姓名、职业、城市、年龄、股民身份、投资年限、备注与归属。并发修改提示刷新，记录历史。 | 客户中心 | CustomerDirectory.cs · Customer、CrmGovernance.cs · SaveOperationalFields、WorkspaceForms.cs |
| W116 | 主档 → 画像条 | 查看本周新增、待跟进、本周入金、在群关系。金额按币种区分，未知建档日期不计入本周。 | 客户中心 | CrmCustomerPulse.cs、CustomerCenter.xaml.cs · RefreshPulse |
| W117 | 名单 → 筛选和排序 | 按姓名、号码、城市、职业、股民身份及业务状态筛选，排序与分页，切换扩展列。 | 客户中心 | CustomerCenter.xaml.cs · LoadPage、ChangeColumns、CrmDirectoryPage.cs |
| W118 | 名单 → 保存视图 | 组合渠道、负责人、助理及跟进情况，保存、重开或移除命名视图，按最新主档查询。 | 客户中心 | CustomerViews.cs · FilterAttribution、ManageDirectoryViews、CrmDirectoryViews.cs |
| W119 | 名单 → 自定义分类 | 新增、改名、删除标签页，单笔或勾选批量加入、移出。删除分类保留主档及业务记录。 | 客户中心 | CustomerCategoryActions.cs · ShowCategoryActions、CrmCustomerLists.cs |
| W120 | 名单 → 热聊和 VIP | 按当前客户添加或取消标记，刷新相应分类、统计及关联会话，不另建客户。 | 客户中心 | CustomerCategoryActions.cs · AddRowCommands、CustomerCenter.xaml.cs · VipMembershipChanged |
| W121 | 表格 → 选择和复制 | 支持选择本页、跨页保留勾选、清空勾选，复制号码或选中行，可附表头。 | 客户中心 | CustomerTableActions.cs · SelectTablePage、CopyTableRows |
| W122 | 名单 → 关联私聊 | 指定普通账号和客户，打开聊天并可返回原名单，恢复页码、勾选和滚动位置。 | 消息工作台 | DirectoryConversation.cs、NativeDirectoryChatChecks.cs |
| W123 | 主档 → 头像查看器 | 导入获准头像、查看缩略图。独立窗口支持原图、适配、双击缩放、拖动、全屏和重新加载。 | 客户中心 | CustomerMedia.cs · ImportAvatar、AvatarViewer.xaml.cs |
| W124 | 主档 → 记录面板 | 按客户切换跟进与各台账页签，编辑原登记留在该页，新增后展示新记录。 | 客户中心 | CustomerRecords.cs · LoadCustomerRecords、EditCustomerRecord |
| W125 | 主档 → 三方跟进 | 按启用的三方账号记录跟进内容或前往对应会话。此处使用主档身份，与手机号登记表独立。 | 跟进中心 | CustomerRecords.cs · ThirdChatRequested、CrmPhoneRegistry.cs · AddThirdFollowUp |

## 跟进和业务

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
| --- | --- | --- | --- | --- |
| W126 | 待办 → 回访 | 从名单或任务打开客户。登记回访、完成来源任务和可选下一任务在同一事务提交。 | 跟进中心 | CrmBusinessFollowUp.cs、CustomerRecords.cs · SaveProfileVisit |
| W127 | 任务 → 调整日期 | 单项或批量改期，校验原日期、完成状态与客户有效性，冲突整批不保存，记录变更。 | 跟进中心 | CrmTaskDesk.cs、OperationsTaskDesk.cs · RenderTaskDesk |
| W128 | 业务流水 → 本单待办 | 按原单筛选任务，新建关联任务或查历程，从任务回到原单。不再匹配筛选时显示提示。 | 跟进中心 | OperationsBusinessFlow.cs · OpenEntryTasks、ReturnToJournal、OperationsPage.xaml.cs |
| W129 | 跟票 → 原单 | 同一客户可逐笔登记，记录标的、代码、数量和单位，数量或单位更正需原因，跟进中可转已结束。 | 业务管理 | LedgerEditor.cs、CrmLedgerRecords.cs、CustomerDirectory.cs · LedgerCatalog |
| W130 | 报名 → 原单 | 同一客户只保留一条新登记入口。待确认、已确认、已取消，记录渠道、回表日期、审核备注及取消原因。 | 业务管理 | CrmLedgerRecords.cs · ledger_single、CustomerCategoryActions.cs · AddRowCommands |
| W131 | 开户 → 原单 | 按客户独立登记，重复入口编辑已有记录。区分待办理、办理中、已开户、已取消，待补资料要列明缺项。 | 业务管理 | CrmLedgerRecords.cs、LedgerEditor.cs |
| W132 | 入金 → 原单 | 按笔登记正数申报额与三位币种，可关联同客户开户。检查外部流水号重复，撤销填原因。 | 业务管理 | CrmLedgerRecords.cs · DuplicateTransferException、LedgerEditor.cs |
| W133 | 入金 → 核实 | 申报与核实金额分存，差异需原因，核实检查外部流水号或凭证。报表按币别统计。 | 业务管理 | CrmDepositReview.cs、CrmLedgerRecords.cs、CrmLedgerAnalysis.cs |
| W134 | 四台账 → 变更及移出 | 按原单客户、类别和版本检查更新，结束、取消或撤销后才允许移出，可从已移出名单恢复。 | 业务管理 | CrmLedgerRecords.cs · MoveLedgerRow、CustomerCategoryActions.cs · AddRowCommands |
| W135 | 业务规则 → 对话与登记 | 聊天中的意向、金额或模型输出不直接写四台账。登记需明确选择客户与业务类别。 | 业务管理 | CrmDialogueProfile.cs · AutoApplyDialogue、WorkspaceForms.cs · NewEntry |

## 交换、采集与系统

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
| --- | --- | --- | --- | --- |
| W136 | 主窗、名单或聊天 → 文件 | 共用导入导出对话框，可保存模板，导出当前筛选或整份名单，计算视图与手工分类区分处理。 | 数据中心 | CustomerFileDialog.cs · Open |
| W137 | 客户和台账 → 导入预览 | 旧版限 64 MB、10 万行。按号码只补空，已有业务编号保留原单，预览后确认并复验。 | 数据中心 | CustomerFileDialog.cs、CrmTableTransfer.cs · ImportTable |
| W138 | 手机号登记 → 五字段 | 旧版以标准国际号码为主键，另存手机位置、编号、所属角色、渠道和更新时间。独立检索、分页和编辑。 | 手机号登记 | CrmPhoneRegistry.cs · RegistrySchema、RegistryNumber、RegistryRows |
| W139 | 手机号登记 → 批量识别 | 旧版支持 Excel、CSV、TSV、TXT、JSON 和 VCF，按字段别名读取，限 8 MB、1 万行。 | 手机号登记 | PhoneRegistry.xaml.cs · Import、TabularFiles.cs · Read、PhoneContactFile.cs |
| W140 | 手机号登记 → 预览与提交 | 列新增、更新、相同或重复、无效数。空字段保留原值，确认时检查原记录，冲突需重新预览。 | 手机号登记 | PhoneRegistry.xaml.cs · Import、CrmPhoneRegistry.cs · SaveRegistry |
| W141 | 手机号登记 → 导出或删除 | 导出搜索范围的全部结果。删除时核对原行，单独操作登记记录，不改客户关系。 | 手机号登记 | PhoneRegistry.xaml.cs · Export、CrmPhoneRegistry.cs · DeleteRegistry |
| W142 | 本地接收 → 文件处理 | 按账号及本地目录接收，校验来源归属，记录批次与失败原因。同一文件分账号追踪。 | 自动化中心 | LocalFeed.cs、CrmFeed.cs、OperationsMonitoring.cs · FeedJobs |
| W143 | 自动化 → 触发跟进 | VIP、热聊、待补城市按规则和客户防重。进退群按事件防重，生成跟进任务并留执行历史。 | 自动化中心 | CrmAutomation.cs · RuleMatches、RunEventRules |
| W144 | 设置 → 传输方式 | 按账号选择设备扫码或 WAHA，保存并读取会话状态。存在设置入口不代表已验证在线通信。 | 系统设置 | WorkspaceSettings.xaml · BridgeChoice、BridgeTransport.cs、WahaTransport.cs |
| W145 | 设置 → 启动行为 | 选择启动页，控制应用运行时是否执行已启用规则。可恢复外观默认值。 | 系统设置 | WorkspaceSettings.xaml.cs · SaveStartup、ResetAppearance |
| W146 | 接入工具 → 单群目录 | Chrome 扩展和原生主机有独立入口，按指定名称和稳定群号核对范围，冲突不写入。 | 群组监控 | tools/GroupBridge/README.md、GroupPipeProtocol.cs、WebGroupSession.cs |
| W147 | 本地库 → 打开和升级 | 当前版本为 31，SQLCipher 加密，Windows 当前用户 DPAPI 保护密钥。阻止打开更新版本，按既有路径升级。 | 工作区 | CrmStore.cs · CrmStore、CrmGovernance.cs · CurrentVersion |
| W148 | 备份 → 换机恢复 | 先校验资料包口令、独立取得的 SHA-256 和目标身份，预览后确认，恢复前保留安全副本。 | 数据中心 | OperationsGovernance.cs · ImportPortable、CrmBackupIdentity.cs |
| W149 | 原生验收 → 隔离工作区 | 数据回归及原生专项绑定合成目录和身份，校验路径与文件。普通库、演示库及验收库不得混用。 | 工作区 | CrmQaWorkspace.cs · Bind、checks/Program.cs、App.xaml.cs |

## 新版承接时需明确改变的旧行为

- 面向 Windows 和 macOS 的自由多窗格使用全新独立本机库。旧版主窗口、托盘、账户密钥与升级方式只作功能参照，不自动打开、迁移或覆盖原库。
- 监控只用一个专用号，覆盖该号全部已授权群。保持群身份、名单完整性、事件证据、排除规则和工作区隔离。客服与 VIP 群聊继续与监控职责分离。
- 多助理采集授权范围内所有可得私聊，包括已归档会话。未匹配私聊保留待关联，等待群建档，不能仅凭私聊新建客户。与 CRM 的“封存档案”及“排除号码”分别处理。
- 智能补档采用 TeamoRouter 多语言问答，仅凭明确回答补空，保留原文证据。不覆盖已确认字段，不据聊天自动生成台账事实。
- 手机号登记始终独立，不绑客户，不自动增删或替换区号。旧版 W028 及明细中的国际号码校验与入库规则不作为新版号码自动改写依据。
