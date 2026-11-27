---
name: maintain-enhancement
description: 维护、升级适配与自定义开发本项目内置的 Antigravity 增强插件（src/Core.Enhancement/Injection/）。当用户要求“Antigravity 升级了，帮我适配增强插件”、“帮我裁剪/新增/修改 Antigravity 界面增强功能”或排查脚本不兼容时使用。
---

# Antigravity 增强插件自主维护与定制技能

本项目的「Antigravity 增强」模块是**完全自有、可自由裁剪和二次开发**的内嵌功能（最初借鉴 `WhiteBr1ck/agy-powertools`，MIT 许可，已深度融合进 `Antigravity Account Manager`）。

你不需要把维护权交给上游，也不必受限于“和上游一模一样”。本技能指导你如何高效地：
1. **在 Antigravity 升级后快速诊断并自主适配**；
2. **按用户偏好自由删减、修改或新增界面功能**；
3. **利用「热覆盖目录」实现免重编译 2 秒实时调试**。

---

## 一、核心代码地图

| 文件 / 目录 | 职责 | 什么时候改它 |
| :--- | :--- | :--- |
| `src/Core.Enhancement/Injection/native-bindings.js` | **77 行核心适配层**：按源码特征从客户端页面查找 31 个内部 React / Redux / Protobuf 对象 | **Antigravity 升级报不兼容时 90% 只需改这里** |
| `src/Core.Enhancement/Injection/native-client.js` | 包装客户端实时状态（上下文、执行流、发送消息、会话分支等） | 客户端内部状态结构变化，或自定义状态读取逻辑 |
| `src/Core.Enhancement/Injection/native-ui.js` | 注入界面主体（输入框圆环、速度、光环、流光、消息编辑、与宿主 RPC 通信） | 增删改输入框周边控件、快捷键、流光样式 |
| `src/Core.Enhancement/Injection/native-panels.js` | 右侧面板（阶段汇报、任务清单、轮次大纲）与侧栏 Powertools 管理页 | 裁剪不喜欢的上游设置项（如隐藏已停用的多账号/代理区块）或加自定义面板 |
| `src/Core.Enhancement/Injection/native-i18n.js` / `zh-tw.mjs` | 界面中文化词典与简繁转换 | 补全英文残留翻译或微调中文文案 |
| `src/Core.Enhancement/Injection/InjectionBundle.cs` | 把 11 个脚本按顺序拼接，并支持读取 `scripts-override/` 热覆盖目录 | 修改了版本号 `Version` 或增删了脚本文件/别名时 |
| `src/Core.Enhancement/Rpc/EnhancementRpcDispatcher.cs` | C# 宿主侧 RPC 应答（会话状态、看板、单价、额度估算、文件右键等） | 新增前端需要调用的本地 C# 能力时 |
| `src/AntigravityManager/ViewModels/EnhancementViewModel.cs` & `Views/EnhancementView.xaml` | WPF 桌面端「Antigravity 增强」设置与状态页 | 新增可开关的自定义功能时同步加上桌面端开关 |

> **关键约束**：
> - `InjectionBundle.Version` 必须与 `native-client.js`、`native-ui.js` 中的 `const version = '...'` 保持一致（`InjectionBundleTests` 会自动校验）。
> - 修改脚本后必须保持 **LF 换行**（目录已有 `.gitattributes` 约束）。
> - 修改 WPF 界面时必须保持窗口最小尺寸 `1040×680` 且 100%–225% DPI 排版测试通过（`dotnet test src\tests\AntigravityManager.Tests`）。

---

## 二、秒级热调试闭环（免重新编译 C#，免重启 Antigravity）

