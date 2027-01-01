using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorksAcpAddin.Acp;
using SolidWorksAcpAddin.SolidWorks;

[assembly: System.Reflection.AssemblyVersion("1.0.7.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.7.0")]

namespace SolidWorksAcpCli
{
    /// <summary>
    /// Companion CLI executable for the global `solidworks-acp-ops` skill.
    /// Talks to the in-process SolidWorks ACP Add-in via Named Pipe (`\\.\pipe\SolidWorksAcpCommandBridge`)
    /// for <10ms STA execution, and seamlessly falls back to direct COM (`SldWorks.Application`) if the pipe is unavailable.
    /// </summary>
    internal static class SwOpsCliProgram
    {
        [STAThread]
        private static int Main(string[] argv)
        {
            Console.OutputEncoding = new UTF8Encoding(false);

            if (argv == null || argv.Length == 0 || argv[0] == "-h" || argv[0] == "--help" || argv[0] == "help")
            {
                PrintHelp();
                return 0;
            }

            string action = argv[0].Trim();
            Dictionary<string, object> parsedArgs;
            try
            {
                parsedArgs = ParseCliArguments(argv, 1);
            }
            catch (Exception ex)
            {
                Console.WriteLine(JsonHelper.Serialize(new Dictionary<string, object>
                {
                    ["ok"] = false,
                    ["action"] = action,
                    ["error"] = "参数解析错误: " + ex.Message
                }));
                return 2;
            }

            try
            {
                var name = action.ToLowerInvariant().Replace('-', '_');
                var result = name == "run_macro_checked"
                    ? CheckedMacro.Run(parsedArgs, Dispatch)
                    : Dispatch(action, parsedArgs);
                if (name == "list_capabilities" || name == "capabilities")
                    result["cliActions"] = new[] { "run_macro_checked" };
                Console.WriteLine(JsonHelper.Serialize(result));
                return JsonHelper.GetBool(result, "ok") ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine(JsonHelper.Serialize(new { ok = false, action, error = ex.Message }));
                return 1;
            }
        }

        private static Dictionary<string, object> Dispatch(string action, Dictionary<string, object> parsedArgs)
        {
            // 1. Primary Fast Path: In-process SolidWorksAcpAddin Named Pipe Bridge
            //    (If SolidWorks hasn't been restarted yet after a CLI upgrade and returns "未知操作",
            //     seamlessly fall through to the up-to-date local engine via COM!)
            if (TryExecuteViaAddinPipe(action, parsedArgs, out string pipeResponseJson, out string fallbackReason))
            {
                var respObj = JsonHelper.DeserializeObject(pipeResponseJson);
                bool isOk = JsonHelper.GetBool(respObj, "ok", false);
                string errText = JsonHelper.GetString(respObj, "error", "") ?? "";
                if (isOk || !errText.StartsWith("未知操作", StringComparison.Ordinal))
                {
                    return respObj;
                }
            }

            // 2. Fallback Path: Direct COM attachment to running SldWorks.Application
            try
            {
                ISldWorks swApp = null;
                try
                {
                    swApp = Marshal.GetActiveObject("SldWorks.Application") as ISldWorks;
                }
                catch
                {
                    swApp = null;
                }

                string normAct = action.Trim().ToLowerInvariant().Replace('-', '_');
                bool canRunHeadless = normAct.StartsWith("pdm_", StringComparison.Ordinal) ||
                                      normAct == "list_capabilities" ||
                                      normAct == "capabilities";

                if (swApp == null && !canRunHeadless)
                {
                    return new Dictionary<string, object>
                    {
                        ["ok"] = false,
                        ["action"] = action,
                        ["error"] = "未能连接到正在运行的 SOLIDWORKS 实例（插件管道与 SldWorks.Application COM 均未响应，请确认 SOLIDWORKS 已启动）。"
                    };
                }

                var engine = new SolidWorksOperationsEngine(swApp);
                var result = engine.Execute(action, parsedArgs);
                result["transport"] = "com_fallback";
                result["fallbackReason"] = fallbackReason;
                return result;
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object>
                {
                    ["ok"] = false,
                    ["action"] = action,
                    ["error"] = ex.Message
                };
            }
        }

