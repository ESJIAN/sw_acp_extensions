# SOLIDWORKS ACP 1.0.4.0 性能复查

2026-12-31，本机 Windows，使用项目 bin/Release。未注册、重启、推送或同步全局技能。

## 实测（毫秒）

| 路径 | 改前 | 改后 |
|---|---:|---:|
| 同一工作目录及 Codex，161 项技能，首次之后连续 4 次 | 45.71–68.65 | 0.014–0.051 |
| PATH 解析 codex、claude、agy 共 3 项，重复 2 次 | 45.92–48.97 | 12.56–14.39 |
| 历史估算，100 次均值 | 5.952 | 0.020–0.064 |
| 有原生用量时的历史估算分支，100 次均值 | 5.251 | <0.001 |
| 100 个短文本+相同公式围栏，尾部追加字符，100 帧平均生成 HTML | 0.865 | 0.182 |
| 真实会话 .NET JSON 序列化，3 次，未含磁盘 | 20.91–46.65 | 17.79–69.22 |

前两项用 PowerShell 对编译 DLL 反射计时，首次技能扫描 78.12 → 111.03，收益仅在缓存命中；找不到的 claude 不缓存。JS 用 Node performance.now 测实际函数，不含 WebView 布局、DOM 及绘制；历史估算前后均为 517769。公式用相同选择集，最终实现复用选择集、围栏前完整段和公式，活动尾段仍重新解析。序列化本身无确定改善：原本已有 1200 ms 防抖，流式忙碌时延至 5000 ms，回合结束立即保存。磁盘写入仍同步，避免乱序覆盖；保存不再提取完整选择。

## 现场证据与限制

- Roaming 中 1 份 2134336 字节会话，155 条记录、543 次工具调用、11 次失败，含 4 次缺文件、浏览器 DevToolsActivePort 不可用、宏及外部命令失败。未发现 COMException 字符串。项目和 LocalAppData 均没有插件日志目录，无可靠逐工具耗时。历史同一工具输出出现“未知操作 verify”和 com_fallback，符合旧桥不支持命令的兼容分支，不能据此断言当时管道不存在。
- Node spawnSync 计时含进程启动。改前 status 361、45253、51972，verify 372、1147、74992；期间活动文档变化，另一次限时采样 6 次均超过 12000。改后 status 在 5342、5389 返回明确超时错误；verify 经管道成功 9627、21664，闭环冒烟现场步骤多次超过 30000。get_selection 一次超过 35000，随后也加入 30000 回包上限。管道响应超时不等于取消宿主执行，不回放已发请求。现场另有早已运行的 run_macro，未干预，无法证明因果。
- 运行中宿主未重载，构建目录有被占用的旧 1.0.0.0 DLL。上述现场数据不能归因于新 DLL，也未强制关闭管道测独立 COM。自动选择保留 140 ms 防抖，详细特征/面/边/组件最多 4 项，超过 4 项跳过整组 IMeasure；手动读取不受影响。原扫描已有半径/带宽裁剪，间隙最多精测 12 个；现在复用盒与源名、延后模型类型读取和位姿属性查询。保留全量健康检查，避免遗漏配合错误。需重启后用同一装配、相同选择复测 STA、verify 和 clearance。

## 交付

- 变更：README.md、tools/SwOpsCliProgram.cs、src/SolidWorksAcpAddin 下的 Properties/AssemblyInfo.cs、Acp/{AcpClientSession,SkillDiscoveryService}.cs、SolidWorks/{SelectionContextExtractor,SolidWorksOperationsEngine,Modules/VerificationModule}.cs、UI/AcpTaskpaneControl.cs、UI/web/{app.js,markdown.js,index.html}、tests/{ComposerContextSmoke.ps1,UsageTelemetrySmoke.ps1,composer-smoke.js}。遥测版本从程序集读取。
- powershell -ExecutionPolicy Bypass -File scripts/build.ps1 -SkipSkillSync 四目标退出 0；四项冒烟脚本退出 0，ClosedLoopVerifySmoke 仅纯逻辑通过，现场超时为 NOTE。全部 4 个 JS 语法通过，CSS 十六进制色值和打包占位符均为 0，git diff --check 退出 0。
- 保存工作并重启 SOLIDWORKS 后，以项目 bin/Release/sw-cli.exe 测试；全局技能目录仍为原版。用 /refresh-skills 强刷目录，用 verify --include-mass false 跳过零件质量。
