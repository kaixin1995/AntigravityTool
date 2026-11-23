# Antigravity Account Manager

一个 .NET 8 WPF 桌面工具 = **Antigravity 账号管理（切号 / 额度查看）** + **Netch 式指定进程代理**。

- 账号逻辑移植自 [lbjlaq/Antigravity-Manager](https://github.com/lbjlaq/Antigravity-Manager)（界面观感亦参考之）
- 进程代理复用 [netchx/netch](https://github.com/netchx/netch) v1.9.7 的原生组件（`Redirector.bin` + `nfapi.dll` + `nfdriver.sys`）
- 明确不做：API 反代网关、模型映射、多协议节点（SS/VMess 等）

## 功能

| 模块 | 能力 |
|------|------|
| 仪表盘 | 账号池健康总览、Gemini / Claude&GPT 双算力池均值（周+5h 双桶，含木桶约束）、最优账号推荐与一键切号、客户端登录状态探测、代理状态与实时流量 |
| 账号管理 | OAuth 授权添加（个人 / GCP 企业客户端）、refresh token 批量导入、双桶配额进度条（weekly + 5h）、单号/全量刷新、状态徽章（正常/403/验证锁/封禁/OAuth 失效）、三目标切号（IDE / agy CLI / 经典款） |
| 进程代理 | netfilter2 驱动安装管理、一键启停、内置 Antigravity 进程规则组、SOCKS5 上游（含账密、连接测试）、DNS 防泄漏、ICMP 伪装、实时流量统计 |
| 设置 | 深浅主题、自动刷新、开机自启、自启代理、客户端路径、UA 指纹覆写（同源校验）、管理面走代理 |

## 构建

要求：Windows 10 1809+ / .NET 8 SDK (x64)

```powershell
cd src
dotnet build -c Release
# 产物：src\AntigravityManager\bin\Release\net8.0-windows\AntigravityManager.exe
# 单文件发布：
dotnet publish AntigravityManager\AntigravityManager.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

原生二进制（`Redirector.bin` / `nfapi.dll` / `nfdriver.sys`）不入库，构建时自动从
`src/assets/bin/` 复制到输出目录。重建方法见 [src/assets/bin/README.md](src/assets/bin/README.md)。

## 运行

程序**默认要求并以管理员身份运行**，三层保障：

1. exe 内嵌 `requireAdministrator` 清单——双击启动时 Windows 自动弹 UAC 提权；
2. 若通过命令行 / `dotnet run` / 第三方拉起等方式以普通权限启动，程序检测到后**自动发起 UAC 提权重启**；
3. UAC 被拒绝时程序明确退出（进程代理需要安装 netfilter2 驱动并拦截系统流量，降级运行无法工作）。

```
1. 运行 AntigravityManager.exe → UAC 选「是」
2. 「账号管理」→ 添加账号（OAuth 或 refresh token）
3. 「进程代理」→ 配置上游 SOCKS5 → 启动
4. 或直接在仪表盘一键切号
```

数据目录：`%APPDATA%\AntigravityAccountManager`（exe 旁放置 `portable.flag` 可切便携模式）

## 项目结构

```
src/
├── Core.Common/      配置 / 原子IO / Protobuf 编解码 / 日志 / 工具
├── Core.Proxy/       aio_* P/Invoke / netfilter2 驱动管理 / 规则引擎 / 启停状态机 / 流量统计
├── Core.Accounts/    账号模型与存储 / OAuth / 配额管线(v1internal) / 切号引擎(vscdb+Keyring+指纹)
├── AntigravityManager/ WPF 界面（深浅主题 / 仪表盘 / 账号 / 代理 / 日志 / 设置 / 托盘 / 对话框）
├── assets/bin/         netch 原生组件（不入库）
└── tests/              xUnit 单元测试（81 个）
```

## 测试

```powershell
cd src && dotnet test
```

## 授权合规（重要）

- netch 原生组件为 **GPLv3**：分发本软件即需以 GPL 兼容方式开源并提供来源声明
- Antigravity-Manager 为 **CC BY-NC-SA 4.0**：仅参考其设计，禁止闭源商用
- 内置 OAuth client_id/secret 来自 AM 硬编码（Google 官方客户端凭据），风险自担

## 已知限制

- 进程代理按**进程路径**过滤，不支持按 IP 段绕过（Redirector 能力边界）
- 上游仅支持 SOCKS5（含用户名/密码认证）
- 封禁探测（generateContent 探针）为 v2 计划，当前 403 仅做展示级分类
