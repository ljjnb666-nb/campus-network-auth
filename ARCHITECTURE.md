# 架构说明（ARCHITECTURE.md）

## 总体结构

```
┌──────────────────────────── 澈知科技.exe（桌面程序，C#/WinForms） ───────────────────────────┐
│  Program.cs          启动、单实例、构建标记、入口分派及核心哈希锚点                        │
│  ConnectionStates.cs 领域状态机（网络/认证/核心/服务四类状态 + 迁移校验 + 展示映射）            │
│  CredentialStore.cs  DPAPI 凭据存储（ACL/原子替换/拒重解析点/损坏拒绝覆盖）                     │
│  ServiceIdentity.cs  服务身份校验（WinVerifyTrust + 厂商核对）                                 │
│  ServiceJournal.cs   服务操作事务记录（pending/完成/重启识别）                                  │
│  内嵌资源             Chezhi.AuthCore（认证核心 exe，SHA-256 常量校验） / Chezhi.Licenses      │
└───────────────┬──────────────────────────────────────────────────────────────────────────────┘
                │ 启动: --ephemeral-auth；凭据经匿名管道 stdin（一行 UTF-8 JSON）
                │ 停止: stdin "STOP\n"；状态: stderr 令牌 + EPHEMERAL_EVENT v1 结构化事件
┌───────────────▼──────────────────────────────────────────────────────────────────────────────┐
│  认证核心 ESurfingClient.exe（C，静态链接 libcurl 8.23.0/Schannel + cJSON）                     │
│  等待接入→认证→心跳保活→（会话失效自动重认证）→优雅登出；释放到 %TEMP%\Chezhi-<GUID>（ACL 隔离） │
└──────────────────────────────────────────────────────────────────────────────────────────────┘
```

## 关键设计决策

1. **双进程 + 管道协议**：凭据不进命令行/磁盘/环境变量；核心每次从资源释放并做哈希校验（防篡改）；退出后核心内存凭据被擦除（Kill 除外，已如实记录）。
2. **领域状态机唯一驱动 UI 状态**：`SetStatus` 仅做展示；连接 pill 由 `ConnectionState` 快照驱动，操作成功（保存/删除/服务切换）不可能改变连接状态（有自动化不变量断言）。
3. **有界自动恢复**：GUI 层 2 次退避重试 + 核心层内置心跳/退避，两层不叠加风暴（GUI 重试仅限"曾见过网络的崩溃"，疑似凭据错误不重试）。
4. **最小权限**：普通认证零提权；服务切换走 UAC 子进程，二次校验（签名/进程/热点状态）后操作。

## 桌面模块与构建清单

`desktop/Sources.psd1` 显式列出 Shared、Licensed、ManualInstaller 和 Updater 四组源码。新增文件时按用途登记。各构建入口单独传入原始或合成的 `Program.cs`，保留核心哈希校验。限定于特定构建的安装交接、更新和测试文件由对应脚本显式加入。

