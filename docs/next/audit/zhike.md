# 知客 6.1.0 功能与新版去向

核对对象为 [知客源码备份 2fa54cba](https://github.com/vincent12233/zhike-6.1.0-source-backup/tree/2fa54cba3cd9125c2676de9f7e67739b4a56a7a6)。下表依据均相对该提交根目录。按原菜单、实际调用和条件分支静态核对，未启动知客、读写客户库、登录账号或调用模型。新版模块表示功能归属，未宣称功能已迁移或通过验收。

**阅读边界**　“条件”表示需要桌面宿主、账号或功能开关。“隔离”表示仅供合成或单独验收。“冻结”表示本次不启用真实连接、发送、付费服务、生产任务或发布。外部平台能返回的资料范围仍须单独验证。旧版已存在的入口与新版决定有差异时，正文标出两者。

## 01　主导航的 23 项入口

按 `resources/app/index.html` 的 `#mainNav` 顺序编号。普通和专用 WS 独立挂载，其余页面经 `resources/app/app.js` 的 `renderCurrentPage` 分发。

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
|---|---|---|---|---|
| Z001 | 今日工作台 · home | 查看有效客户、到期事项、七天新增与跟进趋势，点击指标进入相应名单，查看最近采集和补档结果。 | 运行总览 | `resources/app/app.js` renderHome、showHomeCustomer |
| Z002 | 快速录入 · intake | 粘贴聊天文本或表格、读文件并整理，逐行修正识别值，核对重复和异常后新增客户。 | 客户中心 | `resources/app/app.js` renderIntake、saveIntakeWithSnapshot |
| Z003 | 任务中心 · operations | 合看人工任务与 WS 跟进，按负责人、状态、优先级及关键词筛选，查看完成率。 | 跟进中心 | `resources/app/modules/operations-ui.js` taskPage、taskCompletionChart |
| Z004 | 阶段看板 · stage-board | 按客户阶段查看、搜索、展开成员，拖动客户调整阶段。已记录的流转历史单独统计。 | 跟进中心 | `resources/app/modules/operations-ui.js` boardPage、recordedStageActivity，`resources/app/modules/productivity.js` stageDrag |
| Z005 | 客户中心 · customers | 新增、查找、筛选客户，切换列表预览、打开完整档案，查看关联业务并编辑资料。 | 客户中心 | `resources/app/app.js` renderCustomers、editCustomerModal |
| Z006 | 分类视图 · segments | 组合渠道、页面、助理、群状态、阶段、热聊、跟票、入金和跟进条件，查看并导出匹配名单。 | 客户中心 | `resources/app/app.js` renderSegments、renderSegmentTabs、exportCurrentView |
| Z007 | 热聊管理 · hot | 标记重点客户，筛选长期未跟进、未进群或未入金名单，导出当前范围。 | 客户中心 | `resources/app/app.js` renderHot、exportHotCustomers |
| Z008 | 群组管理 · groups | 按渠道及群编号查询档案汇总，查看成员、进退群事件、热聊和转化，导出群摘要。此处读取 CRM 统计。 | 群组监控 | `resources/app/app.js` renderGroups、exportGroupSummary |
| Z009 | VIP 管理 · vip | 查看新增、待跟进会员，按已采集群名设置或移除 VIP 标记，沿用原客户。 | 客户中心 | `resources/app/app.js` renderVip、vipProfileGroup |
| Z010 | 跟票管理 · tickets | 登记、编辑、删除或导入跟票，按产品、方向、日期、助理、来源筛选并导出。 | 业务管理 | `resources/app/app.js` renderBusiness、importTicketFile |
| Z011 | 报名统计 · registrations | 登记报名、修改或删除流水，按来源、负责人筛选，客户自述与已报名分别展示。 | 业务管理 | `resources/app/app.js` renderRegistrations、changeRegistration |
| Z012 | 入金管理 · deposits | 按客户登记金额、币种、日期和状态，编辑或删除后重算关联汇总，查看待确认记录。 | 业务管理 | `resources/app/app.js` businessModal、saveBusinessEdit、deleteBusinessRecord |
| Z013 | 统计分析 · analytics | 查看渠道、群组、热聊、跟票、入金、阶段和评级分布，钻取客户明细，导出分析报告。 | 数据分析 | `resources/app/app.js` renderAnalytics、exportAnalyticsReport |
| Z014 | WS 工作台 · ws-workbench | 按普通账号进入前台聊天、采集、通讯录、分析和客户关联页，各账号保留独立会话。真实连接冻结。 | 消息工作台 | `resources/app/modules/ws-workbench.js` mountWsWorkbench、WS_WORKSPACE_VIEW_META |
| Z015 | 专用 WS · ws-group-workbench | 独立选择监测账号，发现和核实群组，监测成员关系、统计指定消息阅读情况。真实连接冻结。 | 群组监控 | `resources/app/modules/ws-workbench.js` monitorWorkspaceViews、renderMonitorWorkspace |
| Z016 | GPT 运营助手 · gpt | 选择模式、数据范围和服务商，预览请求内容，生成分析或待确认操作方案。外部调用冻结。 | AI 助手与翻译 | `resources/app/modules/gpt-assistant.js` render、send、applyPlan |
| Z017 | 本地自动化 · automation | 查看固定校验和快照规则，切换首跟进、热聊提醒和助理建议，进入待处理名单。 | 自动化中心 | `resources/app/app.js` renderAutomation |
| Z018 | 数据治理 · quality | 检查同号、异常号码、重复 VIP 编号、导入异常与历史资料，逐项纠正并查看治理记录。 | 数据中心 | `resources/app/app.js` qualityScan、renderQuality |
| Z019 | 数据中心 · data | 下载模板，导入和导出业务表，备份、预览恢复差异、查看本机快照与诊断。 | 数据中心 | `resources/app/app.js` renderData、loadSnapshotPanel |
| Z020 | 操作记录 · activity | 按时间查看最近 30 条本地操作，导出记录，另查持久化批量操作明细。 | 数据中心 | `resources/app/app.js` renderActivity，`resources/app/modules/v4-data-center.js` batchLog |
| Z021 | 回收站 · recycle | 分页核对移除客户，恢复后重新显示关联业务，清空前提示关联数量并建立快照。 | 数据中心 | `resources/app/app.js` renderRecycle、emptyRecycleWithSnapshot |
| Z022 | 系统设置 · settings | 维护渠道、群粉类型、助理、页面、群编号、状态及阶段，调整外观、安全与备份选项。 | 系统设置 | `resources/app/app.js` renderSettings、saveSecuritySettings |
| Z023 | 手机号登记 · phone-registry | 单独记录手机位置、编号、号码、所属角色和接码渠道。独立增删、导入导出，不联动客户。 | 手机号登记 | `resources/app/modules/phone-registry.js` render、mutate |

## 02　工作区、二级页面和档案操作

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
|---|---|---|---|---|
| Z024 | 导航栏及顶部工作台切换 | 在知客与 WS 工作台间切换，折叠侧栏，按页面或分组过滤菜单并清空搜索。 | 工作区 | `resources/app/index.html` workspace-switcher、navQuery，`resources/app/modules/page-finder.js` filterPages |
| Z025 | 工作区资料、管理员头像 | 改工作区名与管理员称呼，上传、移除本机头像，保存失败恢复先前显示。 | 工作区 | `resources/app/app.js` saveWorkspaceProfile、saveProfileAvatar、removeProfileAvatar |
| Z026 | 全局搜索、快捷键帮助 | 联合搜索姓名、号码、群编号、渠道、助理及备注，打开客户档案或全部结果。快捷键可新增、录入、备份或关闭弹窗。 | 工作区 | `resources/app/app.js` globalSearchModal、shortcutHelpModal |
| Z027 | 顶栏提醒、外观、备份 | 从逾期、今日、热聊、待复核及备份提醒进入处理页，调整外观或手动备份。 | 工作区 | `resources/app/index.html` notificationButton、appearanceButton、backupButton，`resources/app/app.js` notificationModal |
| Z028 | 今日工作台 → 自定义首页 | 拖动模块排序、隐藏卡片，恢复默认布局。偏好保存在本机。 | 运行总览 | `resources/app/modules/productivity.js` homeLayout |
| Z029 | 首页、任务中心 → 采集状态 | 查看普通私聊、专用群目录、最近写入、匹配和跳过原因，展开客户查看补档字段来源。 | 运行总览 | `resources/app/modules/collection-overview.js`，`resources/app/server.mjs` /api/collection-overview |
| Z030 | 今日工作台 → 客户跟进 · followups | 切换待处理、逾期、今日、未来七天、未安排和已完成名单，查看实际跟进记录并导出。 | 跟进中心 | `resources/app/app.js` go-followups、renderFollowups、exportFollowups |
| Z031 | 运营日报与优先级 | 结合逾期、评级、热聊和负责人计算本地优先级，调整提醒阈值，导出当日日报。 | 数据分析 | `resources/app/modules/operations-upgrade.js` |
| Z032 | 任务中心 → 任务处理 | 创建标题与截止日，完成、延期、忽略或重开。完成客户跟进需记录实际结果，忽略项不进入完成率分母。 | 跟进中心 | `resources/app/modules/operations-ui.js` newTask、runAiAction、toggleManualTask |
| Z033 | 客户详情 → 登记跟进 | 记录结果，套用常用模板，快捷选择下一次跟进日期。 | 跟进中心 | `resources/app/app.js` followModal，`resources/app/modules/v4-data-center.js` followTools |
| Z034 | 快速录入 → 批次与草稿 | 设置批次默认来源、助理、状态、日期、备注和首跟进，行值优先。保留草稿，写入后可回看最近批次及重复号码归属。 | 客户中心 | `resources/app/app.js` scheduleIntakeDraft、renderIntake，`resources/app/modules/productivity.js` batches、duplicates |
| Z035 | 客户列表 → 视图管理 | 保存筛选条件，客户中心和分类视图分别配置可见列，调整列宽。隐藏列不改变导出字段。 | 客户中心 | `resources/app/app.js` renderSavedViews、customerColumnsModal，`resources/app/modules/productivity.js` columnSizes |
| Z036 | 客户行快捷操作 | 打开档案、复制号码、分配助理、登记跟进或安排日期，保存失败恢复原值。 | 客户中心 | `resources/app/modules/productivity.js` modify、open |
| Z037 | 客户列表 → 批量变更 | 预览助理、进群状态、日期、热聊、评级、报名、阶段、标签的影响名单，区分变化与未变项后确认。 | 客户中心 | `resources/app/app.js` batchModal、previewBatch、applyExtendedBatch |
| Z038 | 客户档案 → 生命周期 | 合看发现、群关系、私聊索引、审核、业务及合并历史，展开来源编号，归属不明的历史号码不自动关联。 | 客户中心 | `resources/app/modules/customer-lifecycle-ui.js`，`resources/app/modules/customer-lifecycle-query.cjs` |
| Z039 | 客户档案 → 群状态和阅读摘要 | 区分初始状态与后续进退群变化，查看客户关联的指定消息回执，按来源导出状态历史。 | 客户中心 | `resources/app/app.js` recordCustomerStatus、customerReadingSummary、exportStatusHistory |
| Z040 | 客户档案 → 资质与热聊画像 | 更新评级并查看档案摘要，结合已有记录显示下一步建议。手工维护值保留。 | 客户中心 | `resources/app/app.js` saveCustomerQualification、computeCrmProfile、renderCustomerHotProfileSummary |
| Z041 | VIP 管理 → 群组采集 · vip-collection | 旧版有独立扫码、按群勾选、查看近期记录、成员匹配及同步入口。新版归入群组监控，VIP 保持标签，不新增第三种登录角色。真实采集冻结。 | 群组监控 | `resources/app/modules/vip-group-chat-ui.js`，`resources/app/server.mjs` startVipSession、/api/vip/group-chat |
| Z042 | 本地自动化 → 助理分配建议 | 根据来源页面的历史归属列出建议，筛选并确认后写入客户。 | 自动化中心 | `resources/app/app.js` renderAssistantSuggestions、applyAssistantSuggestions |
| Z043 | 本地自动化 → 跟进模板 | 维护跟进结果模板，筛查高评级、已报名但未跟进客户。 | 自动化中心 | `resources/app/modules/v4-data-center.js` automation、followTools |
| Z044 | 任务中心 → 阶段流转趋势 | 仅统计具备时间与有效前后阶段的流转条目。当前客户阶段不能反推缺失历史。 | 数据分析 | `resources/app/modules/operations-ui.js` recordedStageActivity、recordedStageChart |

## 03　普通 WS 与专用 WS

`resources/app/modules/ws-workbench.js` 的 `WS_WORKSPACE_VIEW_META` 定义 14 个不同页面。普通入口有 10 项，专用有 8 项，其中账号、CRM、日志和设置为共用标识。专用 CRM 是跳转，设置会按用途切换内容。下表同时列出工作区抽屉和条件面板。

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
|---|---|---|---|---|
| Z045 | 普通 → 工作台首页 · overview | 汇总当前账号、采集、分析队列和跟进情况，进入账号、前台或采集页面。 | 运行总览 | `resources/app/modules/ws-workbench.js` renderWorkspaceOperationalOverview |
| Z046 | 普通、专用 → 账号管理 · accounts | 创建本机登录页、填写显示名和助理，切换或删除登录页。旧服务允许更改用途并撤销原绑定。新版分开单监控号与多助理号，保留历史身份。 | 系统设置 | `resources/app/modules/ws-workbench.js` renderAccountForm、renderAccountList，`resources/app/server.mjs` roleChanged |
| Z047 | 普通 → 前台聊天 · chat | 条件。旧版在内嵌官方页面登录，切换账号、检测连接、刷新或重连。前台与独立采集会话分别管理。 | 消息工作台 | `resources/app/modules/ws-workbench.js` wsBridge、connectionAction、boundsForBrowserView |
| Z048 | 前台聊天 → 本地会话 | 查找会话、建立本地记录，查看方向、时间、原文、译文和清理标记，区分本地消息与实时页面。 | 消息工作台 | `resources/app/modules/ws-workbench.js` createConversation、renderConversationList、renderMessageRows |
| Z049 | 前台聊天 → 导入选中或粘贴内容 | 核对一对一会话和双方发言人，先预览再分批保存，不能确认角色或检测为群聊时拒绝，失败保留输入供续传。 | 消息工作台 | `resources/app/modules/ws-workbench.js` importVisible、capturePreviewText、captureSelection |
| Z050 | 前台聊天 → 翻译控制 | 选择双向、只收、只发、手动或关闭，手动翻译或重试失败消息，翻译失败保留原文。真实模型调用冻结。 | AI 助手与翻译 | `resources/app/modules/ws-workbench.js` applyTranslationMode、translateMessage、retryFailedTranslations |
| Z051 | 普通 → 后台自动采集 · collection | 条件。独立扫码并分开查看采集登录与结果，检查账号、暂停、停止、刷新任务及查看历史断点。 | 消息工作台 | `resources/app/modules/ws-workbench.js` renderCollectionWorkspace、renderCollectionResults、renderResultTasks |
| Z052 | 采集 → 账号级私聊采集 | 条件。逐账号确认授权、扫码或重配、停止自动采集、查看会话数、消息数及补档结果。新版覆盖获授权且可得的全部私聊，含已归档，缺失历史明确提示。 | 消息工作台 | `resources/app/modules/inline-archive-ui.js`，`resources/app/server.mjs` /api/ws/account-archive |
| Z053 | 采集 → 其他采集工具与历史任务 | 旧网页流程跳过未读或状态不明会话，读取当前可信窗口，记录中断点。此路径不能证明全部私聊归档完整。 | 消息工作台 | `resources/app/modules/ws-workbench.js` collectAllReadConversations、resumeCollectionFromCheckpoint、startVisibleIncrementalCapture |
| Z054 | 采集 → 全部私聊历史归档 | 隔离。S5 独立测试号扫码、继续或停止归档，逐会话查看数量、最早时间和覆盖范围。 | 消息工作台 | `resources/app/modules/private-archive-ui.js`，`resources/app/server.mjs` archiveQaEnabled、/api/qa/private-archive |
| Z055 | 采集结果 → 多账号明细 | 分账号查看采集任务和补档结果，解释未匹配、身份冲突、跳过或保存失败，关联客户回看证据。 | 智能补档 | `resources/app/modules/ws-workbench.js` resultAccountPicker、refreshAllResults，`resources/app/modules/collection-overview.js` |
| Z056 | 普通 → 通讯录管理 · contacts | 按账号、姓名、号码、标识和重复情况筛选同步联系人，查看原始号码、核验状态和主档关联。 | 消息工作台 | `resources/app/modules/ws-business-pages.js` contactProfile、renderDirectory |
| Z057 | 普通 → AI 助手 · ai | 查询会话分析队列、结果与依据。从已匹配私聊分析问答、客户资料、跟进建议和优先级。 | 智能补档 | `resources/app/modules/ws-workbench.js` analyzeStoredConversation、renderAnalysis |
| Z058 | AI 助手 → 账号级私聊模型授权 | 条件。模型授权和采集授权可独立关闭，领取任务后核对原文、配对和客户归属。新版由 TeamoRouter 核对多语言明确问答，仅填空，冲突转人工。 | 智能补档 | `resources/app/modules/inline-archive-ui.js` ArchiveAi，`resources/app/server.mjs` fileArchiveFacts、/api/ws/account-archive/provider |
| Z059 | AI 助手 → 队列与 CRM 审核中心 | 隔离。按任务、状态筛选，查看来源、字段差异和保护原因，审核批准或拒绝，失败任务可重试。旧生产消费者冻结。 | 智能补档 | `resources/app/modules/ai-review-center-ui.js`，`resources/app/server.mjs` /api/ws/ai-jobs |
| Z060 | 普通 → CRM 客户 · crm | 检索客户与当前会话匹配情况，打开关联档案，对未核实身份或冲突保留待处理状态。 | 客户中心 | `resources/app/modules/ws-workbench.js` renderWorkspaceCustomers、loadDataArchive |
| Z061 | 普通 → 任务中心 · tasks | 查看跟进任务、历史采集运行状态，处理提醒并回写跟进结果。 | 跟进中心 | `resources/app/modules/ws-workbench.js` renderWorkspaceTaskPage、updateFollowupAlert、saveFollowup |
| Z062 | 普通、专用 → 操作日志 · logs | 按账号、时间、来源、动作、结果、任务和关联对象筛选审计记录及运行快照，区分未开放的诊断信息。 | 数据中心 | `resources/app/modules/ws-business-pages.js` renderFilters、buildDirectoryQuery、acceptDirectoryResult |
| Z063 | 普通 → 工具与设置 · settings | 查看翻译状态、打开共享 GPT 配置和采集诊断。桌面具备对应桥接时可以打开 S5 更新窗口。 | 系统设置 | `resources/app/modules/ws-workbench.js` renderWsWorkspacePage、openS5Update |
| Z064 | 专用 → 群进出监测 · group-monitor | 登录专用账号，查看目录发现、核验进度和监测状态。旧版逐群添加目标并启停，新版单个监控号覆盖其全部可得授权群组。 | 群组监控 | `resources/app/modules/ws-workbench.js` renderMonitorWorkspace、addGroupMonitorTarget、toggleGroupMonitor |
| Z065 | 监测 → 群标识核验 | 自动分批核验稳定群标识，区分暂见名称、核实结果、重复或证据不足项，复制诊断报告。群名本身不能用作唯一身份。 | 群组监控 | `resources/app/modules/ws-workbench.js` queueAutomaticVerification、renderUnverifiedGroupNames、copyGroupDiscoveryReport |
| Z066 | 监测 → 最近成员事件 | 检查已写入、待关联、待确认、忽略等状态，按允许范围核对关联或忽略。仅有部分观测时不能推断退群。 | 群组监控 | `resources/app/modules/ws-workbench.js` renderGroupMonitorBody、resolveGroupMonitorEvent，`docs/development/core-tasks.md` |
| Z067 | 专用 → 群组管理 · groups | 列出本机保存的群目录，搜索分页、查看核验名、历史名称、标识、发言权限、成员数和覆盖证据，编辑本机别名及建档渠道。 | 群组监控 | `resources/app/modules/ws-workbench.js` renderGroupDirectory、renderGroupDirectoryDetail、changeGroupDirectory |
| Z068 | 专用 → 群成员管理 · members | 读取授权群成员，区分群主、管理员、成员及身份待核验项，核对成员事件与客户关系。 | 群组监控 | `resources/app/modules/ws-workbench.js` loadGroupMembers、renderWorkspaceMembers，`resources/app/modules/ws-business-pages.js` renderMembers |
| Z069 | 专用 → 阅读统计 · group-reading | 选群、日期及本账号发出的指定消息，开始或停止统计，列出已核实客户和阅读时间，排除监测白名单。 | 群组监控 | `resources/app/modules/ws-workbench.js` readingWorkspace、readDesignated，`resources/app/modules/designated-group-reading.cjs` |
| Z070 | 专用 → 群目录 → 本地阅读观测 | 隔离。按消息分页核对成员来源、客户和观测状态，可导出。证据不足时不填未读人数或已读率。 | 群组监控 | `resources/app/modules/ws-group-reading-ui.js` |
| Z071 | 专用 → 客户主档案 · crm | 直接转入主客户中心，使用同一档案，不另建群成员客户库。 | 客户中心 | `resources/app/modules/ws-workbench.js` opensCustomerCenter |
| Z072 | 专用 → 监测设置 · settings | 手动添加、导入预览、移除通讯录白名单并查变更。保留观测事件，阻止对排除号码自动建档或更新群状态。 | 群组监控 | `resources/app/modules/ws-business-pages.js` renderGroupExclusions，`resources/app/modules/ws-workbench.js` groupExclusionAction |
| Z073 | 会话辅助抽屉 → 资料 | 查看完整度、对话证据、主题建议及状态颜色，人工修正、锁定资料或修改颜色。 | 客户中心 | `resources/app/modules/hot-chat-profile-core.js` computeCompleteness、applyManualOverride，`resources/app/modules/ws-workbench.js` saveHotProfileFact、saveHotProfileColor |
| Z074 | 会话辅助抽屉 → 分析与回复 | 查看候选、核对后补入档案，采用建议作为回复草稿，再翻译、复制。生成建议不代表消息已发出。 | AI 助手与翻译 | `resources/app/modules/ws-workbench.js` approveAnalysisForCrm、useAiReply、translateReply、copyReply |
| Z075 | 会话辅助抽屉 → 群发与翻译 | 冻结。旧版仅选已读一对一会话，生成文本或附件计划、预览译文，逐条确认并查看可否重试。 | 消息工作台 | `resources/app/modules/ws-workbench.js` renderBroadcastCard、createBroadcastPlan、sendBroadcastItem |
| Z076 | 会话辅助抽屉 → 导出 | 按当前账号准备导出任务，查看完成状态并下载。媒体仅含元数据和索引，不能当作完整附件备份。 | 数据中心 | `resources/app/modules/ws-workbench.js` renderWsExportCard，`resources/app/server.mjs` /api/ws/export-jobs |
| Z077 | 会话辅助抽屉 → 诊断与布局 | 查看采集阶段和翻译服务状态，切换标签、移动、缩放或关闭辅助抽屉。 | 工作区 | `resources/app/modules/ws-workbench.js` assistDrawerBody、handleAssistDrawerMoveStart、handleAssistDrawerResizeStart |

## 04　业务、导入和独立手机号台账

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
|---|---|---|---|---|
| Z078 | 档案 → 业务登记 | 从同一客户分别发起跟票、报名、入金和跟进。原菜单没有独立开户台账，新版沿用 WS Nexus 的独立开户登记。 | 业务管理 | `resources/app/app.js` businessModal、registrationModal、followModal、renderCurrentPage |
| Z079 | 跟票 → 明细与去重 | 规范产品、买入或卖出日期和方向，展开多产品，按业务记录键判定重复，保留同客户的不同票据。 | 业务管理 | `resources/app/modules/ticket-record-core.js` expandTicketRecord、ticketRecordKey |
| Z080 | 跟票 → 导入 | 从表头识别号码、姓名、代码、方向和日期。匹配不到客户、同名不唯一、已存在的记录在预览中标明。 | 业务管理 | `resources/app/app.js` importTicketFile |
| Z081 | 跟票、入金 → 批量编辑 | 预览统一日期、备注、产品及方向或金额及币种，发现完全重复或预览已过期则拦截。写入前快照，支持撤销上批编辑。 | 业务管理 | `resources/app/modules/business-enhancements.js` previewBatch、applyBatch、undoBatch |
| Z082 | 报名 → 历史及口径 | 档案内查报名历史，已报名独立计数，修改或删除按剩余记录核算状态，读取失败提供重试。 | 业务管理 | `resources/app/app.js` renderRegistrations、changeRegistration，`resources/app/modules/v4-data-center.js` registrationHistory |
| Z083 | 私聊 → 业务自述 | 旧版按证据产生“客户自述”的跟票或报名行，检查人工锁和重复来源。新版将自述留作待核实证据，确认前不进入正式台账和成交统计。 | 业务管理 | `resources/app/modules/ordinary-dialog-filing.cjs` ordinaryBusinessEvents，`resources/app/server.mjs` fileArchiveFacts |
| Z084 | 统计 → 多维转化 | 按日期、渠道、页面、助理、评级联动过滤，新增、报名、跟票和入金分别按客户去重，用户可核对维度明细。 | 数据分析 | `resources/app/modules/v4-data-center.js` analytics |
| Z085 | 数据中心 → 智能文件导入 | 读 CSV 和 Excel，识别表头、日期、来源与记录类别，区分客户、跟票、入金、报名、跟进等资料，展示样例与分类判断。 | 数据中心 | `resources/app/app.js` importCsvFiles、csvSampleHtml，`resources/app/modules/smart-import.js` inferRowClassification |
| Z086 | 智能导入 → 字段映射 | 手调列映射和默认来源，保存表头对应方案，相似表格再次导入可提示可用映射。 | 数据中心 | `resources/app/modules/smart-import.js` mappingSuggestions、saveMappingProfile，`resources/app/app.js` saveCurrentImportMapping |
| Z087 | 智能导入 → 确认写入 | 预览后先建立快照，按记录类型导入，检查重复业务、空值及已有字段，无法确定的行留待复核。 | 数据中心 | `resources/app/app.js` commitCsvImportWithSnapshot、commitCsvImport，`resources/app/modules/smart-import.js` mergeCustomerFields |
| Z088 | 数据治理 → 导入待复核 | 按原行修改识别值、重试写入或忽略，保留原文供回查，可导出未解决问题。 | 数据中心 | `resources/app/app.js` importIssueModal、retryImportIssue、ignoreImportIssue、exportImportIssues |
| Z089 | 手机号登记 → 新增与行内编辑 | 记录多开手机位置、设备编号、号码、角色及接码渠道，保存时间并做写前快照。失败还原列表。 | 手机号登记 | `resources/app/modules/phone-registry.js` newModal、saveNew、edit、mutate |
| Z090 | 手机号登记 → 检索与统计 | 按设备、角色、渠道筛选，搜索编号和号码，分页查看登记行、有效号码、设备与重复数。 | 手机号登记 | `resources/app/modules/phone-registry.js` filtered、pager、pageHero、dups |
| Z091 | 手机号登记 → Excel 导入 | 识别普通表格和按手机位置分块的多列模板，预览新增、更新、重复和异常，确认后单独更新登记表。 | 手机号登记 | `resources/app/modules/phone-registry.js` parse、prep、preview、commitImport |
| Z092 | 手机号登记 → 导出 | 分别导出筛选结果与导入异常 CSV，异常附原因。没有创建客户、设置群白名单或启动登录的动作。 | 手机号登记 | `resources/app/modules/phone-registry.js` exportRows、action |
| Z093 | 手机号登记 → 重复值及删除 | 旧版对 12 位且以 91 开头的号码用去前缀值判重，可确认保留组内首行、批删或清空。新版保留原始区号，不沿用该折算，也不与客户匹配。 | 手机号登记 | `resources/app/modules/phone-registry.js` clean、pkey、dups、action |

## 05　智能助手、模型与证据

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
|---|---|---|---|---|
| Z094 | GPT 设置 → 服务商 | 旧版分别管理 OpenAI 与 TeamoRouter，保存或移除当前服务商密钥，测试连接、获取或手填模型。新版按 TeamoRouter 方案承接，真实请求冻结。 | 系统设置 | `resources/app/modules/gpt-assistant.js` settings、settingsAction、readAiStatus |
| Z095 | 助手 → 模式和对话历史 | 切换通用、代码、运营分析、自动化管理，恢复最近对话，取消当前请求。原通用及代码模式在旧版审计中仍待确认。 | AI 助手与翻译 | `resources/app/modules/gpt-assistant.js` modeLabel、renderMessages、cancelActiveRequest，`docs/audit/convergence-ui.md` |
| Z096 | 客户抽屉 → 运营分析 | 选择当前、重点、逾期、已报名、回收站等范围，搜索客户，预览提交范围、号码与附件，主动发送后才请求服务商。 | AI 助手与翻译 | `resources/app/modules/gpt-assistant.js` contextFor、privacyPreview、send |
| Z097 | 助手 → 业务名单追问 | 汇总确认入金的客户、笔数、缺失金额、分币种金额和当前群组。群关系读取失败时单独提示。 | 数据分析 | `resources/app/modules/gpt-assistant.js` wantsDepositRoster、attachDepositGroups、depositRosterHtml，`resources/app/server.mjs` /api/gpt/deposit-groups |
| Z098 | 助手 → 本机服务上下文 | 向分析提供采集状态、异常数、任务分布、群关系与当前客户的补档摘要，对已排除或无效客户限制查询。 | 运行总览 | `resources/app/server.mjs` gptServiceContext、/api/gpt/services |
| Z099 | 助手 → 文件附件 | 添加或移除允许的文本、表格文件，检查格式与数量，选择是否提交给外部模型。真实提交冻结。 | AI 助手与翻译 | `resources/app/modules/gpt-assistant.js` addFiles、renderAttachments |
| Z100 | 助手 → 本机 Excel 导入 | 在本机识别表格并检查号码、重复和日期，预览新客户和异常，确认后先建快照再导入，无需模型。 | 数据中心 | `resources/app/modules/gpt-assistant.js` importExcelLocally |
| Z101 | 助手 → 管理计划 | 旧版支持客户资料、跟进、业务及移入回收站等计划，确认时校验动作并创建快照，归档再次确认。新版业务事实仍需独立人工登记。 | AI 助手与翻译 | `resources/app/modules/gpt-assistant.js` actionLabel、applyPlan |
| Z102 | 助手 → 工作台配置 | 旧版管理计划可调整允许的布局、菜单和外观，保存后应用或重置。该能力在旧审计中列为待确认。 | 工作区 | `resources/app/modules/gpt-assistant.js` update_workspace_config，`resources/app/modules/runtime-customizer.js` applyMenu、reset |
| Z103 | 普通私聊 → 问答核验 | 按账号、会话、消息方向和时间次序匹配问题与客户本人答复，排除来源不明的陈述。新版多语言匹配仍须追溯原句和消息。 | 智能补档 | `resources/app/modules/ordinary-dialog-filing.cjs` verifiedTurns、dialogReviewCandidates、ordinaryAiFacts |
| Z104 | 普通私聊 → 写回资料 | 再核对客户、白名单、字段类型和人工锁，先记来源证据，去重后仅填空字段。旧数据中无来源的否定不作为“非股民”。 | 智能补档 | `resources/app/server.mjs` fileArchiveFacts、confirmedNegativeInvestors，`docs/audit/account-archive-production-ai.md` |
| Z105 | 模型任务 → 失败、撤权与恢复 | 旧版归档模型按会话及匹配客户留存检查点，提交前核对配对世代和原文，拒绝过期结果，失败次数达到上限停止自动重试。 | 智能补档 | `resources/app/server.mjs` /api/ws/account-archive/provider，`docs/audit/account-archive-production-ai.md` |

## 06　治理、恢复及后台边界

| 编号 | 原入口 | 实际操作及结果 | 新版模块 | 核对依据 |
|---|---|---|---|---|
| Z106 | 数据治理 → 号码与 VIP 复核 | 并列展示同号或异常主档，可修正号码、确认特殊值、撤销复核。对重复 VIP 标识先处理归属冲突。 | 数据中心 | `resources/app/app.js` qualityScan、renderQuality |
| Z107 | 数据治理 → 合并预览 | 旧版只支持有效主档与已软删、规范号码一致的来源档。预览引用变更，遇第三方身份重叠、白名单排除或唯一键冲突则拦截。 | 数据中心 | `resources/app/modules/customer-merge.cjs` CRM_MERGE_SCOPE、CRM_MERGE_IDENTITY，`resources/app/modules/business-enhancements.js` previewMerge |
| Z108 | 数据治理 → 合并确认与撤销 | 提交必须携带当前版本，补偿撤销先检查引用和字段是否被后续操作修改，冲突时阻止整批覆盖。 | 数据中心 | `resources/app/server.mjs` /api/crm/customer-merges，`resources/app/modules/customer-merge.cjs` CRM_MERGE_UNDO_CHANGED |
| Z109 | 数据治理 → 治理审计 | 查看自动补齐和冲突来源，按客户编号与原因执行软删、恢复。永久删除分申请及二次确认，保留审计标记。实际删除冻结。 | 数据中心 | `resources/app/modules/customer-governance-ui.js`，`resources/app/server.mjs` /api/data-governance/audit |
| Z110 | 数据治理 → 聊天原文保留 | 默认长期保留。停用指定账号后按截止日期预览，仅全会话到期且无依赖冲突时可申请清理正文和译文，二次确认后保留业务索引及外部副本。 | 数据中心 | `resources/app/modules/chat-retention-ui.js`，`resources/app/modules/ws-chat-retention.cjs` |
| Z111 | 数据中心 → 数据库健康 | 检查结构、完整性、异常关联和容量，导出当前诊断、迁移及导入报告，读取失败不当作空库。 | 数据中心 | `resources/app/modules/v4-data-center.js` dataCenter |
| Z112 | 数据中心 → 档案链路与钻取 | 查看账号、联系人、会话、跟进、群事件及未关联会话，按姓名或号码查摘要并转到客户中心。 | 数据中心 | `resources/app/modules/v4-data-center.js` archiveSummary、archiveDrilldown，`resources/app/server.mjs` /api/data-archive/customer |
| Z113 | 数据中心 → 快照 | 浏览最近本机快照，经确认后以快照恢复工作区，恢复前先保护当前数据。 | 数据中心 | `resources/app/app.js` loadSnapshotPanel、restoreLocalSnapshot，`resources/app/server.mjs` /api/snapshots |
| Z114 | 数据中心 → JSON 备份与恢复 | 验证格式，预览业务差异，处理备份中包含的账号记录，失败时提示回滚情况。旧版说明完整设备迁移未启用，CSV 仅用于表格交换。 | 数据中心 | `resources/app/app.js` restoreBackupFile、importBackupWsAccounts，`resources/app/modules/runtime-customizer.js` transferStatus |
| Z115 | 系统设置 → 到期提醒及定时备份 | 条件。配置桌面提醒、稍后提醒、备份目录、间隔和保留份数，支持立即备份，定时任务仅随应用运行。 | 系统设置 | `resources/app/modules/productivity.js` settings、reminders |
| Z116 | 系统设置 → 安全与清空 | 设置清空密码和自动快照策略。旧版清空前核对对象、验证密码并快照，涉及手机号台账和业务记录，仍保留设置及账号等内容。实际清空冻结。 | 数据中心 | `resources/app/app.js` saveSecuritySettings、clearAllDataWithSnapshot |
| Z117 | 后台 → 本机数据服务 | Windows 宿主管理本机 Node 服务，监听回环地址，持有工作区锁，桌面退出时关闭服务。新版由跨平台本机业务层承接同一写入职责。 | 工作区 | `resources/app/server.mjs` acquireWorkspaceLock、startListening、parentMonitor |
| Z118 | 后台 → 账号级归档开关 | 桌面宿主按运行环境注入归档面板，独立于 S5 测试入口。未提供授权运行环境时服务拒绝请求，普通浏览器无法据此完成配对。 | 消息工作台 | `desktop/src/Zhike.Desktop/Services/LocalServiceManager.cs` ZHIKE_INLINE_PRIVATE_ARCHIVE，`desktop/src/Zhike.Desktop/Views/LegacyUiHostPage.xaml.cs` inline-archive-ui.js |
| Z119 | 后台 → 增量写入与恢复 | 旧版保留采集批次、接收校验和断点恢复逻辑。重试核对同一范围的完整回执，防止数据未写入却推进游标。 | 自动化中心 | `resources/app/modules/ws-capture-ingress.cjs`，`resources/app/server.mjs` /api/ws/ingest/batch，`docs/development/core-tasks.md` |
| Z120 | 后台 → 待关联私聊 | 按可信身份查找既有群成员客户。缺档时等待群建档，身份冲突或受排除规则限制时保留待处理，可在条件满足后重试关联。 | 智能补档 | `resources/app/server.mjs` wsAnalysisCustomer、wsLinkPendingPrivateChat、wsLinkPendingPrivateChats |
| Z121 | 后台 → 采集与 AI 队列 | 旧版提供租约、写入世代校验和单消费者约束，防止过期任务或多个消费者重复提交。生产 Worker 冻结，独立归档模型授权见 Z058。 | 自动化中心 | `resources/app/sidecar-write-coordinator.cjs` SqliteFencedWriter，`resources/app/worker-queue-adapter.cjs` assertSingleConsumer |
| Z122 | 后台 → 群目录恢复与成员覆盖 | 从已绑定且未暂停的连接恢复群目录，记录核验来源和结果。真实全名单、断线期间所有退出事件仍缺完整性证明。 | 群组监控 | `resources/app/server.mjs` saveLinkedDirectory，`resources/app/modules/ws-group-index.cjs`，`docs/development/core-tasks.md` |
| Z123 | 后台 → 共享状态版本与刷新 | 窗口间检查资料版本，避免编辑或等待写入时直接替换当前内容。写入冲突需重新读取再确认。 | 工作区 | `resources/app/app.js` refreshSharedState、applySharedData，`resources/app/server.mjs` /api/state/version |
| Z124 | 后台 → 本机升级与兼容 | 启动时运行已登记迁移，维护客户号码索引，保留旧库的升级历史。新版重建时这些记录仅用作兼容分析依据。 | 数据中心 | `resources/app/migration-runner.cjs`，`resources/app/server.mjs` runMigrations、repairCustomerPhoneIndex |

## 核对结论

- **入口数量和操作数量分开统计。** Z001–Z023 对应 23 个主菜单，其余行追踪二级入口、操作和运行约束，不能按 124 个页面计算。
- **两套私聊路径的覆盖不同。** 旧网页采集受可见范围和已读条件限制。账号级归档另有授权与模型开关。现有材料不证明任意账号都能取回完整历史，也不证明自动补档已通过真实客户验收。
- **旧能力保留来源。** [核心任务](https://github.com/vincent12233/zhike-6.1.0-source-backup/blob/2fa54cba3cd9125c2676de9f7e67739b4a56a7a6/docs/development/core-tasks.md) 记录生产冻结与观测缺口。[账号归档模型说明](https://github.com/vincent12233/zhike-6.1.0-source-backup/blob/2fa54cba3cd9125c2676de9f7e67739b4a56a7a6/docs/audit/account-archive-production-ai.md) 记录了独立模型路径的授权及限制。两处差异按具体入口标注。
