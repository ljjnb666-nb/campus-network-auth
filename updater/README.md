# M10-B Windows 更新内核候选

基线为许可集成 PR #3 的 1e1de176f6dcbe781c57d75e0059afcef96f0ec1（CI 46036828715）。默认分支 bf7eb8aaf523c953a6b232290eb1adaa546d9ec8 未直接用于本候选，因为当前部署依赖 PR #3 的许可集成。候选未改动 Program.cs、许可 SDK、DPAPI、配置目录或认证核心。

## 已实现

独立 Windows 辅助程序 CheZhi.Update.exe 提供 check、stage。使用 stdlib Ed25519 验签，支持构建期配置两个公钥的轮换重叠期。构建期须独立提供版本、清单公钥和 Authenticode 发布者指纹，缺少配置时检查更新拒绝联网。签名清单始终通过固定 HTTPS 主站 update.082515.online 获取，拒绝重定向。独立 checkpoint 拒绝低序号和同序号不同内容，版本按数字三元组比较。清单最长 7 天，较高序号的空发布记为撤回。构建时通过 -X main.minimumSequence=N 固定首装序号下限。暂存完成后，重新读取当前清单，拒绝已撤回或更改的发布。

`check` 返回 `offer_sha256`，它绑定当时的版本、更新日志和安装包信息。界面下载选中的发布时调用 `stage <offer_sha256>`，下载前后均核对该发布。发布内容发生变化或被撤回时，需要重新检查。清单续签保持同一发布内容时，已经选中的摘要仍然有效。

公开客户端的启动检查、托盘检查和设置页检查只读取签名清单。实际下载由「下载更新」发起，由助手使用构建期固定来源和本机更新缓存。遇到临时传输故障时自动退避重连。每个清单获取阶段最多重试八次。下载阶段按已保存字节的历史最高值判断进展，无新增进展时最多重试八次，切换镜像也计入。暂停或取消后保留可续传数据。续传检查签名大小、发布摘要、Range 和 Content-Range，并在来源提供强 ETag 时用 If-Range 核对对象版本。文件全部下载并重新核验发布后，由用户确认退出并安装。

内置安装保留默认或已登记的自定义安装目录，并使用共享安装锁和回退事务。恢复记录绑定原安装目录。便携副本可检查更新。内置安装和手动 Setup 显示实际安装阶段，阶段内使用不定进度；下载百分比按实际接收字节计算。

手动 Setup 打包时必须用同一份已审 Velopack Setup 生成内嵌资源及 `ManualInstallerBuild.SetupBytes`、`ManualInstallerBuild.SetupSHA256`。`package-manifest.json` 的 `manualInnerSetup` 记录两项，交付方应在外层签名之前独立比对嵌入资源与交付清单。运行时对实际打开的内层文件校验，并持只读锁到子进程结束。替换内层 Setup 必须重新生成外层制品并走既有签发审批。

内置安装握手期间继续持有已验证应用文件和目录的只读租约。新恢复记录保存原目录、卷序列和目录文件 ID。卸载登记缺失时使用经核验的事务记录，登记指向另一位置时保留事务等待核对。只有默认路径的历史记录保留兼容恢复通道，缺少目录身份的旧自定义恢复记录需人工核对。

启动验收从持有的文件句柄校验归档成员，并监视启动目录树的名称变化。租约涵盖启动准备、健康回执及提交信号。中止会先确认候选进程停止，再释放租约和回退。受保护的本地应用目录仍属于安装安全边界。

手动升级确认后，事务绑定原安装树、备份目录及新目录的卷序列和文件 ID。移动前从执行重命名的句柄复核源目录。旧手动恢复事务缺少身份证据时保留安装及备份现场，等待人工核对。

安装和恢复会检查应用树与祖先的 Windows 所有者和 DACL。允许祖先目录给普通用户创建无关的兄弟目录；拒绝低信任主体删除目标、改写应用文件或改变相关权限。安装器不会替用户修改既有目录权限。

