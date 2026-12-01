# M10-B Windows 更新内核候选

基线为许可集成 PR #3 的 1e1de176f6dcbe781c57d75e0059afcef96f0ec1（CI 46036828715）。默认分支 bf7eb8aaf523c953a6b232290eb1adaa546d9ec8 未直接用于本候选，因为当前部署依赖 PR #3 的许可集成。候选未改动 Program.cs、许可 SDK、DPAPI、配置目录或认证核心。

## 已实现

独立 Windows 辅助程序 CheZhi.Update.exe 提供 check、stage。使用 stdlib Ed25519 验签，支持构建期配置两个公钥的轮换重叠期。构建期未提供版本和公钥时拒绝联网。HTTPS 仅使用固定 update.082515.online，拒绝重定向。独立 checkpoint 拒绝低序号和同序号不同内容，版本按数字三元组比较。清单最长 7 天，较高序号的空发布记为撤回。构建时通过 -X main.minimumSequence=N 固定首装序号下限。暂存完成后，重新读取当前清单，拒绝已撤回或更改的发布。

清单绑定提交、渠道、版本、包长、SHA256 和 Authenticode 证书摘要。stage 支持严格 HTTP Range、续传、进度、速度和剩余字节。仅对完整哈希匹配的文件调用 Windows Authenticode 验证，有效签名且证书摘要相符才改名为已验证候选。下载接口只接受固定摘要导出的路径，不解包，不启动更新包。Windows 检查覆盖续传、未签名文件隔离和互斥锁，并核对客户端和服务端使用同一协议源码。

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

## M10-B.2 分发候选

客户端读取单个 catalog-envelope.json 对象。catalog 和 signature 字段均为 Base64，分别装载既有规范 JSON 和分离签名。每次发布以单个 R2 对象替换渠道的清单，保留较高序号空发布来撤回。离线签名工具同时输出原分离文件供管理端只读校验。包由按 SHA256 命名的固定路径读取，Worker 不提供写接口，R2 发布身份和对象不可变策略独立管控。发布前安装校验仍需在实际 Velopack 安装交接点完成，暂存状态不构成安装授权。