        private static bool TryExecuteViaAddinPipe(string action, Dictionary<string, object> args, out string responseJson, out string fallbackReason)
        {
            responseJson = null;
            fallbackReason = "unsupported_action";
            bool dispatched = false;
            try
            {
                using (var client = new NamedPipeClientStream(".", SolidWorksCommandPipeServer.PIPE_NAME, PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    client.Connect(200);
                    using (var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, true) { AutoFlush = true, NewLine = "\n" })
                    using (var reader = new StreamReader(client, Encoding.UTF8, false, 4096, true))
                    {
                        string payload = JsonHelper.Serialize(new Dictionary<string, object>
                        {
                            ["action"] = action,
                            ["args"] = args ?? new Dictionary<string, object>()
                        });
                        dispatched = true;
                        writer.WriteLine(payload);
                        var read = reader.ReadLineAsync();
                        // Bound probes only. Long-running CAD edits must not be interrupted or replayed.
                        string probe = action.ToLowerInvariant().Replace('-', '_');
                        int timeout = probe == "verify" || probe == "get_selection" ? 30000 :
                            probe == "status" || probe == "ping" ? 5000 : 0;
                        if (timeout > 0 && !read.Wait(timeout))
                        {
                            throw new TimeoutException("SOLIDWORKS 管道等待超时 (" + timeout + " ms)，请检查宿主是否忙碌或有模态窗口。");
                        }
                        responseJson = read.GetAwaiter().GetResult();
                        if (string.IsNullOrWhiteSpace(responseJson)) throw new EndOfStreamException();
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                if (!dispatched)
                {
                    fallbackReason = "pipe_connect_" + ex.GetType().Name;
                    return false;
                }
                responseJson = JsonHelper.Serialize(new Dictionary<string, object>
                {
                    ["ok"] = false, ["action"] = action, ["transport"] = "pipe",
                    ["executionUnknown"] = true,
                    ["error"] = "请求已发送，未确认执行结果，未重复执行: " + ex.GetBaseException().Message
                });
                return true;
            }
        }

        private static Dictionary<string, object> ParseCliArguments(string[] argv, int startIndex)
        {
            var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

            for (int i = startIndex; i < argv.Length; i++)
            {
                string tok = argv[i];
                if (string.IsNullOrWhiteSpace(tok)) continue;

                if (string.Equals(tok, "--json", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tok, "-j", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= argv.Length) throw new ArgumentException("--json 后缺少 JSON 字符串参数。");
                    string rawJson = argv[++i];
                    var parsed = JsonHelper.DeserializeObject(rawJson);
                    if (parsed != null)
                    {
                        foreach (var kv in parsed) dict[kv.Key] = kv.Value;
                    }
                    continue;
                }

                if (string.Equals(tok, "--json-file", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= argv.Length) throw new ArgumentException("--json-file 后缺少文件路径。");
                    string filePath = argv[++i];
                    string rawJson = File.ReadAllText(filePath, Encoding.UTF8);
                    var parsed = JsonHelper.DeserializeObject(rawJson);
                    if (parsed != null)
                    {
                        foreach (var kv in parsed) dict[kv.Key] = kv.Value;
                    }
                    continue;
                }

                if (tok.StartsWith("--", StringComparison.Ordinal))
                {
                    string key = tok.Substring(2);
                    int eq = key.IndexOf('=');
                    if (eq > 0)
                    {
                        string valStr = key.Substring(eq + 1);
                        key = key.Substring(0, eq);
                        dict[key] = CoerceScalar(valStr);
                    }
                    else if (i + 1 < argv.Length && !argv[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        dict[key] = CoerceScalar(argv[++i]);
                    }
                    else
                    {
                        dict[key] = true;
                    }
                }
            }

            return dict;
        }

        private static object CoerceScalar(string raw)
        {
            if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return false;
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            {
                if (raw.IndexOf('.') < 0 && d >= int.MinValue && d <= int.MaxValue)
                {
                    return (int)d;
                }
                return d;
            }
            return raw;
        }

        private static void PrintHelp()
        {
            Console.WriteLine(@"SolidWorks ACP Native Automation CLI (sw-cli.exe · 11 Modules + CLI wrappers)
用法:
  sw-cli.exe <action> [--key value ...] [--json '{...}'] [--json-file <path>]

[0] 能力发现与闭环几何验证 (Token 高效 · 0.001 mm 精度)
  list_capabilities          列出全部原生模块与支持的操作名
  verify                     快速体检与位姿查询 (--components a,b --selected --include-poses true)
  interference               紧凑原生干涉检查 (--components a,b --coincidence-as-interference false --max-pairs 20)
  clearance                  精确最小间隙或扫描平面遮挡检测 (--from A [--to B] | --scan-origin x,y,z --plane xz --radius 1000 --band 10 --ignore a,b --rays 36)
  snapshot                   保存当前模型轻量状态快照 (--tag latest)
  diff                       对比当前模型与快照的增量变化 (--since latest)
  preview-grid               生成单张 2x2 四视图拼图 JPEG 供人工终审 (--focus <comp> --width 960 --height 540 --quality 82 --out <path>)

[1] 文档生命周期、选择集与视图显示
  status                     检查连接与当前活动文档
  doc_list                   列出所有已打开文档窗口
  doc_new                    新建原生文档 (--type part|assembly|drawing --savePath <path> --visible false --close true)
  doc_open                   打开 SLDPRT/SLDASM/SLDDRW 或导入 STEP/IGS (--path <file> --visible false)
  doc_activate / doc_close   切换激活或关闭指定文档 (--title <name>)
  doc_save                   保存当前文档或另存为 (--saveAsPath <file> --close true)
  save_and_close             保存当前文档并立即关闭其 MDI 子窗口 (--saveAsPath <file>)
  close_inactive_windows     关闭所有非活动 MDI 子窗口释放 GDI 句柄 (--saveDirty false --keepActive true)
  doc_info                   读取配置列表与特征树 (--includeDimensions true)
  select_entity              按名称/类型/坐标/持久引用选中实体 (--name <n> --type PLANE|SKETCH|BODYFEATURE|FACE|EDGE|COMPONENT --append true --mark 0)
  clear_selection            清空选择集
  get_selection              提取当前选中详情与 IMeasure 测量结果
  set_view                   切换标准视角 (--view iso|front|top|right|left|back|bottom)
  display_style              切换显示样式 (--style shaded_with_edges|shaded|hidden_removed|hidden_greyed|wireframe)
  capture_screenshot         导出高清视口截图 PNG (--view iso --outputPath <png>)
  rebuild_save               强制重建并可选保存 (--save true)
  run_sw_command / run_macro 执行原生 swCommands_e 命令 (--commandId <id>) 或 .swp 宏 (--path <swp> --keepChildWindows false)
  run_macro_checked          文本宏副本 GBK/CRLF (--path <swb> --module <name> --procedure <entry> --logPath <file> [--timeoutMs 30000] [--encoding utf8|gbk])

[2] 2D/3D 草图绘制与几何约束 (单位: mm / deg)
  sketch_create              在基准面或选中平面批量绘制图元 (--json '{""plane"":""front"",""entities"":[...]}')
  sketch_relation            添加草图几何约束 (--relation horizontal|vertical|coincident|perpendicular|parallel|tangent|concentric|equal|symmetric|fixed)
  sketch_convert_offset      转换实体引用或等距实体 (--mode convert|offset --offsetMm 2)

[3] 零件三维特征、参考几何体与多实体布尔
  feature_extrude            凸台/切除拉伸 (--operation boss|cut --depthMm 20 --endCondition blind|through_all|mid_plane)
  feature_revolve            旋转凸台/切除 (--operation boss|cut --angleDeg 360)
  feature_sweep              扫描凸台/切除 (--profileSketch 草图1 --pathSketch 草图2 或 --circularDiameterMm 6)
  feature_loft               放样凸台/切除 (--json '{""profiles"":[""草图1"",""草图2""]}')
  feature_hole               在指定平面/选面上单孔或批量坐标打孔 (--diameterMm 5 --throughAll true)
  feature_fillet             等半径圆角 (--radiusMm 2 或 --allEdgesOfFeature ""凸台-拉伸1"")
  feature_chamfer            倒角 (--distanceMm 1 --angleDeg 45 或 --allEdgesOfFeature ""凸台-拉伸1"")
  feature_shell              按当前选中开口面抽壳 (--thicknessMm 2)
  feature_pattern            线性或圆周阵列 (--kind linear|circular --featureName <n> --count1 4 --spacing1Mm 20)
  feature_mirror             镜像特征或镜像实体 (--mirrorPlane right --json '{""features"":[""凸台-拉伸1""]}')
  ref_geometry               创建参考基准面/基准轴/坐标系 (--kind plane|axis|coordsys --basePlane front --offsetMm 25)
  body_combine               多实体布尔组合 (--operation add|subtract|common)
  feature_state              抑制/恢复/重命名/选中/删除特征 (--name <n> --operation suppress|unsuppress|rename|select|delete)

[4] 钣金建模与展开
  sheet_metal_base           创建钣金基体法兰 (--thicknessMm 1.5 --bendRadiusMm 1.5 --widthMm 50)
  sheet_metal_flatten        展开或折叠钣金平板型式并返回下料毛坯尺寸 (--flatten true|false)

[5] 尺寸参数、全局变量/方程式、多配置与材质属性
  list_dimensions            读取全模型所有特征与草图驱动尺寸清单
  set_dimension              单个或批量修改尺寸并重建 (--name ""D1@草图1"" --value 80)
  equations                  读取/新增/修改/删除全局变量与方程式 (--operation list|set|delete --equation '""Thickness"" = 3mm')
  configurations             列出/切换/新建/删除多配置 (--operation list|activate|add|delete --name <cfg>)
  material                   读取或从标准材质库赋予零件材质 (--name ""6061 合金"")
  custom_properties          读取或批量写入文件/配置自定义属性 (--json '{""set"":{""代号"":""JLC-01""}}')

[6] 装配体插装、配合约束、爆炸图、干涉与 BOM
  assembly_components        列出装配体全部零部件实例、坐标与固定/抑制状态
  assembly_insert_component  插入零件或子装配体到指定坐标 (--path <sldprt> --xMm 0 --yMm 0 --zMm 0 --fix true)
  assembly_component_op      固定/浮动/抑制/恢复/隐藏/显示/平移/删除组件 (--name <comp-1> --operation fix|float|suppress|unsuppress|hide|show|move|delete)
  assembly_add_mate          添加标准配合 (--mateType coincident|parallel|perpendicular|tangent|concentric|distance|angle|lock)
  assembly_explode           列出/创建/展开/折叠爆炸视图 (--operation list|create|show|collapse)
  check_interference         装配体碰撞干涉检查
  export_bom                 提取完整 BOM 物料清单并生成 Excel CSV

[7] 二维工程图创建、图纸比例、插视图与自动标注
  create_drawing             从三维模型一键生成国标第一视角三视图+等轴测工程图并可选导出 DXF/DWG/PDF
  drawing_sheets             列出/切换/新建工程图图纸页或调整比例 (--operation list|activate|add|set_scale)
  drawing_add_view           在指定位置插入模型标准视图或钣金平板展开视图 (--view front|top|right|iso|flat_pattern --xMm 150 --yMm 150)
  drawing_annotate           自动标注模型尺寸、中心符号线、技术要求注释或 BOM 明细表 (--operation auto_dimensions|center_marks|add_note|insert_bom_table)

[8] 全格式二维/三维导出与质量测量
  export_2d                  万能导出 DXF/DWG (自动识别工程图 / 选面1:1 / 钣金展开 / 投影三视图)
  export_pdf                 导出工程图(全图纸页)或视图 PDF
  export_3d                  导出 STEP / STL / IGES / Parasolid(x_t) / 3MF
  batch_export_assembly      批量导出装配体子零件 (step / stl / sheet_metal_dxf 批量激光切割展开图)
  mass_properties            计算质量(g/kg)、体积、表面积、重心坐标与 3D 外形包络

[9] 原生 CAE 有限元仿真与机构运动算例 (SOLIDWORKS Simulation & Motion)
  cae_study                  列出/创建/激活/复制/删除有限元算例 (--operation list|create|activate|duplicate|delete --studyType static|frequency|buckling|thermal|nonlinear|drop_test|fatigue|topology)
  cae_material               为算例全部实体指定标准库材料 (--name ""6061 合金"")
  cae_restraint              在选中面/边/顶点施加夹具约束 (--type fixed|immovable|roller|hinge|symmetric|prescribed_displacement)
  cae_load                   施加结构载荷或热载荷 (--kind force|torque|pressure|gravity|temperature|convection|heat_power)
  cae_contact                设置全局组件接触 (--type bonded|no_penetration|allow_penetration|insulated)
  cae_mesh                   划分有限元网格并返回节点/单元数与纵横比 (--quality high|draft --elementSizeMm 0)
  cae_solve                  自动划分网格、运行求解器并一步返回应力(MPa)/位移(mm)/安全系数/固有频率(Hz)/温度(°C)极值
  cae_results                读取已有求解结果极值、激活指定云图并导出高清云图 PNG (--activatePlot Stress1 --screenshotPath <png>)
  cae_motion                 机构运动学与动力学算例管理、旋转/爆炸动画、时间步求解与导出 AVI (--operation list|create|rotate_animation|explode_animation|calculate|export_avi)

[10] SOLIDWORKS PDM 图文档生命周期管理 (EPDM.Interop.epdm)
  pdm_vaults                 列出本机配置的 PDM 本地库视图及当前模型所属 PDM 库
  pdm_status                 查看文件的 PDM 检出状态、本地/最新版本号、修订版、工作流状态与可用流转 (--path <file>)
  pdm_checkout               检出加锁文件以供编辑，可选递归检出子引用 (--path <file> --includeReferences false)
  pdm_checkin                自动保存打开的模型并检入解锁 PDM（默认使用批量引用树检入）(--comment ""修改说明"" --includeReferences true)
  pdm_undo_checkout          撤销检出并可选恢复为服务器最新版本 (--replaceLocalWithLatest true)
  pdm_get_version            拉取最新或指定历史版本到本地库缓存 (--version 0)
  pdm_card_vars              读取或批量写入 PDM 数据卡变量 (--configuration ""@"" --json '{""set"":{""代号"":""JLC-01""}}')
  pdm_references             查询 PDM 引用树：Contains 子组件明细 + Where Used 被哪些上级装配/工程图引用 (--recursive false)
  pdm_workflow               执行 PDM 工作流审批/发布状态流转 (--transition ""提交审核"" --comment ""请审批"")
  pdm_search                 按文件名、目录、工作流状态、检出状态与数据卡变量高速检索库文件 (--query ""支架"" --onlyCheckedOut false)
  pdm_history                查看文件历次版本检入与工作流状态变更审计历史 (--limit 30)
  pdm_add_file               将外部或新导出的文件(DXF/PDF/STEP/SLDPRT)归档入库至 PDM 指定文件夹并自动检入 (--sourcePath <src> --targetFolder <dir>)");
        }
    }
}