| 修改内容 | 从哪里开始 |
|---|---|
| 主窗体与托盘 | desktop/MainWindow.cs、Layout.cs、Closing.cs |
| 公共控件与弹窗 | desktop/Controls.cs、WorkspaceControls.cs、ThroughputGraph.cs、DialogUI.cs |
| 主题和绘制 | desktop/ThemeManager.cs、WindowThemePalette.cs、DesktopTheme.cs、ControlDrawing.cs、ButtonLayout.cs |
| 页面和布局 | desktop/PageControls.cs、PreferencesPage.cs、ResponsiveLayout.cs |
| 连接和退出 | desktop/ConnectionController.cs、Connection.cs、ConnectionRecovery.cs、Closing.cs、WindowLifetime.cs |
| 设置读写 | desktop/SettingsController.cs、DesktopPreferences.cs、PreferenceStore.cs、Settings.cs |
| 网络变化和空闲检查 | desktop/NetworkEvents.cs、NetworkEvidence.cs、IdleEnvironmentMonitor.cs |
| 状态提示和操作按钮 | desktop/OperationCoordinator.cs、OperationStatus.cs、OperationView.cs |
| 核心进程和事件 | desktop/CoreProcess.cs、CoreEvents.cs |
| 服务和恢复 | desktop/ServiceTransactionController.cs、ServiceProcessMonitor.cs、ServiceOperations.cs、ServiceRecovery.cs |
| 账号与授权 | desktop/Credentials.cs、Authorization.cs、LicenseReview.cs、licensing/ |
| 采样和流量 | desktop/Metrics.cs、WindowsNetworkProbe.cs、NetworkSampler.cs、TrafficCounters.cs |
| 更新 | desktop/UpdateCoordinator.cs、InstallCoordinator.cs、Updates.cs、updater/desktop/UpdatePanel.cs、updater/ |
| 通知和诊断 | desktop/NotificationCenter.cs、SessionDiagnostics.cs、NetworkDiagnostics.cs、NetworkReport.cs、DiagnosticReport.cs、TrayStatus.cs |
| 自测 | desktop/CoreSelfTests.cs、WindowSelfTests.cs 及各模块的局部测试 |

桌面编排代码沿用 Program 和 MainWindow 的 partial 类，仍共享实例状态。改动异步处理时须核对退出、代次变化、授权复核及服务恢复。TrafficCounters 独立于 WinForms、网卡和注册表，由调用方传入日期和计数。跨日区间只计入持续中的会话，无法确定归属的字节不计入当天。

### 主窗口与业务模块的边界

- 连接和操作权限由 ConnectionController 与 OperationCoordinator 管理。SessionDiagnostics 按尝试记录分段耗时，忽略旧代次的异步结果。NotificationCenter 负责连接、断线、恢复提醒和去重，TrayStatus 负责托盘显示。
- ConnectionController.TryRetry 返回 Inactive、Wait、Expired 或 Start。仅 Expired 显示等待网络超时，只有 Start 可以进入连接检查。窗口负责定时器、提示与调用原有授权检查。
- WindowsNetworkProbe 封装默认路由、网卡计数、延迟、热点及监控记录的读取。NetworkDiagnostics 接受可替换的查询函数，与主页共享网卡及热点采样。发布与读取结果时校验网络代次、连接代次、认证与网络状态、可达性及休眠状态，缓存最长 60 秒。
- 导出通过 ServiceTransactionController 的独立只读任务取得服务记录，不更新服务操作准入状态。DiagnosticReport 在读取后生成一次文本，预览与保存复用同一份内容。报告只使用状态摘要，不传入认证任务、原始网卡标识或服务日志文件路径。
- ThemeManager 管理主题预览、系统变更合并和标题栏配色。窗口转交系统消息，WindowThemePalette 按控件角色应用颜色。
- ConnectionPreflight 在连接取消时结束前台授权等待。DesktopLicenseGate 继续独占已发出的请求，保留原有结果记录与清理流程。迟到结果只触发按钮状态刷新，不能恢复旧连接、并行核验或触发服务切换。
- ServiceTransactionController 持有查询、管理员启动任务和子进程监控器。管理员启动等待 30 秒，取得进程后等待退出最多 60 秒，事务写入和服务读取各等待 5 秒。超时后继续跟踪原任务，禁止重复执行。启动期间仍须由 Windows 决定是否授予权限。
- ServiceJournal 对原日志文件的完整快照执行写前检查和完成后核对。写入或补偿失败时保留待核对状态，用户可在移动热点页核对实际服务和磁盘记录。仅在确定未启动进程且事务快照匹配时重试取消记录。结果不明的未完成事务继续要求重启证据及明确确认。没有活动进程或写入时可保留记录退出。
- UpdateCoordinator 通过 IUpdateSession 获取当前进程、代次和退出条件。检查和下载沿用 UpdateChecks 和 UpdatePanel。准备成功后由 InstallCoordinator 保管一次性交接，窗口关闭前再次核对。后台更新器保留原有验签和恢复责任。
- 安装准备先检查持久化服务事务并取得与 ServiceJournal 写入共用的文件锁。待完成、损坏、结果不确定、锁冲突或读取超时均拒绝交接。仅保留已确认的恢复责任不阻止安装。停止认证前和退出交接前各读取一次事务，文件锁由交接对象持有至批准或取消，迟到的锁也必须释放。更新器仅在安装需要停止认证时使用较长的交接窗口，详见 updater/README.md。

