using System;
using System.Collections.Generic;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks.Modules
{
    /// <summary>
    /// Encapsulates native SolidWorks Assembly operations:
    /// Component listing, Inserting external parts/sub-assemblies, Fix/Float/Hide/Show/Suppress/Move/Delete components,
    /// Adding Mates (Coincident, Parallel, Perpendicular, Tangent, Concentric, Distance, Angle, Lock), and Exploded Views.
    /// </summary>
    internal static class AssemblyModule
    {
        private static IAssemblyDoc RequireAssembly(IModelDoc2 doc)
        {
            if (doc.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY || !(doc is IAssemblyDoc assy))
            {
                throw new InvalidOperationException("当前活动文档不是装配体（.SLDASM）。");
            }
            return assy;
        }

        public static Dictionary<string, object> ListComponents(IModelDoc2 doc, Dictionary<string, object> args)
        {
            var assy = RequireAssembly(doc);
            bool topLevelOnly = JsonHelper.GetBool(args, "topLevelOnly", true);
            var list = new List<Dictionary<string, object>>();

            if (assy.GetComponents(topLevelOnly) is object[] comps)
            {
                foreach (object co in comps)
                {
                    if (!(co is IComponent2 c)) continue;
                    double[] origin = { 0, 0, 0 };
                    if (SwModuleHelpers.Safe(() => c.Transform2?.ArrayData as double[], null) is double[] m && m.Length >= 12)
                    {
                        origin = new[]
                        {
                            Math.Round(m[9] * 1000.0, 3),
                            Math.Round(m[10] * 1000.0, 3),
                            Math.Round(m[11] * 1000.0, 3)
                        };
                    }

                    list.Add(new Dictionary<string, object>
                    {
                        ["name"] = SwModuleHelpers.Safe(() => c.Name2, ""),
                        ["path"] = SwModuleHelpers.Safe(() => c.GetPathName(), ""),
                        ["configuration"] = SwModuleHelpers.Safe(() => c.ReferencedConfiguration, ""),
                        ["isFixed"] = SwModuleHelpers.Safe(() => c.IsFixed(), false),
                        ["isSuppressed"] = SwModuleHelpers.Safe(() => c.IsSuppressed(), false),
                        ["isHidden"] = SwModuleHelpers.Safe(() => c.IsHidden(false), false),
                        ["originMm"] = origin
                    });
                }
            }

            return SwModuleHelpers.Ok("assembly_components", $"共读取 {list.Count} 个装配体零部件实例", new Dictionary<string, object>
            {
                ["count"] = list.Count,
                ["components"] = list
            });
        }

        public static Dictionary<string, object> InsertComponent(ISldWorks swApp, IModelDoc2 doc, Dictionary<string, object> args)
        {
            var assy = RequireAssembly(doc);
            string compPath = JsonHelper.GetString(args, "path", "");
            if (string.IsNullOrWhiteSpace(compPath) || !File.Exists(compPath))
            {
                throw new InvalidOperationException($"要插入的零部件文件不存在: `{compPath}`");
            }

            string fullPath = Path.GetFullPath(compPath);
            string assyTitle = doc.GetTitle();
            string config = JsonHelper.GetString(args, "configuration", "");

            // SolidWorks API rule: AddComponent5 requires the component document to be loaded in memory first.
            // Open silently with DocumentVisible(false) inside try/finally so we don't leak MDI child windows / GDI handles.
            string ext = Path.GetExtension(fullPath).ToLowerInvariant();
            int compType = ext == ".sldasm" ? (int)swDocumentTypes_e.swDocASSEMBLY : (int)swDocumentTypes_e.swDocPART;
            IModelDoc2 compDoc = null;
            foreach (var existing in SwModuleHelpers.GetOpenDocumentsSafe(swApp))
            {
                string existingPath = SwModuleHelpers.Safe(() => existing.GetPathName(), "");
                if (!string.IsNullOrEmpty(existingPath) && string.Equals(Path.GetFullPath(existingPath), fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    compDoc = existing;
                    break;
                }
            }

            if (compDoc == null)
            {
                int openErr = 0, openWarn = 0;
                try
                {
                    swApp.DocumentVisible(false, compType);
                    compDoc = swApp.OpenDoc6(fullPath, compType, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, config ?? "", ref openErr, ref openWarn);
                }
                finally
                {
                    SwModuleHelpers.RestoreDocumentVisibility(swApp);
                }
            }

            int actErr = 0;
            swApp.ActivateDoc3(assyTitle, true, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr);

            double xM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "xMm", 0));
            double yM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "yMm", 0));
            double zM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "zMm", 0));

            int cfgOpt = (int)swAddComponentConfigOptions_e.swAddComponentConfigOptions_CurrentSelectedConfig;

            var added = assy.AddComponent5(fullPath, cfgOpt, "", !string.IsNullOrWhiteSpace(config), config ?? "", xM, yM, zM);
            if (added == null)
            {
                throw new InvalidOperationException($"插入零部件 `{fullPath}` 失败。");
            }

            if (JsonHelper.GetBool(args, "fix", false))
            {
                doc.ClearSelection2(true);
                added.Select4(false, null, false);
                assy.FixComponent();
            }

            // Close any standalone clean MDI child window for the inserted component while keeping its reference in the assembly.
            string closedCompWindow = null;
            bool keepCompWindow = SwModuleHelpers.GetBoolAny(args, false, "keepComponentWindow", "keep_component_window");
            if (!keepCompWindow && compDoc != null)
            {
                string compTitle = SwModuleHelpers.Safe(() => compDoc.GetTitle(), "");
                if (!string.IsNullOrWhiteSpace(compTitle) &&
                    !string.Equals(compTitle, assyTitle, StringComparison.OrdinalIgnoreCase) &&
                    !SwModuleHelpers.Safe(() => compDoc.GetSaveFlag(), false))
                {
                    try
                    {
                        swApp.CloseDoc(compTitle);
                        closedCompWindow = compTitle;
                    }
                    catch { }
                }
            }

            int reactErr = 0;
            swApp.ActivateDoc3(assyTitle, true, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref reactErr);
            doc.EditRebuild3();
            doc.ViewZoomtofit2();

            var data = new Dictionary<string, object>
            {
                ["componentName"] = added.Name2,
                ["path"] = fullPath,
                ["openWindowCount"] = SwModuleHelpers.GetOpenModelWindowCount(swApp)
            };
            if (!string.IsNullOrEmpty(closedCompWindow)) data["closedComponentWindow"] = closedCompWindow;

            return SwModuleHelpers.Ok("assembly_insert_component", $"已插入零部件 `{added.Name2}`" + (closedCompWindow != null ? $"（已自动关闭独立子窗口 `{closedCompWindow}`）" : ""), data);
        }

        public static Dictionary<string, object> ComponentOperation(ISldWorks swApp, IModelDoc2 doc, Dictionary<string, object> args)
        {
            var assy = RequireAssembly(doc);
            string compName = JsonHelper.GetString(args, "name", null) ?? JsonHelper.GetString(args, "component", null);
            string op = (JsonHelper.GetString(args, "operation", "fix") ?? "fix").Trim().ToLowerInvariant();

            IComponent2 target = null;
            if (!string.IsNullOrWhiteSpace(compName))
            {
                if (assy.GetComponents(false) is object[] comps)
                {
                    foreach (object co in comps)
                    {
                        if (co is IComponent2 c && string.Equals(c.Name2, compName, StringComparison.OrdinalIgnoreCase))
                        {
                            target = c;
                            break;
                        }
                    }
                }
                if (target == null) throw new InvalidOperationException($"未找到装配体组件 `{compName}`。");
                doc.ClearSelection2(true);
                target.Select4(false, null, false);
            }
            else
            {
                var selMgr = doc.SelectionManager as ISelectionMgr;
                if (selMgr != null && selMgr.GetSelectedObjectCount2(-1) > 0)
                {
                    target = (selMgr.GetSelectedObjectsComponent4(1, -1) ?? selMgr.GetSelectedObject6(1, -1)) as IComponent2;
                }
            }

            if (target == null)
            {
                throw new InvalidOperationException("请指定组件实例名称 name（如 `Part1-1`）或先在装配体中选中一个组件。");
            }

            string targetLabel = target.Name2;
            switch (op)
            {
                case "fix":
                    assy.FixComponent();
                    break;
                case "float":
                case "unfix":
                    assy.UnfixComponent();
                    break;
                case "suppress":
                    target.SetSuppression2((int)swComponentSuppressionState_e.swComponentSuppressed);
                    break;
                case "unsuppress":
                case "resolve":
                    target.SetSuppression2((int)swComponentSuppressionState_e.swComponentResolved);
                    break;
                case "hide":
                    doc.HideComponent2();
                    break;
                case "show":
                    doc.ShowComponent2();
                    break;
                case "move":
                {
                    var mathUtil = swApp.GetMathUtility() as IMathUtility;
                    var curXform = target.Transform2;
                    double[] arr = (curXform?.ArrayData as double[]) ?? new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 };
                    if (args.ContainsKey("xMm") || args.ContainsKey("yMm") || args.ContainsKey("zMm"))
                    {
                        arr[9] = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "xMm", arr[9] * 1000.0));
                        arr[10] = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "yMm", arr[10] * 1000.0));
                        arr[11] = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "zMm", arr[11] * 1000.0));
                    }
                    else
                    {
                        arr[9] += SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "dxMm", 0));
                        arr[10] += SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "dyMm", 0));
                        arr[11] += SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "dzMm", 0));
                    }
                    if (mathUtil?.CreateTransform(arr) is MathTransform newXf)
                    {
                        target.Transform2 = newXf;
                    }
                    break;
                }
                case "delete":
                    doc.EditDelete();
                    break;
                default:
                    throw new InvalidOperationException($"不支持的组件操作 `{op}`（支持 fix, float, suppress, unsuppress, hide, show, move, delete）。");
            }

            doc.EditRebuild3();
            return SwModuleHelpers.Ok("assembly_component_op", $"组件 `{targetLabel}` 已执行 `{op}`", new Dictionary<string, object>
            {
                ["componentName"] = targetLabel,
                ["operation"] = op
            });
        }

        public static Dictionary<string, object> AddMate(IModelDoc2 doc, Dictionary<string, object> args)
        {
            var assy = RequireAssembly(doc);
            string mateKind = (JsonHelper.GetString(args, "mateType", "coincident") ?? "coincident").Trim().ToLowerInvariant();

            // Optional named entity selection: e.g. entity1="前视基准面@Part1-1@Assy", entity2="前视基准面@Part2-1@Assy"
            string ent1 = JsonHelper.GetString(args, "entity1", null);
            string ent2 = JsonHelper.GetString(args, "entity2", null);
            string entType1 = JsonHelper.GetString(args, "entity1Type", "PLANE");
            string entType2 = JsonHelper.GetString(args, "entity2Type", "PLANE");

            if (!string.IsNullOrWhiteSpace(ent1) && !string.IsNullOrWhiteSpace(ent2))
            {
                doc.ClearSelection2(true);
                if (!doc.Extension.SelectByID2(ent1, entType1, 0, 0, 0, false, 1, null, 0))
                    throw new InvalidOperationException($"无法选中配合实体 1: `{ent1}` ({entType1})");
                if (!doc.Extension.SelectByID2(ent2, entType2, 0, 0, 0, true, 1, null, 0))
                    throw new InvalidOperationException($"无法选中配合实体 2: `{ent2}` ({entType2})");
            }
            else
            {
                // Re-mark current 2 selected entities with Mark=1 required by AddMate5
                var selMgr = doc.SelectionManager as ISelectionMgr;
                if (selMgr == null || selMgr.GetSelectedObjectCount2(-1) < 2)
                {
                    throw new InvalidOperationException("添加配合前请先在装配体中按住 Ctrl 选中 2 个面/边/轴/基准面，或传入 entity1 与 entity2。");
                }
                for (int i = 1; i <= selMgr.GetSelectedObjectCount2(-1); i++)
                {
                    selMgr.SetSelectedObjectMark(i, 1, (int)swSelectionMarkAction_e.swSelectionMarkSet);
                }
            }

            int swMateType;
            switch (mateKind)
            {
                case "parallel": swMateType = (int)swMateType_e.swMatePARALLEL; break;
                case "perpendicular": swMateType = (int)swMateType_e.swMatePERPENDICULAR; break;
                case "tangent": swMateType = (int)swMateType_e.swMateTANGENT; break;
                case "concentric": swMateType = (int)swMateType_e.swMateCONCENTRIC; break;
                case "distance": swMateType = (int)swMateType_e.swMateDISTANCE; break;
                case "angle": swMateType = (int)swMateType_e.swMateANGLE; break;
                case "lock": swMateType = (int)swMateType_e.swMateLOCK; break;
                default: swMateType = (int)swMateType_e.swMateCOINCIDENT; break;
            }

            string alignStr = (JsonHelper.GetString(args, "align", "closest") ?? "closest").Trim().ToLowerInvariant();
            int swAlign = alignStr == "aligned"
                ? (int)swMateAlign_e.swMateAlignALIGNED
                : (alignStr == "anti_aligned" ? (int)swMateAlign_e.swMateAlignANTI_ALIGNED : (int)swMateAlign_e.swMateAlignCLOSEST);

            bool flip = JsonHelper.GetBool(args, "flip", false);
            double distM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "distanceMm", 0.0));
            double angleRad = SwModuleHelpers.DegToRad(SwModuleHelpers.GetDouble(args, "angleDeg", 0.0));
            bool lockRot = JsonHelper.GetBool(args, "lockRotation", false);

            int mateErr = 0;
            var mate = assy.AddMate5(
                swMateType, swAlign, flip,
                distM, distM, distM,
                1.0, 1.0,
                angleRad, angleRad, angleRad,
                false, lockRot, 0, out mateErr);

            doc.ClearSelection2(true);
            doc.EditRebuild3();

            if (mate == null || mateErr != (int)swAddMateError_e.swAddMateError_NoError)
            {
                throw new InvalidOperationException($"添加 `{mateKind}` 配合失败 (mateErrorCode={mateErr}，可能存在过定义或实体类型不兼容)。");
            }

            var mateFeat = mate as IFeature;
            return SwModuleHelpers.Ok("assembly_add_mate", $"已成功添加 `{mateKind}` 配合 `{mateFeat?.Name ?? "Mate"}`", new Dictionary<string, object>
            {
                ["mateName"] = mateFeat?.Name ?? "",
                ["mateType"] = mateKind
            });
        }

        public static Dictionary<string, object> ExplodeView(IModelDoc2 doc, Dictionary<string, object> args)
        {
            var assy = RequireAssembly(doc);
            string op = (JsonHelper.GetString(args, "operation", "list") ?? "list").Trim().ToLowerInvariant();

            if (op == "create")
            {
                assy.CreateExplodedView();
            }
            else if (op == "show" || op == "collapse")
            {
                bool showIt = op == "show" && JsonHelper.GetBool(args, "show", true);
                string viewName = JsonHelper.GetString(args, "name", "");
                if (string.IsNullOrEmpty(viewName) && assy.GetExplodedViewNames() is string[] existing && existing.Length > 0)
                {
                    viewName = existing[0];
                }
                if (!string.IsNullOrEmpty(viewName))
                {
                    assy.ShowExploded2(showIt, viewName);
                }
            }

            var names = new List<string>();
            if (SwModuleHelpers.Safe(() => assy.GetExplodedViewNames() as string[], null) is string[] arr)
            {
                names.AddRange(arr);
            }

            return SwModuleHelpers.Ok("assembly_explode", $"当前装配体共有 {names.Count} 个爆炸视图", new Dictionary<string, object>
            {
                ["explodedViews"] = names
            });
        }
    }
}