软件支持运行时热覆盖目录：`%APPDATA%\AntigravityAccountManager\enhancement\scripts-override\`。

开发或适配脚本时的最快迭代循环：
1. 直接编辑仓库内的 `src/Core.Enhancement/Injection/<脚本文件>`；
2. 一行命令热部署到运行目录（自动转 LF）：
   ```powershell
   .\scripts\adapt-antigravity.ps1 -HotDeploy -File native-ui.js
   # 或一次性部署全部 11 个脚本
   .\scripts\adapt-antigravity.ps1 -HotDeploy
   ```
3. 让用户在软件「Antigravity 增强」页点击右上角 **「重新注入」**（约 2 秒直接在已打开的 Antigravity 窗口生效，无需重新编译 exe，也不中断会话）；
4. 验收满意后，执行 `.\scripts\adapt-antigravity.ps1 -ClearHotDeploy` 清空热覆盖，再跑测试与编译提交进仓库。

---

## 三、场景 SOP 1：Antigravity 升级导致不兼容（自主适配 5 步走）

当增强页提示 `Antigravity compatibility: <缺失键名>` 或界面控件消失时：

1. **先跑无重启体检 + 静态签名诊断**：
   ```powershell
   # 不重启客户端，先用替身演练确认是否真的不兼容
   .\scripts\adapt-antigravity.ps1 -Check -WithStandIn

   # 如果 Antigravity 已带调试端口运行，导出 /main.js 并扫描全部绑定特征
   .\scripts\adapt-antigravity.ps1 -Diagnose
   ```
2. **可选参考上游（绝不覆盖自定义改动）**：
   ```powershell
   .\scripts\adapt-antigravity.ps1 -DiffUpstream -File native-bindings.js
   ```
   如果上游恰好已经适配了新版，直接看 diff 借鉴其新的特征串即可；如果上游还没适配，继续第 3 步自己修。
3. **根据 `.local/main-js-<版本>.js` 定位新特征**：
   - 查看报错里缺失的绑定名（例如 `UP`、`XP`、`resolve`、`segment` 等）；
   - 在导出的 `.local/main-js-<版本>.js` 中搜索旧特征里的稳定锚点（如 `aria-describedby`、`onRestoreClick:`、`CascadeConfigSchema` 等），对比压缩代码里哪个字段名或条件变了；
   - 更新 `src/Core.Enhancement/Injection/native-bindings.js` 中对应的 `find(...)` 判断条件。
4. **语法 + 替身 + 热覆盖验证**：
   ```powershell
   .\scripts\adapt-antigravity.ps1 -Check -WithStandIn
   .\scripts\adapt-antigravity.ps1 -HotDeploy -File native-bindings.js
   ```
5. **收尾提交**：
   - 更新 `src/Core.Enhancement/Injection/README.md` 中的实测版本记录；
   - 跑全量测试 `dotnet test src\AntigravityManager.sln -c Release`；
   - 清理 `.local/` 中含隐私的临时截图（`.local/` 已 gitignore，绝不入库）。

---

## 四、场景 SOP 2：按用户偏好自由定制 / 裁剪功能

当用户说“我不想要 XX 功能”或“帮我在 Antigravity 里加一个 YY 功能”时：

1. **裁剪/隐藏界面元素**：
   - 直接修改 `native-panels.js`（管理页/侧栏面板）或 `native-ui.js`（输入框周边控件），无需顾虑与上游字节一致；
   - 注意同步在 `InjectionBundleTests.cs` 中确认 `NativeSource_is_syntactically_valid_javascript`（`node --check`）仍然通过；
   - 仅当修改了 `native-client.js` / `native-ui.js` 里的版本号时，同步更新 `InjectionBundle.Version`。
2. **新增需要本地能力的自定义功能**：
   - 前端通过 `globalThis.__agyPowertoolsHost(JSON.stringify({ id, method: 'custom.xxx', ... }))` 调用宿主；
   - 在 `EnhancementRpcDispatcher.cs` 的 `HandleAsync` `switch` 中新增对应 `case` 并始终返回 `JsonObject`；
   - 若需要新增设置开关：在 `EnhancementSettings.cs` 加属性和 `IsValid` 校验 → 在 `EnhancementViewModel.cs` 的 `Features` 集合里加一项 → 在 `EnhancementAppTests.cs` 更新数量断言并跑全量排版测试。
3. **验证原则**：
   - 每次改动脚本必跑 `dotnet test src\tests\Core.Enhancement.Tests -c Release`（自动做 `node --check` 语法检查）；
   - 每次改动 C# 缓存/看板接口必测**连续调用三次**（防止 JSON 节点父引用复写崩溃）；
   - 每次改动 WPF 界面必跑 `dotnet test src\tests\AntigravityManager.Tests -c Release`（覆盖 100%–225% 缩放与 `1040×680` 最小窗口排版）。