### 第二阶段的独立逻辑与测试

以下四个类由主窗体调用，均可在不加载 WinForms 或本机 SDK 的情况下测试。主窗体保留控件、定时器、进程句柄和取消操作的所有权。

- `ConnectionRecovery` 按一次用户连接管理重试次数。新核心进程只重置本轮失败状态。仅明确的网络失败允许重试，等待时间依次为 10 秒、40 秒。休眠后再启动计时，不增加次数。未读完进程输出时取消重试资格。
- `NetworkEvidence` 记录网络变化序号与最近一次有效观测。通知线程只递增序号，界面线程负责接收和过期判断。休眠期间、旧序号、时间倒退或已满 45 秒的观测不能更新可达状态。
- `IdleEnvironmentMonitor` 负责空闲环境查询。等待 5 秒超时后保留对旧查询的跟踪，结束前禁止重复查询。窗口核对任务、网络序号和状态后才能写入缓存。该缓存只用于显示。
- `LicenseReview` 合并重叠定时检查，对失效的异步结果不做界面操作。网络中断仅提示。明确拒绝沿用原有安全停止流程。所有受保护操作仍由 `DesktopLicenseGate` 当场检查。

`scripts/Test-LicensedCandidateCompile.ps1` 会先核对 `desktop/Sources.psd1` 与桌面目录中的源码，再编译运行 `scripts/DesktopPolicySmoke.cs` 和流量回归。新增桌面文件需要更新清单。测试夹具单独放在 scripts 下。

### 第三阶段的设置、操作状态与窗口生命周期

- DesktopPreferences 保存已应用的偏好项，并解析已有的每日流量格式。PreferenceStore 单独处理当前用户的注册表读写。公开版与标准版保留各自的设置路径和登录启动项。自动更新同意状态仍单独读取，不从普通偏好设置推断。
- SettingsController 对偏好项与更新同意状态执行快照、读回和补偿，并核对启动项归属。PreferenceStore 通过 Windows KTM 注册表事务统一提交本次更改的偏好、更新同意和登录启动项。仅修改启动项时才在事务中打开 Run 键，删除前只匹配当前可执行文件的完整带引号命令。未提交就退出时由 Windows 放弃写入。事务不可用时报告失败，不降级为分步写入。保存失败后重新读取实际值。每日流量和窗口位置独立保存。
- OperationView 从操作权限和授权状态产生按钮状态。OperationStatus 将结果应用到控件。按钮文字不参与授权判断，所有受保护操作仍使用原有准入检查。
- WindowLifetime 决定关闭方式、启动偏好、后台检查间隔和停止等待时间。Closing 负责订阅窗口事件、托盘隐藏、确认退出、系统结束与资源释放。退出确认后再次核对原进程及服务状态。安装交接仍独立核验。
- scripts/DesktopSettingsSmoke.cs 通过内存模拟保存和读取，在标准版与公开版两个编译分支中覆盖 16 种偏好组合、部分写入失败、异常流量值、启动项归属、按钮权限和关闭方式。该测试不读写真实注册表。

### 第四阶段的界面依赖与回归

