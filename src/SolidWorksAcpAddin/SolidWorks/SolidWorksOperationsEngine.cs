using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;
using SolidWorksAcpAddin.SolidWorks.Modules;

namespace SolidWorksAcpAddin.SolidWorks
{
    /// <summary>
    /// High-reliability, deterministic SolidWorks CAD operations engine.
    /// Executes directly on the SolidWorks STA UI thread (when hosted in-process) or via COM fallback,
    /// eliminating fragile ad-hoc PowerShell/Python late-binding scripts.
    /// </summary>
    public sealed class SolidWorksOperationsEngine
    {
        private readonly ISldWorks _swApp;
        private readonly SelectionContextExtractor _selectionExtractor;
        private Control _uiInvoker;

        public SolidWorksOperationsEngine(ISldWorks swApp, SelectionContextExtractor selectionExtractor = null)
        {
            _swApp = swApp;
            _selectionExtractor = selectionExtractor ?? new SelectionContextExtractor(swApp);
        }

        public void SetUiInvoker(Control invoker)
        {
            _uiInvoker = invoker;
            _selectionExtractor?.SetUiInvoker(invoker);
        }

        public Dictionary<string, object> Execute(string action, Dictionary<string, object> args)
        {
            if (string.IsNullOrWhiteSpace(action))
            {
                return Fail("missing_action", "必须提供 action 操作名称。");
            }

            string normalized = action.Trim().ToLowerInvariant().Replace('-', '_');
            var safeArgs = args ?? new Dictionary<string, object>();

            return ExecuteOnSta(() =>
            {
                try
                {
                    switch (normalized)
                    {
                        // 0. Capability discovery
                        case "list_capabilities":
                        case "capabilities":
                            return ExecuteListCapabilities();

                        // 1. Document lifecycle, selection, viewport & native commands
                        case "ping":
                        case "status":
                            return ExecuteStatus();
                        case "doc_list":
                            return DocumentViewAndSelectionModule.DocList(_swApp);
                        case "doc_new":
                            return DocumentViewAndSelectionModule.DocNew(_swApp, safeArgs);
                        case "doc_open":
                            return DocumentViewAndSelectionModule.DocOpen(_swApp, safeArgs);
                        case "doc_activate":
                            return DocumentViewAndSelectionModule.DocActivateOrClose(_swApp, "activate", safeArgs);
                        case "doc_close":
                            return DocumentViewAndSelectionModule.DocActivateOrClose(_swApp, "close", safeArgs);
                        case "doc_save":
                            return DocumentViewAndSelectionModule.DocSave(_swApp, RequireActiveDoc(), safeArgs, false);
                        case "save_and_close":
                            return DocumentViewAndSelectionModule.DocSave(_swApp, RequireActiveDoc(), safeArgs, true);
                        case "close_inactive_windows":
                        case "cleanup_windows":
                            return DocumentViewAndSelectionModule.CloseInactiveWindows(_swApp, safeArgs);
                        case "doc_info":
                        case "tree":
                            return ExecuteDocInfo(safeArgs);
                        case "select_entity":
                            return DocumentViewAndSelectionModule.SelectEntity(RequireActiveDoc(), safeArgs);
                        case "locate_entity":
                        {
                            string token = JsonHelper.GetString(safeArgs, "name", null) ?? JsonHelper.GetString(safeArgs, "query", "");
                            bool zoom = JsonHelper.GetBool(safeArgs, "zoom", true);
                            if (_selectionExtractor != null && _selectionExtractor.LocateEntityByToken(token, zoom, out string matchedLbl))
                            {
                                return Ok("locate_entity", $"已在模型中定位并高亮: {matchedLbl}", new Dictionary<string, object>
                                {
                                    ["query"] = token,
                                    ["matched"] = matchedLbl,
                                    ["zoomed"] = zoom
                                });
                            }
                            return Fail("locate_entity", $"未在当前活动模型中匹配到特征或零件 `{token}`。");
                        }
                        case "clear_selection":
                            RequireActiveDoc().ClearSelection2(true);
                            return Ok("clear_selection", "已清空当前选择集", new Dictionary<string, object>());
                        case "get_selection":
                        case "measure_selection":
                            return ExecuteGetSelection(safeArgs);
                        case "set_view":
                            return ExecuteSetView(safeArgs);
                        case "display_style":
                            return DocumentViewAndSelectionModule.SetDisplayStyle(RequireActiveDoc(), safeArgs);
                        case "capture_screenshot":
                        case "screenshot":
                            return ExecuteCaptureScreenshot(safeArgs);
                        case "rebuild_save":
                        case "rebuild":
                            return ExecuteRebuildSave(safeArgs);
                        case "run_sw_command":
                            int cmdId = JsonHelper.GetInt(safeArgs, "commandId", 0);
                            bool cmdOk = _swApp.RunCommand(cmdId, JsonHelper.GetString(safeArgs, "title", ""));
                            return Ok("run_sw_command", $"已执行原生命令 ID={cmdId} (ok={cmdOk})", new Dictionary<string, object> { ["commandId"] = cmdId, ["executed"] = cmdOk });
                        case "run_macro":
                            return ExecuteRunMacro(safeArgs);

                        // 2. 2D/3D Sketching & constraints
                        case "sketch_create":
                        case "sketch_draw":
                            return SketchModule.SketchCreate(RequireActiveDoc(), safeArgs);
                        case "sketch_relation":
                            return SketchModule.SketchRelation(RequireActiveDoc(), safeArgs);
                        case "sketch_convert_offset":
                            return SketchModule.SketchConvertOrOffset(RequireActiveDoc(), safeArgs);

                        // 3. 3D Feature modeling, reference geometry & multi-body direct editing
                        case "feature_extrude":
                            return FeatureModelingModule.Extrude(RequireActiveDoc(), safeArgs);
                        case "feature_revolve":
                            return FeatureModelingModule.Revolve(RequireActiveDoc(), safeArgs);
                        case "feature_sweep":
                            return FeatureModelingModule.Sweep(RequireActiveDoc(), safeArgs);
                        case "feature_loft":
                            return FeatureModelingModule.Loft(RequireActiveDoc(), safeArgs);
                        case "feature_hole":
                            return FeatureModelingModule.Hole(RequireActiveDoc(), safeArgs);
                        case "feature_fillet":
                            return FeatureModelingModule.Fillet(RequireActiveDoc(), safeArgs);
                        case "feature_chamfer":
                            return FeatureModelingModule.Chamfer(RequireActiveDoc(), safeArgs);
                        case "feature_shell":
                            return FeatureModelingModule.Shell(RequireActiveDoc(), safeArgs);
                        case "feature_pattern":
                            return FeatureModelingModule.Pattern(RequireActiveDoc(), safeArgs);
                        case "feature_mirror":
                            return FeatureModelingModule.Mirror(RequireActiveDoc(), safeArgs);
                        case "ref_geometry":
                            return FeatureModelingModule.RefGeometry(RequireActiveDoc(), safeArgs);
                        case "body_combine":
                            return FeatureModelingModule.BodyCombine(RequireActiveDoc(), safeArgs);
                        case "feature_state":
                            return ExecuteFeatureState(safeArgs);

                        // 4. Sheet Metal
                        case "sheet_metal_base":
                            return SheetMetalModule.BaseFlange(RequireActiveDoc(), safeArgs);
                        case "sheet_metal_flatten":
                            return SheetMetalModule.Flatten(RequireActiveDoc(), safeArgs);

                        // 5. Dimensions, Global Variables/Equations, Configurations, Material & Custom Properties
                        case "list_dimensions":
                            return ParamsConfigsMaterialModule.ListAllDimensions(RequireActiveDoc());
                        case "set_dimension":
                        case "modify_dimension":
                            return ExecuteSetDimension(safeArgs);
                        case "equations":
                            return ParamsConfigsMaterialModule.Equations(RequireActiveDoc(), safeArgs);
                        case "configurations":
                            return ParamsConfigsMaterialModule.Configurations(RequireActiveDoc(), safeArgs);
                        case "material":
                            return ParamsConfigsMaterialModule.Material(_swApp, RequireActiveDoc(), safeArgs);
                        case "custom_properties":
                        case "custom_props":
                            return ExecuteCustomProperties(safeArgs);

                        // 6. Assembly Components, Mates, Exploded Views, Interference & BOM
                        case "assembly_components":
                            return AssemblyModule.ListComponents(RequireActiveDoc(), safeArgs);
                        case "assembly_insert_component":
                            return AssemblyModule.InsertComponent(_swApp, RequireActiveDoc(), safeArgs);
                        case "assembly_component_op":
                            return AssemblyModule.ComponentOperation(_swApp, RequireActiveDoc(), safeArgs);
                        case "assembly_add_mate":
                            return AssemblyModule.AddMate(RequireActiveDoc(), safeArgs);
                        case "assembly_explode":
                            return AssemblyModule.ExplodeView(RequireActiveDoc(), safeArgs);
                        case "check_interference":
                            return ExecuteCheckInterference(safeArgs);
                        case "interference":
                            return VerificationModule.Interference(RequireActiveDoc(), safeArgs);
                        case "verify":
                            return VerificationModule.Verify(RequireActiveDoc(), safeArgs);
                        case "clearance":
                            return VerificationModule.Clearance(RequireActiveDoc(), safeArgs);
                        case "snapshot":
                            return VerificationModule.Snapshot(RequireActiveDoc(), safeArgs);
                        case "diff":
                            return VerificationModule.Diff(RequireActiveDoc(), safeArgs);
                        case "preview_grid":
                            return VerificationModule.PreviewGrid(RequireActiveDoc(), safeArgs);
                        case "export_bom":
                        case "get_bom":
                            return ExecuteExportBom(safeArgs);

                        // 7. 2D Engineering Drawings, Sheets, Views & Auto-Annotations
                        case "create_drawing":
                        case "three_views":
                            return ExecuteCreateDrawing(safeArgs);
                        case "drawing_sheets":
                            return DrawingModule.ManageSheets(RequireActiveDoc(), safeArgs);
                        case "drawing_add_view":
                            return DrawingModule.AddView(RequireActiveDoc(), safeArgs);
                        case "drawing_annotate":
                            return DrawingModule.Annotate(_swApp, RequireActiveDoc(), safeArgs);

                        // 8. Universal 2D/3D Exports & Mass/Geometry Evaluation
                        case "export_2d":
                        case "export_dxf":
                        case "export_dwg":
                            return ExecuteExport2D(normalized, safeArgs);
                        case "export_pdf":
                            return ExecuteExportPdf(safeArgs);
                        case "export_3d":
                        case "export_step":
                        case "export_stl":
                        case "export_iges":
                            return ExecuteExport3D(normalized, safeArgs);
                        case "batch_export_assembly":
                        case "batch_export":
                            return ExecuteBatchExportAssembly(safeArgs);
                        case "mass_properties":
                        case "mass":
                            return ExecuteMassProperties();

                        // 9. Native CAE (SOLIDWORKS Simulation FEA & SOLIDWORKS Motion)
                        case "cae_study":
                            return CaeSimulationModule.ManageStudy(_swApp, safeArgs);
                        case "cae_material":
                            return CaeSimulationModule.AssignMaterial(_swApp, RequireActiveDoc(), safeArgs);
                        case "cae_restraint":
                        case "cae_fixture":
                            return CaeSimulationModule.AddRestraint(_swApp, RequireActiveDoc(), safeArgs);
                        case "cae_load":
                            return CaeSimulationModule.AddLoad(_swApp, RequireActiveDoc(), safeArgs);
                        case "cae_contact":
                            return CaeSimulationModule.ConfigureContact(_swApp, safeArgs);
                        case "cae_mesh":
                            return CaeSimulationModule.CreateMesh(_swApp, safeArgs);
                        case "cae_solve":
                        case "cae_run":
                            return CaeSimulationModule.RunSolve(_swApp, RequireActiveDoc(), safeArgs);
                        case "cae_results":
                            return CaeSimulationModule.GetResults(_swApp, RequireActiveDoc(), safeArgs);
                        case "cae_motion":
                            return CaeSimulationModule.MotionStudy(RequireActiveDoc(), safeArgs);

                        // 10. Native SOLIDWORKS PDM (Vault Lifecycle, Check-Out/In, Data Card, Where-Used & Workflow)
                        case "pdm_vaults":
                            return PdmVaultModule.ListVaults(_swApp);
                        case "pdm_status":
                            return PdmVaultModule.GetFileStatus(_swApp, safeArgs);
                        case "pdm_checkout":
                            return PdmVaultModule.CheckOut(_swApp, safeArgs);
                        case "pdm_checkin":
                            return PdmVaultModule.CheckIn(_swApp, safeArgs);
                        case "pdm_undo_checkout":
                            return PdmVaultModule.UndoCheckOut(_swApp, safeArgs);
                        case "pdm_get_version":
                            return PdmVaultModule.GetVersion(_swApp, safeArgs);
                        case "pdm_card_vars":
                            return PdmVaultModule.CardVariables(_swApp, safeArgs);
                        case "pdm_references":
                        case "pdm_where_used":
                            return PdmVaultModule.GetReferences(_swApp, safeArgs);
                        case "pdm_workflow":
                            return PdmVaultModule.ChangeWorkflowState(_swApp, safeArgs);
                        case "pdm_search":
                            return PdmVaultModule.SearchVault(_swApp, safeArgs);
                        case "pdm_history":
                            return PdmVaultModule.GetFileHistory(_swApp, safeArgs);
                        case "pdm_add_file":
                            return PdmVaultModule.AddFileToVault(safeArgs);

                        default:
                            return Fail(normalized, $"未知操作 `{action}`。可运行 `list_capabilities` 查看全部 10 大原生模块与 64 项动作列表。");
                    }
                }
                catch (Exception ex)
                {
                    return Fail(normalized, ex.Message);
                }
            });
        }

