using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SolidWorksAcpAddin.Acp;
using SolidWorksAcpAddin.Config;

namespace SolidWorksAcpTests
{
    internal static class AcpVerificationRunner
    {
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            try
            {
                RunAsync(Array.IndexOf(args, "--offline") >= 0).GetAwaiter().GetResult();
                Console.WriteLine("\n[ALL PASS] SolidWorks ACP 插件核心功能全部验证通过！");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("\n[FAIL] 验证失败: " + ex);
                return 1;
            }
        }

        private static async Task RunAsync(bool offline)
        {
            Console.WriteLine("1. 测试外部 MCP Servers 配置归一化 (兼容 Claude/Cursor JSON 与 ACP 标准格式)...");
            string claudeStyleMcp = @"{
              ""mcpServers"": {
                ""solidworks-mcp"": {
                  ""command"": ""python"",
                  ""args"": [""C:/tools/sw_mcp.py"", ""--port"", ""9000""],
                  ""env"": { ""SW_YEAR"": ""2025"" }
                },
                ""remote-cad"": {
                  ""type"": ""http"",
                  ""url"": ""http://127.0.0.1:8080/mcp"",
                  ""headers"": { ""Authorization"": ""Bearer demo"" }
                }
              }
            }";
            var normalizedMcp = AddinSettings.ParseAcpMcpServers(claudeStyleMcp);
            Assert(normalizedMcp.Count == 2, "Expected 2 normalized MCP servers");
            Assert((string)normalizedMcp[0]["name"] == "solidworks-mcp", "Expected solidworks-mcp name");
            Assert(((List<Dictionary<string, object>>)normalizedMcp[0]["env"]).Count == 1, "Expected normalized env array");
            Console.WriteLine("   -> PASS (成功转换 2 个外部 MCP 配置)");

