# Antigravity Account Manager

<p align="left">
  <img src="https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?logo=dotnet" alt=".NET 8 WPF"/>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?logo=windows" alt="Windows x64"/>
  <img src="https://img.shields.io/badge/Driver-netfilter2%20(WFP)-10B981" alt="netfilter2"/>
  <img src="https://img.shields.io/badge/License-GPLv3%20%2F%20CC%20BY--NC--SA%204.0-F59E0B" alt="License"/>
  <a href="https://github.com/kaixin1995/AntigravityTool/releases"><img src="https://img.shields.io/github/v/release/kaixin1995/AntigravityTool?label=Release&color=6355E8" alt="GitHub Release"/></a>
</p>

专为 **Google Antigravity**（Desktop 桌面版 / IDE / `agy` CLI）打造的 Windows 原生 `.NET 8 WPF` 桌面工作台，将 **「多账号 5H & 周配额监控 + 新老模型套餐代际识别 + 一键全端无感切号」**、**「基于 `netfilter2` 内核驱动的指定进程透明代理（原生兼容 SOCKS5 / HTTP 上游 & 免 UDP 的 TCP/DoH DNS 中转）」** 与 **「精简自主维护的 Antigravity 界面增强 & 分账号用量/流量统计」** 合二为一：提供全量中文汉化、400ms 高频多会话独立 `tok/s`、输入框内联 Gemini 5H & 周限额进度条、360° 仅外边框工作流光、左侧运行中任务高亮，以及默认 30 天可配置留存的日志、分账号流量与用量费用看板。