- DesktopTheme 管理通用色、按钮交互色和状态卡配色。ControlDrawing 提供圆角、单行测量和换行测量。ButtonLayout 根据控件字体和最长候选文案判断是否需要纵向排列。
- Controls、WorkspaceControls、ThroughputGraph、PageControls 和 DialogUI 可脱离 Program 与 MainWindow 编译。授权与更新弹窗直接使用 DialogUI。控件不持有授权、认证进程或注册表对象。
- DialogUI 创建的模态窗口独立订阅主题变化，释放时取消订阅。偏好页和设备选择共用自绘下拉控件。PageGroup 按选项、操作文案和字体测量行高，文案改变时重新排列。更新面板的状态行随文字换行增减高度。
- PreferencesPage 负责展示和编辑草稿。Settings 负责载入、调用 SettingsController 保存和向用户反馈冲突或恢复结果。关闭页面时解除页面分组的尺寸变更订阅。主窗口仍负责导航、控件挂载、窗口还原及 DPI 事件。
- ResponsiveLayout 只接收像素测量值。scripts/Test-LicensedCandidateCompile.ps1 单独编译公共界面及偏好页，并运行 scripts/DesktopLayoutSmoke.cs。在 96、120、144、168、192、240、288 DPI 下计算导航布局、页脚边界、长操作按钮和双列切换。此项不启动窗口，实际字体、缩放和绘制需另行手测。

### 第五阶段的授权、更新与安装

- 授权入口 DesktopLicenseGate 继续持有会话及生命周期。LicenseEnrollment、LicenseRevalidation 和 LicenseOfflineTransfer 以 partial 分别承接激活、复核和离线交互，共享同一份授权状态。ActivationDialogs 只负责交互，LicenseDisplay 分别展示卡密有效期和离线租约。授权判定仍走原有协调器及 SDK。
- UpdatePanel 负责窗口与下载进度。UpdateProtocol 定义助手消息和面向用户的错误，UpdateHelper 负责进程互斥、校验、通信及取消，UpdatePolicyLease 管理强制更新的有效期。后台检查和弹窗使用同一个助手入口。
- ManualInstallPolicy 负责版本和空间判断。ManualInstaller 通过 partial 共享事务上下文，ManualInstallStorage 管理存储及权限，ManualRecovery 处理恢复，ManualShellRecovery 处理首次安装构建中的 Windows 外壳状态，ManualInstallView 负责进度窗口。调整事务步骤时仍需同时检查恢复路径。
- desktop/Sources.psd1 的 Licensed、Updater、ManualInstaller 分组供构建与隔离夹具复用。scripts/Test-LicensedCandidateCompile.ps1 在不引用 WinForms 的情况下编译并运行 DesktopReleaseSmoke，默认还会用合成信任编译安装及回滚界面。只有指定 UpdateSurfaceEvidence 才运行该界面夹具。
- updater/fixture/Test-ManualInstaller.ps1 -TransactionOnly 覆盖临时目录中的安装事务。updater/fixture/Test-PublicManualChoice.ps1 使用本地助手替身验证更新取消、重试及安装确认。两者均不能证明正式安装包在目标设备上可用。

### 第六阶段的异常处理与资源回收

- 桌面设置在变更登录启动项前读取原始命令。仅允许创建空缺项或修改本程序的完整命令。遇到其他路径或额外参数时保留原值并提示。检查与写入是两次注册表操作，无法保证其他进程同时写入时的原子性。
- ServiceRecovery 统一决定是否把子进程和事务交给窗口轮询。窗口已释放时只释放本地句柄，保留未确认的事务，不把超时视为操作成功。打开系统热点设置后也释放返回的进程句柄。
- UpdateProtocol 集中处理 .NET Framework 数字转换异常。无效进度行可忽略，无法解析的最终结果按检查或下载失败处理。进度换算先限幅并使用 decimal 避免长整数乘法溢出。
- DesktopInstallHandoff 仅接受完整的六字符确认消息。读取先完成时取消计时，超时后仍观察迟到的读取异常。只有原有审批路径能发出退出命令。
- Test-LicensedCandidateCompile.ps1 检查桌面、授权与更新目录的编译清单及重复项。DesktopSettingsSmoke 与 DesktopReleaseSmoke 用内存数据覆盖同名命令、异常数字、极大进度值、安装交接回复和超时。服务操作退出竞态、真实注册表及安装包仍需手测。
- 前五阶段拆出的 partial 类仍共用窗口、授权会话或安装事务状态。重复片段扫描发现 NativeLicenseClient 内有相似的缓冲区处理，保留现有 SDK 绑定。