            Console.WriteLine("2. 测试 SolidWorks 选中特征上下文序列化与 ACP EmbeddedResource 封装...");
            var selection = new SelectionContextSnapshot
            {
                documentTitle = "GearHousing.SLDPRT",
                documentPath = @"D:\Models\GearHousing.SLDPRT",
                documentType = "Part",
                activeConfiguration = "Default"
            };
            selection.items.Add(new SelectedEntityItem
            {
                index = 1,
                kind = "Feature",
                swSelectType = "swSelBODYFEATURES",
                name = "凸台-拉伸1",
                featureTypeName = "Extrusion",
                suppressed = false,
                parentFeatures = new List<string> { "前视基准面 (RefPlane)" },
                dimensions = new List<DimensionParamInfo>
                {
                    new DimensionParamInfo { fullName = "D1@凸台-拉伸1", value = 25.0, unit = "mm", rawSystemValue = 0.025 },
                    new DimensionParamInfo { fullName = "D1@草图1", value = 80.0, unit = "mm", rawSystemValue = 0.080 }
                },
                persistReferenceBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 })
            });

            var blocksEmbedded = AcpPromptBuilder.BuildPromptBlocks("把拉伸厚度改成35mm", selection, true);
            Assert(blocksEmbedded.Count == 2 && (string)blocksEmbedded[0]["type"] == "resource", "Expected ACP resource block");
            Assert(((string)blocksEmbedded[1]["text"]).Contains("solidworks-acp-ops"), "Expected global skill directive");
            var blocksFallback = AcpPromptBuilder.BuildPromptBlocks("把拉伸厚度改成35mm", selection, false);
            Assert(blocksFallback.Count == 1 && ((string)blocksFallback[0]["text"]).Contains("<solidworks_selection"), "Expected XML text fallback");
            Console.WriteLine("   -> PASS (支持原生 EmbeddedResource、全局技能指引注入及无损文本回退)");

            Console.WriteLine("3. 测试完整 ACP v1 JSON-RPC 生命周期 (握手 + MCP挂载 + 选中特征上下文提交 + 流式响应 + 权限审批)...");
            string exeDir = Path.GetDirectoryName(typeof(AcpVerificationRunner).Assembly.Location);
            string repoRoot = Path.GetFullPath(Path.Combine(exeDir, @"..\.."));
            string mockScript = Path.Combine(repoRoot, @"tests\mock-acp-agent.js");
            Assert(File.Exists(mockScript), "mock-acp-agent.js not found at " + mockScript);

            var streamedMessages = new StringBuilder();
            var streamedThoughts = new StringBuilder();
            int toolCallEvents = 0;
            int permissionRequests = 0;

            using (var session = new AcpClientSession())
            {
                session.SessionUpdated += (notif) =>
                {
                    var u = JsonHelper.GetDict(notif, "update");
                    string kind = JsonHelper.GetString(u, "sessionUpdate", "");
                    if (kind == "agent_message_chunk")
                    {
                        var c = JsonHelper.GetDict(u, "content");
                        streamedMessages.Append(JsonHelper.GetString(c, "text", ""));
                    }
                    else if (kind == "agent_thought_chunk")
                    {
                        var c = JsonHelper.GetDict(u, "content");
                        streamedThoughts.Append(JsonHelper.GetString(c, "text", ""));
                    }
                    else if (kind == "tool_call" || kind == "tool_call_update")
                    {
                        Interlocked.Increment(ref toolCallEvents);
                    }
                };

                session.PermissionRequested += (reqKey, permParams) =>
                {
                    Interlocked.Increment(ref permissionRequests);
                    // Simulate user clicking "允许本次" in SolidWorks sidebar
                    session.ResolvePermissionRequest(reqKey, "allow_once", false);
                };

                var connInfo = await session.ConnectAndCreateSessionAsync(
                    "node",
                    "\"" + mockScript + "\"",
                    null,
                    repoRoot,
                    normalizedMcp,
                    true,
                    false); // Test interactive permission callback explicitly in test #3

                Assert((string)connInfo["sessionId"] == "sess_sw_test_001", "Unexpected sessionId");
                Assert((bool)connInfo["supportsEmbeddedContext"], "Expected supportsEmbeddedContext == true");

                var promptRes = await session.SendPromptAsync("请将当前选中的拉伸特征深度改为 35mm", selection);
                Assert(JsonHelper.GetString(promptRes, "stopReason", "") == "end_turn", "Expected stopReason == end_turn");

                string finalMsg = streamedMessages.ToString();
                Console.WriteLine("   -> Agent 返回流式文本: " + finalMsg);
                Assert(finalMsg.Contains("GearHousing.SLDPRT") && finalMsg.Contains("Feature:凸台-拉伸1"), "Selection context was not received by ACP agent");
                Assert(finalMsg.Contains("挂载MCP数: 2"), "External MCP servers were not delivered to session/new");
                Assert(finalMsg.Contains("权限审批: 已批准") && permissionRequests == 1, "Interactive permission roundtrip failed");
                Assert(toolCallEvents >= 2, "Expected tool_call and tool_call_update events");
            }
            Console.WriteLine("   -> PASS (完整 ACP 协议闭环联调成功)");

            if (offline) return;
            // 4. Optional live smoke test with locally installed codebuddy-acp-server.cmd if present
            string realCli = @"D:\Computer\SDK\NodeJs\node-v24.13.1-win-x64\codebuddy-acp-server.cmd";
            if (File.Exists(realCli))
            {
                Console.WriteLine("4. 检测到本机已安装真实外部 CLI (`codebuddy-acp-server.cmd`)，执行真实 ACP 协议握手实测...");
                using (var realSession = new AcpClientSession())
                {
                    using (var cts = new CancellationTokenSource(20000))
                    {
                        var realInfo = await realSession.ConnectAndCreateSessionAsync(
                            realCli,
                            "",
                            null,
                            repoRoot,
                            new List<Dictionary<string, object>>(),
                            true,
                            cts.Token);

                        Console.WriteLine($"   -> PASS (真实外部 CLI 请入成功! Agent={realInfo["agentName"]} {realInfo["agentVersion"]}, sessionId={realInfo["sessionId"]})");
                    }
                }
            }

            // 5. Live smoke test with locally installed Google Antigravity CLI (`agy acp`)
            string agyCli = @"D:\Tools\antigravity\cli\agy.exe";
            if (!File.Exists(agyCli))
            {
                agyCli = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".gemini\bin\agy.exe");
            }
            if (File.Exists(agyCli))
            {
                Console.WriteLine($"5. 检测到本机已安装 Antigravity CLI (`{agyCli} acp`)，执行真实 ACP 协议握手与会话创建实测...");
                using (var agySession = new AcpClientSession())
                {
                    agySession.DiagnosticLogged += (cat, txt) =>
                    {
                        if (cat == "stderr" || cat == "error")
                        {
                            Console.WriteLine($"      [agy-{cat}] {txt}");
                        }
                    };
                    using (var cts = new CancellationTokenSource(25000))
                    {
                        var agyInfo = await agySession.ConnectOrSwitchSessionAsync(
                            "agy",
                            "acp",
                            null,
                            repoRoot,
                            new List<Dictionary<string, object>>(),
                            true,
                            true,
                            preferredSessionId: null,
                            forceRestartProcess: false,
                            cancellationToken: cts.Token);

                        string firstSid = Convert.ToString(agyInfo["sessionId"]);
                        Console.WriteLine($"   -> PASS (Antigravity CLI 请入成功! Agent={agyInfo["agentName"]} {agyInfo["agentVersion"]}, sessionId={firstSid}, loadSession={agyInfo["supportsLoadSession"]})");

                        // Verify process-reuse second session + native session/load back to first session!
                        var secondInfo = await agySession.ConnectOrSwitchSessionAsync(
                            "agy", "acp", null, repoRoot, new List<Dictionary<string, object>>(),
                            true, true, preferredSessionId: null, forceRestartProcess: false, cancellationToken: cts.Token);
                        Assert((bool)secondInfo["reusedProcess"], "Expected running agy process reuse");
                        string secondSid = Convert.ToString(secondInfo["sessionId"]);
                        Assert(secondSid != firstSid, "Expected distinct new sessionId");

                        var resumedInfo = await agySession.ConnectOrSwitchSessionAsync(
                            "agy", "acp", null, repoRoot, new List<Dictionary<string, object>>(),
                            true, true, preferredSessionId: firstSid, forceRestartProcess: false, cancellationToken: cts.Token);
                        Assert((bool)resumedInfo["resumedNativeSession"] && Convert.ToString(resumedInfo["sessionId"]) == firstSid,
                            "Expected native session/load back to first sessionId");

                        var cfgRes = await agySession.SetSessionConfigOptionAsync("model", "gemini-4-carbon");
                        Assert(JsonHelper.GetList(cfgRes, "configOptions") != null, "Expected updated configOptions after switching model");
                        Console.WriteLine($"   -> PASS (进程内新建会话 {secondSid.Substring(0,8)}、session/load 切回 {firstSid.Substring(0,8)} 及底部模型实时切换验证通过)");
                    }
                }
            }

            // 6. Verify SessionMemoryStore (Per-Part Conversation History, Session Tab Groups & Tab Closing)
            Console.WriteLine("6. 测试应用内单零件历史会话持久化、会话组 (`SessionTabGroup`) 编排与右键标签页关闭/归档...");
            string tempStoreDir = Path.Combine(Path.GetTempPath(), "SwAcpStoreTest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                var store = new SessionMemoryStore(tempStoreDir);
                string docPathA = @"D:\Models\嘉立创_总装配.SLDASM";
                string docTitleA = "嘉立创_总装配.SLDASM";

                var conv1 = store.CreateConversation("", "antigravity-cli", docTitleA, docPathA, repoRoot);
                string cid1 = Convert.ToString(conv1["id"]);

                store.SaveConversationSnapshot(new Dictionary<string, object>
                {
                    ["id"] = cid1,
                    ["entries"] = new List<object>
                    {
                        new Dictionary<string, object> { ["kind"] = "user", ["text"] = "请分析机械臂夹爪连杆力封闭原理" },
                        new Dictionary<string, object> { ["kind"] = "assistant", ["text"] = "夹爪通过 `Par_motor_gripper-1` 带动 `Biela_Gripper-1/2` 实现对称夹持，满足 $F_f = \\mu N \\ge mg$。" },
                        new Dictionary<string, object> { ["kind"] = "user", ["text"] = "继续校核安全系数" }
                    }
                });

                // Create a Session Tab Group for Part A and assign conv1 + conv2 into the group
                var grp = store.UpsertSessionGroup("grp_jlc", "Group", "#22c55e", false, docTitleA, docPathA, cid1);
                Assert(grp != null && grp.name == "Group" && store.GetConversationMeta(cid1).groupId == "grp_jlc",
                    "Expected SessionTabGroup created and conv1 assigned");

                var conv2 = store.CreateConversation(grp.id, "antigravity-cli", docTitleA, docPathA, repoRoot);
                string cid2 = Convert.ToString(conv2["id"]);
                store.SaveConversationSnapshot(new Dictionary<string, object>
                {
                    ["id"] = cid2,
                    ["groupId"] = grp.id,
                    ["entries"] = new List<object>
                    {
                        new Dictionary<string, object> { ["kind"] = "user", ["text"] = "导出夹爪钣金件 DXF 展开图" }
                    }
                });

                // Reload from disk in a brand-new store instance
                var storeReloaded = new SessionMemoryStore(tempStoreDir);
                var loadedConv = storeReloaded.LoadConversation(cid1);
                Assert(loadedConv != null && Convert.ToString(loadedConv["title"]).Contains("请分析机械臂夹爪"), "Expected auto-derived conversation title");
                Assert(JsonHelper.GetList(loadedConv, "entries").Count == 3, "Expected 3 persisted timeline entries");
                Assert(storeReloaded.GetConversationMeta(cid1).groupId == "grp_jlc" && storeReloaded.GetConversationMeta(cid2).groupId == "grp_jlc",
                    "Expected both conversations of Part A persisted inside SessionTabGroup");

                // Test right-click 'Close tab': closes tab from bottom bar (`tabOpen = false`) while preserving non-empty history
                storeReloaded.CloseConversationTab(cid2);
                Assert(storeReloaded.GetConversationMeta(cid2) != null && !storeReloaded.GetConversationMeta(cid2).tabOpen,
                    "Expected non-empty closed tab to remain archived in history with tabOpen == false");

                // Re-opening from History (`LoadConversation`) automatically sets tabOpen = true
                storeReloaded.LoadConversation(cid2);
                Assert(storeReloaded.GetConversationMeta(cid2).tabOpen, "Expected loading from history to reopen tab");

                // Test ungrouping (`DeleteOrUngroupSessionGroup` with closeTabsInGroup = false)
                storeReloaded.DeleteOrUngroupSessionGroup("grp_jlc", closeTabsInGroup: false);
                Assert(string.IsNullOrEmpty(storeReloaded.GetConversationMeta(cid1).groupId), "Expected conv1 ungrouped cleanly");

                string replay = storeReloaded.BuildConversationReplayContext(cid1);
                Assert(replay.Contains("Par_motor_gripper-1") && !replay.Contains("继续校核安全系数"),
                    "Expected prior turns in replay without duplicating trailing in-flight user prompt");

                var defaultSettings = new AddinSettings();
                Assert(defaultSettings.autoConnectLastCli, "Expected autoConnectLastCli enabled by default");
                Assert(defaultSettings.autoSwitchSessionByPart, "Expected autoSwitchSessionByPart enabled by default");
                Assert(!defaultSettings.showTabNumbers, "Expected showTabNumbers false by default");
                Assert(defaultSettings.themeMode == "dark", "Expected default themeMode == dark");

                // Test per-part conversation ownership & zero-empty-session cleanup when switching parts
                var blankOtherPart = storeReloaded.GetOrCreateConversationForDocument(
                    @"D:\Models\Bracket_B.SLDPRT", "Bracket_B.SLDPRT", "antigravity-cli", repoRoot);
                string blankBid = Convert.ToString(blankOtherPart["id"]);
                Assert(blankBid != cid1, "Expected distinct session for Bracket_B.SLDPRT");

                var switchedBackToA = storeReloaded.GetOrCreateConversationForDocument(
                    docPathA, docTitleA, "antigravity-cli", repoRoot);
                string restoredId = Convert.ToString(switchedBackToA["id"]);
                Assert(restoredId == cid1 || restoredId == cid2, "Expected switching back to Part A to restore Part A's open conversation");
                Assert(storeReloaded.GetConversationMeta(blankBid) == null, "Expected unused 0-turn blank session on Part B to be auto-cleaned");

                Console.WriteLine("   -> PASS (单零件会话组编排、右键标签菜单操作、关闭归档与自动重连验证通过)");
            }
            finally
            {
                try { if (Directory.Exists(tempStoreDir)) Directory.Delete(tempStoreDir, true); } catch { }
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
        }
    }
}