签名清单可包含 `rollout_percent` 和 `minimum_version`。灰度使用保存在更新目录的本机随机分组标识；标识不会发送到分发端。对同一渠道和版本扩大覆盖比例时，原有入组安装仍然可下载。只有全量发布可以要求最低支持版本。预览版显示并验证该策略，实际限制新连接的入口随安装接管启用。连接入口只依据有期限的已验签策略，分发不可达时最多保留五分钟的有效证据。重新验证到撤回后立即清除限制。现有认证会话及自动恢复流程不由此策略停止。

清单绑定提交、渠道、版本、包长、SHA256 和 Authenticode 证书摘要。stage 支持严格 HTTP Range、续传、进度、速度和剩余字节。仅对完整哈希匹配的文件调用 Windows Authenticode 验证，有效签名且证书摘要相符才改名为已验证候选。下载接口只接受固定摘要导出的路径，不解包，不启动更新包。Windows 检查覆盖续传、未签名文件隔离和互斥锁，并核对客户端和服务端使用同一协议源码。

安装包镜像需在构建更新器时以 `-X main.packageMirrorHost=<已批准的独立 HTTPS 主机名>` 固定配置。只接受独立主机名，可用空值禁用。镜像只需按 `/packages/<sha256>.exe` 提供不可变安装包和正确的 HTTP Range 响应。主下载端出现传输中断或 5xx 时最多切换一次，沿用落盘偏移。证书错误、重定向、异常 Range 和本地写入错误直接停止。安装包仍须完整通过签名清单绑定的 SHA256 及 Authenticode 校验。下载完成及安装前仍访问主站核实撤回状态；主站清单不可用时可继续使用当前已安装程序。

隔离 Windows 用两个 TLS 端点实测主端中断、镜像严格续传、镜像篡改拒绝及镜像传输期间主站撤回。证据标记为 `FIXTURE_SIGNED_PACKAGE_MIRROR_RESUME_AND_PRIMARY_WITHDRAWAL_PASS`。公网镜像启用和实网测量单独验收。

## 安装器评估

| 候选 | 适用性和待验收 |
| --- | --- |
| Velopack | 优先验证。带 Windows 安装与独立 Update 程序，支持全量及增量和签名资源。需实测既有 csc 构建、原生 x64 核心、普通用户安装、托盘协作和健康回滚。 |
| NetSparkle | .NET Framework 4.6.2+ 和 WinForms，可使用 Ed25519。更新发现与下载适配较直接，安装事务由外部安装器负责。 |
| WinSparkle | 有原生 Windows API 和 EdDSA 签名，现有 WinForms 需额外原生互操作。安装回滚与进程协调仍需外部设计。 |
| Squirrel.Windows | 有 .NET Framework、独立安装器及增量生态，原项目公开寻求协助维护。优先验证其较现代的后继框架。 |