### 第七阶段的模块解耦

- UpdateChecks 由桌面同步上下文调用。窗口注入查询函数，更新模块持有检查任务、取消源、检查代次、更新设置修订号和强制更新策略。连接前检查可复用正在进行的查询。失败和超时保留仍在有效期内的策略，已验证的撤回才清除原要求。手动检查接管时等待旧查询结束，旧结果不可覆盖手动检查。设置开关、系统托盘和安装交接仍由各自的界面入口处理。
- NetworkChangeMonitor 接管 Windows 地址与可用性事件的订阅、合并和注销。每次通知先让在途网络证据失效，再通过注入的投递函数安排刷新。窗口只在 UI 线程更新观测缓存、流量基线、热点提示和授权复核状态。通知本身不能触发连接、重启核心或批准服务操作。
- 两个模块都能脱离 WinForms 编译。DesktopPolicySmoke 直接调用事件入口，不订阅真实网卡，验证并发通知、投递失败和退出。DesktopReleaseSmoke 注入受控任务，验证查询复用、超时、策略保留、手动接管、设置变更和退出后迟到的结果。
- 手测时关注托盘和设置页同时操作更新开关、后台检查期间打开更新面板、网络接口变化后界面恢复，以及退出后是否仍出现通知。

### 第八阶段的连接、授权、服务与安装事务

- ConnectionPreflight 通过 IConnectionSteps 编排一次连接预检。MainWindow 提供环境读取、授权调用、界面反馈和实际启动。自动重试不主动切换服务。授权版启动前必须再次验证、重新观察本地环境并检查当前授权。最后一次检查和同步启动之间不插入异步等待，核心启动仍会独立复核权限。
- LicenseManagement 管理授权操作互斥、界面锁定、已保存卡密的重试顺序及恢复安排。ISavedCardRecovery 只暴露恢复所需的状态和动作。窗口负责对话框和提示，DesktopLicenseGate 仍负责授权判定，界面解锁本身不能授权连接。
- ServiceProcessMonitor 持有服务助手进程，接收状态读取函数与事务完成回调。进程退出后仍需确认服务状态稳定、日志写入成功。状态未知、切换中或日志写入失败时保留后续轮询责任。关闭窗口释放进程句柄，不结束服务助手，不抹掉待恢复记录。
- ManualDestination 和 ManualTransaction 共享安装目标、备份标识、原版本和修复标记的读写规则。公开版恢复仍要求规范目标，旧版非公开记录保留缺省位置兼容。目录租约、目录身份、权限和注册信息核验仍由安装器执行，恢复时重新读取磁盘记录。
- scripts/DesktopWorkflowSmoke.cs 在不引用 WinForms、授权 SDK 和真实服务的情况下检查预检顺序、拒绝、取消、授权恢复、进程退出与日志重试。服务助手由测试程序自己的空操作子进程代替。DesktopReleaseSmoke 单独检查事务记录兼容和错误目标拒绝。Test-ManualInstaller.ps1 -TransactionOnly 验证临时目录中的安装与恢复。上述测试不覆盖真实校园网、提权服务切换或正式包安装。

### 第九至十六阶段的日常使用与异常恢复

本轮从本地提交 `23ac95b` 接续。以下为候选源码的手测清单。真实设备、校园网、授权、安装升级与回滚均为 NOT_RUN。仅在获准的测试环境使用对应候选包，记录版本、缩放比例、操作和实际提示，反馈时遮盖账号和凭据。