        private T ExecuteOnSta<T>(Func<T> fn)
        {
            if (_uiInvoker != null && _uiInvoker.IsHandleCreated && _uiInvoker.InvokeRequired)
            {
                return (T)_uiInvoker.Invoke(fn);
            }
            return fn();
        }

        private IModelDoc2 RequireActiveDoc()
        {
            var doc = _swApp?.ActiveDoc as IModelDoc2;
            if (doc == null)
            {
                throw new InvalidOperationException("当前 SOLIDWORKS 没有打开的活动文档。");
            }
            return doc;
        }

        private static Dictionary<string, object> ExecuteListCapabilities()
        {
            var modules = new Dictionary<string, object>
            {
                ["document_view_selection"] = new[] { "status", "doc_list", "doc_new", "doc_open", "doc_activate", "doc_close", "doc_save", "save_and_close", "close_inactive_windows", "doc_info", "select_entity", "clear_selection", "get_selection", "set_view", "display_style", "capture_screenshot", "rebuild_save", "run_sw_command", "run_macro" },
                ["sketch_2d_3d"] = new[] { "sketch_create", "sketch_relation", "sketch_convert_offset" },
                ["feature_modeling"] = new[] { "feature_extrude", "feature_revolve", "feature_sweep", "feature_loft", "feature_hole", "feature_fillet", "feature_chamfer", "feature_shell", "feature_pattern", "feature_mirror", "ref_geometry", "body_combine", "feature_state" },
                ["sheet_metal"] = new[] { "sheet_metal_base", "sheet_metal_flatten" },
                ["params_configs_material"] = new[] { "list_dimensions", "set_dimension", "equations", "configurations", "material", "custom_properties" },
                ["assembly"] = new[] { "assembly_components", "assembly_insert_component", "assembly_component_op", "assembly_add_mate", "assembly_explode", "check_interference", "export_bom" },
                ["closed_loop_verify"] = new[] { "verify", "interference", "clearance", "snapshot", "diff", "preview-grid" },
                ["drawing_2d"] = new[] { "create_drawing", "drawing_sheets", "drawing_add_view", "drawing_annotate" },
                ["export_evaluate"] = new[] { "export_2d", "export_pdf", "export_3d", "batch_export_assembly", "mass_properties" },
                ["cae_simulation_motion"] = new[] { "cae_study", "cae_material", "cae_restraint", "cae_load", "cae_contact", "cae_mesh", "cae_solve", "cae_results", "cae_motion" },
                ["pdm_vault"] = new[] { "pdm_vaults", "pdm_status", "pdm_checkout", "pdm_checkin", "pdm_undo_checkout", "pdm_get_version", "pdm_card_vars", "pdm_references", "pdm_workflow", "pdm_search", "pdm_history", "pdm_add_file" }
            };
            return Ok("list_capabilities", "SOLIDWORKS 10 大原生领域模块（共 64 项操作，含 CAE 有限元/运动仿真与 SOLIDWORKS PDM 图文档管理）已就绪", modules);
        }

        private Dictionary<string, object> ExecuteStatus()
        {
            var doc = _swApp?.ActiveDoc as IModelDoc2;
            return Ok("status", "SOLIDWORKS 命令桥在线", new Dictionary<string, object>
            {
                ["swRevision"] = Safe(() => _swApp.RevisionNumber(), ""),
                ["hasActiveDoc"] = doc != null,
                ["activeDocTitle"] = Safe(() => doc?.GetTitle(), ""),
                ["activeDocPath"] = Safe(() => doc?.GetPathName(), ""),
                ["activeDocType"] = doc != null ? DocTypeName(doc.GetType()) : "None"
            });
        }

