# 第三方组件说明（SBOM）

本文件是本项目的软件物料清单（SBOM）与第三方许可说明。构建产物中的每个第三方组件都列明：真实使用版本、来源、许可、在本项目中的用途。运行时的完整许可文本见 `Licenses.txt`（作为 `Chezhi.Licenses` 资源嵌入桌面程序）。

## 组件清单

| 组件 | 版本 | 获取方式与校验 | 许可 | 用途与链接方式 |
|---|---|---|---|---|
| ESurfingClient-CVersion（认证核心） | 上游基线 `ffdfaf13965661ff1c5e298c2c9d9cc6f9194687` 的修改版 | 随仓库携带（`认证核心源码/`），已移除 Web 界面/mongoose/OpenWrt 支持 | Apache-2.0 | 整个认证核心；静态编译进独立 `认证核心.exe`，由桌面程序按 SHA-256 校验后释放执行 |
| libcurl | 8.23.0 | `scripts/Fetch-Curl.ps1` 从 `https://curl.se/download/curl-8.23.0.tar.gz` 下载，SHA-256 `E3DE77CFA6367083C776A26647FC9F633B538C06C3BAA73D931A252AC8F72B49` 固定校验；缓存于 `third-party/`（不入库） | curl license（MIT 系） | HTTP 客户端；静态链接进认证核心（Schannel 后端，关闭 OpenSSL/zlib/PSL/SSH2/Brotli/zstd 与 curl 命令行工具） |
| cJSON | 1.7.19（本地修订） | 随仓库携带（`认证核心源码/esurfingclient/app/third_party/cJSON/`） | MIT | JSON 解析；静态编译进认证核心 |
| .NET Framework | 4.x（Windows 系统自带） | 系统 | Microsoft Windows 许可 | 桌面程序（WinForms）运行时；系统自带，不随本程序分发 |
| Windows 系统 API | DPAPI / WMI / ServiceController / Win32 | 系统 | Microsoft Windows 许可 | 凭据加密、服务与网络状态查询 |

### 在线更新候选包的直接依赖

| 组件 | 已核对的版本 | 许可及分发范围 |
|---|---|---|
| Velopack | 1.2.161 | MIT。客户端打包携带 Velopack.dll 及该版本生成的安装器、启动器和更新器。 |
| Newtonsoft.Json | 13.0.4 | MIT。客户端打包携带上游 net45 DLL。 |
| Go 运行时及标准库 | 隔离 Windows 工作流使用 1.26.11 | BSD-3-Clause。CheZhi.Update.exe 由 Go 构建。 |
| golang.org/x/sys | v0.33.0 | BSD-3-Clause。CheZhi.Update.exe 使用 Windows 接口。 |

以上声明取自固定上游版本，随桌面程序嵌入 Licenses.txt。最终分发还须核对 Velopack 原生安装器的传递依赖、原生授权 SDK 及签名包实际组成。构建归档和 DLL 的校验记录分别以工作流与部署脚本为准。

已移除组件（历史版本曾使用）：mongoose（GPL-2.0-only/商业双许可，Web 界面服务器，已于 V1.2.0 整改中整体移除，不再链接，许可负担随之解除）。

## 漏洞核查记录

- 核查工具：`scripts/Test-CurlVulns.ps1`（OSV 区间精确判定，对照官方 `https://curl.se/docs/vuln.json`）。
- libcurl 8.20.0（历史固定版本）：受影响 **84** 条（含 1 条 High：HTTP/2 upload Use-After-Free，见 CURL-CVE-2026-92392）。
- 处置：升级至 8.23.0。旧扫描器将 Git commit 范围当作版本范围，曾误报 42 条；已修正并加入官方版本专用公告交叉校验。基线 6ad2b93 的 CI 45574796280 两源一致，已知影响记录为 **0**。这是该次版本公告核查结果，不是全部依赖无漏洞证明；历史 8.20.0 数量亦未经新解析器复核。
- 升级验证：完整源码重建 + 全部离线自测（logic/credentials/core/ui）通过后才采纳；认证协议本身（ESurfing HTTP 表单协议）不受传输库升级影响。
- 每次构建时 CI 均执行依赖版本漏洞核查步骤（结果不阻断构建，作为人工复核证据）。

## 分发注意

