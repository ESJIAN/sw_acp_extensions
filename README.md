# SolidWorks ACP CLI Agent Sidebar Add-in

基于 **Agent Client Protocol (ACP v1, JSON-RPC 2.0 over stdio)** 的 SOLIDWORKS 右侧任务窗格（Task Pane）插件。  
无需将模型推理硬编码在插件内，直接把外部支持 ACP 的本地 CLI Agent（如 **CodeBuddy CLI**、**Claude Code**、**Codex CLI**、**Gemini CLI**、**OpenCode** 等）“请入” SOLIDWORKS 侧边栏，并支持将**当前选中的特征 / 草图 / 面 / 边 / 装配组件**作为结构化上下文一键或实时提交给 Agent。

---

## 核心能力

1. **标准 ACP 协议宿主（支持任意外部 ACP CLI）**
   - 完整实现 `initialize` → `session/new` → `session/prompt` → `session/cancel` / `session/set_mode`。
   - 实时渲染流式思考过程（`agent_thought_chunk`）、流式回复（`agent_message_chunk`）、执行计划（`plan`）、工具调用状态卡片（`tool_call` / `tool_call_update`）。
   - 支持侧边栏内交互式**权限审批**（`session/request_permission`：允许本次 / 始终允许 / 拒绝）。
   - 自动处理 Windows `.cmd` / `.bat` / `.exe` 子进程无 BOM UTF-8 通信与进程树清理。

2. **SOLIDWORKS 选中特征上下文提取与回选**
   - 支持**实时自动跟随**（订阅 `NewSelectionNotify` / `ClearSelectionsNotify`）或手动点击 **`@ 抓取选中`**。
   - **特征深度提取**：选中 `凸台-拉伸1` 等特征时，不仅提取特征自身尺寸，还会自动穿透提取其下属子草图（如 `草图1`）的所有控制尺寸，并自动将内部单位（m / rad）换算为 `mm` / `deg`。
   - **几何与装配提取**：支持提取选中面的面积（`mm²`）、法向量、曲面类型、包围盒；选中边的长度与端点坐标；选中装配组件的路径、配置与原点坐标。
   - **持久引用（`PersistReference`）**：点击侧边栏上下文标签可在 SOLIDWORKS 视口中一键高亮反选定位该特征。
   - **智能协议投递**：若外部 CLI 声明支持 `promptCapabilities.embeddedContext`，自动以原生 ACP `EmbeddedResource`（`solidworks://document/.../selection`）投递；否则自动回退为 `<solidworks_selection>` 结构化块。

3. **外部 MCP Servers 透传挂载**
   - 在侧边栏右上角 **⚙ 设置** 中可直接粘贴 Claude Desktop / Cursor 风格的 `{ "mcpServers": { ... } }` 配置或标准 ACP 数组格式，建立会话时自动通过 `session/new` 挂载到外部 CLI Agent。

---

## 快速开始

### 1. 编译工程
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1
```
编译产物位于 `bin\Release\`：
- `SolidWorksAcpAddin.dll`：SOLIDWORKS COM 插件主程序集
- `SolidWorksAcpPreview.exe`：无需打开 SOLIDWORKS 即可独立预览侧边栏并与外部 CLI 联调的桌面窗口
- `AcpVerificationRunner.exe`：ACP 协议闭环与本机 CLI 握手自动化测试程序

### 2. 注册到 SOLIDWORKS（自动请求管理员权限）
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\register-addin.ps1
```
注册后启动 SOLIDWORKS，右侧任务窗格（Task Pane）会出现 **`>_` ACP CLI Agent Sidebar** 标签页（也可在菜单 **工具 → 插件** 中勾选/取消）。

### 3. 卸载插件
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\unregister-addin.ps1
```

---

## 常见外部 ACP CLI 配置参考

| CLI 工具 | 命令 (`Command`) | 参数 (`Arguments`) |
| --- | --- | --- |
| **Antigravity CLI**（本机已安装，默认首选项） | `agy` | `acp` |
| **CodeBuddy CLI**（本机已安装） | `codebuddy-acp-server` | *(留空)* |
| **Claude Code** | `npx` | `-y @zed-industries/claude-code-acp` |
| **Codex CLI** | `npx` | `-y @zed-industries/codex-acp` |
| **Gemini CLI** | `gemini` | `--experimental-acp` |
| **OpenCode** | `opencode` | `acp` |
