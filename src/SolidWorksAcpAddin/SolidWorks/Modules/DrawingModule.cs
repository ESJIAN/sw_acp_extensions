using System;
using System.Collections.Generic;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks.Modules
{
    /// <summary>
    /// Encapsulates native SolidWorks 2D Drawing (.SLDDRW) operations:
    /// Sheet management & scale setup, Placing custom/flat-pattern model views,
    /// Auto-inserting 3D model dimensions, Center marks, Technical Requirement notes, and Drawing BOM tables.
    /// </summary>
    internal static class DrawingModule
    {
        private static IDrawingDoc RequireDrawing(IModelDoc2 doc)
        {
            if (doc.GetType() != (int)swDocumentTypes_e.swDocDRAWING || !(doc is IDrawingDoc drw))
            {
                throw new InvalidOperationException("当前活动文档不是二维工程图（.SLDDRW）。");
            }
            return drw;
        }

        public static Dictionary<string, object> ManageSheets(IModelDoc2 doc, Dictionary<string, object> args)
        {
            var drw = RequireDrawing(doc);
            string op = (JsonHelper.GetString(args, "operation", "list") ?? "list").Trim().ToLowerInvariant();
            string name = JsonHelper.GetString(args, "name", "");

            if (op == "activate")
            {
                if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("切换图纸页需提供 name。");
                if (!drw.ActivateSheet(name)) throw new InvalidOperationException($"无法切换到图纸页 `{name}`。");
            }
            else if (op == "add")
            {
                string sheetName = string.IsNullOrWhiteSpace(name) ? ("图纸" + DateTime.Now.ToString("HHmmss")) : name;
                double s1 = SwModuleHelpers.GetDouble(args, "scaleNumerator", 1.0);
                double s2 = SwModuleHelpers.GetDouble(args, "scaleDenominator", 1.0);
                bool firstAngle = !JsonHelper.GetBool(args, "thirdAngle", false);
                drw.NewSheet3(sheetName, (int)swDwgPaperSizes_e.swDwgPaperA3size, (int)swDwgTemplates_e.swDwgTemplateNone, s1, s2, firstAngle, "", 0.42, 0.297, "默认");
            }
            else if (op == "set_scale")
            {
                double s1 = SwModuleHelpers.GetDouble(args, "scaleNumerator", 1.0);
                double s2 = SwModuleHelpers.GetDouble(args, "scaleDenominator", 2.0);
                var sheet = drw.GetCurrentSheet() as ISheet;
                if (sheet != null)
                {
                    sheet.SetScale(s1, s2, false, false);
                    doc.EditRebuild3();
                }
            }

            var sheetNames = new List<string>();
            if (drw.GetSheetNames() is string[] names) sheetNames.AddRange(names);
            var curSheet = drw.GetCurrentSheet() as ISheet;

            return SwModuleHelpers.Ok("drawing_sheets", $"当前工程图共有 {sheetNames.Count} 张图纸", new Dictionary<string, object>
            {
                ["currentSheet"] = SwModuleHelpers.Safe(() => curSheet?.GetName(), ""),
                ["sheets"] = sheetNames
            });
        }

        public static Dictionary<string, object> AddView(IModelDoc2 doc, Dictionary<string, object> args)
        {
            var drw = RequireDrawing(doc);
            string modelPath = JsonHelper.GetString(args, "modelPath", "");

            if (string.IsNullOrWhiteSpace(modelPath))
            {
                // Infer referenced model path from existing first view on sheet if omitted
                var v = drw.GetFirstView() as IView;
                v = v?.GetNextView() as IView;
                modelPath = SwModuleHelpers.Safe(() => v?.GetReferencedModelName(), "");
            }

            if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            {
                throw new InvalidOperationException("请传入有效的三维模型路径 modelPath。");
            }

            string viewKey = (JsonHelper.GetString(args, "view", "front") ?? "front").Trim();
            string[] candidateViewNames;
            switch (viewKey.ToLowerInvariant())
            {
                case "front": candidateViewNames = new[] { "*前视", "*Front" }; break;
                case "top": candidateViewNames = new[] { "*上视", "*Top" }; break;
                case "right": candidateViewNames = new[] { "*右视", "*Right" }; break;
                case "left": candidateViewNames = new[] { "*左视", "*Left" }; break;
                case "back": candidateViewNames = new[] { "*后视", "*Back" }; break;
                case "bottom": candidateViewNames = new[] { "*下视", "*Bottom" }; break;
                case "iso":
                case "isometric": candidateViewNames = new[] { "*等轴测", "*Isometric" }; break;
                case "flat":
                case "flat_pattern": candidateViewNames = new[] { "*平板型式", "(A) 平板型式", "*Flat pattern", "(A) Flat pattern" }; break;
                default: candidateViewNames = new[] { viewKey }; break;
            }

            double xM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "xMm", 150.0));
            double yM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "yMm", 150.0));

            IView createdView = null;
            foreach (string vn in candidateViewNames)
            {
                createdView = drw.CreateDrawViewFromModelView3(Path.GetFullPath(modelPath), vn, xM, yM, 0);
                if (createdView != null) break;
            }

            if (createdView == null)
            {
                throw new InvalidOperationException($"插入工程视图 `{viewKey}` 失败。");
            }

            doc.EditRebuild3();
            return SwModuleHelpers.Ok("drawing_add_view", $"已在工程图中插入视图 `{createdView.Name}`", new Dictionary<string, object>
            {
                ["viewName"] = createdView.Name
            });
        }

        public static Dictionary<string, object> Annotate(ISldWorks swApp, IModelDoc2 doc, Dictionary<string, object> args)
        {
            var drw = RequireDrawing(doc);
            string op = (JsonHelper.GetString(args, "operation", "auto_dimensions") ?? "auto_dimensions").Trim().ToLowerInvariant();

            switch (op)
            {
                case "auto_dimensions":
                {
                    int types = (int)swInsertAnnotation_e.swInsertDimensionsMarkedForDrawing
                                | (int)swInsertAnnotation_e.swInsertDimensionsNotMarkedForDrawing;
                    object inserted = drw.InsertModelAnnotations3(
                        (int)swImportModelItemsSource_e.swImportModelItemsFromEntireModel,
                        types,
                        true,
                        false,
                        false,
                        true);
                    int count = (inserted is object[] arr) ? arr.Length : 0;
                    return SwModuleHelpers.Ok("drawing_annotate", $"已自动向全部工程视图插入 {count} 个模型驱动尺寸", new Dictionary<string, object>
                    {
                        ["insertedDimensionCount"] = count
                    });
                }

                case "center_marks":
                {
                    int insertedMarks = 0;
                    var view = drw.GetFirstView() as IView;
                    view = view?.GetNextView() as IView; // Skip sheet background view
                    while (view != null)
                    {
                        doc.ClearSelection2(true);
                        doc.Extension.SelectByID2(view.Name, "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0);
                        var cm = drw.InsertCenterMark3((int)swCenterMarkStyle_e.swCenterMark_Single, true, true);
                        if (cm != null) insertedMarks++;
                        view = view.GetNextView() as IView;
                    }
                    return SwModuleHelpers.Ok("drawing_annotate", $"已为工程图视图自动添加圆孔/槽口中心符号线", new Dictionary<string, object>
                    {
                        ["processedViews"] = insertedMarks
                    });
                }

                case "add_note":
                {
                    string text = JsonHelper.GetString(args, "text", "技术要求：\r\n1. 未注公差按 GB/T 1804-m 执行；\r\n2. 去除毛刺及锐边倒钝。");
                    double xM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "xMm", 45.0));
                    double yM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "yMm", 65.0));

                    var note = doc.InsertNote(text) as INote;
                    if (note == null) throw new InvalidOperationException("插入工程图文本注释失败。");
                    if (note.GetAnnotation() is IAnnotation ann)
                    {
                        ann.SetLeader3((int)swLeaderStyle_e.swNO_LEADER, 0, true, false, false, false);
                        ann.SetPosition2(xM, yM, 0);
                    }
                    doc.GraphicsRedraw2();
                    return SwModuleHelpers.Ok("drawing_annotate", "已在图纸指定位置插入文本注释/技术要求", new Dictionary<string, object>
                    {
                        ["xMm"] = SwModuleHelpers.MToMm(xM),
                        ["yMm"] = SwModuleHelpers.MToMm(yM)
                    });
                }

                case "insert_bom_table":
                {
                    var view = drw.GetFirstView() as IView;
                    view = view?.GetNextView() as IView;
                    if (view == null) throw new InvalidOperationException("当前图纸页中没有任何模型视图，无法挂载 BOM 明细表。");

                    string bomTpl = JsonHelper.GetString(args, "template", "");
                    if (string.IsNullOrWhiteSpace(bomTpl))
                    {
                        string exeDir = SwModuleHelpers.Safe(() => swApp.GetExecutablePath(), @"D:\Mechanicals\SolidworksCrop\SOLIDWORKS (2)");
                        string candidate = Path.Combine(exeDir, @"lang\chinese-simplified\bom-standard.sldbomtbt");
                        if (!File.Exists(candidate)) candidate = Path.Combine(exeDir, @"lang\english\bom-standard.sldbomtbt");
                        bomTpl = candidate;
                    }

                    double xM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "xMm", 390.0));
                    double yM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "yMm", 80.0));
                    var bomAnn = view.InsertBomTable4(
                        false, xM, yM,
                        (int)swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_BottomRight,
                        (int)swBomType_e.swBomType_PartsOnly,
                        "", bomTpl, false, 0, false);

                    if (bomAnn == null) throw new InvalidOperationException($"插入工程图 BOM 明细表失败 (模板: {bomTpl})。");
                    return SwModuleHelpers.Ok("drawing_annotate", "已在工程图中插入标准零件明细表", new Dictionary<string, object>
                    {
                        ["template"] = bomTpl
                    });
                }

                default:
                    throw new InvalidOperationException($"不支持的工程图标注操作 `{op}`（支持 auto_dimensions, center_marks, add_note, insert_bom_table）。");
            }
        }
    }
}