- 认证核心为 Apache-2.0 衍生作品：再分发时须保留 `Licenses.txt` 中的 Apache-2.0 声明与版权条款（§4）。
- libcurl 与 cJSON 许可宽松，随附声明即可。
- 桌面界面源码（Program.cs/CredentialStore.cs）当前未附许可声明：**对外分发前必须补充**，在此之前仅限作者自用。

## 构建依赖锁与机器可读清单

- `scripts/build-dependencies.lock.json` 记录 CI #257（45618397006）安装的 20 个 UCRT64 软件包版本及 CMake 4.5.0；构建前检查安装结果，不匹配则失败。此为版本漂移门禁，不是归档字节级锁定或可复现安装；滚动仓库不保证旧版本一直可用。
- cJSON 基于上游 v1.7.19。工作树中的当前本地修订包含解析、输出和复制的资源限额，以及有效所有权树的迭代释放。两份实际源码与上游分别在构建依赖锁中绑定 Git blob。历史基线的差异见 2026-11-26 复核节。
- `build-core/sbom.cdx.json` 由构建清单生成，CycloneDX 1.5 源码级物料清单，记录核心、curl、cJSON 及已检查构建包版本；不代表完整二进制链接/系统组件清单，不是签名或来源证明。

## cJSON 公开公告复审（发布阻断，2026-11-25）