        private Dictionary<string, object> ExecuteDocInfo(Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            bool includeDims = JsonHelper.GetBool(args, "includeDimensions", false);
            int maxFeatures = Math.Max(10, JsonHelper.GetInt(args, "maxFeatures", 120));

            var configs = new List<string>();
            if (Safe(() => doc.GetConfigurationNames() as string[], null) is string[] cfgNames)
            {
                configs.AddRange(cfgNames);
            }

            var features = new List<Dictionary<string, object>>();
            var feat = doc.FirstFeature() as IFeature;
            var systemTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "HistoryFolder", "SensorFolder", "DocsFolder", "DetailCabinet", "MaterialFolder",
                "EnvFolder", "CommentsFolder", "FavoriteFolder", "SelectionSetFolder"
            };

            int count = 0;
            while (feat != null && count < maxFeatures)
            {
                string tName = Safe(() => feat.GetTypeName2(), "");
                if (!systemTypes.Contains(tName))
                {
                    bool suppressed = false;
                    try
                    {
                        if (feat.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null) is bool[] b && b.Length > 0)
                            suppressed = b[0];
                    }
                    catch { }

                    var fEntry = new Dictionary<string, object>
                    {
                        ["name"] = Safe(() => feat.Name, ""),
                        ["type"] = tName,
                        ["suppressed"] = suppressed
                    };

                    if (includeDims)
                    {
                        var dims = CollectDimsOnFeatureAndSubSketches(feat);
                        if (dims.Count > 0) fEntry["dimensions"] = dims;
                    }

                    features.Add(fEntry);
                    count++;
                }
                feat = feat.GetNextFeature() as IFeature;
            }