> 📦 **一键下载**：前往 [GitHub Releases](https://github.com/kaixin1995/AntigravityTool/releases) 获取最新 Windows x64 独立安装包。

---

## 目录

- [核心解决的痛点](#核心解决的痛点)
- [参考与致谢（Acknowledgements）](#参考与致谢acknowledgements)
- [全界面高清预览](#全界面高清预览)
- [三步上手：保姆级图文操作指南](#三步上手保姆级图文操作指南)
  - [第一步：配置代理与网络（进程代理页）](#第一步配置代理与网络进程代理页)
  - [第二步：添加账号、区分新老套餐与一键切号（账号管理页）](#第二步添加账号区分新老套餐与一键切号账号管理页)
  - [第三步：日常监控、最优推荐与快速启动（仪表盘与系统设置）](#第三步日常监控最优推荐与快速启动仪表盘与系统设置)
- [Antigravity 增强与用量费用统计](#antigravity-增强与用量费用统计)
- [从源码构建与发布](#从源码构建与发布)
- [常见问题排查（FAQ）](#常见问题排查faq)
- [项目结构](#项目结构)
- [开源协议与合规声明](#开源协议与合规声明)

---

## 核心解决的痛点

1. **无需开全局 VPN / TUN 网卡**：基于 `netfilter2` 内核驱动按**进程路径**精准分流，只代理 `Antigravity.exe`、`language_server.exe` 与 `agy.exe`，完全不影响微信、WPS、浏览器与国内软件直连。
2. **彻底告别 `lookup oauth2.googleapis.com: no such host`**：许多 SOCKS5 节点不支持 UDP，或仅提供 HTTP 代理端口。本工具内置 **`LocalSocks5RelayBridge` + `DnsTcpResolver`**，将客户端的 UDP DNS 查询在本地转为**纯 TCP DNS / DoH (TCP 443)** 经上游代理安全解析，**100% 摆脱上游 UDP 依赖**。
3. **一眼区分「新模型套餐」与「旧模型套餐」**：由于 Google 默认向新老套餐均开放了基础款 `Gemini 4 Hydrogen`，仅凭 `Hydrogen` 无法区分套餐代际；本程序严格依据账号是否解锁 **`Gemini 4 Argon / Neon`** 核心高阶模型，精准标注 **`✦ 新模型`**（解锁 `Argon / Neon / Carbon + Claude 5.5`）与 **`旧模型`**（仅含默认 `Hydrogen + Gemini 3.8 + Claude 4.6`）。
4. **适配 Google 最新统一双池配额（5H + 周配额）**：同步监控每个账号的 **5 小时滑动窗口（5H）** 与 **7 天周配额** 进度条及精确重置倒计时，切号时一键同步所有已安装客户端并自动闭启运行中的程序。

---

## 参考与致谢（Acknowledgements）

本项目站在以下三个优秀开源项目的肩膀上构建，特此致谢：

| 参考项目 | 开源协议 | 本项目借鉴与复用说明 |
| :--- | :--- | :--- |
| **[lbjlaq/Antigravity-Manager](https://github.com/lbjlaq/Antigravity-Manager)** | `CC BY-NC-SA 4.0` | 参考并移植了其 Google OAuth 多客户端授权管线、`cloudcode-pa.googleapis.com/v1internal` 配额拉取、跨客户端（`state.vscdb` / Keyring / `storage.json` 设备指纹）切号机制，界面卡片布局亦致敬其现代视觉风格。 |
| **[netchx/netch](https://github.com/netchx/netch)** (v1.9.7) | `GPLv3` | 进程透明代理层复用了 Netch v1.9.7 的原生二进制组件（`Redirector.bin` + `nfapi.dll` + `nfdriver.sys`），并在 C# 托管层扩展了**内置 SOCKS5→HTTP 协议转换桥**、**免上游 UDP 的 TCP/DoH DNS 中转桥**与**零下行黑洞看门狗自愈引擎**。 |
| **[WhiteBr1ck/agy-powertools](https://github.com/WhiteBr1ck/agy-powertools)** | `MIT` | 「Antigravity 增强」最初参考了该项目的注入桥接与本地会话解析思路（`src/Core.Enhancement/`），现已完全独立维护与深度定制裁剪：移除冗余页面/多账号/独立代理/提示词改写，新增 400ms 多会话独立流式 `tok/s`、内联 Gemini 5H/周限额条、360° 仅边框流光、侧栏运行任务高亮与 360+ 条 Antigravity 2.35+ 补充汉化词条。 |

---

## 全界面高清预览

### 1. 仪表盘（Pearl 浅色模式 & Obsidian 深色模式）
![仪表盘 - 浅色模式](docs/images/dashboard-light.png)
![仪表盘 - 深色模式](docs/images/dashboard-dark.png)

### 2. 账号管理（新老模型代际识别 & 2×2 统一双池配额矩阵）
![账号管理页](docs/images/accounts-light.png)

### 3. 进程代理（SOCKS5 / HTTP 上游 & 免 UDP 的 TCP/DoH DNS 中转）
![进程代理页](docs/images/proxy-light.png)

### 4. Antigravity 增强（界面全量汉化 · 实时 `tok/s` · 内联限额 · 360° 流光 · 运行任务高亮）
![Antigravity 增强页 - 浅色模式](docs/images/enhancement-light.png)
![Antigravity 增强页 - 深色模式](docs/images/enhancement-dark.png)

### 5. 用量与费用（顶部 5 栏多页切换：用量概览 · 最近会话 · 请求事件 · 错误事件 · 模型单价）
![用量与费用页 - 浅色模式](docs/images/pricing-light.png)
![用量与费用页 - 深色模式](docs/images/pricing-dark.png)

---

## 三步上手：保姆级图文操作指南

> **运行前提**：双击 `AntigravityManager.exe` 启动时，请在 Windows UAC 弹窗中点击 **「是」**（安装 `netfilter2` 内核驱动与拦截进程流量必须具备管理员权限，程序已内置自动提权）。

---

### 第一步：配置代理与网络（进程代理页）

打开软件后，先点击左侧导航栏的 **「🌐 进程代理」**，按以下 4 步完成一次性网络配置：

![进程代理配置指南](docs/images/proxy-light.png)

1. **确认要代理的目标客户端（上方左/右卡片）**：
   - **Antigravity Desktop** 与 **Google Antigravity CLI** 默认开启并自动扫描本机安装路径（显示绿色 `自动发现`）。
   - 如果您的客户端安装在非标准目录（便携版），点击右侧 **「浏览…」** 手动选中 `Antigravity.exe` 或 `agy.exe` 即可。
2. **设置「本程序自身」出站网络（中间通栏卡片）**：
   - 该项控制**本管理器自己**去 Google 登录 OAuth 和刷新配额时的网络出口（独立于上方内核驱动开关）：
     - **`跟随系统`**（默认）：当您电脑开了 Clash / v2rayN 系统代理时自动借道，没开时直连；
     - **`上游代理`**（推荐软路由 / 旁路由用户）：无需开启系统代理，也无需启动上方进程代理，直接走下方填写的 SOCKS5 / HTTP 代理拉取配额；
     - 配置后可点击右侧 **「测试 Google 连通性」**，出现绿色 `✓ Google OAuth 连通正常` 即表示配额刷新通道畅通。
3. **填写「上游代理（SOCKS5 / HTTP）」（左下卡片）**：
   - **协议**：根据您的代理软件端口类型选择 **`SOCKS5`** 或 **`HTTP`**（例如 v2rayN / Clash 混合端口都支持）；
   - **服务器与端口**：填写代理 IP 与端口（如本机 `127.0.0.1 : 10808`，或局域网旁路由 `192.168.x.x : 1081`）；
   - 点击 **「测试上游代理」**，确认提示 `✓ 握手成功`。
4. **保持勾选右侧 3 个核心开关（右下「DNS 与过滤策略」卡片）**：
   - ✅ **断线自动重连**（推荐开启）：监测驱动、本地中转桥、休眠唤醒与「有上传无下载」假死黑洞，异常时自动全量重启恢复；
   - ✅ **DNS 经代理远程解析**（推荐开启）：防止 DNS 污染与泄漏；
   - ✅ **DNS 走 TCP/DoH 中转**（**强烈推荐开启**）：自动在本地将 UDP DNS 转为纯 TCP / DoH 443 查询，彻底解决无 UDP 节点报 `no such host` 的问题；
   - ⚪ **拦截局域网流量**：**请保持默认关闭**（避免误拦内网 DNS 或局域网通信）。

配置完成后，点击右上角 **「保存配置」**，再点击 **「启动代理」** 即可。

---

### 第二步：添加账号、区分新老套餐与一键切号（账号管理页）

点击左侧导航栏的 **「👥 账号管理」**，管理您的所有 Google Antigravity 账号：

![账号管理操作指南](docs/images/accounts-light.png)

#### 1. 如何添加账号？
- **方式 A（OAuth 浏览器登录）**：点击右上角 **「＋ 添加账号」** → 点击「打开浏览器授权」（或复制授权链接到任意已登录 Google 的浏览器）→ 登录成功后浏览器会自动回调；若跨设备授权，把浏览器跳转后的完整 `http://localhost:...` 网址粘贴回弹窗即可自动提取 `code` 完成添加。
- **方式 B（Token / 备份批量导入）**：点击 **「批量导入」**，支持直接粘贴单行/多行 `1//0xxx` Refresh Token，或粘贴导出的 JSON 备份数组。

#### 2. 如何一眼看懂「新老套餐代际」与模型能力徽章？
同样是 `PRO` 或 `FREE` 账号，开放的模型存在代际差异（注：Google 默认向新老套餐均开放了 `Gemini 4 Hydrogen`，因此不能以 `Hydrogen` 区分代际，必须以 **`Gemini 4 Argon / Neon`** 为准）。程序在套餐标签旁自动给出代际标识，并支持在筛选栏按 **`✦ 新模型`** / **`旧模型`** 一键过滤：

| 代际标签 | 判定标准 | 解锁模型阵容 | 卡片底部能力徽章 |
| :--- | :--- | :--- | :--- |
| **`✦ 新模型`** | 模型目录包含 **`Gemini 4 Argon`** 或 **`Gemini 4 Neon`** | 32 个全系模型（含 `Gemini 4 Argon`、`Neon`、`Carbon`、`Hydrogen`、`Claude Opus/Sonnet 5.5`、`GPT-OSS 120B`） | `✦ Argon/Neon · G4`（或 `✦ Argon / Neon`） + `Claude 5.5` + `GPT-120B` |
| **`旧模型`** | 模型目录**不含** `Gemini 4 Argon` 与 `Neon`（即使默认带有 `Hydrogen`） | 15 个或 9 个基础模型（仅含默认 `Gemini 4 Hydrogen`、`Gemini 3.8 Flash`、`Claude 4.6`、`GPT-OSS 120B`） | `Hydrogen · 3.8`（或 `Gemini 3.8`） + `Claude 4.6` + `GPT-120B` |

> **小贴士**：鼠标悬停在卡片底部的 **`N 个模型`** 徽章上，或点击卡片右侧的 **「详情」**，即可查看该账号下每一个具体模型的剩余百分比与重置时间，还可在详情弹窗中为账号绑定**独立设备指纹**。

#### 3. 如何看懂中间的 2×2 双池配额进度条？
Google 最新政策已将所有 Gemini 4 与 Gemini 3.8 模型合并至统一的 **Gemini 配额池**，与 **Claude / GPT 配额池** 构成 2×2 矩阵：
- **第一行（5H 窗口）**：`Gemini 4 / 3.8 5H` 与 `Claude 5.5 / GPT 5H` —— **5 小时高频滑动限流窗口**（右侧 `2h 18m` 为距离满血恢复的倒计时）；
- **第二行（周配额）**：`Gemini 4 / 3.8 周配额` 与 `Claude 5.5 / GPT 周配额` —— **7 天长周期总配额硬顶**（右侧 `5d 1h` 为周重置倒计时）。
- **颜色含义**：🟢 绿色（`≥ 50%` 充裕）、🟡 橙色（`16% ~ 49%` 偏低）、🔴 红色（`≤ 15%` 即将耗尽）。

#### 4. 一键全端切号背后做了什么？
点击任意账号卡片右侧的 **「切换账号」**：
1. 自动检测本机已安装的 `Antigravity Desktop`、`Antigravity IDE` 与 `agy CLI`；
2. **仅关闭当前正在运行的客户端及其后台 `language_server` 子进程**（原本没打开的客户端绝不强行弹窗）；
3. 原子写入 SQLite `state.vscdb`、系统 Keyring、CLI 凭据文件与设备指纹，并执行关闭后二次校验；
4. **自动重新打开刚才正在运行的客户端**，并在左下角与卡片上高亮显示绿色 **`✓ 当前使用中`**。

---

### 第三步：日常监控、最优推荐与快速启动（仪表盘与系统设置）

#### 1. 仪表盘（首页工作台）
![仪表盘操作指南](docs/images/dashboard-light.png)

- **顶部三大 KPI 卡**：
  - **账号底座**：一眼确认总账号数、健康可用数、异常数与 **`✦ 新模型`** 账号数；
  - **Gemini 算力池 & Claude & GPT 算力池**：同时展示所有健康账号的 **「5H 窗口均值进度条」** 与 **「加权周配额均值进度条」**（含木桶效应约束：当周配额见底时 5H 可用值自动受限）。
- **中部左卡「最优账号推荐」**：
  - 综合套餐等级（`ULTRA > PRO > FREE`）、**`✦ 新模型` 代际优先加分**、**5H 实时余量（60% 权重）+ 周配额余量（40% 权重）** 与自定义优先级，自动选出当前最值得切换的账号；
  - 点击 **「一键切换账号」** 即可直接切过去。
- **底部「客户端状态与快速启动」**：
  - 实时显示 `Antigravity Desktop`、`Antigravity IDE`、`agy CLI` 各自的**真实运行进程数与 PID**（如 `● 运行中 · 11 进程 (PID 23848)`）、**透明代理纳管状态**（`⚡ 透明代理分流中` / `🛡 已纳入代理规则`）、**凭据库同步状态**与**安装路径**；
  - 点击卡片右上角 **「打开目录」** 可在资源管理器中直接定位 `.exe`，点击 **「启动」** 可一键拉起客户端。

#### 2. 快速启动代理预热守卫（防首屏加载失败）
当您点击左下角或仪表盘的 **「启动」** 按钮打开客户端，但此时**进程代理尚未开启**时，程序会自动弹出**代理启动守卫**：

<p align="center">
  <img src="docs/images/proxy-guard-light.png" width="480" alt="进程代理启动守卫与 2 秒预热弹窗"/>
</p>

- 点击 **「开启代理并启动（推荐）」** 后，程序会先启动 `netfilter2` 内核驱动与本地 TCP/DoH DNS 中转桥，并**自动倒计时预热 2.0 秒**待分流通道完全稳定后再拉起 `Antigravity.exe`，彻底避免”代理还没就绪软件就已经打开”导致的模型列表加载失败。

#### 3. 系统设置与自动刷新配置
![系统设置页](docs/images/settings-light.png)

- **外观主题**：支持 **Obsidian 深色** 与 **Pearl 浅色** 一键切换，立即生效；
- **配额自动刷新**：可在仪表盘/账号管理顶栏快捷切换 `关闭 / 3 分钟 / 5 分钟 / 10 分钟 / 30 分钟`，也可在设置页自定义并发上限与防风控滑动间隔；
- **通用与启动**：支持**开机自启**（以管理员计划任务方式无弹窗启动）、**静默启动到系统托盘**、以及**启动时自动开启进程代理**。

---

## Antigravity 增强与用量费用统计

增强功能将精简自研的界面脚本通过本机调试端口注入 Antigravity 桌面版，不修改任何客户端安装文件，彻底移除了杂七杂八的冗余功能，只保留高频实用体验，并将全部统计看板与分账号明细收归本程序管理。

### 怎么用

1. 打开 **「Antigravity 增强」** 页，确认 **「启用 Antigravity 增强」** 已勾选（默认开启）；
2. **从本软件启动 Antigravity**（左侧边栏或仪表盘的启动按钮）。启动时会带上一个只有本机能连的调试端口，脚本经这个端口进入界面；
3. 如果 Antigravity 已经在运行但不是从本软件启动的，增强页会提示，并提供 **「重启 Antigravity 以启用」**（会关闭并重新打开它，进行中的对话会中断）。

### 在 Antigravity 里能得到什么（轻量无侵入）

- **全量界面汉化**（简体 / 繁体 / 英文可切换）：内置 Antigravity `2.35+` 全面扫描补齐的 360+ 条界面词条与动态步骤/时间/工具摘要翻译规则；
- **400ms 高频多会话独立 `tok/s`**：生成过程中按 `conversationId` 独立做增量流式词元采样并局部微组件重绘（分屏双会话互不串值、不卡界面），结束后自动无缝回落到 SQLite 精确值；
- **输入框内联 Gemini 5H & 周限额彩色进度条**：直接嵌在底栏 `tok/s` 右侧，悬停查看精确重置倒计时，点击立即刷新；
- **360° 仅外边框工作流光**：模型工作期间仅沿输入框完整外边框 2px 环绕发光，输入框内部 100% 干净不染色（支持 Gemini / 极光 / 缤纷 / 霓虹 / 主题色 / 随额度变化 6 套配色）；
- **左侧运行中任务醒目高亮**：正在执行的前后台会话在左侧栏自动呈现翡翠柔光圆角胶囊 + 绿标运行动画，任务结束立刻恢复原生配色；
- **上下文占用圆环**：紧凑显示当前上下文占用百分比与明细。

### 在本软件里能得到什么

- **「Antigravity 增强」页**：连接状态、当前会话实时统计、精简后的 **4 个核心功能开关** + **2 项语言/流光外观配置**，以及完全脱离上游更新的 **本地维护与免编译热覆盖目录（`scripts-override`）**；
- **「用量与费用」页（顶部 5 栏多页切换）**：支持按时间范围与账号筛选，顶部直接切换 **「用量概览（KPI + 模型健康分布）」「最近会话」「请求事件」「错误事件」「模型单价」** 5 个独立视图，所有明细均标明账号归属；
- **全维度分账号与 30 天可配置留存周期**：
  - 在 **「系统设置 → 日志与明细保留周期」** 可自定义 1 ~ 365 天（**默认 30 天**，提供 7 / 15 / 30 / 90 天预设与一键立即清理）；
  - 统一联动清理 **运行日志**（支持在「运行日志」页按账号筛选）、**按账号代理流量明细**（`traffic-history.json`，在「进程代理」页展示各账号保留期内累计流量）、**额度观测样本** 与 **用量看板统计窗口**；
- **账号管理页与全局联动**：账号卡片展示「满额估算」微标签；侧边栏与托盘同步展示增强实时状态灯与快捷重注入；切号时自动同步账号时间线。

### 自主维护与 AI 接管适配

增强脚本现已彻底脱离上游，作为本软件**完全独立的可定制模块**维护：
- **秒级热覆盖调试（免编译 C#）**：把修改后的脚本放到 `%APPDATA%\AntigravityAccountManager\enhancement\scripts-override\`（或在增强页点「热覆盖目录」），点击右上角 **「重新注入」** 即可 2 秒在当前 Antigravity 窗口生效；改坏点 **「恢复内置」** 立即回滚；
- **一键诊断与 AI 维护工具链**：仓库内置 [`scripts/adapt-antigravity.ps1`](scripts/adapt-antigravity.ps1)（支持 `-Check -WithStandIn` 无重启替身演练、`-Diagnose` 抓取 `/main.js` 逐条体检绑定特征、`-HotDeploy` 秒级热部署）以及 AI 专属维护技能 [`.agent/skills/maintain-enhancement/SKILL.md`](.agent/skills/maintain-enhancement/SKILL.md)。后续 Antigravity 升级或想自定义插件功能时，直接交给 AI 闭环维护即可。

### 需要知道的

- **参考费用不是账单**：按官方 API 单价在本地估算，只用来横向比较用量，订阅套餐实际不按这个计费。
- **统计全部在本机完成**：仅读取本机 Antigravity 会话记录，绝不上传任何对话或账号信息。
- **Antigravity 升级适配**：如遇官方客户端大版本升级导致绑定不兼容，增强页会明确提示且不影响账号与代理功能，直接让 AI 执行 `adapt-antigravity.ps1 -Diagnose` 与替身演练即可快速完成适配。

---

## 从源码构建与发布

### 环境要求
- **操作系统**：Windows 10 (1809+) / Windows 11 x64
- **SDK**：[.NET 8.0 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)

### 1. 准备 Netch 原生二进制组件
出于仓库体积与 GPLv3 合规要求，`Redirector.bin`、`nfapi.dll`、`nfdriver.sys` 三个原生二进制文件不直接入库。首次编译前请放入 [`src/assets/bin/`](src/assets/bin/README.md) 目录（编译时 MSBuild 会自动将其复制到输出目录 `bin\`）：

1. 下载 [netchx/netch v1.9.7 官方发布包 `Netch.7z`](https://github.com/netchx/netch/releases/download/1.9.7/Netch.7z)；
2. 解压后，将 `Netch/bin/` 目录下的 **`Redirector.bin`**、**`nfapi.dll`**、**`nfdriver.sys`** 复制到本仓库的 `src/assets/bin/` 目录下。

### 2. 编译、测试与单文件打包

```powershell
# 1. 编译 Release 版本
dotnet build src\AntigravityManager.sln -c Release
# 编译产物：src\AntigravityManager\bin\Release\net8.0-windows\AntigravityManager.exe

# 2. 运行全量自动化单元测试（共 266 项 xUnit 用例；其中 AntigravityManager.Tests 会在屏幕外
#    真实显示一次主窗口来量排版，所以需要有桌面会话，不能在无桌面的环境里跑）
dotnet test src\AntigravityManager.sln -c Release --no-build

# 3. 发布为独立单文件可执行程序（无需目标机器安装 .NET 运行时）
dotnet publish src\AntigravityManager\AntigravityManager.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

---

## 常见问题排查（FAQ）

<details>
<summary><b>Q1：打开 Antigravity 提示 <code>dial tcp: lookup oauth2.googleapis.com: no such host</code> 怎么办？</b></summary>

1. 进入 **「进程代理」** 页，确保已同时勾选 **「DNS 经代理远程解析」** 与 **「DNS 走 TCP/DoH 中转（兼容无 UDP 与 HTTP，推荐）」**；
2. 确保 **「拦截局域网流量」** 处于**关闭**状态；
3. 先启动进程代理（或通过本软件左下角的「快速启动」按钮由 2 秒预热守卫拉起客户端），不要在未开代理时提前打开客户端。
</details>

<details>
<summary><b>Q2：代理运行一段时间后如果上游节点闪断或出现「只有上传、没有下载」，需要手动关开代理吗？</b></summary>

不需要。请确保勾选了 **「断线自动重连」**：
- 内置看门狗每 8 秒会对 `netfilter2` 驱动、本地 `127.0.0.1` 中转桥和上游代理做端到端健康探活；
- 一旦检测到连续 2 个周期持续有上行请求（`↑ ≥ 1 KiB`）但下行恒为 `0 B`（`↓ = 0 B`），看门狗会自动执行完整的「释放中转桥与 `aio_free` → 内核排空 → 重新 `aio_init`」全量停启自愈。
</details>

<details>
<summary><b>Q3：账号数据与配置文件保存在哪里？如何开启便携模式（Portable Mode）？</b></summary>

- **默认路径**：`%APPDATA%\AntigravityAccountManager`（内含 `config.json`、`accounts/` 账号库、`logs/` 运行日志）；
- **便携模式**：在 `AntigravityManager.exe` 同级目录下新建一个名为 `portable.flag` 的空白文件并重启软件，所有配置与账号数据将自动保存在程序同级的 `data/` 文件夹内，方便放入 U 盘或随目录迁移。
</details>

<details>
<summary><b>Q4：增强页一直显示"等待 Antigravity"，或者 Antigravity 界面里没有出现增强效果？</b></summary>

- 增强只在 Antigravity **从本软件启动**时生效：请用左侧边栏或仪表盘的启动按钮打开它。如果它已经在运行，增强页会出现 **「重启 Antigravity 以启用」**；
- 增强页显示 **"与当前 Antigravity 不兼容"** 说明客户端升级后脚本需要重新适配，按 [`src/Core.Enhancement/Injection/README.md`](src/Core.Enhancement/Injection/README.md) 操作，期间账号与进程代理功能不受影响。想先确认新版本还兼不兼容，不必重启客户端，跑一次替身演练即可：`$env:AGY_STANDIN = "1"; dotnet test src\tests\Core.Enhancement.Tests --filter StandInRehearsalTests`；
- 页面里的 **Powertools 设置**与本软件增强页共用同一份设置，在任意一边修改都会同步。
</details>

---

## 项目结构

```text
AntigravityTool/
├── docs/
│   └── images/               # README 全界面脱敏预览截图
├── src/
│   ├── AntigravityManager/   # WPF 主程序（深浅双主题、仪表盘、账号管理、进程代理、Antigravity 增强、用量与费用、运行日志、系统设置、托盘与守卫弹窗）
│   ├── Core.Accounts/        # 账号领域层（OAuth 授权管线、v1internal 双池配额刷新、新老套餐代际分析引擎、全端无感切号与设备指纹）
│   ├── Core.Proxy/           # 进程代理层（aio_* P/Invoke、netfilter2 驱动服务、LocalSocks5RelayBridge 本地中转桥、DnsTcpResolver TCP/DoH 解析器、看门狗黑洞自愈状态机、按账号流量历史与实时统计）
│   ├── Core.Common/          # 公共基础层（三端客户端自动发现与缓存、配置原子读写、Protobuf 编解码、按天数滚动清理的结构化日志）
│   ├── Core.Enhancement/     # Antigravity 增强层（自研精简界面脚本与热覆盖、调试端口注入宿主、本地会话统计引擎、API 单价与额度容量估算）
│   ├── assets/bin/           # Netch v1.9.7 原生二进制放置目录（Redirector.bin / nfapi.dll / nfdriver.sys，不入库）
│   └── tests/                # xUnit 自动化单元测试套件（共 266 个用例；覆盖账号、代理、留存清理、增强、6 档 DPI 全子页排版与无重启替身演练）
└── README.md
```

---

## 开源协议与合规声明

- **Netch 原生组件（GPLv3）**：进程代理所使用的 `Redirector.bin`、`nfapi.dll`、`nfdriver.sys` 来自 [netchx/netch](https://github.com/netchx/netch)（遵循 **GPLv3** 协议）。分发本软件或其衍生版本时，必须以 GPLv3 兼容方式开源并提供显著的来源声明。
- **Antigravity-Manager 参考设计（CC BY-NC-SA 4.0）**：账号管理与切号逻辑参考自 [lbjlaq/Antigravity-Manager](https://github.com/lbjlaq/Antigravity-Manager)（遵循 `CC BY-NC-SA 4.0` 署名-非商业性使用-相同方式共享协议），**严禁将本项目用于任何闭源分发或商业售卖用途**。
- **agy-powertools 参考实现（MIT）**：「Antigravity 增强」早期参考了 [WhiteBr1ck/agy-powertools](https://github.com/WhiteBr1ck/agy-powertools)（遵循 **MIT** 协议），现已独立裁剪与二次开发，原许可证全文保留于 [`src/Core.Enhancement/Injection/LICENSE-agy-powertools.txt`](src/Core.Enhancement/Injection/LICENSE-agy-powertools.txt)。
- **隐私与免责声明**：本工具仅供个人学习与管理自有 Google Antigravity 账号使用。所有 OAuth Token、配额快照与设备指纹均保存在用户本地计算机磁盘，绝不上传至任何第三方服务器。
