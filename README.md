# Antigravity Account Manager

<p align="left">
  <img src="https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?logo=dotnet" alt=".NET 8 WPF"/>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?logo=windows" alt="Windows x64"/>
  <img src="https://img.shields.io/badge/Driver-netfilter2%20(WFP)-10B981" alt="netfilter2"/>
  <img src="https://img.shields.io/badge/License-GPLv3%20%2F%20CC%20BY--NC--SA%204.0-F59E0B" alt="License"/>
</p>

一个专为 **Google Antigravity**（Desktop / IDE / `agy` CLI）打造的 Windows 原生 `.NET 8 WPF` 桌面管理工具，将 **「多账号配额监控 + 新老模型套餐代际识别 + 一键全端无感切号」** 与 **「基于 `netfilter2` 内核驱动的进程级透明代理（支持 SOCKS5 / HTTP 上游 & 免 UDP 的 TCP/DoH DNS 中转）」** 合二为一。

---

## 界面预览

![Antigravity Account Manager 账号管理与配额总览](docs/images/accounts-preview.jpg)

---

## 参考与致谢（Acknowledgements）

站在巨人的肩膀上，本项目核心设计参考并复用了以下优秀开源项目，特此致谢：

1. **[lbjlaq/Antigravity-Manager](https://github.com/lbjlaq/Antigravity-Manager)**（`CC BY-NC-SA 4.0`）
   - 移植并演进了其 Google OAuth 多客户端授权管线、`cloudcode-pa.googleapis.com/v1internal` 配额拉取、跨客户端（`state.vscdb` / Keyring / `storage.json` 设备指纹）切号逻辑，界面视觉风格亦参考其现代化卡片布局。
2. **[netchx/netch](https://github.com/netchx/netch)**（`GPLv3`，v1.9.7）
   - 进程透明代理层复用了 Netch v1.9.7 的原生二进制组件（`Redirector.bin` + `nfapi.dll` + `nfdriver.sys` `netfilter2` WFP 内核驱动），并在 C# 托管层在其之上扩展了**内置 SOCKS5 中转桥（`LocalSocks5RelayBridge`）**与**纯 TCP / DoH DNS 解析器（`DnsTcpResolver`）**，彻底解决无 UDP 代理节点与 HTTP 代理节点的兼容性问题。

> **定位边界**：本项目专注于**本地客户端账号切换、模型配额监控与进程级透明代理**，明确不做 API 反代网关、模型路由映射或多协议节点订阅管理（SS / VMess / VLESS 等请交由您的上游客户端处理）。

---

## 核心特性

### 1. 新老模型套餐代际识别 & 统一双池配额监控
- **新老套餐代际精准识别（`✦ 新模型` vs `旧模型`）**：
  - 即便同样是 `PRO`（`g1-pro-tier`）或 `FREE`（`standard-tier`）账号，开放的模型阵容也存在代际差异。程序自动分析 `fetchAvailableModels` 与 `QuotaGroups`：
    - **`✦ 新模型`**：已解锁 **Gemini 4 系列**（`Carbon`、`Argon`、`Neon`、`Hydrogen`、`Orchestrator`）或 **Claude 5.x 系列**（`Claude Opus 5.5`、`Claude Sonnet 5.5`），醒目展示 **`✦ Carbon · G4`** / **`✦ Hydrogen`** / **`Claude 5.5`** / **`GPT-120B`** 能力徽章；
    - **`旧模型`**：仅包含上一代基础模型（`Gemini 3.8 Flash`、`Gemini 3.5 Flash Lite`、`Claude 4.6`、`GPT-OSS 120B`），标注 **`旧模型`** 与 **`Gemini 3.8`** 徽章。
  - 支持在账号管理页按 **`✦ 新模型`** / **`旧模型`** / **`ULTRA`** / **`PRO`** / **`FREE`** 一键筛选。
- **适配 Google 最新统一双池配额（5H + 周配额 2×2 矩阵）**：
  - 全面适配 Google 将 `Gemini 4 Carbon / Argon / Neon / Hydrogen / 3.8 Flash` 合并至统一 `Gemini Models` 配额池的新政；
  - 在**仪表盘（首页）**与**账号管理卡片**同步呈现 **`Gemini 4 / 3.8`** 与 **`Claude 5.5 / GPT`** 的 **5 小时窗口（5H）** + **7 天周配额** 进度条、百分比与精确到分钟的重置倒计时。
- **高效并行刷新与智能容错**：
  - 顶栏支持 `关闭 / 3 分钟 / 5 分钟 / 10 分钟 / 30 分钟` 一键切换后台自动刷新频率；
  - `fetchAvailableModels` 与 `retrieveUserQuotaSummary` 并行请求，自动处理 `401` Token 静默续期重试、`429` 历史缓存保底，并精准区分临时验证锁（`VALIDATION_REQUIRED`）与永久 `403` 权限受限。

### 2. 一键全端无感切号 & 代理预热启动守卫
- **三端自动发现与同步切号**：
  - 自动探测本机已安装的 **Antigravity Desktop**、**Antigravity IDE** 与 **Google Antigravity CLI (`agy`)**（未安装的客户端自动跳过并置灰，绝不误读共享凭据库）；
  - 点击「切换账号」或仪表盘「一键切换账号」时，**仅关闭当前正在运行的客户端及其子进程树（`language_server.exe` / `agy.exe`）**，原子写入 `state.vscdb`、Keyring、OAuth 凭据与绑定的独立设备指纹（`machineId` / `devDeviceId` / `sqmId`），完成杀后二次补写校验后**自动重新拉起原先运行中的客户端**。
- **最优账号智能推荐**：
  - 仪表盘综合评估套餐权重（`ULTRA > PRO > FREE`）、**`✦ 新模型` 代际优先加分**、**5H 实时余量（60% 权重）+ 周配额余量（40% 权重）**、自定义优先级与 LRU 最近使用时间，自动推荐当前最健康的账号。
- **进程代理启动守卫（含 2 秒驱动通道预热）**：
  - 从侧边栏或仪表盘点击「桌面版 / IDE / CLI」快速启动时，若检测到进程代理尚未开启，自动弹出深浅主题自适应的**代理启动守卫弹窗**；
  - 选择「先启动代理再打开程序」后，内置 **2.0 秒驱动与本地 DNS 中转通道预热进度条**，确保客户端首屏启动即可顺利通过 `oauth2.googleapis.com` 与 `loadCodeAssist` 模型加载。

### 3. 内核级进程透明代理（免上游 UDP · 兼容 SOCKS5 & HTTP · 断线自愈）
- **内置 `UDP → TCP/DoH` DNS 中转桥（100% 摆脱上游 UDP 依赖）**：
  - 许多机场节点、软路由或 HTTP 代理不支持 SOCKS5 `UDP ASSOCIATE`，传统进程代理开启远程 DNS 后极易报 `dial tcp: lookup oauth2.googleapis.com: no such host`；
  - 开启 **「DNS 走 TCP/DoH 中转（兼容无 UDP 与 HTTP，推荐）」** 后，内置 `LocalSocks5RelayBridge` 在本地 `127.0.0.1` 终结 `Redirector.bin` 的 `CMD=0x03` UDP DNS 请求，由 `DnsTcpResolver` 经上游代理走**纯 TCP DNS（`1.1.1.1:53` / `8.8.8.8:53`）或纯 IP DoH（`https://1.1.1.1/dns-query` TCP 443）**完成解析并原样回填；
  - 内置 **`TCP:53` 单飞探测锁**（防止多路并发同时卡在不可用的 53 端口）、**12 路并发门控**、**5 分钟内存 TTL 缓存**以及 **60 分钟 `Stale-If-Error` 历史缓存兜底**。
- **原生支持 SOCKS5 与 HTTP 上游代理**：
  - 上游协议支持一键切换 **SOCKS5** 或 **HTTP**（含用户名/密码认证），选择 HTTP 时自动启用内置 `SOCKS5 → HTTP CONNECT` 透明中转桥并正确处理 TCP 半关闭。
- **本程序自身三态代理（应用层独立控制 + 内核防回环）**：
  - 本程序自身的 OAuth 登录、Token 刷新与配额拉取可独立选择 **「跟随系统 / 上游代理 / 强制直连」**，无需启动内核进程代理即可直接走上游代理刷新配额；启动进程代理时内核层自动 Bypass 本程序自身进程防止回环死锁。
- **全链路看门狗与「有上行无下行黑洞」自动重启自愈**：
  - 周期性探活 `netfilter2` 驱动服务、本地中转桥握手与上游代理连通性，监听系统休眠唤醒与网络变更（含 6 秒防抖）；
  - 当检测到连续周期**仅有上传流量（`↑ > 0`）但下载恒为 `0 B`（`↓ = 0`）**的假死黑洞时，看门狗自动执行完整的「停止中转桥与 `aio_free` → 内核排空 → 重新 `aio_init`」全量自愈恢复，无需手动关开代理。

---

## 功能模块一览

| 模块 | 核心能力 |
| :--- | :--- |
| **仪表盘** | 账号底座统计（健康 / 异常 / `✦ 新模型` 数量）、Gemini 与 Claude & GPT 双算力池（**5H 窗口均值 + 加权周配额均值双进度条**）、最优账号推荐（含 2×2 实时配额矩阵与一键切号）、进程代理实况与速率、三端客户端状态（含 2×2 配额进度条）与快捷启动 |
| **账号管理** | Google OAuth 授权登录（支持默认客户端与 GCP 企业客户端 + 手动粘贴回调 URL 容错）、Refresh Token / JSON 批量导入与备份导出、`✦ 新模型` / `旧模型` 代际标签与模型能力徽章、2×2 统一双池配额进度条与倒计时、账号详情（模型级明细 + 独立设备指纹捕获/生成）、虚拟化流畅列表 |
| **进程代理** | Antigravity Desktop / CLI 独立代理开关与路径自动扫描、本程序自身三态出站代理（含 Google OAuth 连通性测试）、SOCKS5 / HTTP 上游配置与握手/UDP 能力探测、DNS 远程解析与 TCP/DoH 免 UDP 中转、断线自动重连、自定义正则规则组（Handle / Bypass）、`netfilter2` 驱动管理 |
| **运行日志** | 实时结构化日志流、按级别（ALL / INF / WRN / ERR）与关键词过滤、一键复制与打开日志目录 |
| **系统设置** | 深色 / 浅色双主题实时切换、后台自动刷新开关与并发/滑动延迟配置、开机自启与静默入托盘、启动时自动开启进程代理、三端客户端路径手动覆盖、自定义 User-Agent 指纹覆写（含同源安全校验） |

---

## 构建与发布

### 环境要求
- **操作系统**：Windows 10 (1809+) / Windows 11 x64
- **编译工具**：[.NET 8.0 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)

### 1. 准备原生二进制组件
出于体积与 GPLv3 规范考量，Netch 原生二进制文件（`Redirector.bin` / `nfapi.dll` / `nfdriver.sys`）不直接入库。首次构建前请将其放入 `src/assets/bin/` 目录（构建时会自动复制到输出目录 `bin\`）：

1. 前往 [netchx/netch v1.9.7 Releases](https://github.com/netchx/netch/releases/tag/1.9.7) 下载 `Netch.7z`；
2. 解压后将 `Netch/bin/` 下的 `Redirector.bin`、`nfapi.dll`、`nfdriver.sys` 三个文件复制到本仓库的 [`src/assets/bin/`](src/assets/bin/README.md) 目录。

### 2. 编译与单元测试

```powershell
# 1. 编译 Release 版本
dotnet build src\AntigravityManager.sln -c Release
# 输出路径：src\AntigravityManager\bin\Release\net8.0-windows\AntigravityManager.exe

# 2. 运行全量 xUnit 单元测试（共 116 项测试）
dotnet test src\AntigravityManager.sln -c Release --no-build

# 3. 单文件自包含发布（win-x64）
dotnet publish src\AntigravityManager\AntigravityManager.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

---

## 快速使用指南

程序**默认要求并以管理员权限运行**（安装 `netfilter2` 内核驱动与拦截指定进程流量必须提权，程序内置 `requireAdministrator` 清单与启动自检提权）：

1. **启动程序**：双击运行 `AntigravityManager.exe`，在 Windows UAC 提示中选择「是」；
2. **配置上游代理**：
   - 进入 **「进程代理」** 页，填写您的上游 **SOCKS5** 或 **HTTP** 代理地址与端口（如 `127.0.0.1:10808` 或局域网代理），点击「测试上游代理」确认握手成功；
   - 建议保持勾选 **「断线自动重连」**、**「DNS 经代理远程解析」** 与 **「DNS 走 TCP/DoH 中转（兼容无 UDP 与 HTTP，推荐）」**；
   - 若本机直连无法访问 Google OAuth，可在「本程序自身」卡片中切换为 **「上游代理」**，并点击「测试 Google 连通性」。
3. **添加与管理账号**：
   - 进入 **「账号管理」** 页，点击「＋ 添加账号」（通过浏览器完成 Google OAuth 授权）或「批量导入」（粘贴 Refresh Token 或备份 JSON）；
   - 查看各账号的 **`✦ 新模型` / `旧模型`** 代际标签、**5H 与周配额双池进度条**，点击「切换账号」即可一键同步至本机所有已安装的 Antigravity 客户端。
4. **开启代理并启动客户端**：
   - 在「进程代理」或「仪表盘」点击 **「启动代理」**（或直接点击左下角「快速启动：桌面版 / IDE / CLI」，由代理守卫自动开启代理并预热 2 秒后拉起客户端）。

> **数据与日志存储位置**：默认位于 `%APPDATA%\AntigravityAccountManager`（包含 `config.json`、`accounts/`、`logs/`）。若在 `AntigravityManager.exe` 同级目录新建空白文件 `portable.flag`，即可切换为**便携模式**（数据保存在程序目录 `data/` 下）。

---

## 项目结构

```text
AntigravityTool/
├── docs/
│   └── images/               # README 预览截图
├── src/
│   ├── AntigravityManager/   # WPF 主程序（深浅双主题、仪表盘、账号管理、进程代理、运行日志、系统设置、托盘与对话框）
│   ├── Core.Accounts/        # 账号领域层（OAuth 授权管线、v1internal 双池配额刷新、新老套餐代际分析引擎、全端无感切号与设备指纹）
│   ├── Core.Proxy/           # 进程代理层（aio_* P/Invoke、netfilter2 驱动服务、LocalSocks5RelayBridge 本地中转桥、DnsTcpResolver TCP/DoH 解析器、看门狗自愈状态机、实时流量统计）
│   ├── Core.Common/          # 公共基础层（客户端自动发现、配置原子读写、Protobuf 编解码、结构化日志）
│   ├── assets/bin/           # Netch v1.9.7 原生二进制放置目录（Redirector.bin / nfapi.dll / nfdriver.sys，不入库）
│   └── tests/                # xUnit 自动化单元测试套件（Core.Common.Tests / Core.Accounts.Tests / Core.Proxy.Tests，共 116 个用例）
└── README.md
```

---

## 开源协议与合规声明（License & Compliance）

- **Netch 原生组件（GPLv3）**：进程代理所使用的 `Redirector.bin`、`nfapi.dll`、`nfdriver.sys` 来自 [netchx/netch](https://github.com/netchx/netch)（GPLv3）。分发本软件或其衍生版本时，必须遵循 **GPLv3** 协议开源并提供显著的来源声明。
- **Antigravity-Manager 参考设计（CC BY-NC-SA 4.0）**：账号管理与切号逻辑参考自 [lbjlaq/Antigravity-Manager](https://github.com/lbjlaq/Antigravity-Manager)（遵循 `CC BY-NC-SA 4.0` 署名-非商业性使用-相同方式共享协议），**严禁将本项目用于任何闭源分发或商业售卖用途**。
- **免责声明**：本工具仅供个人学习与管理自有 Google Antigravity 账号使用，所有 Token 与设备指纹均保存在用户本地磁盘，不会上传至任何第三方服务器。使用内置 Google 官方客户端 OAuth 凭据所产生的任何账号风险由使用者自行承担。