            return Ok("doc_info", $"已读取文档信息与 {features.Count} 个特征", new Dictionary<string, object>
            {
                ["title"] = Safe(() => doc.GetTitle(), ""),
                ["path"] = Safe(() => doc.GetPathName(), ""),
                ["docType"] = DocTypeName(doc.GetType()),
                ["activeConfiguration"] = Safe(() => doc.ConfigurationManager?.ActiveConfiguration?.Name, ""),
                ["configurations"] = configs,
                ["featureCount"] = features.Count,
                ["features"] = features
            });
        }

        private Dictionary<string, object> ExecuteGetSelection(Dictionary<string, object> args)
        {
            int maxItems = Math.Max(1, JsonHelper.GetInt(args, "maxItems", 25));
            var snap = _selectionExtractor.CaptureCurrentSelection(maxItems);
            return Ok("get_selection", $"已提取 {snap.items.Count} 个当前选中项及精确测量结果", snap.ToDictionary());
        }

        /// <summary>
        /// Universal 2D CAD drawing export (.dxf / .dwg):
        /// - Drawing (.SLDDRW): exports drawing sheet(s) directly to DXF/DWG.
        /// - Part (.SLDPRT) with selected planar Face: exports 1:1 face contour & holes DXF/DWG (ideal for laser/CNC!).
        /// - Sheet-Metal Part (.SLDPRT): exports 1:1 unfolded flat-pattern DXF/DWG (with optional bend lines).
        /// - Standard Part (.SLDPRT): exports 2D projection views (*Current or *Front/*Top/*Right) OR creates 3-view drawing DXF.
        /// - Assembly (.SLDASM): generates temporary 3-view 2D drawing and exports DXF/DWG!
        /// </summary>
        private Dictionary<string, object> ExecuteExport2D(string actionAlias, Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            string defaultFmt = actionAlias == "export_dwg" ? "dwg" : "dxf";
            string format = (JsonHelper.GetString(args, "format", defaultFmt) ?? defaultFmt).Trim().TrimStart('.').ToLowerInvariant();
            if (format != "dwg" && format != "dxf") format = "dxf";

            string mode = (JsonHelper.GetString(args, "mode", "auto") ?? "auto").Trim().ToLowerInvariant();
            int docType = doc.GetType();

            // 1. Drawing Document (.SLDDRW)
            if (docType == (int)swDocumentTypes_e.swDocDRAWING)
            {
                string outPath = ResolveOutputPath(doc, JsonHelper.GetString(args, "outputPath", null), "", "." + format);
                SaveCopyAs(doc, outPath, null);
                return Ok("export_2d", $"工程图已导出为 {format.ToUpperInvariant()}: {outPath}", new Dictionary<string, object>
                {
                    ["outputPath"] = outPath,
                    ["exportKind"] = "drawing_sheet",
                    ["format"] = format
                });
            }

            // 2. If user explicitly requested 3-view engineering drawing export or active doc is an Assembly
            if (mode == "three_views" || mode == "auto_three_view" || docType == (int)swDocumentTypes_e.swDocASSEMBLY)
            {
                var drwArgs = new Dictionary<string, object>(args)
                {
                    ["exportFormat"] = format,
                    ["keepDrawing"] = JsonHelper.GetBool(args, "keepDrawing", false)
                };
                return ExecuteCreateDrawing(drwArgs);
            }

            // 3. Part Document (.SLDPRT)
            if (docType == (int)swDocumentTypes_e.swDocPART && doc is IPartDoc part)
            {
                string modelPath = doc.GetPathName();
                if (string.IsNullOrWhiteSpace(modelPath))
                {
                    // ExportToDWG2 requires the model to have a saved file path; save to temp if unsaved
                    string tempPart = Path.Combine(Path.GetTempPath(), SafeFileStem(doc.GetTitle()) + ".SLDPRT");
                    int e = 0, w = 0;
                    doc.Extension.SaveAs3(tempPart, (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref e, ref w);
                    modelPath = doc.GetPathName();
                }

                // Check if user selected a planar face
                bool hasSelectedFace = HasSelectedPlanarFace(doc);
                bool hasSheetMetal = HasSheetMetalFeature(doc);
                double[] alignment = new double[12] { 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1 };

                if (mode == "selected_face" || (mode == "auto" && hasSelectedFace))
                {
                    if (!hasSelectedFace)
                    {
                        throw new InvalidOperationException("请先在模型上点选一个需要导出 1:1 轮廓的平面（Face）。");
                    }
                    string outPath = ResolveOutputPath(doc, JsonHelper.GetString(args, "outputPath", null), "_选面1比1", "." + format);
                    bool ok = part.ExportToDWG2(
                        outPath,
                        modelPath,
                        (int)swExportToDWG_e.swExportToDWG_ExportSelectedFacesOrLoops,
                        true,
                        alignment,
                        false,
                        false,
                        0,
                        null);
                    if (!ok || !File.Exists(outPath))
                    {
                        throw new InvalidOperationException("导出选中面 DXF/DWG 失败，请确认所选面为平面。");
                    }
                    return Ok("export_2d", $"已将当前选中平面 1:1 导出为 {format.ToUpperInvariant()}: {outPath}", new Dictionary<string, object>
                    {
                        ["outputPath"] = outPath,
                        ["exportKind"] = "selected_planar_face_1to1",
                        ["format"] = format
                    });
                }

                if (mode == "sheet_metal" || (mode == "auto" && hasSheetMetal))
                {
                    bool includeBendLines = JsonHelper.GetBool(args, "includeBendLines", true);
                    bool includeSketches = JsonHelper.GetBool(args, "includeSketches", false);
                    // Bitmask for ExportToDWG2 SheetMetalOptions:
                    // bit 0 (1) = geometry, bit 1 (2) = hidden edges, bit 2 (4) = bend lines, bit 3 (8) = sketches
                    int smOpts = 1 | (includeBendLines ? 4 : 0) | (includeSketches ? 8 : 0);
                    string outPath = ResolveOutputPath(doc, JsonHelper.GetString(args, "outputPath", null), "_钣金展开", "." + format);
                    bool ok = part.ExportToDWG2(
                        outPath,
                        modelPath,
                        (int)swExportToDWG_e.swExportToDWG_ExportSheetMetal,
                        true,
                        alignment,
                        false,
                        false,
                        smOpts,
                        null);
                    if (ok && File.Exists(outPath))
                    {
                        return Ok("export_2d", $"钣金 1:1 展开图已导出为 {format.ToUpperInvariant()}: {outPath}", new Dictionary<string, object>
                        {
                            ["outputPath"] = outPath,
                            ["exportKind"] = "sheet_metal_flat_pattern",
                            ["includeBendLines"] = includeBendLines,
                            ["format"] = format
                        });
                    }
                }

                // Default Part 2D projection views export (*Front, *Top, *Right or *Current)
                bool multiView = JsonHelper.GetBool(args, "multiView", true);
                string[] views = multiView
                    ? new[] { "*Front", "*Top", "*Right" }
                    : new[] { JsonHelper.GetString(args, "view", "*Current") };

                string viewOutPath = ResolveOutputPath(doc, JsonHelper.GetString(args, "outputPath", null), multiView ? "_三视图" : "_视图", "." + format);
                bool viewOk = part.ExportToDWG2(
                    viewOutPath,
                    modelPath,
                    (int)swExportToDWG_e.swExportToDWG_ExportAnnotationViews,
                    true,
                    alignment,
                    false,
                    false,
                    0,
                    views);
                if (!viewOk || !File.Exists(viewOutPath))
                {
                    throw new InvalidOperationException("导出零件二维视图 DXF/DWG 失败。");
                }
                return Ok("export_2d", $"零件二维视图已导出为 {format.ToUpperInvariant()}: {viewOutPath}", new Dictionary<string, object>
                {
                    ["outputPath"] = viewOutPath,
                    ["exportKind"] = "part_projection_views",
                    ["views"] = views,
                    ["format"] = format
                });
            }

            throw new InvalidOperationException("不支持当前文档类型的 2D 导出。");
        }

        private Dictionary<string, object> ExecuteExportPdf(Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            string outPath = ResolveOutputPath(doc, JsonHelper.GetString(args, "outputPath", null), "", ".pdf");
            object pdfDataObj = null;

            if (doc.GetType() == (int)swDocumentTypes_e.swDocDRAWING)
            {
                var pdfData = _swApp.GetExportFileData((int)swExportDataFileType_e.swExportPdfData) as IExportPdfData;
                if (pdfData != null)
                {
                    pdfData.ViewPdfAfterSaving = false;
                    bool currentOnly = JsonHelper.GetBool(args, "currentSheetOnly", false);
                    pdfData.SetSheets(
                        currentOnly
                            ? (int)swExportDataSheetsToExport_e.swExportData_ExportCurrentSheet
                            : (int)swExportDataSheetsToExport_e.swExportData_ExportAllSheets,
                        null);
                    pdfDataObj = pdfData;
                }
            }

            SaveCopyAs(doc, outPath, pdfDataObj);
            return Ok("export_pdf", $"已成功导出 PDF: {outPath}", new Dictionary<string, object>
            {
                ["outputPath"] = outPath
            });
        }

        /// <summary>
        /// Automatically creates a 2D Drawing (.SLDDRW) with standard three-views (+ optional isometric view)
        /// from the active Part or Assembly, and optionally exports DXF / DWG / PDF immediately!
        /// </summary>
        private Dictionary<string, object> ExecuteCreateDrawing(Dictionary<string, object> args)
        {
            var sourceDoc = RequireActiveDoc();
            if (sourceDoc.GetType() == (int)swDocumentTypes_e.swDocDRAWING)
            {
                throw new InvalidOperationException("当前文档已经是工程图（.SLDDRW），可直接调用 export_2d 或 export_pdf。");
            }

            string sourcePath = sourceDoc.GetPathName();
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                throw new InvalidOperationException("请先保存当前三维模型（生成二维工程图需要关联已保存的模型文件路径）。");
            }

            string templatePath = ResolveDrawingTemplatePath();
            // Paper size 9 = swDwgPaperA3size (0.42m x 0.297m landscape)
            var drwModel = _swApp.NewDocument(templatePath, (int)swDwgPaperSizes_e.swDwgPaperA3size, 0.42, 0.297) as IModelDoc2;
            if (drwModel == null || !(drwModel is IDrawingDoc drw))
            {
                throw new InvalidOperationException($"无法新建二维工程图（模板路径: {templatePath}）。请在 SOLIDWORKS 系统选项 -> 默认模板 中确认工程图模板可用。");
            }

            bool thirdAngle = JsonHelper.GetBool(args, "thirdAngle", false);
            bool createdViews = thirdAngle
                ? drw.Create3rdAngleViews2(sourcePath)
                : drw.Create1stAngleViews2(sourcePath);

            if (JsonHelper.GetBool(args, "includeIsometric", true))
            {
                try { drw.CreateDrawViewFromModelView3(sourcePath, "*等轴测", 0.33, 0.21, 0); } catch { }
                try { drw.CreateDrawViewFromModelView3(sourcePath, "*Isometric", 0.33, 0.21, 0); } catch { }
            }

            drwModel.EditRebuild3();
            drwModel.ViewZoomtofit2();

            var outputs = new Dictionary<string, object>
            {
                ["sourceModel"] = sourcePath,
                ["viewsCreated"] = createdViews,
                ["projection"] = thirdAngle ? "ThirdAngle" : "FirstAngle_GB"
            };

            string exportFmt = (JsonHelper.GetString(args, "exportFormat", "dxf") ?? "").Trim().TrimStart('.').ToLowerInvariant();
            bool keepDrawing = JsonHelper.GetBool(args, "keepDrawing", true);

            if (!string.IsNullOrEmpty(exportFmt) && (exportFmt == "dxf" || exportFmt == "dwg" || exportFmt == "pdf"))
            {
                string outFile = ResolveOutputPath(sourceDoc, JsonHelper.GetString(args, "outputPath", null), "_工程图", "." + exportFmt);
                SaveCopyAs(drwModel, outFile, null);
                outputs["outputPath"] = outFile;
                outputs["format"] = exportFmt;
            }

            if (keepDrawing)
            {
                string slddrwOut = JsonHelper.GetString(args, "drawingPath", null);
                if (!string.IsNullOrWhiteSpace(slddrwOut))
                {
                    EnsureParentDir(slddrwOut);
                    int e = 0, w = 0;
                    drwModel.Extension.SaveAs3(slddrwOut, (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref e, ref w);
                    outputs["drawingPath"] = slddrwOut;
                }
            }
            else
            {
                string tempTitle = drwModel.GetTitle();
                _swApp.CloseDoc(tempTitle);
            }

            string msg = outputs.ContainsKey("outputPath")
                ? $"已生成标准三视图并导出为: {outputs["outputPath"]}"
                : "已为当前模型创建标准三视图二维工程图";

            return Ok("create_drawing", msg, outputs);
        }

        private Dictionary<string, object> ExecuteExport3D(string actionAlias, Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            string defaultFmt = "step";
            if (actionAlias == "export_stl") defaultFmt = "stl";
            else if (actionAlias == "export_iges") defaultFmt = "igs";

            string format = (JsonHelper.GetString(args, "format", defaultFmt) ?? defaultFmt).Trim().TrimStart('.').ToLowerInvariant();
            string ext;
            switch (format)
            {
                case "step":
                case "stp":
                    ext = ".STEP";
                    break;
                case "stl":
                    ext = ".STL";
                    break;
                case "iges":
                case "igs":
                    ext = ".IGS";
                    break;
                case "parasolid":
                case "x_t":
                case "xt":
                    ext = ".x_t";
                    break;
                case "3mf":
                    ext = ".3mf";
                    break;
                default:
                    throw new InvalidOperationException($"不支持的 3D 导出格式 `{format}`（支持 step, stl, igs, x_t, 3mf）。");
            }

            string outPath = ResolveOutputPath(doc, JsonHelper.GetString(args, "outputPath", null), "", ext);
            SaveCopyAs(doc, outPath, null);

            return Ok("export_3d", $"3D 模型已导出为 {ext}: {outPath}", new Dictionary<string, object>
            {
                ["outputPath"] = outPath,
                ["format"] = ext.TrimStart('.').ToLowerInvariant()
            });
        }

        private Dictionary<string, object> ExecuteBatchExportAssembly(Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            if (doc.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY || !(doc is IAssemblyDoc assy))
            {
                throw new InvalidOperationException("batch_export_assembly 仅适用于装配体文档（.SLDASM）。");
            }

            string format = (JsonHelper.GetString(args, "format", "step") ?? "step").Trim().TrimStart('.').ToLowerInvariant();
            bool sheetMetalOnlyDxf = format == "sheet_metal_dxf" || JsonHelper.GetBool(args, "sheetMetalOnly", false);
            string baseDir = JsonHelper.GetString(args, "outputDir", null);
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                string docDir = GetDocDirectoryOrDesktop(doc);
                baseDir = Path.Combine(docDir, SafeFileStem(doc.GetTitle()) + "_批量导出_" + format.ToUpperInvariant());
            }
            Directory.CreateDirectory(baseDir);

            var exportedFiles = new List<string>();
            var skipped = new List<string>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (assy.GetComponents(false) is object[] comps)
            {
                double[] alignment = new double[12] { 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1 };
                foreach (object co in comps)
                {
                    if (!(co is IComponent2 comp) || Safe(() => comp.IsSuppressed(), false)) continue;
                    var compDoc = Safe(() => comp.GetModelDoc2() as IModelDoc2, null);
                    if (compDoc == null || compDoc.GetType() != (int)swDocumentTypes_e.swDocPART) continue;

                    string compPath = Safe(() => compDoc.GetPathName(), "");
                    string key = string.IsNullOrEmpty(compPath) ? compDoc.GetTitle() : compPath;
                    if (!seenPaths.Add(key)) continue;

                    string stem = SafeFileStem(Path.GetFileNameWithoutExtension(key));
                    try
                    {
                        if (sheetMetalOnlyDxf || format == "dxf" || format == "dwg")
                        {
                            if (!HasSheetMetalFeature(compDoc))
                            {
                                skipped.Add(stem + " (非钣金件)");
                                continue;
                            }
                            string ext = format == "dwg" ? ".dwg" : ".dxf";
                            string outFile = Path.Combine(baseDir, stem + "_展开" + ext);
                            bool ok = ((IPartDoc)compDoc).ExportToDWG2(
                                outFile, compPath, (int)swExportToDWG_e.swExportToDWG_ExportSheetMetal,
                                true, alignment, false, false, 5, null);
                            if (ok && File.Exists(outFile)) exportedFiles.Add(outFile);
                            else skipped.Add(stem + " (展开导出失败)");
                        }
                        else
                        {
                            string ext = format == "stl" ? ".STL" : (format == "igs" ? ".IGS" : ".STEP");
                            string outFile = Path.Combine(baseDir, stem + ext);
                            SaveCopyAs(compDoc, outFile, null);
                            exportedFiles.Add(outFile);
                        }
                    }
                    catch (Exception ex)
                    {
                        skipped.Add($"{stem} ({ex.Message})");
                    }
                }
            }

            return Ok("batch_export_assembly", $"批量导出完成：成功 {exportedFiles.Count} 个零件 -> {baseDir}", new Dictionary<string, object>
            {
                ["outputDir"] = baseDir,
                ["exportedCount"] = exportedFiles.Count,
                ["exportedFiles"] = exportedFiles,
                ["skipped"] = skipped
            });
        }

        private Dictionary<string, object> ExecuteExportBom(Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            if (doc.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY || !(doc is IAssemblyDoc assy))
            {
                throw new InvalidOperationException("export_bom 仅适用于装配体文档（.SLDASM）。");
            }

            bool topLevelOnly = JsonHelper.GetBool(args, "topLevelOnly", false);
            bool saveCsv = JsonHelper.GetBool(args, "saveCsv", true);

            var bomMap = new Dictionary<string, BomAccumulator>(StringComparer.OrdinalIgnoreCase);
            if (assy.GetComponents(topLevelOnly) is object[] comps)
            {
                foreach (object co in comps)
                {
                    if (!(co is IComponent2 comp) || Safe(() => comp.IsSuppressed(), false)) continue;
                    string path = Safe(() => comp.GetPathName(), "");
                    string cfg = Safe(() => comp.ReferencedConfiguration, "Default");
                    var cDoc = Safe(() => comp.GetModelDoc2() as IModelDoc2, null);

                    int modelType = cDoc != null ? cDoc.GetType() : (int)swDocumentTypes_e.swDocPART;
                    if (!topLevelOnly && modelType == (int)swDocumentTypes_e.swDocASSEMBLY)
                    {
                        continue;
                    }

                    string partName = !string.IsNullOrEmpty(path)
                        ? Path.GetFileNameWithoutExtension(path)
                        : Safe(() => comp.Name2, "Component");
                    string key = $"{path}|{cfg}|{partName}";

                    if (!bomMap.TryGetValue(key, out var acc))
                    {
                        acc = new BomAccumulator
                        {
                            PartName = partName,
                            DocType = DocTypeName(modelType),
                            Configuration = cfg,
                            FilePath = path,
                            Quantity = 0
                        };

                        if (cDoc != null)
                        {
                            var props = ReadAllCustomProperties(cDoc, cfg);
                            acc.PartNumber = FirstNonEmpty(props, "代号", "图号", "PartNo", "Part Number", "PartNumber", "编码");
                            acc.Description = FirstNonEmpty(props, "名称", "描述", "Description", "规格", "Title");
                            acc.Material = FirstNonEmpty(props, "材料", "材质", "Material");

                            if (string.IsNullOrEmpty(acc.Material) && cDoc is IPartDoc pd)
                            {
                                string db = "";
                                acc.Material = Safe(() => pd.GetMaterialPropertyName2(cfg, out db), "");
                            }

                            try
                            {
                                var mp = cDoc.Extension?.CreateMassProperty() as IMassProperty;
                                if (mp != null && mp.Mass > 0)
                                {
                                    acc.UnitMassGrams = Math.Round(mp.Mass * 1000.0, 2);
                                }
                            }
                            catch { }
                        }

                        try
                        {
                            if (comp.GetBox(false, false) is double[] b && b.Length >= 6)
                            {
                                double dx = Math.Abs(b[3] - b[0]) * 1000.0;
                                double dy = Math.Abs(b[4] - b[1]) * 1000.0;
                                double dz = Math.Abs(b[5] - b[2]) * 1000.0;
                                if (dx < 1e7) acc.SizeMm = $"{dx:0.#}×{dy:0.#}×{dz:0.#}";
                            }
                        }
                        catch { }

                        bomMap[key] = acc;
                    }
                    acc.Quantity++;
                }
            }

            var rows = new List<Dictionary<string, object>>();
            var csv = new StringBuilder();
            csv.AppendLine("序号,零件名称,代号/图号,名称/规格,类型,配置,数量,材料,外形尺寸(mm),单重(g),总重(g),文件路径");

            int index = 1;
            foreach (var acc in bomMap.Values)
            {
                double totalMass = Math.Round(acc.UnitMassGrams * acc.Quantity, 2);
                rows.Add(new Dictionary<string, object>
                {
                    ["index"] = index,
                    ["partName"] = acc.PartName,
                    ["partNumber"] = acc.PartNumber ?? "",
                    ["description"] = acc.Description ?? "",
                    ["docType"] = acc.DocType,
                    ["configuration"] = acc.Configuration,
                    ["quantity"] = acc.Quantity,
                    ["material"] = acc.Material ?? "",
                    ["sizeMm"] = acc.SizeMm ?? "",
                    ["unitMassG"] = acc.UnitMassGrams,
                    ["totalMassG"] = totalMass,
                    ["filePath"] = acc.FilePath ?? ""
                });

                csv.AppendLine(string.Join(",",
                    index,
                    CsvEscape(acc.PartName),
                    CsvEscape(acc.PartNumber),
                    CsvEscape(acc.Description),
                    CsvEscape(acc.DocType),
                    CsvEscape(acc.Configuration),
                    acc.Quantity,
                    CsvEscape(acc.Material),
                    CsvEscape(acc.SizeMm),
                    acc.UnitMassGrams,
                    totalMass,
                    CsvEscape(acc.FilePath)));
                index++;
            }

            string csvPath = null;
            if (saveCsv)
            {
                csvPath = ResolveOutputPath(doc, JsonHelper.GetString(args, "outputPath", null), "_BOM物料清单", ".csv");
                // Write UTF-8 WITH BOM so Microsoft Excel / WPS opens Chinese columns cleanly!
                File.WriteAllText(csvPath, csv.ToString(), new UTF8Encoding(true));
            }

            return Ok("export_bom", $"已提取 {rows.Count} 种零部件 BOM 清单" + (csvPath != null ? $": {csvPath}" : ""), new Dictionary<string, object>
            {
                ["uniqueItems"] = rows.Count,
                ["csvPath"] = csvPath ?? "",
                ["items"] = rows
            });
        }

        private Dictionary<string, object> ExecuteCheckInterference(Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            if (doc.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY || !(doc is IAssemblyDoc assy))
            {
                throw new InvalidOperationException("check_interference 仅适用于装配体文档（.SLDASM）。");
            }

            var mgr = assy.InterferenceDetectionManager;
            if (mgr == null)
            {
                throw new InvalidOperationException("无法初始化装配体干涉检查管理器。");
            }

            try
            {
                mgr.TreatCoincidenceAsInterference = JsonHelper.GetBool(args, "treatCoincidenceAsInterference", false);
                mgr.TreatSubAssembliesAsComponents = JsonHelper.GetBool(args, "treatSubAssembliesAsComponents", false);
                mgr.IncludeMultibodyPartInterferences = true;
                mgr.IgnoreHiddenBodies = true;

                object rawList = mgr.GetInterferences();
                int total = mgr.GetInterferenceCount();
                var details = new List<Dictionary<string, object>>();

                if (rawList is object[] arr)
                {
                    int cap = Math.Min(arr.Length, 50);
                    for (int i = 0; i < cap; i++)
                    {
                        if (arr[i] is IInterference inf)
                        {
                            var compNames = new List<string>();
                            if (inf.Components is object[] icomps)
                            {
                                foreach (object c in icomps)
                                {
                                    if (c is IComponent2 c2) compNames.Add(c2.Name2);
                                }
                            }
                            details.Add(new Dictionary<string, object>
                            {
                                ["index"] = i + 1,
                                ["components"] = compNames,
                                ["volumeMm3"] = Math.Round(inf.Volume * 1e9, 4),
                                ["isFastener"] = Safe(() => inf.IsFastener, false)
                            });
                        }
                    }
                }

                return Ok("check_interference", total == 0 ? "装配体零干涉！" : $"检测到 {total} 处零部件干涉", new Dictionary<string, object>
                {
                    ["interferenceCount"] = total,
                    ["interferences"] = details
                });
            }
            finally
            {
                try { mgr.Done(); } catch { }
            }
        }

        private Dictionary<string, object> ExecuteMassProperties()
        {
            var doc = RequireActiveDoc();
            var mp = doc.Extension?.CreateMassProperty() as IMassProperty;
            if (mp == null)
            {
                throw new InvalidOperationException("当前文档不支持计算质量属性（请确认模型中包含实体或为零件/装配体）。");
            }

            var data = new Dictionary<string, object>
            {
                ["massKg"] = Math.Round(mp.Mass, 6),
                ["massG"] = Math.Round(mp.Mass * 1000.0, 3),
                ["volumeMm3"] = Math.Round(mp.Volume * 1e9, 3),
                ["volumeCm3"] = Math.Round(mp.Volume * 1e6, 4),
                ["surfaceAreaMm2"] = Math.Round(mp.SurfaceArea * 1e6, 3),
                ["densityGCm3"] = Math.Round(mp.Density / 1000.0, 4)
            };

            if (mp.CenterOfMass is double[] com && com.Length >= 3)
            {
                data["centerOfMassMm"] = new[]
                {
                    Math.Round(com[0] * 1000.0, 4),
                    Math.Round(com[1] * 1000.0, 4),
                    Math.Round(com[2] * 1000.0, 4)
                };
            }

            // Overall 3D bounding box
            try
            {
                double[] box = null;
                if (doc is IPartDoc pd)
                    box = pd.GetPartBox(true) as double[];
                else if (doc is IAssemblyDoc ad)
                    box = ad.GetBox((int)swBoundingBoxOptions_e.swBoundingBoxIncludeRefPlanes) as double[];

                if (box != null && box.Length >= 6)
                {
                    data["boundingBoxMm"] = new Dictionary<string, object>
                    {
                        ["dx"] = Math.Round(Math.Abs(box[3] - box[0]) * 1000.0, 3),
                        ["dy"] = Math.Round(Math.Abs(box[4] - box[1]) * 1000.0, 3),
                        ["dz"] = Math.Round(Math.Abs(box[5] - box[2]) * 1000.0, 3)
                    };
                }
            }
            catch { }

            return Ok("mass_properties", $"质量: {data["massG"]} g，体积: {data["volumeCm3"]} cm³", data);
        }

        private Dictionary<string, object> ExecuteSetDimension(Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            var updates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            string singleName = JsonHelper.GetString(args, "name", null);
            if (!string.IsNullOrWhiteSpace(singleName) && args.TryGetValue("value", out object singleVal) && singleVal != null)
            {
                updates[singleName] = Convert.ToDouble(singleVal);
            }

            var batchDict = JsonHelper.GetDict(args, "dimensions");
            if (batchDict != null)
            {
                foreach (var kv in batchDict)
                {
                    if (kv.Value != null) updates[kv.Key] = Convert.ToDouble(kv.Value);
                }
            }

            if (updates.Count == 0)
            {
                throw new InvalidOperationException("请提供尺寸名称与目标数值，例如 {\"name\":\"D1@草图1\", \"value\":50} 或 {\"dimensions\":{\"D1@草图1\":50}}（单位：线性尺寸默认 mm，角度默认 deg）。");
            }

            string explicitUnit = (JsonHelper.GetString(args, "unit", "") ?? "").Trim().ToLowerInvariant();
            var results = new List<Dictionary<string, object>>();

            foreach (var kv in updates)
            {
                var dim = doc.Parameter(kv.Key) as IDimension;
                if (dim == null)
                {
                    throw new InvalidOperationException($"未找到尺寸参数 `{kv.Key}`（完整格式示例：D1@草图1 或 D1@凸台-拉伸1）。");
                }

                swDimensionType_e dt = (swDimensionType_e)Safe(() => dim.GetType(), 0);
                double oldSys = dim.SystemValue;
                double newSys;
                string unitUsed;

                if (explicitUnit == "rad")
                {
                    newSys = kv.Value;
                    unitUsed = "rad";
                }
                else if (explicitUnit == "m")
                {
                    newSys = kv.Value;
                    unitUsed = "m";
                }
                else if (explicitUnit == "deg" || dt == swDimensionType_e.swAngularDimension || dt == swDimensionType_e.swAngularOrdinateDimension)
                {
                    newSys = kv.Value * (Math.PI / 180.0);
                    unitUsed = "deg";
                }
                else if (dt == swDimensionType_e.swScalarDimension)
                {
                    newSys = kv.Value;
                    unitUsed = "";
                }
                else
                {
                    newSys = kv.Value / 1000.0; // mm -> m
                    unitUsed = "mm";
                }

                int setErr = dim.SetSystemValue3(newSys, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                double oldHuman = unitUsed == "mm" ? oldSys * 1000.0 : (unitUsed == "deg" ? oldSys * (180.0 / Math.PI) : oldSys);

                results.Add(new Dictionary<string, object>
                {
                    ["name"] = kv.Key,
                    ["oldValue"] = Math.Round(oldHuman, 5),
                    ["newValue"] = kv.Value,
                    ["unit"] = unitUsed,
                    ["status"] = setErr == (int)swSetValueReturnStatus_e.swSetValue_Successful ? "updated" : $"code_{setErr}"
                });
            }

            doc.EditRebuild3();
            doc.GraphicsRedraw2();

            return Ok("set_dimension", $"已更新 {results.Count} 个尺寸参数并完成模型重建", new Dictionary<string, object>
            {
                ["updated"] = results
            });
        }

        private Dictionary<string, object> ExecuteFeatureState(Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            string featName = JsonHelper.GetString(args, "name", null);
            string persistRef = JsonHelper.GetString(args, "persistRef", null);
            string op = (JsonHelper.GetString(args, "operation", "select") ?? "select").Trim().ToLowerInvariant();

            IFeature target = null;
            if (!string.IsNullOrWhiteSpace(persistRef))
            {
                try
                {
                    byte[] pid = Convert.FromBase64String(persistRef);
                    target = doc.Extension?.GetObjectByPersistReference3(pid, out int _) as IFeature;
                }
                catch { }
            }

            if (target == null && !string.IsNullOrWhiteSpace(featName))
            {
                var f = doc.FirstFeature() as IFeature;
                while (f != null)
                {
                    if (string.Equals(f.Name, featName, StringComparison.OrdinalIgnoreCase))
                    {
                        target = f;
                        break;
                    }
                    f = f.GetNextFeature() as IFeature;
                }
            }

            if (target == null)
            {
                throw new InvalidOperationException($"未找到目标特征 `{featName ?? persistRef}`。");
            }

            string originalName = target.Name;
            switch (op)
            {
                case "suppress":
                    target.SetSuppression2((int)swFeatureSuppressionAction_e.swSuppressFeature, (int)swInConfigurationOpts_e.swThisConfiguration, null);
                    doc.EditRebuild3();
                    break;
                case "unsuppress":
                    target.SetSuppression2((int)swFeatureSuppressionAction_e.swUnSuppressFeature, (int)swInConfigurationOpts_e.swThisConfiguration, null);
                    doc.EditRebuild3();
                    break;
                case "rename":
                    string newName = JsonHelper.GetString(args, "newName", "");
                    if (string.IsNullOrWhiteSpace(newName)) throw new InvalidOperationException("重命名特征需要提供 newName。");
                    target.Name = newName;
                    break;
                case "select":
                    doc.ClearSelection2(true);
                    target.Select2(false, 0);
                    break;
                case "delete":
                    doc.ClearSelection2(true);
                    target.Select2(false, 0);
                    doc.EditDelete();
                    doc.EditRebuild3();
                    return Ok("feature_state", $"已删除特征 `{originalName}`", new Dictionary<string, object>
                    {
                        ["featureName"] = originalName,
                        ["operation"] = "delete"
                    });
                default:
                    throw new InvalidOperationException($"不支持的特征操作 `{op}`（支持 suppress, unsuppress, rename, select, delete）。");
            }

            return Ok("feature_state", $"特征 `{originalName}` 已执行 `{op}`", new Dictionary<string, object>
            {
                ["featureName"] = target.Name,
                ["operation"] = op
            });
        }

        private Dictionary<string, object> ExecuteCustomProperties(Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            string configName = JsonHelper.GetString(args, "configuration", "");
            var mgr = doc.Extension?.CustomPropertyManager[configName ?? ""];
            if (mgr == null)
            {
                throw new InvalidOperationException("无法访问文档自定义属性管理器。");
            }

            var toSet = JsonHelper.GetDict(args, "set");
            var written = new List<string>();
            if (toSet != null && toSet.Count > 0)
            {
                foreach (var kv in toSet)
                {
                    mgr.Add3(
                        kv.Key,
                        (int)swCustomInfoType_e.swCustomInfoText,
                        Convert.ToString(kv.Value ?? ""),
                        (int)swCustomPropertyAddOption_e.swCustomPropertyDeleteAndAdd);
                    written.Add(kv.Key);
                }
            }

            string activeCfg = Safe(() => doc.ConfigurationManager?.ActiveConfiguration?.Name, "");
            var allProps = ReadAllCustomProperties(doc, string.IsNullOrEmpty(configName) ? activeCfg : configName);

            return Ok("custom_properties", written.Count > 0 ? $"已写入 {written.Count} 项属性并读取最新属性表" : $"已读取 {allProps.Count} 项自定义属性", new Dictionary<string, object>
            {
                ["configuration"] = configName ?? "",
                ["writtenKeys"] = written,
                ["properties"] = allProps
            });
        }

        private Dictionary<string, object> ExecuteCaptureScreenshot(Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            string viewName = JsonHelper.GetString(args, "view", null);
            if (!string.IsNullOrWhiteSpace(viewName))
            {
                ApplyStandardView(doc, viewName);
            }
            if (JsonHelper.GetBool(args, "zoomToFit", true))
            {
                doc.ViewZoomtofit2();
            }

            string outPng = ResolveOutputPath(doc, JsonHelper.GetString(args, "outputPath", null), "_截图", ".png");
            string tempBmp = Path.Combine(Path.GetTempPath(), "sw_acp_cap_" + Guid.NewGuid().ToString("N") + ".bmp");
            try
            {
                bool saved = doc.SaveBMP(tempBmp, 0, 0);
                if (!saved || !File.Exists(tempBmp))
                {
                    throw new InvalidOperationException("视口截图失败。");
                }
                using (var bmp = new Bitmap(tempBmp))
                {
                    bmp.Save(outPng, ImageFormat.Png);
                }
            }
            finally
            {
                try { if (File.Exists(tempBmp)) File.Delete(tempBmp); } catch { }
            }

            return Ok("capture_screenshot", $"已保存当前视口截图: {outPng}", new Dictionary<string, object>
            {
                ["outputPath"] = outPng
            });
        }

        private Dictionary<string, object> ExecuteSetView(Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            string view = JsonHelper.GetString(args, "view", "iso");
            ApplyStandardView(doc, view);
            if (JsonHelper.GetBool(args, "zoomToFit", true))
            {
                doc.ViewZoomtofit2();
            }
            return Ok("set_view", $"已切换视角至 `{view}` 并适屏缩放", new Dictionary<string, object>
            {
                ["view"] = view
            });
        }

        private Dictionary<string, object> ExecuteRebuildSave(Dictionary<string, object> args)
        {
            var doc = RequireActiveDoc();
            bool topOnly = JsonHelper.GetBool(args, "topOnly", false);
            bool rebuilt = doc.ForceRebuild3(topOnly);
            bool saved = false;
            if (JsonHelper.GetBool(args, "save", false) && !string.IsNullOrWhiteSpace(doc.GetPathName()))
            {
                int e = 0, w = 0;
                saved = doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w);
            }
            return Ok("rebuild_save", saved ? "模型已强制重建并保存" : "模型已强制重建", new Dictionary<string, object>
            {
                ["rebuilt"] = rebuilt,
                ["saved"] = saved
            });
        }

        private Dictionary<string, object> ExecuteRunMacro(Dictionary<string, object> args)
        {
            string macroPath = JsonHelper.GetString(args, "path", "");
            if (string.IsNullOrWhiteSpace(macroPath) || !File.Exists(macroPath))
            {
                throw new InvalidOperationException($"宏文件不存在: {macroPath}");
            }
            string moduleName = JsonHelper.GetString(args, "module", "SolidWorksMacro");
            string procName = JsonHelper.GetString(args, "procedure", "main");
            bool keepChildWindows = SwModuleHelpers.GetBoolAny(args, false, "keepChildWindows", "keep_child_windows");

            var beforeTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in SwModuleHelpers.GetOpenDocumentsSafe(_swApp))
            {
                string t = SwModuleHelpers.Safe(() => d.GetTitle(), "");
                if (!string.IsNullOrWhiteSpace(t)) beforeTitles.Add(t);
            }
            int windowsBefore = SwModuleHelpers.GetOpenModelWindowCount(_swApp);

            int err = 0;
            bool ok;
            try
            {
                ok = _swApp.RunMacro2(macroPath, moduleName, procName, (int)swRunMacroOption_e.swRunMacroUnloadAfterRun, out err);
            }
            finally
            {
                // Always restore DocumentVisible(true, ...) in case the macro toggled it off and failed/exited early.
                SwModuleHelpers.RestoreDocumentVisibility(_swApp);
            }

            if (!ok)
            {
                throw new InvalidOperationException($"宏执行失败 (errorCode={err})。");
            }

            string activeAfter = SwModuleHelpers.Safe(() => (_swApp.ActiveDoc as IModelDoc2)?.GetTitle(), "");
            var leakedTitles = new List<string>();
            foreach (var d in SwModuleHelpers.GetOpenDocumentsSafe(_swApp))
            {
                string t = SwModuleHelpers.Safe(() => d.GetTitle(), "");
                if (!string.IsNullOrWhiteSpace(t) && !beforeTitles.Contains(t))
                {
                    leakedTitles.Add(t);
                }
            }

            var autoClosed = (!keepChildWindows && leakedTitles.Count > 0)
                ? DocumentViewAndSelectionModule.AutoCleanupExcessPartWindows(_swApp, activeAfter, DocumentViewAndSelectionModule.WindowWarningThreshold, leakedTitles)
                : new List<string>();
            int windowsAfter = SwModuleHelpers.GetOpenModelWindowCount(_swApp);

            var data = new Dictionary<string, object>
            {
                ["macroPath"] = macroPath,
                ["openWindowCountBefore"] = windowsBefore,
                ["openWindowCountAfter"] = windowsAfter
            };
            if (leakedTitles.Count > 0) data["leakedWindows"] = leakedTitles;
            if (autoClosed.Count > 0) data["autoClosedWindows"] = autoClosed;
            string warn = DocumentViewAndSelectionModule.BuildWindowWarning(windowsAfter);
            if (!string.IsNullOrEmpty(warn)) data["windowWarning"] = warn;

            string msg = autoClosed.Count > 0
                ? $"宏执行完成: {macroPath}（已自动清理 {autoClosed.Count} 个新建零件子窗口）"
                : $"宏执行完成: {macroPath}";
            return Ok("run_macro", msg, data);
        }

        #region Helpers

        private class BomAccumulator
        {
            public string PartName;
            public string PartNumber;
            public string Description;
            public string DocType;
            public string Configuration;
            public string FilePath;
            public string Material;
            public string SizeMm;
            public double UnitMassGrams;
            public int Quantity;
        }

        private static void SaveCopyAs(IModelDoc2 doc, string outputPath, object exportData)
        {
            EnsureParentDir(outputPath);
            if (File.Exists(outputPath))
            {
                try { File.Delete(outputPath); } catch { }
            }
            int errors = 0;
            int warnings = 0;
            int opts = (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy);
            bool ok = doc.Extension.SaveAs3(
                outputPath,
                (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                opts,
                exportData,
                null,
                ref errors,
                ref warnings);
            if (!ok || !File.Exists(outputPath))
            {
                throw new InvalidOperationException($"导出文件失败: {outputPath} (Errors={errors}, Warnings={warnings})");
            }
        }

        private string ResolveDrawingTemplatePath()
        {
            string tpl = Safe(() => _swApp.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplateDrawing), "");
            if (!string.IsNullOrWhiteSpace(tpl) && File.Exists(tpl)) return tpl;

            string tplFolders = Safe(() => _swApp.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swFileLocationsDocumentTemplates), "");
            foreach (string folder in (tplFolders ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    if (Directory.Exists(folder))
                    {
                        var found = Directory.GetFiles(folder, "*.drwdot");
                        if (found.Length > 0) return found[0];
                    }
                }
                catch { }
            }

            var programDataTpls = Directory.Exists(@"C:\ProgramData\SOLIDWORKS")
                ? Directory.GetFiles(@"C:\ProgramData\SOLIDWORKS", "*.drwdot", SearchOption.AllDirectories)
                : new string[0];
            if (programDataTpls.Length > 0) return programDataTpls[0];

            return tpl ?? "";
        }

        private static bool HasSelectedPlanarFace(IModelDoc2 doc)
        {
            var selMgr = doc.SelectionManager as ISelectionMgr;
            if (selMgr == null) return false;
            int count = Safe(() => selMgr.GetSelectedObjectCount2(-1), 0);
            for (int i = 1; i <= count; i++)
            {
                int idx = i;
                if (Safe(() => selMgr.GetSelectedObject6(idx, -1), null) is IFace2 face)
                {
                    var surf = Safe(() => face.GetSurface() as ISurface, null);
                    if (surf != null && Safe(() => surf.IsPlane(), false))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool HasSheetMetalFeature(IModelDoc2 doc)
        {
            var f = doc.FirstFeature() as IFeature;
            while (f != null)
            {
                string tn = Safe(() => f.GetTypeName2(), "");
                if (string.Equals(tn, "SheetMetal", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tn, "FlatPattern", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tn, "SMBaseFlange", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                f = f.GetNextFeature() as IFeature;
            }
            return false;
        }

        private static List<Dictionary<string, object>> CollectDimsOnFeatureAndSubSketches(IFeature feat)
        {
            var list = new List<Dictionary<string, object>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Scan(IFeature target)
            {
                var dd = Safe(() => target.GetFirstDisplayDimension() as IDisplayDimension, null);
                int guard = 0;
                while (dd != null && guard++ < 30)
                {
                    var d = Safe(() => dd.GetDimension2(0) as IDimension, null);
                    if (d != null && !string.IsNullOrEmpty(d.FullName) && seen.Add(d.FullName))
                    {
                        swDimensionType_e dt = (swDimensionType_e)Safe(() => d.GetType(), 0);
                        double val = (dt == swDimensionType_e.swAngularDimension || dt == swDimensionType_e.swAngularOrdinateDimension)
                            ? d.SystemValue * (180.0 / Math.PI)
                            : (dt == swDimensionType_e.swScalarDimension ? d.SystemValue : d.SystemValue * 1000.0);
                        string unit = (dt == swDimensionType_e.swAngularDimension || dt == swDimensionType_e.swAngularOrdinateDimension)
                            ? "deg"
                            : (dt == swDimensionType_e.swScalarDimension ? "" : "mm");

                        list.Add(new Dictionary<string, object>
                        {
                            ["name"] = d.FullName,
                            ["value"] = Math.Round(val, 4),
                            ["unit"] = unit
                        });
                    }
                    dd = Safe(() => target.GetNextDisplayDimension(dd) as IDisplayDimension, null);
                }
            }

            Scan(feat);
            var sub = Safe(() => feat.GetFirstSubFeature() as IFeature, null);
            int sGuard = 0;
            while (sub != null && sGuard++ < 6)
            {
                Scan(sub);
                sub = Safe(() => sub.GetNextSubFeature() as IFeature, null);
            }
            return list;
        }

        private static Dictionary<string, string> ReadAllCustomProperties(IModelDoc2 doc, string activeConfig)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string cfg in new[] { "", activeConfig ?? "" })
            {
                try
                {
                    var mgr = doc.Extension?.CustomPropertyManager[cfg];
                    if (mgr == null) continue;
                    object namesObj = null, typesObj = null, valsObj = null, resolvedObj = null;
                    mgr.GetAll2(ref namesObj, ref typesObj, ref valsObj, ref resolvedObj);
                    if (namesObj is string[] names)
                    {
                        string[] resolved = resolvedObj as string[];
                        string[] rawVals = valsObj as string[];
                        for (int i = 0; i < names.Length; i++)
                        {
                            string n = names[i];
                            if (string.IsNullOrEmpty(n)) continue;
                            string v = (resolved != null && i < resolved.Length && !string.IsNullOrEmpty(resolved[i]))
                                ? resolved[i]
                                : ((rawVals != null && i < rawVals.Length) ? rawVals[i] : "");
                            map[n] = v ?? "";
                        }
                    }
                }
                catch { }
            }
            return map;
        }

        private static string FirstNonEmpty(Dictionary<string, string> props, params string[] keys)
        {
            if (props == null) return "";
            foreach (string k in keys)
            {
                if (props.TryGetValue(k, out string v) && !string.IsNullOrWhiteSpace(v))
                {
                    return v.Trim();
                }
            }
            return "";
        }

        private static void ApplyStandardView(IModelDoc2 doc, string view)
        {
            string v = (view ?? "iso").Trim().ToLowerInvariant().Replace('-', '_');
            switch (v)
            {
                case "front": doc.ShowNamedView2("*前视", (int)swStandardViews_e.swFrontView); break;
                case "back": doc.ShowNamedView2("*后视", (int)swStandardViews_e.swBackView); break;
                case "top": doc.ShowNamedView2("*上视", (int)swStandardViews_e.swTopView); break;
                case "bottom": doc.ShowNamedView2("*下视", (int)swStandardViews_e.swBottomView); break;
                case "left": doc.ShowNamedView2("*左视", (int)swStandardViews_e.swLeftView); break;
                case "right": doc.ShowNamedView2("*右视", (int)swStandardViews_e.swRightView); break;
                case "trimetric": doc.ShowNamedView2("*不等角轴测", (int)swStandardViews_e.swTrimetricView); break;
                case "dimetric": doc.ShowNamedView2("*二等角轴测", (int)swStandardViews_e.swDimetricView); break;
                case "normal_to": doc.ViewZoomTo2(0, 0, 0, 0, 0, 0); doc.ShowNamedView2("", (int)swStandardViews_e.swIsometricView); break;
                default: doc.ShowNamedView2("*等轴测", (int)swStandardViews_e.swIsometricView); break;
            }
        }

        private static string ResolveOutputPath(IModelDoc2 doc, string explicitPath, string suffix, string extWithDot)
        {
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                string full = Path.GetFullPath(explicitPath);
                if (Directory.Exists(full))
                {
                    string stemInDir = SafeFileStem(Path.GetFileNameWithoutExtension(doc.GetTitle()));
                    return Path.Combine(full, stemInDir + suffix + extWithDot);
                }
                if (!Path.HasExtension(full))
                {
                    full += extWithDot;
                }
                EnsureParentDir(full);
                return full;
            }

            string dir = GetDocDirectoryOrDesktop(doc);
            string docTitle = Safe(() => doc.GetTitle(), "Model");
            string stem = SafeFileStem(Path.GetFileNameWithoutExtension(docTitle));
            if (string.IsNullOrWhiteSpace(stem)) stem = "SolidWorks_Export";
            string outFile = Path.Combine(dir, stem + suffix + extWithDot);
            EnsureParentDir(outFile);
            return outFile;
        }

        private static string GetDocDirectoryOrDesktop(IModelDoc2 doc)
        {
            string p = Safe(() => doc.GetPathName(), "");
            if (!string.IsNullOrWhiteSpace(p))
            {
                string d = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) return d;
            }
            return System.Environment.GetFolderPath(System.Environment.SpecialFolder.DesktopDirectory);
        }

        private static void EnsureParentDir(string filePath)
        {
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        private static string SafeFileStem(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Model";
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            return name.Trim();
        }

        private static string CsvEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            {
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            }
            return s;
        }

        private static string DocTypeName(int dt)
        {
            switch ((swDocumentTypes_e)dt)
            {
                case swDocumentTypes_e.swDocPART: return "Part";
                case swDocumentTypes_e.swDocASSEMBLY: return "Assembly";
                case swDocumentTypes_e.swDocDRAWING: return "Drawing";
                default: return "None";
            }
        }

        private static Dictionary<string, object> Ok(string action, string message, Dictionary<string, object> data)
        {
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["action"] = action,
                ["message"] = message,
                ["data"] = data ?? new Dictionary<string, object>()
            };
        }

        private static Dictionary<string, object> Fail(string action, string error)
        {
            return new Dictionary<string, object>
            {
                ["ok"] = false,
                ["action"] = action,
                ["error"] = error ?? "操作失败"
            };
        }

        private static T Safe<T>(Func<T> fn, T fallback)
        {
            try { return fn(); } catch { return fallback; }
        }

        #endregion
    }
}
