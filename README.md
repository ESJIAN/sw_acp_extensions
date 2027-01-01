# SOLIDWORKS ACP CLI Agent Sidebar

[![Version](https://img.shields.io/badge/version-v1.0.7.0-blue.svg)](#版本演进摘要)
[![Platform](https://img.shields.io/badge/platform-Windows%20x64-lightgrey.svg)](#环境要求)
[![Runtime](https://img.shields.io/badge/.NET%20Framework-4.8-512BD4.svg)](#环境要求)
[![Protocol](https://img.shields.io/badge/protocol-ACP%20v1%20(JSON--RPC%202.0)-0A7EA4.svg)](#核心特性)

基于 **`.NET Framework 4.8` + `WebView2`** 的原生 **SOLIDWORKS 任务窗格（Task Pane）COM 插件** 与进程内高速命名管道操作引擎（`sw-cli.exe`）。

无需在插件内硬编码模型推理，即可将本机任意兼容 **Agent Client Protocol (ACP v1, JSON-RPC 2.0 over stdio)** 的外部 CLI Agent —— **Antigravity CLI (`agy acp`)**、**Codex CLI (`codex-acp`)**、**Claude Code (`claude-code-acp`)**、**CodeBuddy ACP**、**Gemini CLI (`--experimental-acp`)**、**OpenCode CLI (`opencode acp`)** 及自定义外部 ACP CLI —— 直接请进 SOLIDWORKS 右侧边栏，实时捕获装配体/零件/草图选中特征的几何上下文，并通过进程内 STA 管道闭环驱动建模、装配与几何核验。

---

## 目录

- [核心特性](#核心特性)
- [架构概览](#架构概览)
- [目录结构](#目录结构)
- [环境要求与快速开始](#环境要求与快速开始)
- [常见外部 ACP CLI 配置参考](#常见外部-acp-cli-配置参考)
- [`sw-cli.exe` 常用命令与运行约束](#sw-cliexe-常用命令与运行约束)
- [自动化测试与发布打包](#自动化测试与发布打包)
- [性能与诊断说明](#性能与诊断说明)
- [版本演进摘要](#版本演进摘要)

---

## 核心特性

### 1. ACP Workbench UI v1.0 离线静态前端架构
- 模块化解耦于 [`src/SolidWorksAcpAddin/UI/web/`](src/SolidWorksAcpAddin/UI/web/)（`index.html` / `tokens.css` / `styles.css` / `icons.js` / `markdown.js` / `choices.js` / `app.js`），编译期自动内联打包并嵌入 DLL 清单资源，**零外部网络依赖**。
- 支持 **深色 / 浅色 / 跟随系统** 三主题切换（消除启动闪白，CSS **零硬编码 Hex 色值**）。
- 内置右侧**轮次导航栏**、**智能滚动锁**、离线 **GFM + MathML** 公式流式增量渲染（长公式与历史段落缓存复用）。
- 底部支持按**零件/文档级隔离**的 Obsidian 风格会话标签与分组管理，实时跟随或独立回溯历史会话。

### 2. 多模态与三维工程上下文输入
- **`@` 选中特征 / 文档上下文胶囊**：
  - 订阅 `NewSelectionNotify` / `ClearSelectionsNotify` 实时跟随（或手动点击 **`抓取选中`**），提取特征、子草图控制尺寸（自动换算为 `mm` / `deg`）、面（面积、法向量、曲面类型、包围盒）、边（长度、端点坐标）、装配组件（路径、配置、原点坐标）与持久引用 `PersistReference`（点击胶囊可在视口中一键高亮反选）。
  - 自动同步多选时，仅前 4 项提取详细特征/面/边/组件几何（后续简化项标记 `geometry.detailsOmitted`），超过 4 项跳过整组慢速 `IMeasure`，避免卡顿；手动刷新或调用 `get_selection` 仍可获取完整详情。
  - 输入栏支持 `@` 搜索引用与胶囊增删；若外部 CLI 声明 `promptCapabilities.embeddedContext`，则以原生 ACP `EmbeddedResource` 投递，否则自动回退为 `<solidworks_selection>` 结构化块。
- **`/` Agent Skills 与快捷命令**：
  - 按当前 Agent 自动扫描本机 `SKILL.md` 技能与运行时命令，带 **30 秒**目录级与 CLI 路径 TTL 缓存；输入 `/refresh-skills` 可强制重新扫描。
- **粘贴网页长链自动折叠（`v1.0.1.0`）**：
  - 粘贴网页链接时自动异步解析标题并折叠为缩写上下文块，发送时无损附带完整 `web_links`。
- **剪贴板粘贴图片、拖拽附图与画廊预览（`v1.0.6.0`）**：
  - 支持在输入框直接 `Ctrl+V` 粘贴截图、从资源管理器复制图片文件粘贴，或拖拽图片进入输入区（每轮最多 **6 张**，长边自动缩放压缩至 `1920px` 以内）。
  - 支持全屏 **Lightbox** 放大查看、仅发送图片、聊天内嵌双列缩略图网格与可点击本地文件芯片。
  - 图片持久化保存于 `%APPDATA%\SolidWorksAcpAddin\attachments`，会话仅记录引用；支持原生 ACP `image` 内容块直传，不支持图片的代理自动回退传递本地文件路径（清理该目录将导致历史图片无法打开）。

### 3. 运行中发送模式（队列 / 打断）与停止中断控制（`v1.0.5.0`）
- Agent 运行期间输入框**不锁定**，底栏可一键切换：
  - **队列模式（FIFO）**：新消息排队等待当前回合完成后自动按序排空发送。
  - **打断模式**：发送 `session/cancel` 自动解锁挂起的权限审批，配合 **4 秒超时防死锁兜底**并立即发送新消息（支持 **`Alt+Enter`** 临时反选当前模式）。
- 可见待发队列栏支持：**立即插队打断**、**移回输入框重新编辑**（完整还原文字与所有 `@` / 网页 / 图片附件）、**删除**；手动点击 **停止** 会自动暂停队列，防止误发。

### 4. 交互式询问方案选择卡片（`v1.0.2.0`）
- 自动识别 `acp-choices` JSON 代码块、`ask_question` 工具调用及回复末尾的 2–6 项 Markdown 多方案列表，渲染为交互式卡片。
- 支持**单选 / 多选 / 补充说明**一键回传并保留已提交状态，也可填入输入框后继续追加 `@` 引用或 `/` 技能。

### 5. 高效率闭环几何核验与 `2×2` 紧凑拼图预览（`VerificationModule` + `sw-cli`）
- **`verify`**：特征重建报错、过定义/欠定义配合健康度检查（零件支持 `--include-mass false` 跳过质量计算）。
- **`interference`**：精确体积干涉检测。
- **`clearance`**：组件最小净空与传感器光学扫描平面 `RayIntersections` 射线遮挡检测。
- **`snapshot` / `diff`**：建模前后结构化增量对比。
- **`preview-grid`**：生成 `960×540` 四视角紧凑 JPEG 拼图，大幅降低界面截图耗时与多模态 Token 消耗。

### 6. 进程内高速命名管道、可信文本宏与脱敏遥测（`v1.0.3.0`–`v1.0.6.0`）
- **命名管道桥接（`\\.\pipe\SolidWorksAcpCommandBridge`）**：STA 线程安全调度，避免外部 COM 反复封送开销。
- **超时快速失败与防重放**：`status` / `ping` 等待上限 **5 秒**，`verify` / `get_selection` 等待上限 **30 秒**；已发送但未收到结果的请求**不会**经 COM 自动重放，回退结果附带 `fallbackReason`。
- **可信文本宏检查（`run_macro_checked`）**：支持 `.swb` / `.bas` / `.txt` 严格 UTF-8 或 GBK 编码安全转换临时副本执行，并按独立日志文件采集本轮输出。
- **脱敏操作遥测**：ACP 回合、工具调用与管道操作异步记录至 `logs/usage-ops.jsonl`（未定位解决方案目录时写入 `%LOCALAPPDATA%\SolidWorksAcpAddin\logs`），超过 **2 MiB** 自动轮换为 `usage-ops.prev.jsonl`；自动脱敏常见密钥及 Bearer 令牌。

### 7. 标准 ACP 协议宿主与外部 MCP 透传
- 完整实现 `initialize` → `session/new` → `session/prompt` → `session/cancel` / `session/set_mode`。
- 实时渲染流式思考（`agent_thought_chunk`）、流式回复（`agent_message_chunk`）、执行计划（`plan`）、工具调用状态卡片（`tool_call` / `tool_call_update`）及交互式权限审批（`session/request_permission`：允许本次 / 始终允许 / 拒绝）。
- 在右上角 **⚙ 设置** 中可直接粘贴 Claude Desktop / Cursor 风格的 `{ "mcpServers": { ... } }` 或标准 ACP 数组配置，建立会话时自动注入外部 CLI Agent。
- 自动处理 Windows `.cmd` / `.bat` / `.exe` 子进程无 BOM UTF-8 通信与进程树清理。

---

## 架构概览

```mermaid
flowchart LR
  subgraph SW["SOLIDWORKS 进程 (STA)"]
    Addin["SolidWorksAcpAddin.dll<br/>Taskpane + WebView2 宿主"]
    UI["离线单文件 UI<br/>(UI/web/* 内嵌资源)"]
    Pipe["命名管道服务<br/>SolidWorksAcpCommandBridge"]
    Engine["SolidWorksOperationsEngine<br/>11 个强类型操作模块"]
    Verify["VerificationModule<br/>verify / clearance / preview-grid"]
    Addin --- UI
    Addin --- Pipe
    Pipe --> Engine
    Engine --- Verify
  end

  subgraph External["外部进程"]
    Agent["ACP CLI Agent<br/>(agy / codex / claude / gemini / opencode)"]
    Cli["sw-cli.exe<br/>(命名管道优先, COM 回退)"]
  end

  Addin <-->|"ACP v1<br/>JSON-RPC 2.0 over stdio"| Agent
  Agent -->|"Skills / Shell"| Cli
  Cli -->|"高速 STA 通道"| Pipe
  Cli -.->|"管道不可用或未知操作时回退"| Engine
```

---

## 目录结构

```text
sw_acp_extensions/
├── manifest.json                         # 插件版本与 CLI 能力清单 (v1.0.7.0)
├── PERFORMANCE-1.0.4.md                  # 1.0.4.0 性能复查与现场实测基线记录
├── SolidWorksAcpAddin.sln                # Visual Studio 解决方案
├── src/SolidWorksAcpAddin/
│   ├── SwAcpAddin.cs                     # SOLIDWORKS COM 插件入口与任务窗格注册
│   ├── Properties/AssemblyInfo.cs        # 程序集版本信息 (1.0.7.0)
│   ├── Config/                           # 配置持久化与会话记忆存储
│   ├── Acp/                              # ACP 客户端会话、模型定义、Skill 发现与脱敏遥测
│   │   ├── AcpClientSession.cs
│   │   ├── AcpModels.cs
│   │   ├── SkillDiscoveryService.cs
│   │   ├── UsageTelemetryLogger.cs
│   │   └── JsonHelper.cs
│   ├── SolidWorks/                       # 选中上下文提取、命名管道服务与操作引擎
│   │   ├── SelectionContextExtractor.cs
│   │   ├── SolidWorksCommandPipeServer.cs
│   │   ├── SolidWorksOperationsEngine.cs
│   │   └── Modules/                      # 建模/草图/钣金/装配/工程图/CAE/PDM/VerificationModule
│   └── UI/
│       ├── AcpTaskpaneControl.cs         # WebView2 宿主、附件管理、消息桥接
│       ├── SidebarHtml.cs                # 内嵌单文件 HTML 资源加载器
│       └── web/                          # 模块化离线前端资源
│           ├── index.html
│           ├── tokens.css
│           ├── styles.css
│           ├── icons.js
│           ├── markdown.js
│           ├── choices.js
│           └── app.js
├── tools/
│   ├── SwOpsCliProgram.cs                # sw-cli.exe 命令行工具（管道优先 + COM 回退）
│   └── CheckedMacro.cs                   # run_macro_checked 可信文本宏执行封装
├── scripts/
│   ├── build.ps1                         # 零依赖离线 PowerShell 编译脚本（自动拉取 NuGet 依赖与 Roslyn）
│   ├── package.ps1                       # 隔离发布打包脚本（生成版本化 ZIP，拒绝覆盖同名包）
│   ├── register-addin.ps1                # 管理员权限 COM 注册脚本
│   └── unregister-addin.ps1              # COM 卸载脚本
└── tests/
    ├── StandalonePreviewProgram.cs       # SolidWorksAcpPreview.exe 独立侧边栏调试窗口
    ├── AcpVerificationRunner.cs          # ACP 协议离线/握手验证程序
    ├── CheckedMacroSmoke.cs              # 文本宏派发逻辑冒烟测试（不连接 SW）
    ├── composer-smoke.js                 # 前端输入栏/队列/图片/公式/选择卡片冒烟测试
    ├── ComposerContextSmoke.ps1          # @ 选中上下文、Skill 缓存与路径解析测试
    ├── ClosedLoopVerifySmoke.ps1         # 闭环几何核验逻辑与现场抽样测试
    └── UsageTelemetrySmoke.ps1           # 遥测日志脱敏与轮换测试
```

---

## 环境要求与快速开始

### 环境要求
- **操作系统**：Windows 10 / 11 x64
- **运行时**：.NET Framework 4.8、Microsoft Edge WebView2 Runtime
- **CAD**：SOLIDWORKS 2022–2026 x64（编译时需提供 `api\redist` 与 PDM Interop DLL 目录）
- **开发/测试工具**（可选）：Node.js（运行 `tests/composer-smoke.js`）；`scripts/build.ps1` 会自动下载 Roslyn 编译器与 WebView2 NuGet 包，**无需安装 Visual Studio**。

### 1. 编译工程
仅在本仓库构建（推荐，不修改全局技能目录）：
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 -SkipSkillSync
```
若本机 SOLIDWORKS 安装在其他路径，可显式传入参数：
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 `
  -SolidWorksRedistDir "<SOLIDWORKS 安装目录>\api\redist" `
  -SolidWorksPdmDir "<SOLIDWORKS PDM 安装目录>" `
  -SkipSkillSync
```
编译产物位于 `bin\Release\`：
- `SolidWorksAcpAddin.dll`：SOLIDWORKS COM 插件主程序集
- `sw-cli.exe`：命名管道优先、COM 自动回退的命令行工具
- `SolidWorksAcpPreview.exe`：无需启动 SOLIDWORKS 即可独立预览侧边栏并与外部 CLI 联调的桌面窗口
- `AcpVerificationRunner.exe`：ACP 协议闭环与本机 CLI 握手自动化验证程序
- `CheckedMacroSmoke.exe`：文本宏检查执行逻辑冒烟测试

### 2. 注册到 SOLIDWORKS（自动请求管理员权限）
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\register-addin.ps1
```
注册后启动（或重启）SOLIDWORKS，右侧任务窗格（Task Pane）会出现 **`>_` ACP CLI Agent Sidebar** 标签页（也可在 **工具 → 插件** 中勾选/取消）。

> **提示**：更新 DLL 后请重启 SOLIDWORKS 以加载新版本；`scripts/build.ps1` 在文件被占用时支持 NTFS 热重命名替换。

### 3. 独立预览调试（免启动 SOLIDWORKS）
```powershell
.\bin\Release\SolidWorksAcpPreview.exe
```

### 4. 卸载插件
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\unregister-addin.ps1
```

---

## 常见外部 ACP CLI 配置参考

| CLI 工具 | 命令 (`Command`) | 参数 (`Arguments`) |
| --- | --- | --- |
| **Antigravity CLI**（默认首选项） | `agy` | `acp` |
| **Codex CLI** | `npx` | `-y @zed-industries/codex-acp` |
| **Claude Code** | `npx` | `-y @zed-industries/claude-code-acp` |
| **CodeBuddy CLI** | `codebuddy-acp-server` | *(留空)* |
| **Gemini CLI** | `gemini` | `--experimental-acp` |
| **OpenCode CLI** | `opencode` | `acp` |
| **自定义外部 ACP CLI** | 任意可执行文件 / `.cmd` / `.bat` | 对应启动参数 |

---

## `sw-cli.exe` 常用命令与运行约束

```powershell
# 查看版本与支持的命令
.\bin\Release\sw-cli.exe --help

# 查看连接状态与能力清单
.\bin\Release\sw-cli.exe status
.\bin\Release\sw-cli.exe list_capabilities

# 闭环几何核验（零件可加 --include-mass false 跳过质量计算）
.\bin\Release\sw-cli.exe verify
.\bin\Release\sw-cli.exe interference
.\bin\Release\sw-cli.exe clearance
.\bin\Release\sw-cli.exe snapshot
.\bin\Release\sw-cli.exe diff
.\bin\Release\sw-cli.exe preview-grid

# 运行可信文本宏并校验独立日志输出
.\bin\Release\sw-cli.exe run_macro_checked `
  --path "D:\Macros\report.swb" `
  --module SolidWorksMacro `
  --procedure main `
  --logPath "D:\Macros\report.log" `
  --timeoutMs 30000
```

**`run_macro_checked` 安全与行为说明**：
- 仅运行可信文本宏（`.swb` / `.bas` / `.txt`，内容须兼容 SWB）；默认严格 UTF-8，可用 `--encoding gbk` 指定 GBK 源。仅转换临时 `.swb` 副本为 GBK/CRLF，无法无损转换则拒绝执行。二进制 `.swp` 仍使用 `run_macro`。
- 宏须自行写入并关闭同一专用日志文件，不能与其他写入者共用；`--logPath` 不会改写宏源码。旧日志会改名备份至 `previousLogPath`，返回的 `log` 仅含本轮内容（优先 UTF-8，否则 GBK）。
- `ok` 代表执行成功且读到非空日志，不判定日志中的业务语义；`--timeoutMs` 默认 `30000` 覆盖宏调用与等待日志，超时不代表已取消宿主执行。若结果未知，保留 `copyPath` 与日志旁的 `.pending`，确认宿主结束后再手动清理，切勿自动重试。

---

## 自动化测试与发布打包

### 冒烟测试
```powershell
# 前端输入栏、队列/打断、图片附件、公式缓存与选择卡片冒烟测试
node .\tests\composer-smoke.js

# @ 上下文、技能缓存与 CLI 路径解析测试
powershell -ExecutionPolicy Bypass -File .\tests\ComposerContextSmoke.ps1

# 闭环几何核验纯逻辑与可选现场抽样测试
powershell -ExecutionPolicy Bypass -File .\tests\ClosedLoopVerifySmoke.ps1

# 脱敏遥测与轮换测试
powershell -ExecutionPolicy Bypass -File .\tests\UsageTelemetrySmoke.ps1

# 离线协议与文本宏冒烟测试
.\bin\Release\AcpVerificationRunner.exe --offline
.\bin\Release\CheckedMacroSmoke.exe
```

### 隔离发布打包
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 -OutputSubDir bin\Release-1.0.7.0 -SkipSkillSync
.\bin\Release-1.0.7.0\CheckedMacroSmoke.exe
.\bin\Release-1.0.7.0\AcpVerificationRunner.exe --offline
powershell -ExecutionPolicy Bypass -File .\scripts\package.ps1
```
打包产物输出至 `bin\SolidWorksAcpAddin-v1.0.7.0-win-x64.zip`（若同名 ZIP 已存在则拒绝覆盖）。

---

## 性能与诊断说明

- 详细实测数据与限制见 [`PERFORMANCE-1.0.4.md`](PERFORMANCE-1.0.4.md)。
- 关键优化：
  - 技能目录与已解析 CLI 路径缓存 **30 秒**（`/refresh-skills` 可强刷）。
  - 自动多选提取上限为 **4 项**详情，超过 4 项跳过整组 `IMeasure`。
  - 历史 Token 估算与流式 Markdown/MathML 渲染复用缓存。
  - 命名管道回包超时上限：`status`/`ping` **5 秒**，`verify`/`get_selection` **30 秒**；已发未回的请求**不**通过 COM 自动重放，避免重复副作用。
- 本地日志 `logs/usage-ops.jsonl`（超过 `2 MiB` 轮换）会自动脱敏常见密钥与 Bearer 令牌，但在对外分享前仍请检查是否含业务敏感信息。

---

## 版本演进摘要

| 版本 | 核心变更 |
| --- | --- |
| **`v1.0.7.0`** | 修复批量新建/打开多零件时 MDI 子窗口未关闭导致的 GDI/OpenGL 句柄耗尽卡顿与 `sldExitAppResu.dll` 崩溃：`doc_new` / `doc_open` 支持 `--visible false` 后台无窗口模式（`try/finally` 强制恢复 `DocumentVisible(true, ...)`）；`doc_save` 支持 `--close true` 并新增 `save_and_close` 与 `close_inactive_windows`；`assembly_insert_component` 默认后台静默加载并自动关闭独立子窗口；`run_macro` 增加可见性恢复与泄漏零件子窗口自动清理；内置 MDI 子窗口数量看门狗（超过 6 个告警并自动清理干净已保存零件子窗口） |
| **`v1.0.6.0`** | 输入框支持 `Ctrl+V` 粘贴截图/复制图片文件与拖拽附图（最多 6 张、长边压缩至 `1920px`、Lightbox 全屏预览、ACP 原生 `image` 内容块与路径回退兜底）；新增 `run_macro_checked` 可信文本宏检查命令、`manifest.json` 与 `scripts/package.ps1` 隔离发布打包脚本 |
| **`v1.0.5.0`** | 运行中支持 **队列模式（FIFO 自动排空）** 与 **打断模式（`session/cancel` + 挂起审批解锁 + `4s` 超时防死锁）** 及 `Alt+Enter` 临时反选；新增可见待发队列栏（插队打断、移回编辑并还原附件、删除）与手动停止自动暂停队列 |
| **`v1.0.4.0`** | 性能优化与诊断加固：技能目录与 CLI 路径 `30s` TTL 缓存（`/refresh-skills`）、多选 `IMeasure` 自动裁剪、`verify --include-mass false`、管道回包超时保护（`5s`/`30s` 防重放）与 `fallbackReason`、历史估算/公式渲染缓存；附 [`PERFORMANCE-1.0.4.md`](PERFORMANCE-1.0.4.md) |
| **`v1.0.3.0`** | 新增 `logs/usage-ops.jsonl` 异步脱敏操作遥测（`2 MiB` 自动轮换），完善 `VerificationModule` 闭环几何核验与 `sw-cli` 命令行诊断 |
| **`v1.0.2.0`** | 新增交互式询问方案选择卡片（`choices.js`），自动识别 `acp-choices`、`ask_question` 及 Markdown 方案列表，支持单选/多选/补充说明一键回传 |
| **`v1.0.1.0`** | 新增粘贴网页长链自动折叠为缩写上下文块（异步解析网页标题、无损透传 `web_links`）、`@` 引用与 `/` Skill 快捷菜单优化 |
| **`v1.0.0.0`** | 首个开源版本：ACP Workbench UI v1.0 离线静态前端、标准 ACP v1 宿主、SOLIDWORKS 选中特征提取与反选、外部 MCP 透传、进程内命名管道引擎与 11 个强类型操作模块 |