| 批次 | 手测场景 | 验收要点 |
| --- | --- | --- |
| 9 账号 | 新账号回车连接，已有会话下编辑账号，再取消切换 | 当前任务和已保存账号分别脱敏。沿用会话不声称密码验证成功。确认切换后先停止，需再次明确连接。启动未自动连接时可在设置查看原因。 |
| 10 托盘 | 关闭、双击恢复、托盘停止，调整通知和启动选项 | 默认关闭收进托盘，首次提示可关闭。启动后收起默认关闭，需要确认时保留窗口。悬停可见最近一次热点采样时间，网络切换后旧读数失效。 |
| 11 重连 | 在授权环境模拟断网，分别尝试立即重试、取消、等待恢复 | 仅明确网络失败触发两次自动重试，分别等待 10 秒、40 秒。取消后无延迟重启。连续确认联网 10 分钟才重置额度，采样间隔超过 15 秒重新计时。认证失败引导检查账号。 |
| 12 热点与诊断 | 复查热点关闭、无设备和手机已连接三个场景，切换接口后复查报告 | 电脑连通与手机可上网分别判断。诊断等待上限 10 秒，超时恢复操作，旧结果不得覆盖新网络。导出前检查脱敏预览。 |
| 13 流量 | 切换单位、网卡，休眠唤醒，跨午夜保持连接 | 检查采样来源、估算说明和单位。采样中断不连线，换接口不计入跳变，跨日只重置今日计数。 |
| 14 设置与隐私 | 修改后切页，分别保存、放弃、取消。取消退出后再切页。移除外接屏后重启 | 未处理的草稿仍受保护。窗口回到可见区域。密码失焦或显示满 10 秒重新遮盖。可选主窗口跟随 Windows 应用配色，下次启动生效，另查高对比度和弹窗可读性。 |
| 15 授权与更新 | 检查授权摘要和高级详情，在隔离环境检查更新、取消下载、交接、恢复原版本 | 在线核验、离线期限和网络故障分开显示。交接不代表安装成功。兼容更新器确认提交后才显示启动结果。关于页保留当前 Windows 用户最近 20 条事件，不补录历史，不参与授权、验签或回滚决策。 |
| 16 版本与布局 | 对照关于页和使用指南，检查多个缩放比例、窄窗口、键盘及托盘 | 源码、测试和授权候选构建按编译标识展示，技术信息在说明内。未引入正式发行标记。检查长文案、暗色状态、设置保存按钮和退出确认。 |

`scripts/Test-LicensedCandidateCompile.ps1` 包含 `DesktopExperienceSmoke.cs`。该夹具使用独立空账号目录、隐藏的自测窗体、模拟流量及子进程标准流回执，覆盖两套配色、设置草稿和更新结果显示。它不启动认证核心，也不执行安装。真实 Windows 缩放、托盘通知、系统主题及终端联网仍需人工验收。

### 第十七阶段的连接状态机

- ConnectionState 校验认证与核心进程的状态转换。新进程须经过 Starting 才能进入 Running。Stopping 之后只能结束，同状态重复通知允许幂等处理。非法转换保留最近 200 条记录。进程身份检查和退出回调去重仍由窗口负责。
- ConnectionRecovery 管理单次失败的重试计划、截止时间和消费权。明确网络失败才可安排重试，重复调度不会重复计数。等待中的计划可以休眠暂停，唤醒后重新计时。手动立即重试和到期计时器只能有一个进入连接检查。关闭自动重试会取消尚未启动核心的重试检查，不中断已经运行的正常认证。
- NetworkEvidence 对正向探测和等待网络、需要认证、无法判断等提示检查网络代次、休眠及时间。旧接口排队的提示不得覆盖当前接口状态。认证拒绝、核心退出和停止确认仍按进程归属处理。
- DesktopPolicySmoke 覆盖核心进程 36 组转换、重复调度、计时边界和过期探测。DesktopExperienceSmoke 用管道子进程和模拟服务观察结果检查停止、重复退出、休眠恢复、取消与设置联动。独立运行原有的操作权限 256 组组合、认证和服务交接不变量。未执行真实核心、校园网或电源切换。
- 手测时重点观察重试倒计时期间休眠后唤醒、唤醒后立即取消、等待服务期间关闭自动重试、停止后再连接。预期每次只启动一个任务，取消后不自行恢复，首页和托盘状态一致。