上游资料为 [Velopack](https://docs.velopack.io/)、[Velopack 签名](https://docs.velopack.io/packaging/signing)、[NetSparkle](https://github.com/NetSparkleUpdater/NetSparkle)、[WinSparkle](https://winsparkle.org/) 和 [Squirrel.Windows](https://github.com/Squirrel/Squirrel.Windows)。本候选没有引入安装框架运行时。许可证、依赖下载与实际大小以冻结实现为准。

## 交付与发布前门禁

优先以 Cloudflare R2 独立对象存储承载清单和按 SHA256 命名的全量包。验证跨网实际可达、Range 与缓存策略后再开放域名。GitHub Releases 作为镜像备选。保留适用合规条件下的本地对象存储或 CDN 方案，以真实大陆网络测量选择。授权手机只维护管理元数据，不中转下载。

后续安装器必须在独立 Windows 测试帐户或虚拟机完成。先验证签名和更新材料，再在应用显式同意且无认证会话时通过正常退出路径关闭托盘、主程序和己方子进程。用已有权限隔离机制启动固定安装流程。记录当前版本恢复点，等待可验证的健康回执，否则恢复旧版。升级及回滚不得搬动 DPAPI 数据、设备密钥或授权保存目录。安装器事务、真实授权数据兼容、UI 启动检查、强更、灰度、发布审批、遥测和 M12 尚待验收。

构建启用安装的许可客户端后，用 `updater/Pack-WindowsCandidate.ps1` 生成全量包和 Setup。输入是候选目录、Velopack 1.2.161 CLI 的原始 nupkg、已独立核验的 .NET 10 x64 运行时及其 `dotnet.exe` SHA256，以及尚不存在的输出目录。脚本使用构建环境中的 Go 核对 Setup 内嵌全量包与单独输出的全量包一致，并核对候选清单、固定依赖、包内摘要及安装身份 `CheZhiCampus / CheZhi-LicensedCandidate.exe / win-x64`，输出 `package-manifest.json`，包含候选文件、Velopack CLI 和 .NET 启动程序的输入摘要。托管验收从已校验的 .NET ZIP 解压后记录启动程序摘要，并在打包阶段沿用。完整 .NET 运行时仍需通过独立可信归档核验。清单的 installedFileSha256 记录 ZIP 内所有 lib/app 文件的完整路径和摘要，包括 Velopack 生成的载荷；授权 SDK 等要求出现在安装目录根部。交付分发前对 Setup 完成独立 Authenticode 签名并以签名后的文件重新计算摘要，再走服务端发布审批。

打包时将同一三段版本用于更新助手的 `main.currentVersion` 和桌面构建的 `-UpdateVersion`，并通过 `-SourceCommit` 记录构建源码。使用 `-PreviousPackageManifest` 指向当前产品最高已发版本的归档清单及与它同目录的全量包。打包器校验前版的摘要和产品元数据，拒绝同版本、降级或产品标识漂移。首次打包使用显式 `-InitialInstall`。

内部手动验收使用 `-IncludeManualInstaller` 生成 `CheZhiCampus-Manual-Setup.exe`。它在安装前复核当前版本和共享安装锁，拒绝降级或正在运行的客户端，重复运行同版本直接结束。经用户确认后调用内嵌的 Velopack Setup，并复核安装后的版本和桌面文件摘要。直接用于更新分发的 Velopack Setup 仍由现有签名、授权及恢复流程处理。标准用户安装、升级、失败和回退应在隔离 Windows 用户或虚拟机验证。

## M10-B.2 分发候选

客户端读取单个 catalog-envelope.json 对象。catalog 和 signature 字段均为 Base64，分别装载既有规范 JSON 和分离签名。每次发布以单个 R2 对象替换渠道的清单，保留较高序号空发布来撤回。离线签名工具同时输出原分离文件供管理端只读校验。包由按 SHA256 命名的固定路径读取，Worker 不提供写接口，R2 发布身份和对象不可变策略独立管控。发布前安装校验仍需在实际 Velopack 安装交接点完成，暂存状态不构成安装授权。

## 隔离 Windows 安装与授权恢复

独立工作流以 Velopack 1.2.161 打包两个 x64 WinForms 版本。测试从真实的每用户 Setup 安装 A，在临时 HTTPS 服务完成合成卡激活，再调用 Velopack 应用 B。每次启动都通过冻结版原生许可 SDK 验证授权签名，检查 CNG 指纹、已保存卡密和 DPAPI 密文，且启动期间不会再弹出发卡输入框。临时服务只保留一个设备绑定，拒绝其他指纹。

测试分别验证 B 健康时提交事务、B 启动失败时自动恢复 A，以及应用 B 后事务进程退出、由新进程恢复 A。测试使用独立安装目录和许可配置。可用工作流的测试输出核对 `FIXTURE_VELOPACK_*` 和 `FIXTURE_SDK_DPAPI_AND_DEVICE_ACROSS_INSTALL_AND_ROLLBACK_PASS`。

切换前从当前 Velopack 安装的缓存取得完整旧版包。回滚包的产品和版本标识、应用目录、根启动器和 Update.exe 均须与运行的旧版逐项匹配。核验后的回滚包留在事务目录中，恢复执行前再次核对 SHA256，恢复后再比较已安装文件并验证启动。事务目录须由调用方先确保本机独占和访问控制。隔离验收的对应标记为 `FIXTURE_INSTALLED_ROLLBACK_PACKAGE_MATCH_PASS`。

Windows 安装接管使用个人 LocalAppData 中的 `CheZhi.Update.Transactions`。目录和桌面锁只接受当前用户与 SYSTEM 的显式 ACL。锁文件句柄不共享，桌面退出并完成清理后才释放。隔离安装器从预检到应用更新持有同一锁，回滚前也重新取得锁。快速安装钩子只运行 Velopack 的退出钩子，普通启动在持锁后才能执行包缓存清理。Windows 合约 CI 用独立的 WinForms 同源组件进程和 Go 进程验证双向互斥。

测试从 Velopack Setup 读取嵌入的全量更新包，检查其 SHA256 与 Velopack 独立输出一致，并拒绝截断的 Setup。安装交接检查包内产品 ID、签名版本、主程序和 x64 清单，以及可能在 Windows 上重叠的归档路径。交接期间锁定原 Setup、解出的全量包及其父目录，检查 SHA256 和 Authenticode，并在调用安装器前刷新签名清单。

独立 Windows 工作流在临时托管运行器上签发本次运行专用的测试代码签名证书。签名包通过回环 HTTPS 上的 Ed25519 清单下载，交接检查错误发布者、分发不可达及撤回，随后由本地 Velopack Update.exe 安装。可通过 `FIXTURE_SIGNED_HTTPS_INSTALL_HANDOFF_PASS` 核对这条链路。测试证书只用于该运行器。

隔离事务在启动 B 前比对完整包中的应用文件、根启动器和 Update.exe。启动时用继承的匿名管道取得包含随机值和版本号的健康回执。候选创建窗口句柄后等待确认，事务先持久化提交状态，再确认启动。桌面入口在进入交互事件循环前执行同一回执协议。候选崩溃、管道断开或版本回执不匹配时，隔离测试恢复 A 并验证原设备身份。健康回执覆盖本机初始化，许可签名和设备绑定由独立的 SDK 探针核验。桌面界面的安装确认仍需接通正式事务适配器后进行单独端到端验收。

隔离 Windows 会在收到 B 的健康回执后、写入提交标记前退出更新进程。恢复进程通过实际桌面锁确认 B 已退出，再恢复 A，并检查 B 未收到提交确认。证据标记为 `FIXTURE_VELOPACK_LOST_RECEIPT_PARENT_ROLLBACK_PASS`。

Windows 安装适配器由真实 Velopack 隔离流程调用。它固定安装根和事务目录的路径句柄，要求事务目录位于安装根之外，拒绝重解析点和多硬链接的安装器或安装包。运行 Update.exe 前按保留的旧版包校验已打开的可执行文件，并保持读句柄到进程创建。普通桌面升级要求新旧包携带相同的 Velopack 引擎。引擎替换需要单独的恢复流程；包内澈知更新辅助程序属于桌面载荷。隔离测试在事务已经保存回滚包后替换 Update.exe，验证升级和回滚都拒绝执行该文件，再放回已核验引擎并恢复。证据标记为 `FIXTURE_UNTRUSTED_VELOPACK_ENGINE_REFUSED_PASS`。

安装工作进程仅由构建时指定 `-X main.installProduct=CheZhiCampus` 的辅助程序提供。桌面以 `-EnableUpdateInstall` 构建，并在 Windows LocalAppData 的固定产品位置安装后，已核验的下载可通过「退出并安装」确认。桌面验证并启动私有目录内的辅助程序副本。工作进程先检查签名发布状态和下载包，在桌面仍联网时保留并验证回滚包，再次联网检查签名发布状态、撤回和适用范围。工作进程发出 READY 后，桌面才自动停止已确认的认证会话，等待同一个核心正常退出并排空输出。服务切换、启动检查或停止未完成时不批准退出。通过继承管道确认批准和桌面正常退出后，工作进程取得独占锁，复核安装文件、回滚包、适用范围、清单期限和本次交接时限，全程无需再次联网。签名清单只在本次交接内存中使用，断网后无法观察新的撤回。更新后核对落盘文件和启动镜像，收到新版回执后才提交。发出 READY 前要求清单剩余有效期严格超过本次交接总时限。空闲安装沿用桌面 50 秒、工作进程 55 秒、总计 60 秒。需要停止认证时使用独立的 install-stop 命令，桌面 125 秒、工作进程 145 秒、总计 150 秒。桌面在发起停止前须留足认证正常停止的 100 秒和额外 10 秒。各时限从交接准备阶段计算，不相加。旧更新器不支持该命令时不得回退到短窗口停机。取得独占锁后仍检查总时限与清单。超时不强制结束认证。下载记录仅保存当前版本、目标版本和发布摘要，重新打开时须联网匹配，不能代替安装授权或包校验。候选构建默认关闭安装入口。隔离安装事务证据为 `FIXTURE_PRODUCTION_TRANSACTION_ENTRY_PASS`。

中断后启动桌面会检查唯一待恢复事务。桌面发现中断时从用户私有目录交接给原更新工作进程。该进程核验事务记录和回滚包中的原更新程序，再使用经过校验的 Velopack 恢复并启动旧版。恢复无需联网。桌面程序无法打开时，可以从本机非管理员 PowerShell 运行 `& "$env:LOCALAPPDATA\CheZhi.Update.Transactions\worker\CheZhi.Update.exe" recover`。文件校验失败、存在多个待恢复事务或恢复引擎无法启动时，流程停止并保留证据。隔离验收标记为 `FIXTURE_OFFLINE_RECOVERY_WORKER_PIN_PASS` 和 `FIXTURE_OFFLINE_RECOVERY_REOPENED_A_PASS`。

Velopack 替换目录期间丢失 `current` 时，已记录的回滚事务可从核验过的旧包中原子写入 `current/sq.version`。随后仍由原生 Velopack 应用完整旧包并恢复启动。若 `current` 已存在，恢复不会向该目录补写清单。隔离测试通过移动旧目录后立即退出更新进程复现磁盘状态，并验证缺失目录的恢复与无清单现存目录的保留。对应标记是 `FIXTURE_VELOPACK_CURRENT_DIRECTORY_GAP_RECOVERED_PASS` 和 `FIXTURE_RECOVERY_PRESERVES_UNRECOGNIZED_DIRECTORY_PASS`。

更新工作进程要求 Windows amd64，候选打包会同时核验其 SHA256 与 PE 架构。隔离流程给 A 和 B 装入不同版本的 x64 更新程序，使用只存在于测试构建中的信任材料。每个阶段从实际安装目录启动对应程序，经回环 HTTPS 验证签名清单，并在安装目录之外反复读取同一检查点。新版拒绝低序号、同序号不同内容及不可信签名。新版接受撤回后，回滚的旧版仍拒绝撤回前的清单。证据标记为 `FIXTURE_SIGNED_WORKER_REPLAY_STATE_INSTALLED_PASS`、`FIXTURE_SIGNED_WORKER_REPLAY_STATE_UPGRADED_PASS` 和 `FIXTURE_SIGNED_WORKER_REPLAY_STATE_RESTORED_PASS`。

Windows 验收使用实际 WinForms 更新窗口和系统确认对话框，依次点击下载、选择「否」、再选择「是」。下载完成前「退出并安装」不可用，选择「否」后不会产生安装同意，选择「是」交付原先选定的发布摘要。隔离桌面使用正式交接代码校验、复制并启动独立更新器，工作进程验证该窗口所在的进程路径、Windows 会话、继承管道批准和正常退出。托管 Windows 版本通过隔离 TLS 签名分发下载真实 Setup，并由该独立更新器把实际暂存的包交给真实 Velopack 事务，再验证新版启动回执。普通本地版本使用合成分发响应验收窗口和进程交接，无需向本机证书库写入测试根。验收标记包括 `FIXTURE_WINFORMS_DOWNLOAD_NO_YES_PASS` 和 `FIXTURE_WINFORMS_DETACHED_WORKER_EXIT_PASS`，两者均记录模式。

托管 Windows 使用固定文件名归集该次测试实际使用的 A、B 签名 Setup、对应全量包、回环授权服务、公开测试证书、摘要和构建记录。签名安装、回滚和数据保留测试通过后，公开仓库只上传构建记录与 SHA256 摘要，产物名为 `m10b-windows-isolated-evidence`。若工作流在私有仓库运行，才上传完整的 `m10b-windows-isolated-audit`。两种产物的保留期均为七天。测试证书仅适用于一次性 Windows 虚拟机，签名有效期见 `fixture.json`。

`fixture.json` 分别记录分支源提交和构建检出的提交。在 PR 工作流中，构建检出的是 GitHub 生成的临时合并提交。

在一次性 Windows x64 虚拟机检出对应提交后，可用 PowerShell 7 从归档独立复测。先通过交付记录取得 ZIP 摘要，再指定新的验收父目录。

```powershell
./updater/fixture/Replay-VelopackFixture.ps1 -Bundle <ZIP路径> -BundleSha256 <独立提供的摘要> -EvidenceRoot <存在的空父目录> -DisposableVm
```

签名复测需在隔离虚拟机中预先信任归档所附的有效测试发布证书。脚本验证归档、两份签名、A 的合成授权、从 WinForms 下载和安装 B、故障回滚以及 DPAPI 与设备身份。托管 Windows 在另一个安装目录用导出归档复测后才上传证据。本机未签名归档需显式加 `-Mode local-unsigned`，该模式执行离线全量包事务和回滚。

更新器通过 Windows 查询当前用户可用的卷容量。解出全量包前检查暂存空间，桌面退出前和取得维护锁后检查新版解包、旧版回滚及备份空间。若退出前容量不足，桌面提示释放空间并继续运行。安装目录的现存文件也会在写入待恢复事务前检查 Windows 删除共享权限。该探针只尝试获取句柄。隔离测试用真实锁定句柄验证旧版字节保持不变，标记为 `FIXTURE_WINDOWS_OCCUPIED_INSTALL_REFUSED_NO_MUTATION_PASS`。容量预检用例使用真实系统查询判定超出可用容量的请求。另有 Windows 托管运行器测试在一次性 192 MiB VHD 上耗尽实际可写空间，要求回滚包备份返回 Win32 磁盘已满、清理本次半成品、未写入待恢复标记，且旧版仍与原包逐文件一致。通过标记为 `FIXTURE_WINDOWS_NATIVE_DISK_FULL_ROLLBACK_BACKUP_NO_MUTATION_PASS`。独立用例在记录待恢复事务之后耗尽安装卷，请求原生 Velopack 应用新版并要求观察到磁盘已满错误，再释放测试占用，核对原生回滚后的完整旧版和事务状态。通过标记为 `FIXTURE_WINDOWS_NATIVE_DISK_FULL_VELOPACK_RESTORED_A_PASS`。

归档还会在同一临时 Windows 虚拟机中新建的标准用户账户下复测。子进程核对账户 SID、Users 组、管理员组缺席及专用 Windows 用户配置文件。安装和数据位于该账户的 LocalAppData。签名安装、在线升级和失败回滚通过后才输出 `FIXTURE_STANDARD_USER_SIGNED_INSTALL_UPGRADE_ROLLBACK_PASS`。测试使用正式 `CredentialStore` 代码，在隔离目录保存合成凭据及渠道选择，分别由 A、B 和恢复的 A 读取，并核对 DPAPI 密文摘要。探针无需启动认证核心连接校园网。

签名主回放在 GitHub 托管 Windows 中以新建的仅回环 PostgreSQL 数据目录运行真实 V2 授权 handler。服务签发一张隔离测试卡，在首次激活后及升级、回滚全部结束后分别读取绑定表。要求始终只有一条绑定，卡标识、公钥、设备、修订号和授权期限保持一致，并要求一次激活及多次验证。证据标记为 `FIXTURE_REAL_POSTGRES_SINGLE_BINDING_PASS`。独立归档仍带轻量回环 HTTPS 授权服务，供无需安装 PostgreSQL 的签名与标准用户回放使用。

签名 A/B 回放在已安装的进程中启动同一提交编译的许可版 `MainWindow`。首次安装、B 启动回执和 A 恢复都要求该主窗口加载保存的配置、无提示地在线验证保存的授权、核对并运行离线原生核心，以及验证运行期间拒绝更新交接和正常停止。签名升级、恢复及真实 PostgreSQL 绑定检查完成后，工作流输出 `FIXTURE_SIGNED_INSTALL_UPGRADE_ROLLBACK_LICENSED_WINDOW_PASS`。

正式客户端自身作为安装后的主进程启动、生产安装目录 ACL 和生产授权服务启动配置仍需单独验证。

许可桌面候选的构建可额外传入 `-VelopackAssemblyPath` 和 `-NewtonsoftAssemblyPath`，并同时提供已核验的更新辅助程序、SHA256 和版本。构建核对指定两份程序集的固定 SHA256，调用 Velopack 启动钩子时禁用自动应用待更新包。普通启动和安装钩子由同一入口处理，原许可检查与更新清单验证继续使用已配置的信任材料。

## 更新信任轮换

依次交付旧钥签发的双钥过渡客户端、新钥签发的递增序号清单和仅固定新钥的后续客户端。更新器读取现有私有检查点，换钥期间不会重置。Windows 合约测试通过三阶段加载相同检查点，验证双钥接受新旧签名、新钥单独拒绝旧钥签发的更高序号，并拒绝低于已存序号的新钥清单。仍固定旧钥的已安装版本需要迁移。泄露后的独立可信恢复与抗伪造序号迁移尚需验收。

签名 Windows 验收还实际启动三个更新器二进制。安装的 A 固定旧钥，升级后的 B 固定两把钥匙，最后独立编译的仅新钥测试更新器读取同一检查点。新钥清单和原程序集回滚均在隔离 HTTPS 下验证。仅新钥二进制用于测试轮换门禁，未作为第三个桌面安装包发布。

更新密钥泄露后可用独立签发的恢复授权构建恢复版更新器。授权固定频道、新公钥及最低清单序号。更新器读到第一份有效新清单后才原子保存独立的恢复检查点，保留旧检查点用于审计。恢复根公钥、代次与授权摘要持久化，拒绝恢复根替换、较旧更新器及重复从同一代次重置序号。完整构建参数及独立可信介质要求见服务端 `updatefeed/OPERATIONS.md`。本次隔离测试覆盖旧钥推到最大序号、有效新钥恢复及恢复后重放拒绝；早期未实现该机制的更新器需要通过可信介质替换。

## 安装启动回执的授权组件预检

许可版候选在发送启动回执前离线验证原生 SDK 摘要、加载结果和 ABI 导出，然后核验认证核心并初始化窗口。授权服务离线仍可完成该预检。实际联网授权和设备凭据操作沿用正常启动流程。若在安装事务提交前丢失有效回执，保留原回滚流程。若事务已经持久化提交但应答管道关闭，启动确认仍可能失败，下一次正常启动按已提交版本处理。

## M12 初期发布与签名过渡

M12 首发候选采用独立 Ed25519 自主签名模式。构建更新器时固定 `main.updateTrustScope=chezhi.windows-update.self-signed.v1`、`main.trustedKeys`、独立的 `main.trustedPackageKeys` 和 `main.recoveryAuthority`，并保留渠道、版本和序号下限。该构建的 `main.trustedPublishers` 必须为空。商业 Authenticode 构建继续使用原有配置。

自主签名使用单独的 HTTPS 清单路径及本机缓存目录。清单签名与独立 Setup 签名均验证通过后才提供更新。Setup 签名绑定渠道、版本、构建提交、文件长度及 SHA-256。暂存和安装交接重新核验实际文件及签名，安装前刷新清单并检查撤回。两种模式均保留原安装事务、目录保护和启动回执。操作系统仍按原策略处理安装和执行，Ed25519 信任只在 CheZhi 更新器内部生效。

自主模式的实际 Velopack 标准用户升级、异常回退、数据保留和跨模式过渡仍须验收。详见 [分阶段发布计划](../RELEASE_CHECKLIST.md#m12-分阶段发布计划)。

## 独立固定安装包发布者

构建联网更新器时用 `-X main.trustedPublishers=<证书DER的SHA256>` 固定经独立核验的 Authenticode 证书。证书轮换窗口可用逗号列出两枚不同的小写十六进制摘要。以已批准的发布者证书为来源，不能从服务器清单动态载入。客户端先验清单签名，再核对其发布者是否在构建固定清单内，校验不通过时不提供更新、不写入序号、也不应用最低版本策略。下载后以及安装前仍校验安装包真实 Authenticode 签名和对应证书摘要。

## 本机更新结果

`CheZhi.Update.exe stats` 导出当前渠道最近有记录 UTC 日的累计操作结果。只记录已返回的检查、暂存和安装结果，按预设原因分类。该命令不访问网络，不发送统计。更新器保留一天的快照文件，跨日首次记录替换旧快照；强制终止和尚未取得锁的调用可能没有记录。更新工具的成功或失败不取决于统计写入。只有自愿导出的隔离样本由后台汇总展示。
