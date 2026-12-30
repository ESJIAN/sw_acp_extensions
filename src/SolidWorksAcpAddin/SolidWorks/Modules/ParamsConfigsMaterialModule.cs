using System;
using System.Collections.Generic;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks.Modules
{
    /// <summary>
    /// Encapsulates native SolidWorks Parameters, Global Variables & Equations, Multi-Configuration management,
    /// and Material database assignment.
    /// </summary>
    internal static class ParamsConfigsMaterialModule
    {
        public static Dictionary<string, object> ListAllDimensions(IModelDoc2 doc)
        {
            var allDims = new List<Dictionary<string, object>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CollectFromFeature(IFeature feat)
            {
                if (feat == null) return;
                string fName = SwModuleHelpers.Safe(() => feat.Name, "");
                string fType = SwModuleHelpers.Safe(() => feat.GetTypeName2(), "");

                var dd = SwModuleHelpers.Safe(() => feat.GetFirstDisplayDimension() as IDisplayDimension, null);
                int guard = 0;
                while (dd != null && guard++ < 50)
                {
                    var d = SwModuleHelpers.Safe(() => dd.GetDimension2(0) as IDimension, null);
                    if (d != null && !string.IsNullOrEmpty(d.FullName) && seen.Add(d.FullName))
                    {
                        swDimensionType_e dt = (swDimensionType_e)SwModuleHelpers.Safe(() => d.GetType(), 0);
                        bool isAng = dt == swDimensionType_e.swAngularDimension || dt == swDimensionType_e.swAngularOrdinateDimension;
                        bool isScalar = dt == swDimensionType_e.swScalarDimension;
                        double val = isAng ? SwModuleHelpers.RadToDeg(d.SystemValue) : (isScalar ? d.SystemValue : SwModuleHelpers.MToMm(d.SystemValue));
                        string unit = isAng ? "deg" : (isScalar ? "" : "mm");

                        allDims.Add(new Dictionary<string, object>
                        {
                            ["name"] = d.FullName,
                            ["featureName"] = fName,
                            ["featureType"] = fType,
                            ["value"] = Math.Round(val, 5),
                            ["unit"] = unit,
                            ["readOnly"] = SwModuleHelpers.Safe(() => d.ReadOnly, false)
                        });
                    }
                    dd = SwModuleHelpers.Safe(() => feat.GetNextDisplayDimension(dd) as IDisplayDimension, null);
                }
            }

            var f = doc.FirstFeature() as IFeature;
            while (f != null)
            {
                CollectFromFeature(f);
                var sub = SwModuleHelpers.Safe(() => f.GetFirstSubFeature() as IFeature, null);
                int sGuard = 0;
                while (sub != null && sGuard++ < 10)
                {
                    CollectFromFeature(sub);
                    sub = SwModuleHelpers.Safe(() => sub.GetNextSubFeature() as IFeature, null);
                }
                f = f.GetNextFeature() as IFeature;
            }

            return SwModuleHelpers.Ok("list_dimensions", $"共读取 {allDims.Count} 个模型尺寸参数", new Dictionary<string, object>
            {
                ["count"] = allDims.Count,
                ["dimensions"] = allDims
            });
        }

        public static Dictionary<string, object> Equations(IModelDoc2 doc, Dictionary<string, object> args)
        {
            var eqMgr = doc.GetEquationMgr();
            if (eqMgr == null) throw new InvalidOperationException("无法访问当前文档的方程式管理器（IEquationMgr）。");

            string op = (JsonHelper.GetString(args, "operation", "list") ?? "list").Trim().ToLowerInvariant();

            if (op == "add" || op == "set")
            {
                string expr = JsonHelper.GetString(args, "equation", null);
                if (string.IsNullOrWhiteSpace(expr))
                {
                    string varName = JsonHelper.GetString(args, "name", "");
                    string varVal = JsonHelper.GetString(args, "value", "");
                    if (!string.IsNullOrWhiteSpace(varName))
                    {
                        string lhs = varName.StartsWith("\"") ? varName : ("\"" + varName + "\"");
                        expr = $"{lhs} = {varVal}";
                    }
                }
                if (string.IsNullOrWhiteSpace(expr))
                {
                    throw new InvalidOperationException("请传入 equation 表达式，例如 `\"Thickness\" = 3mm` 或 `\"D2@草图1\" = \"D1@草图1\" * 0.5`。");
                }

                // Check if LHS already exists -> update in-place; else add new
                string lhsKey = expr.Split('=')[0].Trim();
                int updatedIdx = -1;
                int existingCount = eqMgr.GetCount();
                for (int i = 0; i < existingCount; i++)
                {
                    string cur = eqMgr.Equation[i] ?? "";
                    if (cur.Split('=')[0].Trim().Equals(lhsKey, StringComparison.OrdinalIgnoreCase))
                    {
                        eqMgr.Equation[i] = expr;
                        updatedIdx = i;
                        break;
                    }
                }

                if (updatedIdx < 0)
                {
                    updatedIdx = eqMgr.Add2(-1, expr, true);
                }

                doc.EditRebuild3();
            }
            else if (op == "delete")
            {
                int idx = JsonHelper.GetInt(args, "index", -1);
                if (idx < 0) throw new InvalidOperationException("删除方程式需提供有效的 index (从 0 开始)。");
                eqMgr.Delete(idx);
                doc.EditRebuild3();
            }

            int count = eqMgr.GetCount();
            var items = new List<Dictionary<string, object>>();
            for (int i = 0; i < count; i++)
            {
                items.Add(new Dictionary<string, object>
                {
                    ["index"] = i,
                    ["equation"] = eqMgr.Equation[i] ?? "",
                    ["value"] = eqMgr.Value[i],
                    ["suppressed"] = eqMgr.Suppression[i]
                });
            }

            return SwModuleHelpers.Ok("equations", $"当前文档共有 {items.Count} 条全局变量/方程式", new Dictionary<string, object>
            {
                ["count"] = items.Count,
                ["equations"] = items
            });
        }

        public static Dictionary<string, object> Configurations(IModelDoc2 doc, Dictionary<string, object> args)
        {
            string op = (JsonHelper.GetString(args, "operation", "list") ?? "list").Trim().ToLowerInvariant();
            string name = JsonHelper.GetString(args, "name", "");

            switch (op)
            {
                case "activate":
                    if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("切换配置需传入 name。");
                    if (!doc.ShowConfiguration2(name))
                    {
                        throw new InvalidOperationException($"切换到配置 `{name}` 失败（请确认配置名称存在）。");
                    }
                    doc.EditRebuild3();
                    break;

                case "add":
                    if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("新建配置需传入 name。");
                    string comment = JsonHelper.GetString(args, "comment", "");
                    string parentCfg = JsonHelper.GetString(args, "parent", "");
                    var added = doc.ConfigurationManager?.AddConfiguration2(name, comment, "", 0, parentCfg ?? "", "", true);
                    if (added == null) throw new InvalidOperationException($"新建配置 `{name}` 失败。");
                    break;

                case "delete":
                    if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("删除配置需传入 name。");
                    if (!doc.DeleteConfiguration2(name))
                    {
                        throw new InvalidOperationException($"删除配置 `{name}` 失败（当前处于激活状态的配置无法直接删除）。");
                    }
                    break;
            }

            var cfgList = new List<string>();
            if (doc.GetConfigurationNames() is string[] names) cfgList.AddRange(names);
            string active = SwModuleHelpers.Safe(() => doc.ConfigurationManager?.ActiveConfiguration?.Name, "");

            return SwModuleHelpers.Ok("configurations", $"活动配置: `{active}`（共 {cfgList.Count} 个配置）", new Dictionary<string, object>
            {
                ["activeConfiguration"] = active,
                ["configurations"] = cfgList
            });
        }

        public static Dictionary<string, object> Material(ISldWorks swApp, IModelDoc2 doc, Dictionary<string, object> args)
        {
            if (!(doc is IPartDoc part))
            {
                throw new InvalidOperationException("材质设置仅适用于零件文档（.SLDPRT）。");
            }

            string config = JsonHelper.GetString(args, "configuration", null)
                            ?? SwModuleHelpers.Safe(() => doc.ConfigurationManager?.ActiveConfiguration?.Name, "");
            string setMatName = JsonHelper.GetString(args, "name", null) ?? JsonHelper.GetString(args, "material", null);

            if (!string.IsNullOrWhiteSpace(setMatName))
            {
                string dbPath = JsonHelper.GetString(args, "database", null);
                if (string.IsNullOrWhiteSpace(dbPath))
                {
                    dbPath = ResolveStandardMaterialDatabase(swApp, setMatName);
                }

                part.SetMaterialPropertyName2(config, dbPath ?? "", setMatName);
                doc.EditRebuild3();
            }

            string outDb = "";
            string currentMat = SwModuleHelpers.Safe(() => part.GetMaterialPropertyName2(config, out outDb), "");
            if (!string.IsNullOrWhiteSpace(setMatName) && string.IsNullOrWhiteSpace(currentMat))
            {
                throw new InvalidOperationException($"未能匹配材质名称 `{setMatName}`（常用标准名称示例：`普通碳钢`、`1060 合金`、`6061 合金`、`AISI 304`、`ABS`、`黄铜`、`Plain Carbon Steel`、`6061 Alloy`）。");
            }

            return SwModuleHelpers.Ok("material", $"当前零件材质: `{(string.IsNullOrEmpty(currentMat) ? "未指定" : currentMat)}`", new Dictionary<string, object>
            {
                ["material"] = currentMat ?? "",
                ["database"] = outDb ?? "",
                ["configuration"] = config
            });
        }

        private static string ResolveStandardMaterialDatabase(ISldWorks swApp, string requestedMaterial)
        {
            try
            {
                string exeDir = SwModuleHelpers.Safe(() => swApp.GetExecutablePath(), @"D:\Mechanicals\SolidworksCrop\SOLIDWORKS (2)");
                string[] candidates =
                {
                    Path.Combine(exeDir, @"lang\chinese-simplified\sldmaterials\solidworks materials.sldmat"),
                    Path.Combine(exeDir, @"lang\chinese-simplified\sldmaterials\GB.sldmat"),
                    Path.Combine(exeDir, @"lang\english\sldmaterials\solidworks materials.sldmat")
                };

                foreach (string c in candidates)
                {
                    if (File.Exists(c))
                    {
                        string xml = File.ReadAllText(c);
                        if (xml.IndexOf("\"" + requestedMaterial + "\"", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return c;
                        }
                    }
                }

                foreach (string c in candidates)
                {
                    if (File.Exists(c)) return c;
                }
            }
            catch { }
            return "solidworks materials.sldmat";
        }
    }
}