- [CVE-2026-16554](https://cert.pl/en/posts/2026/07/CVE-2026-16554/)：1.7.19 的 32 位 print_string_ptr 整数溢出。Windows 当前核心构建目标为 x86_64，仍需核实实际二进制架构、输入大小约束及其他平台；不得泛化为已修复。
- [CVE-2026-67215](https://security-tracker.debian.org/tracker/CVE-2026-67215)：JSON Patch 递归资源消耗风险。当前 CMakeLists 仅编译 cJSON.c，未列入 cJSON_Utils.c；仍需核对调用与链接证据。
- [CVE-2026-67216](https://security-tracker.debian.org/tracker/CVE-2026-67216)：cJSON_Compare 的递归比较算法复杂度风险，不能描述为仅二次复杂度；需审查实际调用与输入边界。
- 2026-11-25 复核 CERT Polska 与 Debian Security Tracker 原始公告，确认上述编号及问题描述。此前引用未经充分核验，现以该公开来源为准。上述为已发现公告，不是穷尽扫描；必须完成当前公告清单、实际调用路径、修复/不适用证据和回归。curl 的零条版本公告不能代替 cJSON 或其他依赖核查。

### 后续整改与证据（2026-11-25）

- CI #268（45619253721）通过版本锁、manifest、源码级 SBOM 生成及 Linux crypto 审计。该 CI 不包含下列新门禁。
- 本地 cJSON 增加 ensure 与 print_string_ptr 的长度累加上限检查；已同步本地源码 blob 锁。新增合成 ASan/UBSan 边界回归，待最新 CI 验证；没有执行 32 位完整构建或大型分配测试。
- 复审发现旧 JSON Patch 扫描误用了 cJSON_ 前缀，实际工具 API 使用 cJSONUtils_。已修正为扫描 cJSON_Compare 和全部 cJSONUtils_ 标识符，新增正反例；旧 CI 不能证明该规则通过。CMake 组件检查保留。源码级门禁不是完整程序可达性证明；新 CI 尚待验证，不标记上游 CVE 已修复。
- 新增 PE 直接导入表及 x86-64 原生核心检查，输出 pe-imports.json；不覆盖传递依赖、运行时动态加载或所有静态链接组件。
- CycloneDX 1.5 官方三份 Schema 按 Git blob 校验，并局部化外部引用后使用 PowerShell Test-Json 校验，加入无效格式负向测试；待 CI 验证。
- 最新工作流修复了中间提交出现的重复步骤，检查最终文件仅有一组上传步骤及两个预期 job。


## 2026-11-26 公告范围与清单语义复审

公告来源：[Debian cJSON 开放问题清单](https://security-tracker.debian.org/tracker/source-package/cjson)，本轮查询共有六项开放记录。Debian 包状态不能直接代替本仓库本地修订的适用性结论。

| 公告 | 风险类别 | 本仓库初步适用性 |
| --- | --- | --- |
| [CVE-2026-16554](https://cert.pl/en/posts/2026/07/CVE-2026-16554/) | 32 位打印长度整数溢出 | 有本地边界修订；32 位完整验证未完成 |
| [CVE-2026-67215](https://security-tracker.debian.org/tracker/CVE-2026-67215) | JSON Patch 递归资源耗尽 | 工具模块未见入库/编译；待最终链接与调用证据 |
| [CVE-2026-67216](https://security-tracker.debian.org/tracker/CVE-2026-67216) | 递归比较复杂度 | 已有历史源码门禁；待当前构建和可达性证据 |
| [CVE-2026-67217](https://security-tracker.debian.org/tracker/CVE-2026-67217) | JSON Patch 失败时非原子数据修改 | 新补录；工具模块未见入库/编译，待最终核验 |
| [CVE-2026-29036](https://security-tracker.debian.org/tracker/CVE-2026-29036) | JSON Pointer 解析导致目标数据错误修改 | 新补录；工具模块未见入库/编译，待最终核验 |
| [CVE-2026-87933](https://security-tracker.debian.org/tracker/CVE-2026-87933) | MergePatch 释放后使用 | 新补录；工具模块未见入库/编译，待最终核验 |

已读取 5bdfec5 的递归树：vendored cJSON 仅有 cJSON.c、cJSON.h，app/CMakeLists.txt 列入 cJSON.c，未见 cJSON_Utils.c。上述是源码组成证据，不是最终二进制符号或可达性证明；尚不标记为修复或不适用。其他公告数据库与后续变更仍需复审。

SBOM：dc517ca / 1f599e7 / 1400689 为源码级清单增加 CycloneDX 标准 compositions aggregate=incomplete，覆盖已声明的应用、核心及依赖关系；验证器拒绝缺失或错误 complete 声明。新门禁尚未取得 CI 成功证据。独立包归档、动态/传递依赖、签名及独立环境复现仍未关闭。

CI #364 的 scanner self-test 四项通过，但正式敏感信息扫描失败，保留阻断。未修改扫描规则、未增加例外或绕过步骤。真实环境验收按既有决定延期，不等于通过。


## 2026-11-26 冻结基线的源码与公告适用性复核

固定对象：`716ab3193bf26c2d2ad34fad5e07e8220be4b121`，CI #443。以下是源码组成与公开公告的初步适用性判断，不是正式 VEX 声明、法律意见或“全部漏洞已修复”的结论。

### cJSON 1.7.19 本地修订

以下两条 blob 记录对应当时的复核基线。候选 `15a939c` 的后续修订以 `scripts/build-dependencies.lock.json` 中的两份新本地摘要为准。上游参照与版本保持原值。新限额不涉及此前延期的 `CVE-2026-67216`。

- 上游 `v1.7.19` 的 `cJSON.h` Git blob 与本仓库一致：`cab5feb427725f8e5c82287f7fe59481b609b9b5`。
- 上游 `cJSON.c` blob：`6e4fb0dd369cd905923da515be87ab06db6c1ee0`；本地 blob：`021b5c1fa7fe4871c03caf2568ce400f5ab7d01a`。
- 逐行核对确认 7 处本地差异：SetNumberHelper 空指针保护、ensure 长度累加边界、转义字符计数边界、打印字符串总长度上限、两个输出嵌套深度门禁。其余行与上游顺序一致；不能据此宣称所有公告均修复。
- vendored 目录只有 `cJSON.c`、`cJSON.h`；CMakeLists.txt 编译 `cJSON.c`，未列入 `cJSON_Utils.c`。Linux CI #443 实际日志含 `CJSON_BOUNDS_REGRESSION_PASS`、`CJSON_UNUSED_API_SOURCE_GATE_PASS`。源码门禁不能替代最终链接成员、动态可达性或 32 位构建证据。

### 六项公开公告的初步适用性

| 公告 | 上游风险 | 当前源码证据 | 未关闭事项 |
|---|---|---|---|
| [CVE-2026-16554](https://cert.pl/en/posts/2026/07/CVE-2026-16554/) | 32 位字符串打印长度整数溢出 | 本地打印长度边界修订；冻结 Windows 核心为 x86-64 | 32 位 harness/支持范围与边界实测；不能仅凭 x64 排除所有调用 |
| [CVE-2026-67215](https://security-tracker.debian.org/tracker/CVE-2026-67215) | JSON Patch 递归资源耗尽 | 当前源码树未见 `cJSON_Utils.c`，CMake 未编译 utilities | 最终链接成员和完整调用路径核验 |
| [CVE-2026-67216](https://security-tracker.debian.org/tracker/CVE-2026-67216) | `cJSON_Compare` 递归比较复杂度 | CI 源码门禁未发现业务源码引用 | 最终二进制可达性及外部调用路径 |
| [CVE-2026-67217](https://security-tracker.debian.org/tracker/CVE-2026-67217) | JSON Patch 失败时非原子修改 | utilities 未见入库/编译 | 最终链接成员核验 |
| [CVE-2026-29036](https://osv.dev/vulnerability/CVE-2026-29036) | JSON Pointer 解析/目标修改 | utilities 未见入库/编译 | 最终链接成员核验 |
| [CVE-2026-87933](https://security-tracker.debian.org/tracker/CVE-2026-87933) | MergePatch 内存生命周期 | utilities 未见入库/编译 | 最终链接成员核验 |

### 其他依赖与许可范围

- libcurl 固定 8.23.0；2026-11-26 查询官方版本公告页时，该版本页列出的已发布安全问题为 0。发布时仍需重查；0 条不表示无未知漏洞或其他依赖安全。
- 当前 Windows CMake 使用 `-static -static-libgcc -static-libstdc++`，工具链版本锁含 GCC、libgcc、libstdc++、MinGW-w64 headers/CRT、libwinpthread、binutils 等包。当前 PE 直接导入报告不能证明这些静态成员的实际链接组成。
- 20 项依赖版本锁是版本漂移门禁，不是包归档字节锁。实际 MSYS2 包归档字节/签名没有完整独立证据；应通过最终 link map、归档成员及可信包签名核验实际分发组件。
- 当前 Licenses.txt 已包含 ESurfingClient Apache-2.0、cJSON MIT、curl license 文本；固定上游文本核对通过。GCC Runtime Library Exception、MinGW-w64、winpthreads 等具体许可/NOTICE 义务须在实际链接成员确认后逐项核验，不能因当前未发现某段文字就断言违法，也不能默认无需补充。
- 桌面 GUI 源码目前没有对外分发许可；权利人授权确认前，不对外分发源代码或二进制。

当前状态：`SOURCE_LEVEL_CJSON_TRIAGE_COMPLETE`；`FINAL_LINK_COMPOSITION_AND_LICENSE_REVIEW_PENDING`；`FULL_RELEASE_ACCEPTANCE_BLOCKED`。

## 固定 UCRT64 工具链的 Windows x64 链接许可补充

独立构建使用发行方签名的 20 个锁定包归档与 Kitware CMake 4.5.0。GNU ld map 和交叉引用表确认选入了 libcurl 8.23.0 的静态成员、本地 cJSON 1.7.19 对象、libgcc 16.2.0-7 运行库成员及 MinGW-w64 CRT 14.0.0.r598.ge3d18511f-1 的启动对象、运行库成员和 Windows DLL 导入存根。插入 map 输出选项前后的核心 EXE 原始 SHA-256 相同。

- 固定锁定构建的 map 未选入 libstdc++ 或 winpthreads 归档成员。这两者保留在工具链审计范围。使用较旧的本机 GCC 15.2.0 工具链诊断时，map 实际选入了 winpthreads 成员。变更工具链后须重新核查组成及许可。
- Licenses.txt 保留既有 Apache-2.0、MIT 和 curl 文本，并附上锁定 MSYS2 包内的 MinGW-w64 CRT 运行时通知、GCC Runtime Library Exception 3.1 和 GPLv3 原文。来源分别为 CRT 包的 `share/licenses/crt/COPYING.MinGW-w64-runtime.txt` 与提供静态归档及启动对象的 GCC 包的 `share/licenses/gcc/{COPYING.RUNTIME,COPYING3}`。已核对同版本 libgcc 包中对应文本的原始摘要一致。
- Windows 系统 DLL 在 PE 中是动态导入。桌面源码分发授权、二进制签名、动态及传递依赖和正式发布仍须单独验收。