### 1.0.4 基线后的本地回归与手测

基线为 `3cfd6b0`。本地基础版、候选版、合成信任的公开版及在线夹具编译通过。离线调度、流量边界、候选隔离测试、手动更新选择夹具及更新器 Go 测试通过。未执行真实授权、安装升级、生产联网、签名和发布。

手测使用由本次源码生成并经过批准的候选包。桌面原版未替换。

1. 打开、最小化到托盘、恢复窗口，检查授权页、设置页和流量显示。跨日后确认今日计数清零，持续会话的累计值保留。
2. 在授权测试环境验证临时占用后的复核。已激活上下文按 15、30、60 秒退避，受定时器和网络变化影响。持续占用后提示手动重试。拒绝和损坏记录不得借此获得授权。
3. 在配置了获准测试源的版本中检查关于页的自动检查结果。中断下载后确认没有新进展时最多重试八次，恢复后手动续传。取消时检查助手退出前不能并发启动。
4. 在候选环境切换实时网速、断线重试等偏好，核对取消、保存、重启后的显示及托盘与设置页更新开关的一致性。核对关闭窗口隐藏到托盘、取消退出、服务操作期间退出提示、正常退出和重新打开。
5. 在可用的显示器缩放比例下反复调整窗口宽高，检查横向导航、紧凑侧栏、完整侧栏切换，确认设置页长说明与按钮互不遮挡，保存与取消均可操作。检查最大化、还原和托盘返回后的布局与网速曲线。
6. 核对退出及恢复流程。安装升级、保留账号与设备身份、失败回退另按发布清单验收。

## A25 预留（多设备网络管理，仅接口设计）

预留能力边界（**当前不实现，不引入任何网络监听服务**）：
- `IDeviceSessionRegistry`：本地只读查询接口（枚举本程序保活的会话/设备通道）。
- `IRemoteControlChannel`：预留基于现有控制通道（127.0.0.1 回环 + 令牌）的扩展点；启用任何远程管理前必须新增：默认关闭的开关、双向认证、明示的监听地址与端口说明。
- 现状：控制通道（ControlServer）仅在核心非 ephemeral 模式启动，桌面 ephemeral 路径不监听任何端口。

## 数据流与安全边界

- 凭据明文仅存在于：GUI 内存（TextBox/序列化缓冲，发送后擦除字节数组）→ 管道 → 核心输入缓冲（读取后擦除）→ 认证请求（协议加密，密钥上游内嵌）。
- 落盘仅一处：DPAPI 加密的 credentials.v1.dat（用户勾选且认证成功后）。
- 日志/诊断：核心 ephemeral 模式日志级别 FATAL（无文件输出）；GUI 诊断导出为脱敏快照。

## 2026-11-26 冻结基线与边界补充

当前内部 RC 基线为 `716ab3193bf26c2d2ad34fad5e07e8220be4b121`。桌面 GUI 仍是 WinForms/.NET Framework 4.x；Roslyn 仅作为隔离候选完成同 runner 双编译与 11 项离线自测，未替换默认构建工具链。

认证核心 Windows 产物为 x86-64；CMake 配置启用 libcurl 与 GCC/MinGW 运行库静态链接；实际进入最终产物的归档成员尚待验证。PE 直接导入报告只能描述 PE 导入表，不能揭示全部静态链接归档成员。最终依赖组成须通过链接 map、归档成员和工具链来源记录补足。

认证协议仍使用明文 HTTP。DPAPI、匿名管道、核心哈希和本地状态机不改变上游协议的传输安全性质。任何远程控制接口、监听服务或额外网络权限均不在当前版本范围内。
