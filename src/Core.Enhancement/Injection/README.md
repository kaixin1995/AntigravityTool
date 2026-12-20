# 注入脚本维护与二次开发说明

这个目录里的脚本是 Antigravity 增强功能的"界面层"：本软件通过调试端口把它们注入 Antigravity 的页面，由它们改造界面（汉化、上下文圆环、速度统计、阶段汇报、额度光环、流光、会话分支、Powertools 页面等）。
脚本初始基线来自开源项目 [agy-powertools](https://github.com/WhiteBr1ck/agy-powertools)（**MIT**，许可证见同目录 `LICENSE-agy-powertools.txt`），现已作为**本软件自有模块独立维护**，可按个人需求自由裁剪、二次开发，也可随时交给 AI 助手完成升级适配。

> **给 AI 助手的专属操作手册**：仓库已内置 [`.agent/skills/maintain-enhancement/SKILL.md`](../../../../.agent/skills/maintain-enhancement/SKILL.md) 与自动化脚本 [`scripts/adapt-antigravity.ps1`](../../../../scripts/adapt-antigravity.ps1)。以后 Antigravity 升级或需要定制功能时，直接让 AI 按该技能执行即可。

## 最快维护与二次开发方式（两条捷径）

### 捷径 A：免重新编译「热覆盖目录」2 秒实时调试
软件支持从 `%APPDATA%\AntigravityAccountManager\enhancement\scripts-override\` 优先加载同名脚本（支持只放 1 个修改后的文件，其余自动回退内置脚本）：
1. 修改本目录下的任意脚本（例如 `native-bindings.js` / `native-ui.js` / `native-panels.js` / `native-i18n.js`）；
2. 运行 `.\scripts\adapt-antigravity.ps1 -HotDeploy`（或直接把文件拖进增强页里的「热覆盖目录」）；
3. 在软件「Antigravity 增强」页点击右上角 **「重新注入」**，无需重新编译 C#、无需重启 Antigravity，2 秒看到实机效果；改坏了点 **「恢复内置」** 立刻回滚。

### 捷径 B：Antigravity 升级后一行命令自动诊断
```powershell
# 1. 不重启客户端：检查版本 + 跑单元测试 + 替身演练
.\scripts\adapt-antigravity.ps1 -Check -WithStandIn

# 2. 如果报不兼容：自动导出当前客户端 /main.js 并逐条扫描 native-bindings.js 签名定位失效项
.\scripts\adapt-antigravity.ps1 -Diagnose

# 3. 可选：仅查看上游新版对某个文件改了什么（绝不覆盖你的自定义修改）
.\scripts\adapt-antigravity.ps1 -DiffUpstream -File native-bindings.js
```

## 文件与作用

自 `v2.18.0` 起，本目录已完成**去脆弱化解耦与闲置功能彻底清理**：删除了页面内设置大面板（`native-panels.js`）、日历库（`calendar-vendor.js`）、SSH 粘贴拦截（`native-ssh-paste.mjs`）以及多账号/代理/更新横幅/消息编辑/会话分支/右键菜单等闲置代码，仅保留全部在用核心能力（共 8 个脚本文件）。

| 文件 | 作用 |
| --- | --- |
| `native-i18n.js` | **零依赖独立前置启动**的界面全量汉化层（按英文原文 DOM 替换，不依赖 React 或内部混淆符号） |
| `zh-tw.mjs` | 简体 → 繁体转换 |
| `native-bindings.js` | 全可选、零抛错轻量探测器（仅可选探测 `React`，绝不因客户端混淆变量变化抛出 `Antigravity compatibility` 异常） |
| `native-client.js` | 极简状态适配层（零混淆变量依赖）：通过 React Fiber Context 读取配额、当前会话与子代理活跃执行态、运行中会话 ID、输入框 `cascadeId` |
| `native-ui.js` | 纯原生 React 增强界面层（内置 `AgyPopover` / `AgyTriggerButton` / `AgyCollapsible`，零客户端内部 UI 组件依赖）：输入框底栏上下文圆环、400ms 实时 `tok/s` 速度、Gemini 5H/周限额胶囊、360° 流光边框（6 套配色）、左侧运行中任务高亮，以及与宿主的 `settings.get`/`state`/`quota.observe` 通信 |
| `dashboard.mjs` `cache.mjs` `account-helpers.mjs` | 页面内用到的纯函数（缓存观察窗口、倒计时格式化、订阅身份解析） |

`InjectionBundle.cs` 采用**两级解耦启动**：第一级仅需 `document.body` 即独立启动界面汉化；第二级在 `React` / `ReactDOM.createRoot` 就绪后启动核心增强控件（已彻底移除 `createFileRoute` 阻塞与客户端混淆组件硬绑定）。

## 内嵌版本

`InjectionBundle.Version`（当前见该文件顶部）必须和 `native-client.js`、`native-ui.js` 第 2 行写死的版本号一致，否则页面永远不会报告"健康"，宿主会不停重注入。
测试 `InjectionBundleTests.Version_matches_literal_written_inside_scripts` 会在不一致时失败。

实测记录：2.34.0 实机验证通过（2026-11-26）；2.35.2 实机验证通过（2026-11-27）；`v2.17.0` 适配 Antigravity `2.39.0`（2026-12-09）；适配 Antigravity `2.40.0`（2026-12-12）；`2.40.1` 补齐调试端口丢失恢复闭环（2026-12-15）；`v2.17.1` 适配 Antigravity `2.41.1`（2026-12-15）；`v2.18.0` **彻底去脆弱化解耦与闲置清理**（2026-12-15：物理删除 `native-panels.js`、`calendar-vendor.js`、`native-ssh-paste.mjs` 及所有闲置功能死代码，脚本由 11 个精简为 8 个；废除 31 个客户端内部混淆绑定硬校验与 `createFileRoute` 阻塞；汉化层提至最前零依赖独立启动；底栏弹层/按钮/折叠面板全部改用自有纯原生 React 实现，核心功能实现零混淆符号硬依赖与组件级 `Boundary` 隔离）。

## Antigravity 升级后怎么重新适配

1. **判断症状**：增强页显示"与当前 Antigravity 不兼容"并给出错误文本（通常是 `Antigravity compatibility: …`，后面列的是没找到的内部对象）；或者界面上增强元素消失、显示异常。
   这类错误只影响增强功能，不影响账号管理与进程代理。
2. **替身演练（不用重启客户端，一两分钟）**：客户端正常运行即可，不必带调试端口。
   ```powershell
   $env:AGY_STANDIN = "1";  dotnet test src\tests\Core.Enhancement.Tests --filter StandInRehearsalTests
   ```
   它用无头 Chrome 载入客户端自己的界面页面，再让真正的注入宿主把这个页面当作主窗口接入。
   输出里出现 `健康=True 错误=''`，说明注入、内部绑定和宿主通信在这个版本上仍然正常；出现 `Antigravity compatibility: …` 就是客户端内部结构变了，按第 9 步处理。
   演练中途会把替身客户端关掉再开一个（新进程、新端口），确认宿主能重新接入并恢复健康——切号后重新拉起客户端走的就是这条路。
   页面没有登录态，所以这一步不验证登录后的界面效果。它不会改动客户端的任何数据：静态文件只读取自客户端的本地服务，接口请求一律不转发。
   需要本机装有 Node 和 Chrome（或 Edge）。客户端的界面端口会自动查找，找不到时用 `AGY_STANDIN_UI_PORT` 指定。
3. **先看上游**：增强页点「检查上游更新」。上游是活跃维护的项目，新版本大概率已经适配了新的客户端。
4. **同步脚本**：从上游仓库取上表 11 个文件的最新版本，覆盖本目录下的同名文件。
   请取仓库里的原始字节（LF 换行），例如在上游仓库目录执行
   `git show <标签或分支>:lib/native-ui.js > 目标路径`；不要从 Windows 检出目录里直接复制（`autocrlf` 会把换行改成 CRLF，本目录已用 `.gitattributes` 固定为 LF）。
5. **同步版本号**：把 `InjectionBundle.Version` 改成新脚本里的版本号。
6. **对照拼接规则**：打开上游 `lib/native-host.mjs`，确认 `nativeSource()` 的拼接顺序、别名表（`aliases`）和启动流程没有变化；有变化就同步修改 `InjectionBundle.cs`。
7. **跑测试**：
   ```powershell
   dotnet test src\tests\Core.Enhancement.Tests
   # 与上游拼接结果逐字节对照（指向上游 lib 目录）
   $env:AGY_UPSTREAM_LIB = "<上游仓库>\lib"; dotnet test src\tests\Core.Enhancement.Tests --filter InjectionBundle
   ```
8. **实机验证**：带调试端口启动 Antigravity（从本软件启动即可），然后
   ```powershell
   $env:AGY_LIVE_CDP = "1";  dotnet test src\tests\Core.Enhancement.Tests --filter LiveInjectionTests   # 接入并检查健康状态
   $env:AGY_LIVE_E2E = "1";  dotnet test src\tests\Core.Enhancement.Tests --filter LiveEndToEndTests  # 端到端：所有调用在真实数据上的回复形状
   $env:AGY_LIVE_CONVERSATION = "1";  dotnet test src\tests\Core.Enhancement.Tests --filter LiveInjectionTests   # 用真实分发器观察至少 35 秒：页面里的增强元素、看板缓存过期后的重复调用；截图在 %TEMP%\agy-live-conversation.jpg
   ```
   最后一项默认探测当前页面；加上 `$env:AGY_LIVE_CONVERSATION_NAVIGATE = "1"` 会先把客户端整页跳转到最近更新的一个会话，这样才能看到输入框旁的圆环、速度、光环等元素。
9. **上游还没适配时**：需要自己改 `native-bindings.js` 里的特征。它为每个需要的内部对象保存了一段函数源码特征，在页面的 `main.js` 里查找唯一匹配。
   拿新客户端的 `main.js`（页面地址栏同源下的 `/main.js`），对比旧特征找出变化，更新特征串即可；改完记得更新 `InjectionBundle.Version`，并放弃"原样内嵌"的承诺——在提交说明里写清楚改了什么，方便下次再同步。

## 与上游不同的地方

这些差异在 C# 侧（`EnhancementHost`、`EnhancementRpcDispatcher`、`EnhancementSettings`），脚本本身没有改。

- **默认值**：`composerQuotaHalo`、`composerWorkingBeam` 默认开启；`autoCheckUpdates` 默认关闭。
- **重注入**：同一窗口两次注入至少间隔 8 秒；绑定失败后退避重试（8 → 16 → 30 → 之后每 60 秒），上游是每 4 秒无条件重试。
- **代理**：进程代理由本软件的驱动接管，不使用脚本自带的"带代理重启"。`proxy.status` 始终返回 `canRelaunch: false`，页面不会弹重启横幅。
- **更新**：脚本随本软件发布，`update.install` 直接报错；`update.check` 查询的是上游仓库的发布，仅用于提醒维护者可以同步脚本。
- **多账号**：脚本自带一套"备份/恢复凭据再重启客户端"的切号，本软件有自己的切号，这套**已经停用**：页面里打不开它的开关（`settings.set` 带 `multiAccount: true` 会被拒绝），回给页面的设置里这两个开关恒为关闭，所有 `accounts.*` 调用一律报错。本软件切号后重新拉起的 Antigravity 会带上调试端口，增强不会因为切号而失效（`ClientLauncherService.DebugPortArgumentsFor`，由 `ProcessKiller.LaunchArgumentsProvider` 在切号重启时调用）。
- **出站请求**：价目页与上游发布查询走本软件的"自身代理模式"。

## C# 与脚本之间的契约

脚本通过 `globalThis.__agyPowertoolsHost(JSON.stringify({id, method, ...参数}))` 调用宿主，宿主用 `globalThis.__agyPowertoolsReceive(id, 回复对象)` 应答。**回复必须是一个对象**，出错时回 `{ error: "…" }`。

| 方法 | 用途 | 回复要点 |
| --- | --- | --- |
| `settings.get` / `settings.set` | 读写增强设置 | 完整的 45 个键，缺失的键会被页面当成默认值 |
| `state` | 某个会话的实时状态 | `contextWindow.categories`、`turns`、每个 `turn.toolCalls`、`requests`、`errors` 必须是数组；`telemetry`、`progress` 必须是对象；`conversationId` 必须原样返回 |
| `dashboard` | Powertools 管理页的数据 | `requests`、`errors`、`days`、`quotaSamples`、`accountEmails` 为数组，`pricing` 为对象 |
| `quota.observe` | 额度快照 → 满额估算 | `{ estimates: [...] }` |
| `subagents.stats` | 子智能体统计 | `{ items: { 会话ID: 摘要 } }`，`items` 是对象不是数组 |
| `sessions.search` | 会话全文搜索 | `results` 为数组 |
| `proxy.status` / `proxy.test` | 代理状态与连通性测试 | 见上文"代理" |
| `update.*` | 更新提示 | 见上文"更新" |
| `pricing.refresh` | 从官方页面更新单价 | 新的单价表对象 |
| `file.*` | 文件右键菜单 | 路径只接受本机或局域网 |

回复的形状不对会让页面渲染出错，宿主随后反复重注入，所以每次改动 C# 侧的回复都要跑 `RpcDispatcherTests` 和 `LiveEndToEndTests`。
